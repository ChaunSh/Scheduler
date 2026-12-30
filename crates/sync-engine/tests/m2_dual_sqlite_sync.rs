use chrono::{NaiveDate, NaiveTime, TimeZone, Utc, Weekday};
use schedule_core::{
    Activity, Course, CourseComponent, CourseSlot, EvalOptions, Exam, PersonalEvent,
    ScheduleRepository, Semester,
};
use sync_engine::{
    parse_manual_endpoint, AuthoritySyncEngine, ConflictResolution, ConflictResolutionRequest,
    EntityKind, OpApplyStatus, ReplicaSyncEngine,
};
use tempfile::tempdir;
use uuid::Uuid;

fn d(y: i32, m: u32, day: u32) -> NaiveDate {
    NaiveDate::from_ymd_opt(y, m, day).unwrap()
}

fn t(h: u32, m: u32) -> NaiveTime {
    NaiveTime::from_hms_opt(h, m, 0).unwrap()
}

fn ts(day: u32, hour: u32) -> chrono::DateTime<Utc> {
    Utc.with_ymd_and_hms(2026, 9, day, hour, 0, 0).unwrap()
}

#[test]
fn dual_sqlite_offline_concurrent_edits_and_canvas_auto_merge() {
    let tmp = tempdir().unwrap();
    let win_db = tmp.path().join("windows.db");
    let and_db = tmp.path().join("android.db");

    let win = AuthoritySyncEngine::new(ScheduleRepository::open_path(&win_db).unwrap()).unwrap();
    let android =
        ReplicaSyncEngine::new("android-pixel-9", ScheduleRepository::open_path(&and_db).unwrap())
            .unwrap();

    // 1. Seed initial state on Windows: Semester + Course + Exam + Activity + PersonalEvent + Canvas v1.
    let sem = Semester::new("Fall 2026", d(2026, 9, 1), d(2026, 12, 5)).unwrap();
    win.upsert_authoritative(
        EntityKind::Semester,
        sem.id,
        &serde_json::to_string(&sem).unwrap(),
        ts(1, 8),
    )
    .unwrap();

    let mut course = Course::new(sem.id, "COMP 2011", "Programming", ts(1, 8)).unwrap();
    let slot = CourseSlot::new(
        course.id,
        CourseComponent::Lecture,
        vec![Weekday::Mon],
        t(10, 30),
        t(11, 50),
        ts(1, 8),
    )
    .unwrap();
    course.slots.push(slot);
    win.upsert_authoritative(
        EntityKind::Course,
        course.id,
        &serde_json::to_string(&course).unwrap(),
        ts(1, 8),
    )
    .unwrap();

    let exam = Exam::new(
        Some(course.id),
        "Midterm Exam",
        d(2026, 10, 14),
        t(19, 0),
        t(21, 0),
        ts(1, 8),
    )
    .unwrap();
    win.upsert_authoritative(
        EntityKind::Exam,
        exam.id,
        &serde_json::to_string(&exam).unwrap(),
        ts(1, 8),
    )
    .unwrap();

    let act = Activity {
        id: Uuid::now_v7(),
        semester_id: Some(sem.id),
        title: "Robotics Club".into(),
        location: Some("Lab A".into()),
        notes: None,
        color_hex: None,
        start_date: Some(d(2026, 9, 10)),
        is_all_day: false,
        start_time: Some(t(18, 0)),
        end_time: Some(t(20, 0)),
        recurrence: None,
        skip_on_holiday: false,
        allow_cross_semester: false,
        reminders_minutes: vec![],
        rev: 1,
        updated_at: ts(1, 8),
        deleted_at: None,
    };
    win.upsert_authoritative(
        EntityKind::Activity,
        act.id,
        &serde_json::to_string(&act).unwrap(),
        ts(1, 8),
    )
    .unwrap();

    let personal = PersonalEvent {
        id: Uuid::now_v7(),
        semester_id: None,
        title: "Dentist".into(),
        location: Some("Central".into()),
        notes: None,
        color_hex: None,
        start_date: Some(d(2026, 9, 11)),
        is_all_day: false,
        start_time: Some(t(14, 0)),
        end_time: Some(t(15, 0)),
        recurrence: None,
        skip_on_holiday: false,
        allow_cross_semester: false,
        reminders_minutes: vec![],
        rev: 1,
        updated_at: ts(1, 8),
        deleted_at: None,
    };
    win.upsert_authoritative(
        EntityKind::PersonalEvent,
        personal.id,
        &serde_json::to_string(&personal).unwrap(),
        ts(1, 8),
    )
    .unwrap();

    let ics_v1 = include_str!("../../../fixtures/canvas/canvas_feed_v1.ics");
    let ics_v2 = include_str!("../../../fixtures/canvas/canvas_feed_v2_updated.ics");
    win.sync_canvas_ics_authoritative(ics_v1, chrono_tz::Asia::Hong_Kong, ts(1, 9))
        .unwrap();

    // 2. Initial bootstrap sync -> both SQLite databases evaluate identically.
    let req0 = android.prepare_sync_request().unwrap();
    let resp0 = win.process_sync_batch(&req0, ts(1, 10)).unwrap();
    android.apply_sync_response(&resp0, ts(1, 10)).unwrap();

    let win_eval = win
        .repo()
        .evaluate_range(d(2026, 9, 7), d(2026, 10, 20), &EvalOptions::default())
        .unwrap();
    let and_eval = android
        .repo()
        .evaluate_range(d(2026, 9, 7), d(2026, 10, 20), &EvalOptions::default())
        .unwrap();
    assert_eq!(win_eval, and_eval);

    // 3. Diverge OFFLINE on BOTH ends:
    //    - Windows edits Exam location, Activity title, PersonalEvent location, AND refreshes Canvas ICS v2!
    let mut win_exam = exam.clone();
    win_exam.location = Some("Hall B".into());
    win.upsert_authoritative(
        EntityKind::Exam,
        exam.id,
        &serde_json::to_string(&win_exam).unwrap(),
        ts(2, 9),
    )
    .unwrap();

    let mut win_act = act.clone();
    win_act.title = "Robotics Club (Win)".into();
    win.upsert_authoritative(
        EntityKind::Activity,
        act.id,
        &serde_json::to_string(&win_act).unwrap(),
        ts(2, 9),
    )
    .unwrap();

    let mut win_personal = personal.clone();
    win_personal.location = Some("Mong Kok".into());
    win.upsert_authoritative(
        EntityKind::PersonalEvent,
        personal.id,
        &serde_json::to_string(&win_personal).unwrap(),
        ts(2, 9),
    )
    .unwrap();

    win.sync_canvas_ics_authoritative(ics_v2, chrono_tz::Asia::Hong_Kong, ts(2, 10))
        .unwrap();

    //    - Android OFFLINE edits Exam location, Activity title, PersonalEvent notes, AND checks off Canvas PA1!
    let mut and_exam = exam.clone();
    and_exam.location = Some("Hall C".into());
    android
        .apply_local_upsert(
            EntityKind::Exam,
            exam.id,
            &serde_json::to_string(&and_exam).unwrap(),
            ts(2, 11),
        )
        .unwrap();

    let mut and_act = act.clone();
    and_act.title = "Robotics Club (Android)".into();
    android
        .apply_local_upsert(
            EntityKind::Activity,
            act.id,
            &serde_json::to_string(&and_act).unwrap(),
            ts(2, 11),
        )
        .unwrap();

    let mut and_personal = personal.clone();
    and_personal.notes = Some("Bring X-ray".into());
    android
        .apply_local_upsert(
            EntityKind::PersonalEvent,
            personal.id,
            &serde_json::to_string(&and_personal).unwrap(),
            ts(2, 11),
        )
        .unwrap();

    let pa1_id = schedule_core::list_canvas_deadlines(android.repo().connection())
        .unwrap()
        .into_iter()
        .find(|x| x.ics_uid == "event-assignment-1001")
        .unwrap()
        .id;
    android
        .apply_local_canvas_complete(pa1_id, true, ts(2, 12))
        .unwrap();

    assert_eq!(android.pending_ops_count().unwrap(), 4);

    // 4. Sync -> 3 conflicts queued (NO silent overwrite!) + 1 Canvas DDL auto-merge!
    let req1 = android.prepare_sync_request().unwrap();
    let resp1 = win.process_sync_batch(&req1, ts(2, 13)).unwrap();
    assert_eq!(resp1.pending_conflicts, 3);

    let auto_merged_count = resp1
        .op_statuses
        .iter()
        .filter(|s| matches!(s, OpApplyStatus::AutoMerged { .. }))
        .count();
    let conflict_count = resp1
        .op_statuses
        .iter()
        .filter(|s| matches!(s, OpApplyStatus::ConflictQueued { .. }))
        .count();
    assert_eq!(auto_merged_count, 1);
    assert_eq!(conflict_count, 3);

    // Replay the EXACT same batch -> idempotent (still 3 conflicts, same statuses).
    let resp1_retry = win.process_sync_batch(&req1, ts(2, 14)).unwrap();
    assert_eq!(resp1_retry.pending_conflicts, 3);
    assert_eq!(resp1_retry.op_statuses, resp1.op_statuses);

    android.apply_sync_response(&resp1, ts(2, 14)).unwrap();
    assert_eq!(android.pending_ops_count().unwrap(), 0);

    // Verify Canvas PA1 auto-merged: has v2 extended title/date AND is_completed = true!
    let win_pa1 = schedule_core::list_canvas_deadlines(win.repo().connection())
        .unwrap()
        .into_iter()
        .find(|x| x.ics_uid == "event-assignment-1001")
        .unwrap();
    assert_eq!(win_pa1.title, "PA1: Dynamic Maze Solver (Extended)");
    assert_eq!(win_pa1.due_local_date, d(2026, 10, 17));
    assert!(win_pa1.is_completed);
    assert!(win_pa1.manual_override);

    // 5. Resolve all 3 conflicts using all 3 strategies: KeepWindows, KeepAndroid, MergedFields.
    let conflicts = win.list_conflicts(true).unwrap();
    assert_eq!(conflicts.len(), 3);

    for c in conflicts {
        match c.entity_type {
            EntityKind::Exam => {
                assert!(c.differing_fields.contains(&"location".to_string()));
                let r = win
                    .resolve_conflict(c.conflict_id, &ConflictResolutionRequest::KeepWindows, ts(2, 15))
                    .unwrap();
                assert_eq!(r.resolution, ConflictResolution::KeepWindows);
            }
            EntityKind::Activity => {
                assert!(c.differing_fields.contains(&"title".to_string()));
                let r = win
                    .resolve_conflict(c.conflict_id, &ConflictResolutionRequest::KeepAndroid, ts(2, 15))
                    .unwrap();
                assert_eq!(r.resolution, ConflictResolution::KeepAndroid);
            }
            EntityKind::PersonalEvent => {
                assert!(c.differing_fields.contains(&"location".to_string()));
                assert!(c.differing_fields.contains(&"notes".to_string()));
                let mut merged = win_personal.clone();
                merged.location = Some("Mong Kok".into());
                merged.notes = Some("Bring X-ray".into());
                let r = win
                    .resolve_conflict(
                        c.conflict_id,
                        &ConflictResolutionRequest::MergedFields {
                            merged_payload_json: serde_json::to_string(&merged).unwrap(),
                        },
                        ts(2, 15),
                    )
                    .unwrap();
                assert_eq!(r.resolution, ConflictResolution::MergedFields);
            }
            other => panic!("unexpected conflict entity {other}"),
        }
    }
    assert_eq!(win.count_pending_conflicts().unwrap(), 0);

    // 6. Final sync -> Windows and Android converge identically!
    let req2 = android.prepare_sync_request().unwrap();
    let resp2 = win.process_sync_batch(&req2, ts(2, 16)).unwrap();
    android.apply_sync_response(&resp2, ts(2, 16)).unwrap();

    let final_win = win
        .repo()
        .evaluate_range(d(2026, 9, 7), d(2026, 10, 20), &EvalOptions::default())
        .unwrap();
    let final_and = android
        .repo()
        .evaluate_range(d(2026, 9, 7), d(2026, 10, 20), &EvalOptions::default())
        .unwrap();
    assert_eq!(final_win, final_and);

    // Check resolved field values explicitly.
    let final_exam = android.repo().list_exams().unwrap().pop().unwrap();
    assert_eq!(final_exam.location.as_deref(), Some("Hall B"));
    let final_act = android.repo().list_activities().unwrap().pop().unwrap();
    assert_eq!(final_act.title, "Robotics Club (Android)");
    let final_personal = android.repo().list_personal_events().unwrap().pop().unwrap();
    assert_eq!(final_personal.location.as_deref(), Some("Mong Kok"));
    assert_eq!(final_personal.notes.as_deref(), Some("Bring X-ray"));
}

