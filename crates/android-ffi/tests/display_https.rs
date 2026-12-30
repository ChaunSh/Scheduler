//! Both actual listeners, pinned clients, synthetic data only. No external LAN.
use android_ffi::{AndroidScheduleEngine, FfiExamUpsertRequest};
use chrono::{Duration, Utc};
use schedule_core::{PersonalEvent, ScheduleRepository};
use serde_json::Value;
use sync_engine::{
    DeviceRole, EntityKind, LanSyncHttpClient, OpKind, OpLogRecord, PairRequest, SyncBatchRequest,
    SyncError,
};
use uuid::Uuid;
use win_daemon::{spawn_daemon_servers, DaemonHandle};

fn issue(server: &DaemonHandle, role: DeviceRole) -> String {
    server
        .state
        .authority
        .lock()
        .unwrap()
        .pairing()
        .issue(
            role,
            300,
            vec![],
            &server.cert_fingerprint_sha256,
            Utc::now(),
        )
        .unwrap()
        .pairing_code_6digit
}
fn request(code: String, id: &str) -> PairRequest {
    PairRequest {
        expected_role: None,
        expected_server_id: None,
        pairing_code: code,
        device_id: id.into(),
        device_name: "Fixture".into(),
    }
}
fn status<T>(result: Result<T, SyncError>, expected: u16) {
    match result {
        Err(SyncError::Http(e)) => assert_eq!(e.status().unwrap().as_u16(), expected),
        _ => panic!("unexpected HTTP result"),
    }
}
fn read(rt: &tokio::runtime::Runtime, c: &LanSyncHttpClient) -> Value {
    let bytes = rt.block_on(c.display_agenda("UTC", None, None)).unwrap();
    assert!(!String::from_utf8_lossy(&bytes).contains("PRIVATE"));
    serde_json::from_slice(&bytes).unwrap()
}

#[test]
fn token_binds_role_device_and_every_op_before_sync() {
    let rt = tokio::runtime::Runtime::new().unwrap();
    let bind = "127.0.0.1:0".parse().unwrap();
    let server = rt
        .block_on(spawn_daemon_servers(
            ScheduleRepository::open_in_memory().unwrap(),
            bind,
            bind,
            false,
        ))
        .unwrap();
    let addr = server.lan_addr.to_string();
    let pair = |code, id: &str| {
        rt.block_on(LanSyncHttpClient::pair_with_pin(
            &addr,
            &request(code, id),
            Some(server.cert_fingerprint_sha256.clone()),
        ))
    };
    let (mobile, _) = pair(issue(&server, DeviceRole::Sync), "mobile").unwrap();
    let code = issue(&server, DeviceRole::Display);
    assert!(matches!(
        pair(code.clone(), "mobile"),
        Err(SyncError::Unauthorized)
    ));
    let (screen, grant) = pair(code, "screen").unwrap();
    assert_eq!(grant.role, DeviceRole::Display);
    rt.block_on(screen.ping()).unwrap();
    let mut batch = SyncBatchRequest {
        device_id: "screen".into(),
        history_id: None,
        since_cursor: 0,
        ops: vec![],
    };
    status(rt.block_on(screen.sync(&batch)), 403);
    status(rt.block_on(mobile.sync(&batch)), 403);
    status(rt.block_on(mobile.display_agenda("UTC", None, None)), 403);
    status(
        rt.block_on(screen.display_agenda("Invalid/Zone", None, None)),
        400,
    );
    batch.ops.push(OpLogRecord::new(
        "screen",
        EntityKind::Exam,
        Uuid::new_v4(),
        OpKind::Delete,
        1,
        "{}",
        Utc::now(),
    ));
    status(rt.block_on(screen.sync(&batch)), 403);
    batch.device_id = "mobile".into();
    status(rt.block_on(mobile.sync(&batch)), 403);
    assert_eq!(read(&rt, &screen)["source"]["cursor"], 0);
    server
        .state
        .authority
        .lock()
        .unwrap()
        .pairing()
        .revoke("screen", Utc::now())
        .unwrap();
    status(rt.block_on(screen.display_agenda("UTC", None, None)), 401);
    assert!(matches!(
        rt.block_on(screen.ping()),
        Err(SyncError::Unauthorized)
    ));
    batch.ops.clear();
    rt.block_on(mobile.sync(&batch)).unwrap();
    rt.block_on(server.shutdown());
}

