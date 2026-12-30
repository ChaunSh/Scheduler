use std::net::SocketAddr;

use android_ffi::{
    AndroidScheduleEngine, FfiError, FfiExamUpsertRequest, FfiInstanceOverrideRequest,
    FfiL2UpsertRequest,
};
use chrono::{NaiveDate, NaiveTime, Utc};
use schedule_core::{Course, CourseComponent, CourseSlot, ScheduleRepository, Semester};
use sync_engine::EntityKind;
use win_daemon::spawn_daemon_servers;

#[test]
fn android_ffi_offline_crud_parity_guard_overrides_and_reminders() {
    let engine = AndroidScheduleEngine::open_in_memory("android-unit-1".to_string()).unwrap();

    // Odd week without semester MUST be rejected by Rust core
    let bad_req = FfiL2UpsertRequest {
        id: None,
        semester_id: None,
        title: "Robotics Club".to_string(),
        location: Some("Lab 2".to_string()),
        notes: None,
        color_hex: None,
        start_date_iso: Some("2026-09-07".to_string()),
        is_all_day: false,
        start_time: Some("18:00".to_string()),
        end_time: Some("19:30".to_string()),
        recurrence_kind: "ODD_WEEK".to_string(),
        interval: 1,
        weekdays: vec!["MON".to_string()],
        day_of_month: None,
        ordinal: None,
        end_kind: "NEVER".to_string(),
        until_date_iso: None,
        count: None,
        skip_on_holiday: false,
        allow_cross_semester: false,
        reminders_minutes: vec![30],
    };
    assert!(matches!(
        engine.upsert_activity_form(bad_req.clone()),
        Err(FfiError::Validation { .. })
    ));

    // Create semester then retry -> succeeds and expands only on odd teaching weeks (Wk 1, Wk 3)
    let sem = engine
        .upsert_semester(
            None,
            "Fall 2026".to_string(),
            "2026-09-07".to_string(),
            "2026-10-04".to_string(),
        )
        .unwrap();
    let mut good_req = bad_req;
    good_req.semester_id = Some(sem.id.clone());
    good_req.start_date_iso = None; // inherits semester start
    let act_id = engine.upsert_activity_form(good_req).unwrap();

    // Add standalone exam
    let _exam_id = engine
        .upsert_exam_form(FfiExamUpsertRequest {
            id: None,
            course_id: None,
            title: "IELTS Speaking".to_string(),
            exam_kind: Some("External".to_string()),
            exam_date_iso: "2026-09-14".to_string(),
            start_time: "09:00".to_string(),
            end_time: "10:00".to_string(),
            location: Some("Center A".to_string()),
            seat: None,
            notes: None,
            reminders_minutes: vec![10080, 1440, 120],
        })
        .unwrap();

    let days = engine
        .evaluate_range("2026-09-07".to_string(), "2026-09-21".to_string(), true)
        .unwrap();
    let wk1 = days.iter().find(|d| d.date_iso == "2026-09-07").unwrap();
    let wk2 = days.iter().find(|d| d.date_iso == "2026-09-14").unwrap();
    let wk3 = days.iter().find(|d| d.date_iso == "2026-09-21").unwrap();
    assert!(wk1.has_activity_or_personal && wk1.busy_minutes == 90);
    assert!(!wk2.has_activity_or_personal && wk2.has_exam && wk2.busy_minutes == 60);
    assert!(wk3.has_activity_or_personal);

    // Skip single occurrence on Wk 3
    engine
        .skip_recurrence_occurrence("ACTIVITY".to_string(), act_id.clone(), "2026-09-21".to_string())
        .unwrap();
    let wk3_after = engine
        .evaluate_range("2026-09-21".to_string(), "2026-09-21".to_string(), true)
        .unwrap();
    assert!(!wk3_after[0].has_activity_or_personal);
    let skipped = engine.list_adjustments().unwrap().remove(0);
    engine.delete_entity(skipped.entity_kind, skipped.id.clone()).unwrap();
    assert!(engine.list_adjustments().unwrap().is_empty());
    let again = engine.skip_recurrence_occurrence("ACTIVITY".into(), act_id, "2026-09-21".into()).unwrap();
    assert_eq!(again, skipped.id);

    // Reminder computation returns multi-level reminders in ascending order
    let now_ms = chrono::NaiveDate::from_ymd_opt(2026, 9, 6)
        .unwrap()
        .and_hms_opt(12, 0, 0)
        .unwrap()
        .and_utc()
        .timestamp_millis();
    let reminders = engine
        .compute_upcoming_reminders(now_ms, 10, 480)
        .unwrap();
    assert!(!reminders.is_empty());
    assert!(reminders.windows(2).all(|w| w[0].trigger_epoch_millis <= w[1].trigger_epoch_millis));
}