#[test]
fn manual_ip_port_parser_handles_ipv4_tailscale_ipv6_and_rejects_missing_port() {
    let v4 = parse_manual_endpoint("192.168.1.42:9443").unwrap();
    assert_eq!(v4.base_url, "https://192.168.1.42:9443");
    assert_eq!(v4.port, 9443);

    let ts_ip = parse_manual_endpoint("100.90.12.7:8443/").unwrap();
    assert_eq!(ts_ip.base_url, "https://100.90.12.7:8443");

    let v6 = parse_manual_endpoint("[::1]:8443").unwrap();
    assert_eq!(v6.base_url, "https://[::1]:8443");

    assert!(parse_manual_endpoint("192.168.1.42").is_err());
    assert!(parse_manual_endpoint("").is_err());
    assert!(parse_manual_endpoint("http://192.168.1.42:9443").is_err());
    assert!(parse_manual_endpoint("https://user@host:9443").is_err());
    assert!(parse_manual_endpoint("https://host:9443/pair?code=1").is_err());
    assert!(parse_manual_endpoint("host:0").is_err());
    assert_eq!(parse_manual_endpoint("host:443").unwrap().port, 443);
}

#[test]
fn sis_replacement_rolls_back_courses_and_cursor_on_error() {
    use schedule_core::{HkustSisParser, SisScheduleParser};

    let win = AuthoritySyncEngine::new(ScheduleRepository::open_in_memory().unwrap()).unwrap();
    let sem = Semester::new("Fall", d(2026, 9, 1), d(2026, 12, 5)).unwrap();
    let now = ts(1, 8);
    win.upsert_authoritative(
        EntityKind::Semester,
        sem.id,
        &serde_json::to_string(&sem).unwrap(),
        now,
    )
    .unwrap();
    let preview = HkustSisParser
        .parse(
            include_str!("../../../fixtures/sis/hkust_single.html"),
            &sem,
        )
        .unwrap();
    let initial = win.import_sis_authoritative(sem.id, &preview, false, now).unwrap();
    let cursor = win.current_cursor().unwrap();
    let mut broken = preview.clone();
    let mut invalid_course = broken.courses[0].clone();
    invalid_course.slots[0].end_time = invalid_course.slots[0].start_time;
    broken.courses.push(invalid_course);
    // This fails after the tombstone and the first new course have been written.
    assert!(win.import_sis_authoritative(sem.id, &broken, true, now).is_err());
    broken.courses.clear();
    assert!(win.import_sis_authoritative(sem.id, &broken, true, now).is_err());
    broken = preview.clone();
    broken.semester_bounds.1 = d(2026, 12, 6);
    assert!(win.import_sis_authoritative(sem.id, &broken, true, now).is_err());
    assert_eq!(cursor, win.current_cursor().unwrap());
    let preserved = win.repo().list_courses(Some(sem.id)).unwrap();
    assert_eq!(preserved.len(), 1);
    assert_eq!(preserved[0].id, initial[0].id);
    assert_eq!(preserved[0].slots[0].id, initial[0].slots[0].id);

    let replacement = win.import_sis_authoritative(sem.id, &preview, true, now).unwrap();
    assert_ne!(replacement[0].id, initial[0].id);
    assert_eq!(win.repo().list_courses(Some(sem.id)).unwrap().len(), 1);
    assert!(win.current_cursor().unwrap() > cursor);
}

