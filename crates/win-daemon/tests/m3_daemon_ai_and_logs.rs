use std::sync::Arc;
use std::time::Duration;

use axum::routing::post;
use axum::{Json, Router};
use chrono::{NaiveDate, Utc};
use futures_util::StreamExt;
use schedule_core::{ScheduleRepository, Semester};
use serde_json::json;
use tempfile::tempdir;
use tokio_tungstenite::connect_async;
use win_ai_mail::{
    AiInvocationRecord, AiInvocationSummary, AiMailService, InMemorySecretStore,
    IngestEmailOutcome, LlmPresetKind, LlmProviderConfig, RegionEndpoint, SystemLogEntry,
};
use win_daemon::{spawn_daemon_servers_with_services, DaemonWsEvent};

async fn mock_llm_handler(Json(req): Json<serde_json::Value>) -> Json<serde_json::Value> {
    let parts=req["messages"][1]["content"].as_array().unwrap();
    assert_eq!(parts.len(),3);
    for page in &parts[1..] {
        assert!(page["image_url"]["url"].as_str().unwrap().starts_with("data:image/png;base64,"));
    }
    let extraction = json!({
        "summary": "Quiz notice",
        "proposals": [{
            "category": "PERSONAL_EVENT",
            "title": "Study Group Review",
            "date": "2026-10-21",
            "start_time": "16:00",
            "end_time": "17:30",
            "location": "Library",
            "evidence_quote": "Study Group Review on 2026-10-21 16:00-17:30"
        }]
    });
    Json(json!({
        "choices": [{ "message": { "content": extraction.to_string() } }],
        "usage": { "prompt_tokens": 100, "completion_tokens": 50, "total_tokens": 150 }
    }))
}

