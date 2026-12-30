use std::time::Duration;

use chrono::{NaiveDate, NaiveTime, TimeZone, Utc};
use futures_util::StreamExt;
use schedule_core::{PersonalEvent, ScheduleRepository, Semester};
use sync_engine::{
    ConflictResolutionRequest, EntityKind, LanSyncHttpClient, PairRequest, PairingTicketInfo,
    ReplicaSyncEngine, SyncConflictRecord, SyncError,
};
use tokio_tungstenite::connect_async;
use uuid::Uuid;
use win_daemon::{spawn_daemon_servers, DaemonWsEvent};

fn d(y: i32, m: u32, day: u32) -> NaiveDate {
    NaiveDate::from_ymd_opt(y, m, day).unwrap()
}

fn t(h: u32, m: u32) -> NaiveTime {
    NaiveTime::from_hms_opt(h, m, 0).unwrap()
}

async fn next_ws_event(
    ws: &mut (impl StreamExt<Item = Result<tokio_tungstenite::tungstenite::Message, tokio_tungstenite::tungstenite::Error>>
              + Unpin),
) -> DaemonWsEvent {
    let msg = tokio::time::timeout(Duration::from_secs(5), ws.next())
        .await
        .expect("timed out waiting for ws event")
        .expect("ws closed")
        .expect("ws error");
    let text = msg.into_text().expect("expected text frame");
    serde_json::from_str(&text).expect("valid DaemonWsEvent json")
}