#[test]
fn sis_teachers_survive_schema_upgrade_restart_and_replication() {
    use schedule_core::{HkustSisParser, SisScheduleParser};
    let dir = tempdir().unwrap();
    let db = dir.path().join("sis.db");
    let sem = Semester::new("Fall 2026", d(2026, 9, 1), d(2026, 12, 5)).unwrap();
    let now = ts(1,8);
    {
        let win = AuthoritySyncEngine::new(ScheduleRepository::open_path(&db).unwrap()).unwrap();
        win.upsert_authoritative(EntityKind::Semester,sem.id,&serde_json::to_string(&sem).unwrap(),now).unwrap();
        let mut old = Course::new(sem.id, "OLD 1000", "Old record", now).unwrap();
        old.slots.push(CourseSlot::new(old.id, CourseComponent::Lecture, vec![Weekday::Tue], t(8,0), t(9,0), now).unwrap());
        win.repo().insert_course(&old).unwrap();
        // Recreate the v1 layout in this temporary test database.
        win.repo().connection().execute_batch(
            "ALTER TABLE course_slots DROP COLUMN instructor; DELETE FROM schema_migrations WHERE version = 2;"
        ).unwrap();
    }
    {
        let win = AuthoritySyncEngine::new(ScheduleRepository::open_path(&db).unwrap()).unwrap();
        let old = win.repo().list_courses(Some(sem.id)).unwrap();
        assert_eq!(old[0].slots[0].instructor,None);
        let html = include_str!("../../../fixtures/sis/hkust_schedule.html");
        let preview = HkustSisParser.parse(html, &sem).unwrap();
        win.import_sis_authoritative(sem.id, &preview, false, now).unwrap();
    }
    let win = AuthoritySyncEngine::new(ScheduleRepository::open_path(&db).unwrap()).unwrap();
    let replica = ReplicaSyncEngine::new("test",ScheduleRepository::open_in_memory().unwrap()).unwrap();
    let response = win.process_sync_batch(&replica.prepare_sync_request().unwrap(),now).unwrap();
    replica.apply_sync_response(&response,now).unwrap();
    for repo in [win.repo(), replica.repo()] {
        let courses = repo.list_courses(Some(sem.id)).unwrap();
        let comp = courses.iter().find(|c| c.code=="COMP 2011").unwrap();
        assert_eq!(comp.slots.len(),2);
        for slot in &comp.slots {
            let expected = if slot.component==CourseComponent::Lab { "TA Staff" } else { "Prof. Chan; Dr. Lee" };
            assert_eq!(slot.instructor.as_deref(),Some(expected));
        }
    }
}

