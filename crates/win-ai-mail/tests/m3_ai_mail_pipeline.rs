use std::fs;
use std::path::Path;
use std::sync::{Arc, Mutex};

use axum::extract::State;
use axum::http::{header, HeaderMap, StatusCode};
use axum::routing::{get, post};
use axum::{Json, Router};
use base64::engine::general_purpose::STANDARD;
use base64::Engine;
use chrono::{Duration, NaiveDate, NaiveTime, TimeZone, Utc, Weekday};
use lopdf::content::{Content, Operation};
use lopdf::{dictionary, Document, Object, Stream};
use schedule_core::{Course, CourseComponent, CourseSlot, ScheduleRepository, Semester};
use serde_json::{json, Value};
use sync_engine::{sha256_hex, AuthoritySyncEngine, EntityKind};
use tempfile::tempdir;
use win_ai_mail::{
    AiFileRole, AiMailService, InMemorySecretStore, LlmPresetKind, LlmProviderConfig,
    ProposalActionPayload, ProposalStatus, RegionEndpoint, WinRtPdfRasterizer,
};

fn make_valid_png(width: u32, height: u32, color: [u8; 4]) -> Vec<u8> {
    let mut buf = Vec::new();
    {
        let mut encoder = png::Encoder::new(&mut buf, width, height);
        encoder.set_color(png::ColorType::Rgba);
        encoder.set_depth(png::BitDepth::Eight);
        // Disable compression so image stays well above 2 KB tracking-pixel threshold.
        encoder.set_compression(png::Compression::Fast);
        let mut writer = encoder.write_header().unwrap();
        let mut data = Vec::with_capacity((width * height * 4) as usize);
        for y in 0..height {
            for x in 0..width {
                // Pseudo-noise pattern keeps PNG size > 2 KB reliably even with deflate.
                let r = color[0].wrapping_add((x.wrapping_mul(37) ^ y.wrapping_mul(17)) as u8);
                let g = color[1].wrapping_add((x.wrapping_mul(13) ^ y.wrapping_mul(29)) as u8);
                let b = color[2].wrapping_add((x.wrapping_mul(53) ^ y.wrapping_mul(43)) as u8);
                data.extend_from_slice(&[r, g, b, color[3]]);
            }
        }
        writer.write_image_data(&data).unwrap();
    }
    buf
}

fn make_2page_test_pdf() -> Vec<u8> {
    let mut doc = Document::with_version("1.5");
    let pages_id = doc.new_object_id();
    let font_id = doc.add_object(dictionary! {
        "Type" => "Font",
        "Subtype" => "Type1",
        "BaseFont" => "Helvetica",
    });
    let resources_id = doc.add_object(dictionary! {
        "Font" => dictionary! { "F1" => font_id },
    });

    let make_page = |doc: &mut Document, text: &str| {
        let content = Content {
            operations: vec![
                Operation::new("BT", vec![]),
                Operation::new("Tf", vec!["F1".into(), 14.into()]),
                Operation::new("Td", vec![50.into(), 720.into()]),
                Operation::new("Tj", vec![Object::string_literal(text)]),
                Operation::new("ET", vec![]),
            ],
        };
        let cid = doc.add_object(Stream::new(dictionary! {}, content.encode().unwrap()));
        doc.add_object(dictionary! {
            "Type" => "Page",
            "Parent" => pages_id,
            "Contents" => cid,
            "Resources" => resources_id,
            "MediaBox" => vec![0.into(), 0.into(), 612.into(), 792.into()],
        })
    };

    let p1 = make_page(&mut doc, "Page 1: 2026-10-01 National Day Holiday - No Classes");
    let p2 = make_page(&mut doc, "Page 2: 2026-10-10 Saturday follows Wednesday timetable");

    let pages = dictionary! {
        "Type" => "Pages",
        "Kids" => vec![p1.into(), p2.into()],
        "Count" => 2,
    };
    doc.objects.insert(pages_id, Object::Dictionary(pages));
    let catalog_id = doc.add_object(dictionary! {
        "Type" => "Catalog",
        "Pages" => pages_id,
    });
    doc.trailer.set("Root", catalog_id);
    doc.compress();

    let mut out = Vec::new();
    doc.save_to(&mut out).unwrap();
    out
}