#[test]
fn android_ffi_pairs_and_syncs_with_live_win_daemon_https() {
    let rt = tokio::runtime::Runtime::new().unwrap();
    let now = Utc::now();

    // Seed Windows authority DB with a semester, course, and Canvas DDL
    let win_repo = ScheduleRepository::open_in_memory().unwrap();
    let sem = Semester::new(
        "Fall 2026",
        NaiveDate::from_ymd_opt(2026, 9, 1).unwrap(),
        NaiveDate::from_ymd_opt(2026, 12, 5).unwrap(),
    )
    .unwrap();
    let mut course = Course::new(sem.id, "COMP 2011", "Programming", now).unwrap();
    let slot = CourseSlot::new(
        course.id,
        CourseComponent::Lecture,
        vec![chrono::Weekday::Mon, chrono::Weekday::Wed],
        NaiveTime::from_hms_opt(10, 30, 0).unwrap(),
        NaiveTime::from_hms_opt(11, 50, 0).unwrap(),
        now,
    )
    .unwrap();
    let slot_id = slot.id;
    course.slots.push(slot);

    win_repo.insert_semester(&sem).unwrap();
    win_repo.insert_course(&course).unwrap();
    let ics = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:m6-ddl-1\r\nSUMMARY:HW1 [COMP2011]\r\nDTSTART:20260910T155900Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
    win_repo
        .sync_canvas_ics(ics, chrono_tz::Asia::Hong_Kong, now)
        .unwrap();

    let loopback: SocketAddr = "127.0.0.1:0".parse().unwrap();
    let lan: SocketAddr = "127.0.0.1:0".parse().unwrap();
    let handle = rt
        .block_on(spawn_daemon_servers(win_repo, loopback, lan, false))
        .unwrap();

    let ticket = handle
        .state
        .authority
        .lock()
        .unwrap()
        .pairing().issue(sync_engine::DeviceRole::Sync,
            300,
            vec![handle.lan_addr.to_string()],
            &handle.cert_fingerprint_sha256,
            now,
        )
        .unwrap();

    // Pair Android FFI engine over real TLS HTTPS with pinned cert verification
    let dir = tempfile::tempdir().unwrap();
    let android_db = dir.path().join("android.db");
    let android = AndroidScheduleEngine::open(
        android_db.to_string_lossy().to_string(),
        "android-pixel-9".to_string(),
    )
    .unwrap();
    let status = android
        .pair_with_windows(
            handle.lan_addr.to_string(),
            ticket.pairing_code_6digit,
            "Pixel 9".to_string(),
        )
        .unwrap();
    assert!(status.is_paired);

    // Initial pull from Windows authority
    let sync1 = android.sync_now().unwrap();
    assert!(sync1.received_changes >= 3);
    assert_eq!(android.list_courses(None).unwrap()[0].slots[0].weekdays.len(), 2);

    // Offline edit on Android: cancel one Monday class & mark Canvas DDL complete
    android
        .upsert_instance_override_form(FfiInstanceOverrideRequest {
            id: None,
            slot_id: slot_id.to_string(),
            original_date_iso: "2026-09-07".to_string(),
            override_kind: "CANCEL".to_string(),
            reason: Some("Conference".to_string()),
            new_date_iso: None,
            new_start_time: None,
            new_end_time: None,
            new_location: None,
        })
        .unwrap();

    let day_with_ddl = android
        .evaluate_range("2026-09-10".to_string(), "2026-09-10".to_string(), true)
        .unwrap();
    let ddl_id = day_with_ddl[0].deadlines[0].id.clone();
    android.set_canvas_deadline_completed(ddl_id.clone(), true).unwrap();

    // Simulate concurrent Windows ICS title refresh while Android was offline
    let ics_v2 = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:m6-ddl-1\r\nSUMMARY:HW1 Updated [COMP2011]\r\nDTSTART:20260910T155900Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
    handle
        .state
        .authority
        .lock()
        .unwrap()
        .sync_canvas_ics_authoritative(ics_v2, chrono_tz::Asia::Hong_Kong, now)
        .unwrap();

    assert_eq!(android.get_sync_status().unwrap().pending_ops_count, 2);

    // Push & merge: override applies cleanly; DDL completion AUTO-MERGES with zero conflict!
    let sync2 = android.sync_now().unwrap();
    assert_eq!(sync2.applied_ops, 1);
    assert_eq!(sync2.auto_merged_ops, 1);
    assert_eq!(sync2.queued_conflicts, 0);
    assert_eq!(android.get_sync_status().unwrap().pending_ops_count, 0);

    // Verify Windows authority sees both the cancelled override AND completed+updated DDL
    let win_snap = handle
        .state
        .authority
        .lock()
        .unwrap()
        .repo()
        .get_entity_snapshot(EntityKind::CanvasDeadline.as_str(), ddl_id.parse().unwrap())
        .unwrap()
        .unwrap()
        .2;
    assert!(win_snap.contains("HW1 Updated"));
    assert!(win_snap.contains("\"is_completed\":true"));
    let mut form = android.list_adjustments().unwrap().remove(0).instance.unwrap();
    form.override_kind = "MODIFY_LOCATION".into();
    form.new_location = Some("Lab".into());
    let id = android.upsert_instance_override_form(form).unwrap();
    assert_eq!(android.list_adjustments().unwrap().len(), 1);
    android.delete_entity("COURSE_INSTANCE_OVERRIDE".into(), id).unwrap();
    android.sync_now().unwrap();
    assert!(handle.state.authority.lock().unwrap().repo().list_instance_overrides().unwrap().is_empty());

    rt.block_on(handle.shutdown());
}