#[test]
fn first_sync_recovers_historical_slot_snapshots_without_losing_pending_edits() {
    let dir = tempdir().unwrap();
    let path = dir.path().join("pc.db");
    let pc = AuthoritySyncEngine::new(ScheduleRepository::open_path(&path).unwrap()).unwrap();
    let phone = ReplicaSyncEngine::new("phone", ScheduleRepository::open_in_memory().unwrap()).unwrap();
    let now = ts(1, 8);
    let term = Semester::new("Fall", d(2026, 9, 1), d(2026, 12, 1)).unwrap();
    pc.upsert_authoritative(EntityKind::Semester, term.id, &serde_json::to_string(&term).unwrap(), now).unwrap();
    let mut course = Course::new(term.id, "A1", "Example", now).unwrap();
    for days in [vec![Weekday::Tue], vec![Weekday::Mon, Weekday::Thu]] {
        course.slots.push(CourseSlot::new(course.id, CourseComponent::Lecture, days,
            t(9, 0), t(10, 0), now).unwrap());
    }
    pc.upsert_authoritative(EntityKind::Course, course.id, &serde_json::to_string(&course).unwrap(), now).unwrap();
    let mut removed = course.clone();
    removed.id = Uuid::now_v7();
    removed.code = "A2".into();
    for slot in &mut removed.slots {
        slot.id = Uuid::now_v7();
        slot.course_id = removed.id;
    }
    pc.upsert_authoritative(EntityKind::Course, removed.id, &serde_json::to_string(&removed).unwrap(), now).unwrap();
    pc.delete_authoritative(EntityKind::Course, removed.id, now).unwrap();
    let offline = Semester::new("Next", d(2027, 1, 1), d(2027, 6, 1)).unwrap();
    phone.apply_local_upsert(EntityKind::Semester, offline.id, &serde_json::to_string(&offline).unwrap(), now).unwrap();
    // The v4 course table migrated, but older Windows changelog rows still
    // encode the single day. Simulate a response already sent by that daemon.
    let request = phone.prepare_sync_request().unwrap();
    let mut batch = pc.process_sync_batch(&request, now).unwrap();
    for change in &mut batch.changes {
        if change.entity_type != EntityKind::Course { continue; }
        let mut json: serde_json::Value = serde_json::from_str(&change.snapshot_json).unwrap();
        let slot = json["slots"][0].as_object_mut().unwrap();
        let days = slot.remove("weekdays").unwrap();
        slot.insert("weekday".into(), days[0].clone());
        change.snapshot_json = json.to_string();
        pc.repo().connection().execute(
            "UPDATE authority_changelog SET snapshot_json=?1 WHERE sync_seq=?2",
            rusqlite::params![change.snapshot_json, change.sync_seq]).unwrap();
    }
    // Represent a database created before the log migration existed.
    pc.repo().connection().execute("DELETE FROM sync_meta WHERE key='course_snapshot_weekdays_v4'", []).unwrap();
    let cursor = batch.new_cursor;
    let mut invalid = batch.clone();
    invalid.changes.iter_mut().find(|c| c.entity_id == removed.id).unwrap().snapshot_json = "{}".into();
    assert!(phone.apply_sync_response(&invalid, now).is_err());
    assert_eq!(phone.last_cursor().unwrap(), 0);
    assert_eq!(phone.pending_ops_count().unwrap(), 1);
    phone.apply_sync_response(&batch, now).unwrap();
    assert_eq!(phone.last_cursor().unwrap(), cursor);
    assert_eq!(phone.pending_ops_count().unwrap(), 0);
    assert_eq!(phone.repo().list_semesters().unwrap().len(), 2);
    let courses = phone.repo().list_courses(None).unwrap();
    assert_eq!(courses.len(), 1);
    for expected in &course.slots {
        let saved = courses[0].slots.iter().find(|s| s.id == expected.id).unwrap();
        assert_eq!(saved.weekdays, expected.weekdays);
    }
    drop(pc);
    let pc = AuthoritySyncEngine::new(ScheduleRepository::open_path(&path).unwrap()).unwrap();
    assert_eq!(pc.current_cursor().unwrap(), cursor);
    let latest = pc.list_changes_since(0).unwrap();
    for change in latest.iter().filter(|c| c.entity_type == EntityKind::Course) {
        let parsed: Course = serde_json::from_str(&change.snapshot_json).unwrap();
        assert_eq!(parsed.slots[0].weekdays, [Weekday::Tue]);
        assert_eq!(change.is_deleted, change.entity_id == removed.id);
    }
    let again = pc.process_sync_batch(&phone.prepare_sync_request().unwrap(), now).unwrap();
    assert!(again.changes.is_empty());
}