#[tokio::test]
async fn loopback_rest_ws_and_lan_https_pairing_sync_conflict_revocation() {
    let handle = spawn_daemon_servers(
        ScheduleRepository::open_in_memory().unwrap(),
        "127.0.0.1:0".parse().unwrap(),
        "127.0.0.1:0".parse().unwrap(),
        false,
    )
    .await
    .unwrap();

    let loopback = format!("http://{}", handle.loopback_addr);
    let lan_endpoint = format!("127.0.0.1:{}", handle.lan_addr.port());
    let http = reqwest::Client::new();

    // 1. WebSocket rejects unauthorized token, accepts valid token.
    let bad_ws = connect_async(format!(
        "ws://{}/ws/events?token=wrong",
        handle.loopback_addr
    ))
    .await;
    assert!(bad_ws.is_err());

    let (mut ws, _) = connect_async(format!(
        "ws://{}/ws/events?token={}",
        handle.loopback_addr, handle.auth_token
    ))
    .await
    .expect("ws should connect with valid token");

    // 2. Create Semester + import HKUST SIS fixture over Loopback REST.
    let sem = Semester::new("Fall 2026", d(2026, 9, 1), d(2026, 12, 5)).unwrap();
    let created_sem: Semester = http
        .post(format!("{loopback}/api/v1/semesters"))
        .bearer_auth(&handle.auth_token)
        .json(&sem)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap();
    assert_eq!(created_sem.rev, 1);

    let evt = next_ws_event(&mut ws).await;
    assert!(matches!(evt, DaemonWsEvent::DataChanged { deleted: false, .. }));

    let sis_html = include_str!("../../../fixtures/sis/hkust_schedule.html");
    let imported: Vec<schedule_core::Course> = http
        .post(format!("{loopback}/api/v1/sis/import"))
        .bearer_auth(&handle.auth_token)
        .json(&serde_json::json!({
            "html": sis_html,
            "semester_id": sem.id,
            "replace_existing": false
        }))
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap();
    assert_eq!(imported.len(), 2);
    let _ = next_ws_event(&mut ws).await;
    let _ = next_ws_event(&mut ws).await;

    // 3. Query evaluated range over Loopback REST.
    let days: Vec<schedule_core::EvaluatedDay> = http
        .get(format!(
            "{loopback}/api/v1/calendar/range?start=2026-09-07&end=2026-09-13"
        ))
        .bearer_auth(&handle.auth_token)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap();
    assert_eq!(days.len(), 7);
    assert!(!days[0].timeline_items.is_empty());

    // 4. Issue 6-digit pairing ticket, test wrong code failure, then valid pinned-TLS pairing!
    let ticket: PairingTicketInfo = http
        .post(format!("{loopback}/api/v1/sync/pairing-ticket"))
        .bearer_auth(&handle.auth_token)
        .json(&serde_json::json!({ "ttl_secs": 300, "role": "sync" }))
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap();
    assert_eq!(ticket.pairing_code_6digit.len(), 6);

    let wrong = LanSyncHttpClient::pair(
        &lan_endpoint,
        &PairRequest {
            expected_role: Some(sync_engine::DeviceRole::Sync),
            expected_server_id: None,
            pairing_code: "000000".into(),
            device_id: "bad-phone".into(),
            device_name: "Bad".into(),
        },
    )
    .await;
    assert!(matches!(wrong, Err(SyncError::Unauthorized)));

    let (lan_client, _pair_resp) = LanSyncHttpClient::pair(
        &lan_endpoint,
        &PairRequest {
            expected_role: Some(sync_engine::DeviceRole::Sync),
            expected_server_id: None,
            pairing_code: ticket.pairing_code_6digit.clone(),
            device_id: "android-1".into(),
            device_name: "Pixel 9".into(),
        },
    )
    .await
    .expect("valid pairing over HTTPS must succeed");
    assert_eq!(
        lan_client.pinned_cert_sha256,
        handle.cert_fingerprint_sha256
    );

    let evt_pair = next_ws_event(&mut ws).await;
    assert!(matches!(evt_pair, DaemonWsEvent::DevicePaired { .. }));

    // Replaying the consumed one-time code must be rejected.
    let replay = LanSyncHttpClient::pair(
        &lan_endpoint,
        &PairRequest {
            expected_role: Some(sync_engine::DeviceRole::Sync),
            expected_server_id: None,
            pairing_code: ticket.pairing_code_6digit.clone(),
            device_id: "android-2".into(),
            device_name: "Replay".into(),
        },
    )
    .await;
    assert!(matches!(replay, Err(SyncError::Unauthorized)));

    // 5. Real ReplicaSyncEngine <-> HTTPS LAN sync bootstrap.
    lan_client.ping().await.unwrap();
    let android =
        ReplicaSyncEngine::new("android-1", ScheduleRepository::open_in_memory().unwrap()).unwrap();
    let resp0 = lan_client
        .sync(&android.prepare_sync_request().unwrap())
        .await
        .unwrap();
    android.apply_sync_response(&resp0, Utc::now()).unwrap();
    assert_eq!(android.repo().list_courses(Some(sem.id)).unwrap().len(), 2);
    let _ = next_ws_event(&mut ws).await; // SyncCompleted

    // 6. Trigger a concurrent conflict over LAN HTTPS and resolve via Loopback REST.
    let now = Utc.with_ymd_and_hms(2026, 9, 10, 9, 0, 0).unwrap();
    let ev = PersonalEvent {
        id: Uuid::now_v7(),
        semester_id: None,
        title: "Coffee Chat".into(),
        location: Some("Library".into()),
        notes: None,
        color_hex: None,
        start_date: Some(d(2026, 9, 15)),
        is_all_day: false,
        start_time: Some(t(15, 0)),
        end_time: Some(t(16, 0)),
        recurrence: None,
        skip_on_holiday: false,
        allow_cross_semester: false,
        reminders_minutes: vec![],
        rev: 1,
        updated_at: now,
        deleted_at: None,
    };
    http.post(format!("{loopback}/api/v1/personal-events"))
        .bearer_auth(&handle.auth_token)
        .json(&ev)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap();
    let _ = next_ws_event(&mut ws).await; // DataChanged

    let resp_pull = lan_client
        .sync(&android.prepare_sync_request().unwrap())
        .await
        .unwrap();
    android.apply_sync_response(&resp_pull, now).unwrap();
    let _ = next_ws_event(&mut ws).await; // SyncCompleted

    // Windows edits location; Android edits title offline.
    let mut win_ev = ev.clone();
    win_ev.location = Some("Starbucks".into());
    http.put(format!("{loopback}/api/v1/personal-events/{}", ev.id))
        .bearer_auth(&handle.auth_token)
        .json(&win_ev)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap();
    let _ = next_ws_event(&mut ws).await; // DataChanged

    let mut and_ev = ev.clone();
    and_ev.title = "Coffee Chat with Bob".into();
    android
        .apply_local_upsert(
            EntityKind::PersonalEvent,
            ev.id,
            &serde_json::to_string(&and_ev).unwrap(),
            now,
        )
        .unwrap();

    let resp_conf = lan_client
        .sync(&android.prepare_sync_request().unwrap())
        .await
        .unwrap();
    assert_eq!(resp_conf.pending_conflicts, 1);

    let evt_conf = next_ws_event(&mut ws).await;
    assert!(matches!(evt_conf, DaemonWsEvent::ConflictDetected { .. }));
    let _ = next_ws_event(&mut ws).await; // SyncCompleted

    let conflicts: Vec<SyncConflictRecord> = http
        .get(format!("{loopback}/api/v1/sync/conflicts?pending_only=true"))
        .bearer_auth(&handle.auth_token)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap();
    assert_eq!(conflicts.len(), 1);

    http.post(format!(
        "{loopback}/api/v1/sync/conflicts/{}/resolve",
        conflicts[0].conflict_id
    ))
    .bearer_auth(&handle.auth_token)
    .json(&ConflictResolutionRequest::KeepAndroid)
    .send()
    .await
    .unwrap()
    .error_for_status()
    .unwrap();

    let evt_res = next_ws_event(&mut ws).await;
    assert!(matches!(evt_res, DaemonWsEvent::ConflictResolved { .. }));

    // 7. Revoke paired device -> subsequent LAN ping MUST return Unauthorized.
    http.delete(format!("{loopback}/api/v1/sync/devices/android-1"))
        .bearer_auth(&handle.auth_token)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap();

    assert!(matches!(lan_client.ping().await, Err(SyncError::Unauthorized)));

    handle.shutdown().await;
}