#[test]
fn separate_phone_pin_offline_agenda_reconnect_revoke_and_original_pairing() {
    let rt = tokio::runtime::Runtime::new().unwrap();
    let dir = tempfile::tempdir().unwrap();
    let bind = "127.0.0.1:0".parse().unwrap();
    let server = rt
        .block_on(spawn_daemon_servers(
            ScheduleRepository::open_path(dir.path().join("pc.db")).unwrap(),
            bind,
            bind,
            false,
        ))
        .unwrap();
    let open = || {
        AndroidScheduleEngine::open(
            dir.path().join("phone.db").to_string_lossy().into_owned(),
            "android-test".into(),
        )
        .unwrap()
    };
    let phone = open();
    let pc_addr = server.lan_addr.to_string();
    phone
        .pair_verified(
            pc_addr.clone(),
            issue(&server, DeviceRole::Sync),
            "Phone".into(),
            Some(server.cert_fingerprint_sha256.clone()),
        )
        .unwrap();
    let now = Utc::now();
    let tomorrow = now.date_naive() + Duration::days(1);
    let event = PersonalEvent {
        id: Uuid::new_v4(),
        semester_id: None,
        title: "Overnight".into(),
        location: Some("Hall".into()),
        notes: Some("PRIVATE".into()),
        color_hex: None,
        start_date: Some(tomorrow),
        is_all_day: false,
        start_time: Some("23:00:00".parse().unwrap()),
        end_time: Some("01:00:00".parse().unwrap()),
        recurrence: None,
        skip_on_holiday: false,
        allow_cross_semester: false,
        reminders_minutes: vec![],
        rev: 1,
        updated_at: now,
        deleted_at: None,
    };
    server
        .state
        .authority
        .lock()
        .unwrap()
        .upsert_authoritative(
            EntityKind::PersonalEvent,
            event.id,
            &serde_json::to_string(&event).unwrap(),
            now,
        )
        .unwrap();
    phone.sync_now().unwrap();
    let (pc_display, pc_grant) = rt
        .block_on(LanSyncHttpClient::pair_with_pin(
            &pc_addr,
            &request(issue(&server, DeviceRole::Display), "desk"),
            Some(server.cert_fingerprint_sha256.clone()),
        ))
        .unwrap();
    let windows = read(&rt, &pc_display);
    assert_eq!(windows["days"].as_array().unwrap().len(), 8);
    phone.start_display_share("127.0.0.1".into()).unwrap();
    let s = phone.display_share_status().unwrap();
    let addr = s.endpoint.unwrap();
    let pin = s.fingerprint.unwrap();
    assert_ne!(pin, server.cert_fingerprint_sha256);
    let mut req = request(s.code.unwrap(), "desk");
    req.expected_role = Some(DeviceRole::Display);
    req.expected_server_id = Some("other-phone".into());
    status(
        rt.block_on(LanSyncHttpClient::pair_with_pin(
            &addr,
            &req,
            Some(pin.clone()),
        )),
        409,
    );
    req.expected_server_id = Some("android-test".into());
    assert!(matches!(
        rt.block_on(LanSyncHttpClient::pair_with_pin(
            &addr,
            &req,
            Some(server.cert_fingerprint_sha256.clone())
        )),
        Err(SyncError::CertificatePinMismatch { .. })
    ));
    let (display, grant) = rt
        .block_on(LanSyncHttpClient::pair_with_pin(
            &addr,
            &req,
            Some(pin.clone()),
        ))
        .unwrap();
    assert_eq!(grant.server_device_id, "android-test");
    assert_eq!(grant.role, DeviceRole::Display);
    assert!(grant.device_token != pc_grant.device_token);
    assert!(phone.display_share_status().unwrap().code.is_none());
    let wrong = LanSyncHttpClient::new(&addr, pc_grant.device_token, &pin).unwrap();
    assert!(matches!(
        rt.block_on(wrong.ping()),
        Err(SyncError::Unauthorized)
    ));
    status(
        rt.block_on(display.sync(&SyncBatchRequest {
            device_id: "desk".into(),
            history_id: None,
            since_cursor: 0,
            ops: vec![],
        })),
        404,
    );
    let android = read(&rt, &display);
    for c in [&pc_display, &display] {
        let page = rt
            .block_on(c.display_agenda_limited("UTC", None, None, Some(2048)))
            .unwrap();
        assert!(page.len() <= 2048);
        status(
            rt.block_on(c.display_agenda_limited("UTC", None, None, Some(2047))),
            400,
        );
    }
    for i in 0..8 {
        assert_eq!(windows["days"][i]["items"], android["days"][i]["items"]);
        assert_ne!(windows["days"][i]["version"], android["days"][i]["version"]);
    }
    for key in ["history_id", "authority_id", "cursor"] {
        assert_eq!(windows["source"][key], android["source"][key]);
        assert!(!android["source"][key].is_null());
    }
    assert!(android["source"]["synced_at"].is_string());
    assert_eq!(android["source"]["pending"], false);
    server
        .state
        .authority
        .lock()
        .unwrap()
        .delete_authoritative(EntityKind::PersonalEvent, event.id, now)
        .unwrap();
    assert!(
        read(&rt, &pc_display)["source"]["cursor"].as_i64().unwrap()
            > android["source"]["cursor"].as_i64().unwrap()
    );
    rt.block_on(server.shutdown());
    assert!(phone.sync_now().is_err());
    assert_eq!(read(&rt, &display), android);
    phone
        .upsert_exam_form(FfiExamUpsertRequest {
            id: None,
            course_id: None,
            title: "Offline exam".into(),
            exam_kind: None,
            exam_date_iso: tomorrow.to_string(),
            start_time: "09:00".into(),
            end_time: "10:00".into(),
            location: None,
            seat: None,
            notes: Some("PRIVATE".into()),
            reminders_minutes: vec![],
        })
        .unwrap();
    let local = read(&rt, &display);
    assert_eq!(local["source"]["pending"], true);
    assert_eq!(local["source"]["cursor"], android["source"]["cursor"]);
    assert_ne!(local["days"], android["days"]);
    phone.stop_display_share().unwrap();
    assert!(rt.block_on(display.ping()).is_err());
    drop(phone);
    let phone = open();
    assert!(phone.display_share_status().unwrap().endpoint.is_none());
    assert_eq!(phone.display_share_status().unwrap().devices.len(), 1);
    phone.start_display_share("127.0.0.1".into()).unwrap();
    let s = phone.display_share_status().unwrap();
    assert_eq!(s.fingerprint.as_deref(), Some(pin.as_str()));
    let reconnected =
        LanSyncHttpClient::new(&s.endpoint.unwrap(), grant.device_token, pin).unwrap();
    assert_eq!(read(&rt, &reconnected), local);
    phone.revoke_display("desk".into()).unwrap();
    status(
        rt.block_on(reconnected.display_agenda("UTC", None, None)),
        401,
    );
    phone.stop_display_share().unwrap();
    let status = phone.get_sync_status().unwrap();
    assert!(status.is_paired);
    assert_eq!(status.pending_ops_count, 1);
}