#[test]
fn qr_ticket_requires_a_pin_and_discards_localhost() {
    let raw = serde_json::json!({"code": "012345", "fp": "a".repeat(64),
        "endpoints": ["127.0.0.1:456", "10.0.0.5:456", "invalid"]});
    let ticket = android_ffi::parse_pairing_ticket(raw.to_string()).unwrap();
    assert_eq!(ticket.endpoints, ["10.0.0.5:456"]);
    let mut display=raw.clone();
    display["role"]=serde_json::json!("display");
    assert!(android_ffi::parse_pairing_ticket(display.to_string()).is_err());
    assert!(android_ffi::parse_pairing_ticket(raw.to_string().replace("012345", "12345x")).is_err());
    assert!(android_ffi::parse_pairing_ticket(raw.to_string().replace(&"a".repeat(64), "short")).is_err());
}

#[cfg(windows)]
#[test]
fn offline_queue_and_pin_survive_restart_and_port_change() {
    let rt = tokio::runtime::Runtime::new().unwrap();
    let dir = tempfile::tempdir().unwrap();
    let bind = "127.0.0.1:0".parse().unwrap();
    let start = || rt.block_on(spawn_daemon_servers(
        ScheduleRepository::open_path(dir.path().join("authority.db")).unwrap(), bind, bind, false,
    )).unwrap();
    let open = || AndroidScheduleEngine::open(dir.path().join("phone.db").to_string_lossy().into_owned(), "phone".into()).unwrap();
    let server = start();
    let addr = server.lan_addr;
    let pin = server.cert_fingerprint_sha256.clone();
    let ticket = server.state.authority.lock().unwrap().pairing().issue(sync_engine::DeviceRole::Sync,
        300, vec![addr.to_string()], &pin, Utc::now()).unwrap();
    let phone = open();
    assert!(phone.pair_verified(addr.to_string(), ticket.pairing_code_6digit.clone(),
        "Phone".into(), Some("0".repeat(64))).is_err());
    assert!(!phone.get_sync_status().unwrap().is_paired);
    let selected = phone.locate_pairing_host(
        vec![server.loopback_addr.to_string(), addr.to_string()], pin.clone()
    ).unwrap();
    assert_eq!(selected, addr.to_string());
    phone.pair_verified(selected, ticket.pairing_code_6digit, "Phone".into(), Some(pin.clone())).unwrap();
    phone.sync_now().unwrap();
    rt.block_on(server.shutdown());
    phone.upsert_semester(None, "Fall".into(), "2026-09-01".into(), "2026-12-01".into()).unwrap();
    assert!(phone.sync_now().is_err());
    drop(phone);
    let phone = open();
    assert_eq!(phone.get_sync_status().unwrap().pending_ops_count, 1);
    // Occupy the previous port to force a genuine endpoint change. Windows
    // may already be holding it while the prior connection shuts down.
    let _occupied = std::net::TcpListener::bind(addr).ok();
    let server = start();
    assert_ne!(server.lan_addr.port(), addr.port());
    assert_eq!(server.cert_fingerprint_sha256, pin);
    assert_eq!(phone.sync_at(Some(server.lan_addr.to_string())).unwrap().applied_ops, 1);
    rt.block_on(server.shutdown());
    let server = start();
    assert_eq!(phone.sync_now().unwrap().applied_ops, 0);
    assert_eq!(server.state.authority.lock().unwrap().repo().list_semesters().unwrap().len(), 1);
    phone.unpair_windows().unwrap();
    assert!(phone.sync_now().is_err());
    assert_eq!(phone.list_semesters().unwrap().len(), 1);
    rt.block_on(server.shutdown());
}