#[tokio::test]
async fn daemon_exposes_ai_proposals_logs_and_binary_file_streaming() {
    let tmp = tempdir().unwrap();
    let mock_router = Router::new().route("/chat/completions", post(mock_llm_handler));
    let mock_listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
    let mock_addr = mock_listener.local_addr().unwrap();
    tokio::spawn(async move {
        axum::serve(mock_listener, mock_router).await.unwrap();
    });

    let ai_mail = AiMailService::open_in_memory(
        tmp.path().join("cache"),
        Arc::new(InMemorySecretStore::default()),
    )
    .unwrap();
    let handle = spawn_daemon_servers_with_services(
        ScheduleRepository::open_in_memory().unwrap(),
        ai_mail,
        "127.0.0.1:0".parse().unwrap(),
        "127.0.0.1:0".parse().unwrap(),
        false,
    )
    .await
    .unwrap();

    let base = format!("http://{}", handle.loopback_addr);
    let http = reqwest::Client::new();

    let (mut ws, _) = connect_async(format!(
        "ws://{}/ws/events?token={}",
        handle.loopback_addr, handle.auth_token
    ))
    .await
    .unwrap();

    // Configure Kimi mock endpoint via Loopback REST.
    let cfg = LlmProviderConfig::from_preset(
        LlmPresetKind::Kimi,
        RegionEndpoint::CustomUrl(format!("http://{mock_addr}")),
    );
    http.put(format!("{base}/api/v1/ai/provider-config"))
        .bearer_auth(&handle.auth_token)
        .json(&json!({ "config": cfg, "api_key": "sk-test-secret" }))
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap();

    // Create a semester so calendar range works cleanly.
    let sem = Semester::new(
        "Fall 2026",
        NaiveDate::from_ymd_opt(2026, 9, 1).unwrap(),
        NaiveDate::from_ymd_opt(2026, 12, 5).unwrap(),
    )
    .unwrap();
    http.post(format!("{base}/api/v1/semesters"))
        .bearer_auth(&handle.auth_token)
        .json(&sem)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap();
    let _ = tokio::time::timeout(Duration::from_secs(3), ws.next()).await;

    // Ingest a raw email with an embedded PNG > 2 KB.
    let mut png_bytes = Vec::new();
    {
        let mut enc = png::Encoder::new(&mut png_bytes, 64, 64);
        enc.set_color(png::ColorType::Rgba);
        enc.set_depth(png::BitDepth::Eight);
        enc.set_compression(png::Compression::Fast);
        let mut w = enc.write_header().unwrap();
        let data: Vec<u8> = (0..(64 * 64 * 4))
            .map(|i| ((i * 37) ^ (i >> 3)) as u8)
            .collect();
        w.write_image_data(&data).unwrap();
    }
    use base64::engine::general_purpose::STANDARD;
    use base64::Engine;
    let raw_eml = format!(
        "From: advisor@ust.hk\r\nSubject: Study Group Review\r\nMIME-Version: 1.0\r\nContent-Type: multipart/related; boundary=\"B\"\r\n\r\n--B\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<p>Study Group Review on 2026-10-21 16:00-17:30</p><img src=\"cid:img1\"/>\r\n--B\r\nContent-Type: image/png; name=\"p.png\"\r\nContent-Transfer-Encoding: base64\r\nContent-ID: <img1>\r\n\r\n{}\r\n--B--\r\n",
        STANDARD.encode(&png_bytes)
    );

    let outcome: IngestEmailOutcome = http
        .post(format!("{base}/api/v1/ai/ingest-raw-email"))
        .bearer_auth(&handle.auth_token)
        .json(&json!({ "raw_eml": raw_eml }))
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap();
    assert!(outcome.trace_id.is_none() && !outcome.is_filtered);
    let id=outcome.message_id;
    let endpoint=format!("{base}/api/v1/mail/messages");
    let list:serde_json::Value = http.get(&endpoint).bearer_auth(&handle.auth_token)
        .send().await.unwrap().json().await.unwrap();
    assert_eq!(list[0]["message_id"],id);
    assert_eq!(list[0]["subject"],"Study Group Review");
    assert_eq!(list[0]["sender"],"advisor@ust.hk");
    assert_eq!(http.get(format!("{endpoint}/{id}/content")).send().await.unwrap().status(), 401);
    let content: serde_json::Value = http
        .get(format!("{endpoint}/{id}/content"))
        .bearer_auth(&handle.auth_token)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap();
    assert_eq!(content["subject"], "Study Group Review");
    assert!(content["body_text"].as_str().unwrap().contains("2026-10-21 16:00-17:30"));
    assert_eq!(content["attachments"].as_array().unwrap().len(), 1);
    let att_idx = content["attachments"][0]["index"].as_u64().unwrap();
    let att_resp = http
        .get(format!("{endpoint}/{id}/attachments/{att_idx}"))
        .bearer_auth(&handle.auth_token)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap();
    assert_eq!(att_resp.headers().get("content-type").unwrap(), "image/png");
    assert_eq!(att_resp.bytes().await.unwrap().as_ref(), png_bytes.as_slice());
    assert_eq!(http.post(format!("{endpoint}/{id}/send")).send().await.unwrap().status(),401);
    let outcome:IngestEmailOutcome=http.post(format!("{endpoint}/{id}/send"))
        .bearer_auth(&handle.auth_token).send().await.unwrap().error_for_status().unwrap().json().await.unwrap();
    assert_eq!(outcome.proposals.len(), 1);
    let duplicate = http.post(format!("{endpoint}/{id}/send")).bearer_auth(&handle.auth_token)
        .send().await.unwrap();
    assert_eq!(duplicate.status(),409);
    let trace_id = outcome.trace_id.unwrap();
    let prop_id = outcome.proposals[0].id;

    let snapshot: serde_json::Value = http
        .get(format!("{base}/api/v1/desktop/snapshot"))
        .bearer_auth(&handle.auth_token)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap();
    assert_eq!(snapshot["pending_proposal_count"], 1);
    assert_eq!(snapshot["pending_pdf_count"], 0);
    assert!(!snapshot.to_string().contains(&trace_id.to_string()));
    assert!(!snapshot.to_string().contains(&prop_id.to_string()));

    // WS must broadcast ProposalCreated.
    let msg = tokio::time::timeout(Duration::from_secs(3), ws.next())
        .await
        .unwrap()
        .unwrap()
        .unwrap();
    let evt: DaemonWsEvent = serde_json::from_str(&msg.into_text().unwrap()).unwrap();
    assert!(matches!(evt, DaemonWsEvent::ProposalCreated { .. }));

    // Approve proposal -> WS broadcasts ProposalReviewed.
    http.post(format!("{base}/api/v1/ai/proposals/{prop_id}/approve"))
        .bearer_auth(&handle.auth_token)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap();
    let msg2 = tokio::time::timeout(Duration::from_secs(3), ws.next())
        .await
        .unwrap()
        .unwrap()
        .unwrap();
    let evt2: DaemonWsEvent = serde_json::from_str(&msg2.into_text().unwrap()).unwrap();
    assert!(matches!(evt2, DaemonWsEvent::ProposalReviewed { .. }));

    // Query System Logs & AI Audit Logs + stream cached PDF bytes.
    let sys_logs: Vec<SystemLogEntry> = http
        .get(format!("{base}/api/v1/logs/system?limit=20"))
        .bearer_auth(&handle.auth_token)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap();
    assert!(!sys_logs.is_empty());

    let ai_list: Vec<AiInvocationSummary> = http
        .get(format!("{base}/api/v1/logs/ai"))
        .bearer_auth(&handle.auth_token)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap();
    assert_eq!(ai_list.len(), 1);
    assert_eq!(ai_list[0].trace_id, trace_id);

    let detail: AiInvocationRecord = http
        .get(format!("{base}/api/v1/logs/ai/{trace_id}"))
        .bearer_auth(&handle.auth_token)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap();
    assert!(detail.user_prompt.contains("single email"));
    assert_eq!(detail.files.len(), 1);
    let file_id = detail.files[0].file_id;

    let file_resp = http
        .get(format!("{base}/api/v1/logs/ai/{trace_id}/files/{file_id}"))
        .bearer_auth(&handle.auth_token)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap();
    assert_eq!(
        file_resp.headers().get("content-type").unwrap(),
        "application/pdf"
    );
    let streamed = file_resp.bytes().await.unwrap();
    assert!(streamed.starts_with(b"%PDF-"));
    http.post(format!("{endpoint}/{id}/exclude")).bearer_auth(&handle.auth_token)
        .send().await.unwrap().error_for_status().unwrap();
    let list:serde_json::Value=http.get(&endpoint).bearer_auth(&handle.auth_token)
        .send().await.unwrap().json().await.unwrap();
    assert_eq!(list,json!([]));
    let filtered:serde_json::Value=http.get(format!("{base}/api/v1/mail/filtered")).bearer_auth(&handle.auth_token)
        .send().await.unwrap().json().await.unwrap();
    assert_eq!(filtered[0]["field"],"manual");
    assert!(!http.post(format!("{endpoint}/{id}/send")).bearer_auth(&handle.auth_token)
        .send().await.unwrap().status().is_success());

    // Sanity check cleanup endpoint returns valid JSON.
    let _ = Utc::now();
    http.post(format!("{base}/api/v1/maintenance/cleanup"))
        .bearer_auth(&handle.auth_token)
        .json(&json!({ "retention_days": 14 }))
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap();

    handle.shutdown().await;
}