#[derive(Clone)]
struct MockState {
    flyer_png: Vec<u8>,
    tiny_pixel: Vec<u8>,
    captured_openai: Arc<Mutex<Vec<(String, Value)>>>,
    captured_gemini: Arc<Mutex<Vec<(String, Value)>>>,
}

async fn flyer_handler(State(st): State<MockState>) -> impl axum::response::IntoResponse {
    ([(header::CONTENT_TYPE, "image/png")], st.flyer_png)
}

async fn pixel_handler(State(st): State<MockState>) -> impl axum::response::IntoResponse {
    ([(header::CONTENT_TYPE, "image/gif")], st.tiny_pixel)
}

async fn mock_openai_handler(
    State(st): State<MockState>,
    headers: HeaderMap,
    Json(body): Json<Value>,
) -> (StatusCode, Json<Value>) {
    let auth = headers
        .get("authorization")
        .and_then(|v| v.to_str().ok())
        .unwrap_or("")
        .to_string();
    st.captured_openai.lock().unwrap().push((auth, body));

    let extraction = json!({
        "summary": "COMP 2011 midterm exam and Monday lecture reschedule",
        "proposals": [
            {
                "category": "EXAM",
                "title": "COMP 2011 Midterm Exam",
                "course_code": "COMP 2011",
                "date": "2026-10-20",
                "start_time": "19:00",
                "end_time": "21:00",
                "location": "LTA",
                "reason": "Midterm assessment",
                "evidence_quote": "Midterm Exam is on 2026-10-20 19:00-21:00 at LTA."
            },
            {
                "category": "CLASS_RESCHEDULE",
                "title": "Move COMP 2011 Mon lecture",
                "course_code": "COMP 2011",
                "section": "L1",
                "date": "2026-10-19",
                "new_date": "2026-10-22",
                "new_start_time": "15:00",
                "new_end_time": "16:20",
                "location": "Rm 2464",
                "reason": "Faculty symposium",
                "evidence_quote": "Monday lecture 2026-10-19 is moved to 2026-10-22 15:00-16:20 in Rm 2464."
            }
        ]
    });

    (
        StatusCode::OK,
        Json(json!({
            "choices": [{
                "message": {
                    "content": extraction.to_string(),
                    "reasoning_content": "Matched course code COMP 2011 and seat zone inline images."
                }
            }],
            "usage": {
                "prompt_tokens": 1200,
                "completion_tokens": 220,
                "total_tokens": 1420
            }
        })),
    )
}

async fn mock_gemini_handler(
    State(st): State<MockState>,
    headers: HeaderMap,
    Json(body): Json<Value>,
) -> (StatusCode, Json<Value>) {
    let key = headers
        .get("x-goog-api-key")
        .and_then(|v| v.to_str().ok())
        .unwrap_or("")
        .to_string();
    st.captured_gemini.lock().unwrap().push((key, body));

    let extraction = json!({
        "summary": "Fall 2026 National Day holiday & Saturday substitution",
        "rules": [
            {
                "kind": "HOLIDAY_CANCEL",
                "label": "National Day",
                "start_date": "2026-10-01",
                "end_date": "2026-10-01",
                "page_number": 1,
                "evidence_quote": "2026-10-01 National Day Holiday - No Classes"
            },
            {
                "kind": "DAY_SUBSTITUTION",
                "label": "Follows Wed",
                "start_date": "2026-10-10",
                "end_date": "2026-10-10",
                "follows_weekday": "WED",
                "replace_original": true,
                "page_number": 2,
                "evidence_quote": "2026-10-10 Saturday follows Wednesday timetable"
            }
        ]
    });

    (
        StatusCode::OK,
        Json(json!({
            "candidates": [{
                "content": {
                    "parts": [{ "text": extraction.to_string() }]
                }
            }],
            "usageMetadata": {
                "promptTokenCount": 600,
                "candidatesTokenCount": 140,
                "totalTokenCount": 740
            }
        })),
    )
}