#[test]
fn weekday_migration_preserves_pending_ops_and_rolls_back_with_conflicts() {
    use sync_engine::storage::{get_meta, init_sync_schema};
    let db = rusqlite::Connection::open_in_memory().unwrap();
    init_sync_schema(&db).unwrap();
    db.execute_batch(r#"
        DELETE FROM sync_meta WHERE key = 'course_snapshot_weekdays_v4';
        INSERT INTO client_oplog(op_id, device_id, entity_type, entity_id, op_kind, base_rev, payload_json, created_at)
        VALUES ('op','phone','COURSE_SLOT','slot','"UPSERT"',3,'{"weekday":"Fri","section":"L1"}','t');
        INSERT INTO sync_conflicts(conflict_id, source_op_id, device_id, entity_type, entity_id,
            windows_rev, android_base_rev, windows_snapshot_json, android_op_kind, android_payload_json,
            differing_fields_json, resolution, resolved_payload_json, created_at)
        VALUES('c','op','phone','COURSE_SLOT','slot',5,3,'{"weekdays":["Mon","Wed"]}','"UPSERT"',
            '{"weekday":"Fri"}','[]','"PENDING"',NULL,'t');
        CREATE TRIGGER simulate_failure BEFORE UPDATE ON sync_conflicts
        BEGIN SELECT RAISE(ABORT,'write error'); END;
    "#).unwrap();
    assert!(init_sync_schema(&db).is_err());
    assert_eq!(get_meta(&db, "course_snapshot_weekdays_v4").unwrap(), None);
    let scalar = |sql| db.query_row(sql, [], |r| r.get::<_, String>(0)).unwrap();
    assert_eq!(scalar("SELECT json_extract(payload_json,'$.weekday') FROM client_oplog"), "Fri");
    db.execute_batch("DROP TRIGGER simulate_failure").unwrap();
    init_sync_schema(&db).unwrap();
    init_sync_schema(&db).unwrap();
    assert_eq!(scalar("SELECT json_extract(payload_json,'$.weekdays[0]') FROM client_oplog
        WHERE op_id='op' AND base_rev=3 AND synced_at IS NULL AND json_extract(payload_json,'$.section')='L1'"), "Fri");
    assert_eq!(scalar("SELECT json_extract(android_payload_json,'$.weekdays[0]') FROM sync_conflicts
        WHERE resolved_payload_json IS NULL AND windows_rev=5 AND android_base_rev=3"), "Fri");
    assert_eq!(scalar("SELECT windows_snapshot_json FROM sync_conflicts"), r#"{"weekdays":["Mon","Wed"]}"#);
}