#[test]
fn paired_phone_retries_same_cursor_after_legacy_course_replay_failure() {
    let rt = tokio::runtime::Runtime::new().unwrap();
    let bind = "127.0.0.1:0".parse().unwrap();
    let server = rt.block_on(spawn_daemon_servers(
        ScheduleRepository::open_in_memory().unwrap(), bind, bind, false,
    )).unwrap();
    let now = Utc::now();
    let term = Semester::new("Test", NaiveDate::from_ymd_opt(2026, 9, 1).unwrap(),
        NaiveDate::from_ymd_opt(2026, 12, 1).unwrap()).unwrap();
    let mut course = Course::new(term.id, "BIO", "Test", now).unwrap();
    course.slots.push(CourseSlot::new(course.id, CourseComponent::Lecture, vec![chrono::Weekday::Fri],
        NaiveTime::from_hms_opt(9, 0, 0).unwrap(), NaiveTime::from_hms_opt(10, 0, 0).unwrap(), now).unwrap());
    let ticket = {
        let pc = server.state.authority.lock().unwrap();
        pc.upsert_authoritative(EntityKind::Semester, term.id, &serde_json::to_string(&term).unwrap(), now).unwrap();
        pc.upsert_authoritative(EntityKind::Course, course.id, &serde_json::to_string(&course).unwrap(), now).unwrap();
        pc.repo().connection().execute(
            "UPDATE authority_changelog SET snapshot_json='{}' WHERE entity_type='COURSE'", []).unwrap();
        pc.pairing().issue(sync_engine::DeviceRole::Sync, 300, vec![server.lan_addr.to_string()], &server.cert_fingerprint_sha256, now).unwrap()
    };
    let phone = AndroidScheduleEngine::open_in_memory("test-phone".into()).unwrap();
    phone.pair_verified(server.lan_addr.to_string(), ticket.pairing_code_6digit,
        "Test".into(), Some(server.cert_fingerprint_sha256.clone())).unwrap();
    assert!(matches!(phone.sync_now(), Err(FfiError::Validation { msg }) if msg == "apply"));
    let failed = phone.get_sync_status().unwrap();
    assert!(failed.is_paired);
    assert_eq!(failed.last_error.as_deref(), Some("apply"));
    assert!(phone.list_semesters().unwrap().is_empty());
    let mut old = serde_json::to_value(course).unwrap();
    let slot = old["slots"][0].as_object_mut().unwrap();
    slot.remove("weekdays");
    slot.insert("weekday".into(), "Fri".into());
    server.state.authority.lock().unwrap().repo().connection().execute(
        "UPDATE authority_changelog SET snapshot_json=?1 WHERE entity_type='COURSE'", [old.to_string()]).unwrap();
    assert_eq!(phone.sync_now().unwrap().received_changes, 2);
    assert_eq!(phone.list_courses(None).unwrap()[0].slots[0].weekdays, ["FRI"]);
    assert_eq!(phone.sync_now().unwrap().received_changes, 0);
    assert!(phone.get_sync_status().unwrap().last_error.is_none());
    rt.block_on(server.shutdown());
}