#[tokio::test]
async fn full_m3_multimodal_email_pdf_audit_redaction_and_cleanup() {
    let tmp = tempdir().unwrap();
    let cache_dir = tmp.path().join("cache");
    let cid_png = make_valid_png(64, 64, [20, 120, 220, 255]);
    let flyer_png = make_valid_png(80, 80, [220, 80, 40, 255]);
    assert!(cid_png.len() > 2048);
    assert!(flyer_png.len() > 2048);
    let tiny_pixel = b"GIF89a\x01\x00\x01\x00\x00\x00\x00;".to_vec();

    let state = MockState {
        flyer_png: flyer_png.clone(),
        tiny_pixel,
        captured_openai: Arc::new(Mutex::new(vec![])),
        captured_gemini: Arc::new(Mutex::new(vec![])),
    };

    let router = Router::new()
        .route("/assets/flyer.png", get(flyer_handler))
        .route("/assets/pixel.gif", get(pixel_handler))
        .route("/files",post(|bytes: axum::body::Bytes| async move {
            let body = String::from_utf8_lossy(&bytes);
            assert!(body.find("rich_layout_recognition").unwrap() < body.find("filename=").unwrap());
            assert!(body.contains("application/pdf"));
            assert!(body.contains("%PDF-"));
            Json(json!({"id":"file-api-email"}))
        }))
        .route("/files/file-api-email",axum::routing::delete(|| async { "deleted" }))
        .route("/chat/completions", post(mock_openai_handler))
        .route("/v1beta/models/gemini-helium:generateContent", post(mock_gemini_handler))
        .with_state(state.clone());
    let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
    let addr = listener.local_addr().unwrap();
    tokio::spawn(async move {
        axum::serve(listener, router).await.unwrap();
    });

    // Seed formal ScheduleRepository with Fall 2026 + COMP 2011 (Mon 10:30-11:50) + conflicting event on Oct 20 19:30-20:30.
    let authority = AuthoritySyncEngine::new(ScheduleRepository::open_in_memory().unwrap()).unwrap();
    let now = Utc.with_ymd_and_hms(2026, 10, 12, 10, 0, 0).unwrap();
    let sem = Semester::new(
        "Fall 2026",
        NaiveDate::from_ymd_opt(2026, 9, 1).unwrap(),
        NaiveDate::from_ymd_opt(2026, 12, 5).unwrap(),
    )
    .unwrap();
    authority
        .upsert_authoritative(EntityKind::Semester, sem.id, &serde_json::to_string(&sem).unwrap(), now)
        .unwrap();
    let mut comp = Course::new(sem.id, "COMP 2011", "Programming", now).unwrap();
    let mon_slot = CourseSlot::new(
        comp.id,
        CourseComponent::Lecture,
        vec![Weekday::Mon],
        NaiveTime::from_hms_opt(10, 30, 0).unwrap(),
        NaiveTime::from_hms_opt(11, 50, 0).unwrap(),
        now,
    )
    .unwrap();
    let mut mon_slot = mon_slot;
    mon_slot.section = Some("L1".into());
    comp.slots.push(mon_slot);
    authority
        .upsert_authoritative(EntityKind::Course, comp.id, &serde_json::to_string(&comp).unwrap(), now)
        .unwrap();

    // Conflicting personal dinner on 2026-10-20 19:30-20:30.
    let dinner = schedule_core::PersonalEvent {
        id: uuid::Uuid::now_v7(),
        semester_id: None,
        title: "Team Dinner".into(),
        location: None,
        notes: None,
        color_hex: None,
        start_date: Some(NaiveDate::from_ymd_opt(2026, 10, 20).unwrap()),
        is_all_day: false,
        start_time: Some(NaiveTime::from_hms_opt(19, 30, 0).unwrap()),
        end_time: Some(NaiveTime::from_hms_opt(20, 30, 0).unwrap()),
        recurrence: None,
        skip_on_holiday: false,
        allow_cross_semester: false,
        reminders_minutes: vec![],
        rev: 1,
        updated_at: now,
        deleted_at: None,
    };
    authority
        .upsert_authoritative(
            EntityKind::PersonalEvent,
            dinner.id,
            &serde_json::to_string(&dinner).unwrap(),
            now,
        )
        .unwrap();

    let service = AiMailService::open_in_memory(&cache_dir, Arc::new(InMemorySecretStore::default()))
        .unwrap();

    // Configure DeepSeek deepseek-flash (multimodal-only, json_object requiring "json" keyword).
    let secret_ds_key = "sk-deepseek-SUPER-SECRET-987654";
    let ds_cfg = LlmProviderConfig::from_preset(
        LlmPresetKind::DeepSeek,
        RegionEndpoint::CustomUrl(format!("http://{addr}")),
    );
    service.set_provider_config(&ds_cfg, Some(secret_ds_key)).unwrap();

    // 1. Pre-filter MUST drop promotional spam with 0 LLM calls.
    let spam_eml = include_str!("../../../fixtures/mail/campus_newsletter_spam.eml");
    let spam_out = service
        .ingest_raw_email(spam_eml.as_bytes(), "acc-1", "spam-1")
        .unwrap();
    assert!(spam_out.trace_id.is_none());
    assert!(spam_out.proposals.is_empty());
    assert!(state.captured_openai.lock().unwrap().is_empty());

    // 2. Multimodal email: cid PNG + downloaded external flyer PNG + skipped 1x1 tracking pixel + MIME text.
    let eml_tpl = include_str!("../../../fixtures/mail/comp2011_midterm_and_flyer.eml");
    let eml = eml_tpl
        .replace("__EXTERNAL_FLYER_URL__", &format!("http://{addr}/assets/flyer.png"))
        .replace("__TRACKING_PIXEL_URL__", &format!("http://{addr}/assets/pixel.gif"))
        .replace("__CID_PNG_BASE64__", &STANDARD.encode(&cid_png));
    let out = service
        .ingest_raw_email(eml.as_bytes(), "acc-1", "msg-1")
        .unwrap();
    assert!(!out.is_filtered && out.trace_id.is_none());
    assert!(spam_out.is_filtered);
    assert_eq!(service.inbox_messages().unwrap().len(),1);
    assert_eq!(service.filtered_messages(0,50).unwrap().len(),1);
    assert!(state.captured_openai.lock().unwrap().is_empty());
    let id = uuid::Uuid::parse_str(&out.message_id).unwrap();
    let out = service.send_mail_to_ai(id, &authority.repo().load_snapshot().unwrap(), false).await.unwrap();
    assert_eq!(service.inbox_messages().unwrap()[0].trace_id, out.trace_id.map(|v|v.to_string()));
    assert_eq!(out.skipped_tracking_pixels, 1);
    assert_eq!(out.attached_file_count, 1);
    assert_eq!(out.proposals.len(), 2);
    assert_eq!(service.pending_proposal_counts().unwrap(), (2, 0));

    // Ensure AI NEVER wrote directly to formal schedule tables before approval!
    assert!(authority.repo().list_exams().unwrap().is_empty());
    assert!(authority.repo().list_instance_overrides().unwrap().is_empty());

    // Confirm DeepSeek request carried Bearer auth, "json" keyword, MIME text, AND BOTH inline images.
    {
        let caps = state.captured_openai.lock().unwrap();
        assert_eq!(caps.len(), 1);
        assert_eq!(caps[0].0, format!("Bearer {secret_ds_key}"));
        let sys_content = caps[0].1["messages"][0]["content"].as_str().unwrap();
        assert!(sys_content.to_ascii_lowercase().contains("json"));
        let parts = caps[0].1["messages"][1]["content"].as_array().unwrap();
        assert_eq!(parts.len(), 2);
        assert_eq!(parts[0],json!({"type":"file","file_id":"file-api-email"}));
        assert_eq!(parts[1]["type"],"text");
    }

    // Confirm live conflict pre-check caught Team Dinner overlapping Midterm Exam.
    let exam_prop = out
        .proposals
        .iter()
        .find(|p| matches!(p.action, ProposalActionPayload::CreateExam { .. }))
        .unwrap();
    assert_eq!(exam_prop.conflicts.len(), 1);
    assert_eq!(exam_prop.conflicts[0].conflicting_title, "Team Dinner");
    assert!(exam_prop.source_sender.as_deref().is_some_and(|s| s.contains('@')));

    // Confirm list_proposals also populates source_sender retroactively from mail_processed_messages / ai_invocation_logs.
    let listed = service.list_proposals(Some("PENDING")).unwrap();
    let listed_exam = listed.iter().find(|p| p.id == exam_prop.id).unwrap();
    assert_eq!(listed_exam.source_sender, exam_prop.source_sender);

    // Verify AI Audit Log recorded prompts, reasoning, raw response, files (SHA-256), AND redacted API key!
    let email_trace_id = out.trace_id.unwrap();
    let trace = service.get_ai_trace(email_trace_id).unwrap().unwrap();
    assert!(trace.system_prompt.to_ascii_lowercase().contains("json"));
    assert!(trace.user_prompt.contains("single email"));
    assert!(trace.raw_response_body.contains("COMP 2011 Midterm Exam"));
    assert!(trace.reasoning_content.as_deref().unwrap().contains("inline images"));
    assert!(!trace.endpoint_url_redacted.contains(secret_ds_key));
    assert!(!trace.raw_response_body.contains(secret_ds_key));
    assert_eq!(trace.files.len(), 1);
    assert_eq!(trace.files[0].role,AiFileRole::EmailPdfAttachment);
    let doc=lopdf::Document::load(&trace.files[0].local_cache_path).unwrap();
    assert_eq!(doc.get_pages().len(),3);
    assert!(doc.extract_text(&[1]).unwrap().contains("Midterm Exam"));
    for f in &trace.files {
        let p = Path::new(&f.local_cache_path);
        assert!(p.exists());
        assert_eq!(sha256_hex(&fs::read(p).unwrap()), f.sha256_hex);
    }

    service.exclude_message(id).unwrap();
    assert_eq!(service.pending_proposal_counts().unwrap(), (0,0));
    assert!(service.list_proposals(Some("PENDING")).unwrap().is_empty());
    assert!(service.reject_proposal(exam_prop.id,now).is_err());
    service.restore_message(id).unwrap();
    assert_eq!(service.pending_proposal_counts().unwrap(), (2,0));

    // Reject reschedule proposal, approve exam proposal -> only exam enters AuthoritySyncEngine.
    let move_prop = out
        .proposals
        .iter()
        .find(|p| matches!(p.action, ProposalActionPayload::SingleClassOverride { .. }))
        .unwrap();
    service.reject_proposal(move_prop.id, now).unwrap();
    assert_eq!(service.pending_proposal_counts().unwrap(), (1, 0));
    let approved = service
        .approve_proposal(exam_prop.id, None, &authority, now)
        .unwrap();
    assert_eq!(approved.status, ProposalStatus::Approved);
    assert_eq!(authority.repo().list_exams().unwrap().len(), 1);
    assert!(authority.repo().list_instance_overrides().unwrap().is_empty());

    // 3. Real 2-page PDF test: (a) WinRtPdfRasterizer (Windows.Data.Pdf) PNG rendering + text extraction
    let pdf_bytes = make_2page_test_pdf();
    let raster = win_ai_mail::PdfRasterizer::rasterize_pages_to_png(&WinRtPdfRasterizer, &pdf_bytes, 800)
        .expect("Windows.Data.Pdf must rasterize 2-page PDF to PNGs");
    assert_eq!(raster.len(), 2);
    assert!(raster[0].starts_with(b"\x89PNG\r\n\x1a\n"));
    assert!(raster[1].starts_with(b"\x89PNG\r\n\x1a\n"));

    // (b) Gemini native PDF ingestion with x-goog-api-key header & redacted audit trace
    let secret_gem_key = "AIza-SUPER-SECRET-GEMINI-KEY";
    let gem_cfg = LlmProviderConfig::from_preset(
        LlmPresetKind::Gemini,
        RegionEndpoint::CustomUrl(format!("http://{addr}/v1beta")),
    );
    service.set_provider_config(&gem_cfg, Some(secret_gem_key)).unwrap();
    let (pdf_trace_id, pdf_props) = service
        .parse_calendar_pdf("fall2026_calendar.pdf", &pdf_bytes)
        .await
        .unwrap();
    assert_eq!(pdf_props.len(), 2);
    assert_eq!(pdf_props[0].pdf_page_number, Some(1));
    assert_eq!(pdf_props[1].pdf_page_number, Some(2));
    {
        let gcaps = state.captured_gemini.lock().unwrap();
        assert_eq!(gcaps.len(), 1);
        assert_eq!(gcaps[0].0, secret_gem_key);
        let inline_mime = gcaps[0].1["contents"][0]["parts"][0]["inlineData"]["mimeType"].as_str().unwrap();
        assert_eq!(inline_mime, "application/pdf");
    }
    let pdf_trace = service.get_ai_trace(pdf_trace_id).unwrap().unwrap();
    assert_eq!(service.pending_proposal_counts().unwrap(), (0, pdf_props.len()));
    assert_eq!(pdf_trace.files.len(), 1);
    assert_eq!(pdf_trace.files[0].role, AiFileRole::CalendarNativePdf);

    // 4. Retention cleanup: backdate logs by 30 days.
    //    - email_trace (all proposals reviewed) MUST be deleted along with its cached files.
    //    - pdf_trace (still has PENDING proposals!) MUST be skipped and preserved.
    //    - Formal approved exam in AuthoritySyncEngine MUST remain untouched!
    let old_ts = now - Duration::days(30);
    service.backdate_log_entries_for_test(old_ts).unwrap();
    let cleanup = service.run_cleanup(14, now).unwrap();
    assert_eq!(cleanup.deleted_ai_traces, 1);
    assert_eq!(cleanup.skipped_pending_proposal_traces, 1);
    assert_eq!(cleanup.deleted_cache_files, 1);
    assert!(service.get_ai_trace(email_trace_id).unwrap().is_none());
    assert!(service.get_ai_trace(pdf_trace_id).unwrap().is_some());
    assert_eq!(authority.repo().list_exams().unwrap().len(), 1);
}