#[test]
fn wrong_pairing_target_does_not_spend_ticket_or_replace_grant() {
    let rt = tokio::runtime::Runtime::new().unwrap();
    let bind = "127.0.0.1:0".parse().unwrap();
    let server = rt
        .block_on(spawn_daemon_servers(
            ScheduleRepository::open_in_memory().unwrap(),
            bind,
            bind,
            false,
        ))
        .unwrap();
    let addr = server.lan_addr.to_string();
    let pair = |req: &PairRequest| {
        rt.block_on(LanSyncHttpClient::pair_with_pin(
            &addr,
            req,
            Some(server.cert_fingerprint_sha256.clone()),
        ))
    };
    let mut req = request(issue(&server, DeviceRole::Sync), "phone");
    req.expected_role = Some(DeviceRole::Display);
    status(pair(&req), 409);
    req.expected_role = Some(DeviceRole::Sync);
    let (mobile, grant) = pair(&req).unwrap();
    req.pairing_code = issue(&server, DeviceRole::Display);
    status(pair(&req), 409);
    req.expected_role = Some(DeviceRole::Display);
    req.device_id = "desk".into();
    req.expected_server_id = Some("other-pc".into());
    status(pair(&req), 409);
    req.expected_server_id = Some(grant.server_device_id);
    let (desk, _) = pair(&req).unwrap();
    rt.block_on(mobile.ping()).unwrap();
    rt.block_on(desk.ping()).unwrap();
    rt.block_on(server.shutdown());
}

#[test]
fn empty_phone_rebinds_without_old_history_but_edits_and_synced_data_stay_bound() {
    let rt = tokio::runtime::Runtime::new().unwrap();
    let bind = "127.0.0.1:0".parse().unwrap();
    let spawn = || {
        rt.block_on(spawn_daemon_servers(
            ScheduleRepository::open_in_memory().unwrap(),
            bind,
            bind,
            false,
        ))
        .unwrap()
    };
    let a = spawn();
    let b = spawn();
    let phone = AndroidScheduleEngine::open_in_memory("android-test".into()).unwrap();
    let pair = |s: &DaemonHandle| {
        phone.pair_verified(
            s.lan_addr.to_string(),
            issue(s, DeviceRole::Sync),
            "Phone".into(),
            Some(s.cert_fingerprint_sha256.clone()),
        )
    };
    let first = pair(&a).unwrap().server_device_id.unwrap();
    assert_eq!(phone.sync_now().unwrap().new_cursor, 0);
    phone.unpair_windows().unwrap();
    let second = pair(&b).unwrap().server_device_id.unwrap();
    assert_ne!(first, second);
    assert_eq!(phone.sync_now().unwrap().new_cursor, 0);
    phone
        .upsert_exam_form(FfiExamUpsertRequest {
            id: None,
            course_id: None,
            title: "Offline exam".into(),
            exam_kind: None,
            exam_date_iso: Utc::now().date_naive().to_string(),
            start_time: "09:00".into(),
            end_time: "10:00".into(),
            location: None,
            seat: None,
            notes: None,
            reminders_minutes: vec![],
        })
        .unwrap();
    assert!(pair(&a).is_err());
    assert_eq!(phone.get_sync_status().unwrap().pending_ops_count, 1);
    assert!(phone.sync_now().unwrap().new_cursor > 0);
    assert_eq!(phone.get_sync_status().unwrap().pending_ops_count, 0);
    assert!(pair(&a).is_err());
    assert_eq!(
        phone.get_sync_status().unwrap().server_device_id,
        Some(second)
    );
    assert!(phone.sync_now().unwrap().new_cursor > 0);
    rt.block_on(a.shutdown());
    rt.block_on(b.shutdown());
}