#[tokio::test]
async fn mail_migration_retries_and_empty_results_survive_restart() {
    let tmp=tempdir().unwrap();
    let db=tmp.path().join("mail.db");
    let open=|| AiMailService::open_path(&db, tmp.path().join("cache"),
        Arc::new(InMemorySecretStore::default())).unwrap();
    // Recreate pre-inbox schema, including a previously parsed message without a proposal.
    rusqlite::Connection::open(&db).unwrap().execute_batch("
        CREATE TABLE mail_processed_messages (
        account_id TEXT NOT NULL,message_key TEXT NOT NULL,subject TEXT NOT NULL,sender TEXT NOT NULL,
        filter_decision TEXT NOT NULL,trace_id TEXT,raw_cache_path TEXT,processed_at TEXT NOT NULL,
        PRIMARY KEY(account_id,message_key));
        INSERT INTO mail_processed_messages VALUES
        ('a','old','Old','a@b','ok','00000000-0000-0000-0000-000000000001',NULL,'2026-01-01T12:00:00Z'),
        ('a','spam','Skip','a@b','SkipNoMatch',NULL,NULL,'2026-01-01T12:00:00Z');").unwrap();
    let service=open();
    let inbox=service.inbox_messages().unwrap();
    assert_eq!(inbox.len(),1);
    assert!(!inbox[0].has_source);
    assert_eq!(service.filtered_messages(0,20).unwrap()[0].subject,"Skip");

    let email=format!("From: Faculty <faculty@school.edu>\r\nSubject: 教室调整\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=xyz\r\n\r\n--xyz\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n时间待定\r\n{}\r\n末行\r\n--xyz\r\nContent-Type: application/pdf; name=notice.pdf\r\nContent-Disposition: attachment; filename=notice.pdf\r\nContent-Transfer-Encoding: base64\r\n\r\n{}\r\n--xyz--\r\n",
        "测试自动换行".repeat(360),STANDARD.encode(make_2page_test_pdf()));
    let receipt=service.ingest_raw_email(email.as_bytes(),"a","uid:12").unwrap();
    let id=uuid::Uuid::parse_str(&receipt.message_id).unwrap();
    drop(service);
    let service=open();
    assert_eq!(service.inbox_messages().unwrap().len(),2);
    assert_eq!(service.filtered_messages(0,20).unwrap().len(),1);
    assert_eq!(service.ingest_raw_email(email.as_bytes(),"a","uid:12").unwrap().message_id,receipt.message_id);

    let mock=Router::new()
        .route("/models/gemini-helium:generateContent", post(|Json(body):Json<Value>|async move{
            let parts=body["contents"][0]["parts"].as_array().unwrap();
            assert_eq!(parts.len(),2);
            assert_eq!(parts[0]["inlineData"]["mimeType"],"application/pdf");
            let bytes=STANDARD.decode(parts[0]["inlineData"]["data"].as_str().unwrap()).unwrap();
            let doc=Document::load_mem(&bytes).unwrap();
            assert_eq!(doc.get_pages().len(),4);
            let text=doc.extract_text(&[1,2]).unwrap();
            assert!(text.contains("教室调整") && text.contains("末行"));
            let reply=json!({"summary":"待定","proposals":[]});
            Json(json!({"candidates":[{"content":{"parts":[{"text":reply.to_string()}]}}]}))
        }))
        .route("/chat/completions", post(|Json(body):Json<Value>|async move{
            let parts=body["messages"][1]["content"].as_array().unwrap();
            assert_eq!(parts.len(),5);
            assert!(parts[1..].iter().all(|p|p["image_url"]["url"].as_str().unwrap().starts_with("data:image/png;base64,")));
            assert!(body["messages"][0]["content"].as_str().unwrap().contains("evidence_quote"));
            assert!(body.get("response_format").is_none());
            let reply=json!({"summary":"待定","proposals":[]});
            Json(json!({"choices":[{"message":{"content":reply.to_string()}}]}))
        }));
    let listener=tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
    let addr=listener.local_addr().unwrap();
    tokio::spawn(async move{axum::serve(listener,mock).await.unwrap()});
    let snapshot=ScheduleRepository::open_in_memory().unwrap().load_snapshot().unwrap();
    for preset in [LlmPresetKind::Gemini,LlmPresetKind::MiniMax] {
        let cfg=LlmProviderConfig::from_preset(preset,RegionEndpoint::CustomUrl(format!("http://{addr}")));
        service.set_provider_config(&cfg,Some("fake-key")).unwrap();
        let result=service.send_mail_to_ai(id,&snapshot,preset==LlmPresetKind::MiniMax).await.unwrap();
        assert!(result.proposals.is_empty());
        assert_eq!(result.attached_file_count,1);
        let row=service.inbox_messages().unwrap().remove(0);
        assert_eq!(row.trace_id,result.trace_id.map(|t|t.to_string()));
        assert_eq!(row.summary,"待定");
        assert!(row.has_source && !row.sending);
    }
    let before=service.inbox_messages().unwrap()[0].trace_id.clone();
    let cfg=LlmProviderConfig::from_preset(LlmPresetKind::DeepSeek,RegionEndpoint::CustomUrl(format!("http://{addr}")));
    service.set_provider_config(&cfg,Some("fake-key")).unwrap();
    assert!(service.send_mail_to_ai(id,&snapshot,true).await.is_err());
    let row=service.inbox_messages().unwrap().remove(0);
    assert!(!row.sending && row.trace_id==before);
    assert_eq!(fs::read_dir(tmp.path().join("cache/mail_pdf")).unwrap().count(),2);
    service.exclude_message(id).unwrap();
    assert!(service.ingest_raw_email(email.as_bytes(),"a","uid:12").unwrap().is_filtered);
    assert!(service.send_mail_to_ai(id,&snapshot,true).await.is_err());
    assert_eq!(service.inbox_messages().unwrap().len(),1);
}


#[tokio::test]
async fn message_content_extracts_gb18030_sanitizes_html_and_skips_tracking_pixels() {
    let tmp = tempdir().unwrap();
    let svc = AiMailService::open_in_memory(
        tmp.path().join("cache"),
        Arc::new(InMemorySecretStore::default()),
    )
    .unwrap();

    // 1. HTML-only email with script tag, 1x1 tracking pixel, and real 64x64 inline image.
    let pixel = make_valid_png(1, 1, [0, 0, 0, 0]);
    let poster = make_valid_png(64, 64, [20, 90, 200, 255]);
    let html_eml = format!(
        "From: \"Registrar\" <reg@ust.hk>\r\nTo: student@ust.hk\r\nSubject: Room Change Notice\r\nMIME-Version: 1.0\r\nContent-Type: multipart/related; boundary=\"M\"\r\n\r\n--M\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<html><head><script>alert(1)</script></head><body><p>Class moved to <b>LTB</b>.</p><img src=\"cid:px\"/><img src=\"cid:poster\" alt=\"Map\"/></body></html>\r\n--M\r\nContent-Type: image/png; name=\"px.png\"\r\nContent-Transfer-Encoding: base64\r\nContent-ID: <px>\r\n\r\n{}\r\n--M\r\nContent-Type: image/png; name=\"poster.png\"\r\nContent-Transfer-Encoding: base64\r\nContent-ID: <poster>\r\n\r\n{}\r\n--M--\r\n",
        STANDARD.encode(&pixel),
        STANDARD.encode(&poster)
    );
    let out = svc
        .ingest_raw_email(html_eml.as_bytes(), "manual", "msg-html")
        .unwrap();
    let msg_id = uuid::Uuid::parse_str(&out.message_id).unwrap();
    let content = svc.message_content(msg_id).unwrap();
    assert_eq!(content.subject, "Room Change Notice");
    assert_eq!(content.to, vec!["student@ust.hk"]);
    assert!(content.body_text.contains("Class moved to LTB."));
    assert!(!content.body_text.contains("alert(1)"));
    assert_eq!(content.attachments.len(), 1);
    assert_eq!(content.attachments[0].name, "poster.png");
    assert!(content.attachments[0].is_image);
    let (bytes, mime, name) = svc
        .message_attachment_bytes(msg_id, content.attachments[0].index)
        .unwrap();
    assert_eq!(bytes, poster);
    assert_eq!(mime, "image/png");
    assert_eq!(name, "poster.png");

    // 2. Missing message returns NotFound.
    let err = svc.message_content(uuid::Uuid::now_v7()).unwrap_err();
    assert!(matches!(err, win_ai_mail::AiMailError::NotFound(_)));
}
