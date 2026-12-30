use axum::http::StatusCode;
use chrono::{DateTime, Duration, Utc, Weekday};
use schedule_core::*;
use serde_json::Value;
use sync_engine::{display::*, *};
use uuid::Uuid;

fn now() -> DateTime<Utc> {
    "2026-09-07T12:00:00Z".parse().unwrap()
}
fn query() -> AgendaQuery {
    AgendaQuery {
        tzid: "Asia/Hong_Kong".into(),
        ..Default::default()
    }
}
fn event(i: u128, day: i64) -> PersonalEvent {
    PersonalEvent {
        id: Uuid::from_u128(i),
        semester_id: None,
        title: format!("Sample {i}"),
        location: None,
        notes: Some("PRIVATE".into()),
        color_hex: None,
        start_date: Some(now().date_naive() + Duration::days(day)),
        is_all_day: true,
        start_time: None,
        end_time: None,
        recurrence: None,
        skip_on_holiday: false,
        allow_cross_semester: false,
        reminders_minutes: vec![],
        rev: 1,
        updated_at: now(),
        deleted_at: None,
    }
}
fn pc() -> AuthoritySyncEngine {
    AuthoritySyncEngine::new(ScheduleRepository::open_in_memory().unwrap()).unwrap()
}
fn page(
    pc: &AuthoritySyncEngine,
    data: &ScheduleSnapshot,
    at: DateTime<Utc>,
    q: AgendaQuery,
) -> Value {
    let bytes = agenda(data.clone(), Source::windows(pc).unwrap(), at, q).unwrap();
    assert!(bytes.len() <= MAX_BODY);
    assert!(!String::from_utf8_lossy(&bytes).contains("PRIVATE"));
    serde_json::from_slice(&bytes).unwrap()
}
fn known(p: &Value) -> String {
    p["days"]
        .as_array()
        .unwrap()
        .iter()
        .map(|d| {
            format!(
                "{}:{}",
                d["date"].as_str().unwrap(),
                d["version"].as_str().unwrap()
            )
        })
        .collect::<Vec<_>>()
        .join(",")
}

#[test]
fn delta_distinguishes_no_change_empty_moved_rollover_zone_and_other_source() {
    let pc1 = pc();
    let mut data = ScheduleSnapshot {
        personal_events: vec![event(1, 0), event(2, 8)],
        ..Default::default()
    };
    let first = page(&pc1, &data, now(), query());
    assert_eq!(first["days"].as_array().unwrap().len(), 8);
    assert_eq!(first["end"], "2026-09-14");
    assert_eq!(first["full"], true);
    let delta = || AgendaQuery {
        known: Some(known(&first)),
        ..query()
    };
    assert_eq!(
        page(&pc1, &data, now(), delta())["days"],
        serde_json::json!([])
    );
    let next = page(&pc1, &data, now() + Duration::hours(4), delta());
    assert_eq!(next["days"].as_array().unwrap().len(), 1);
    assert_eq!(next["days"][0]["date"], "2026-09-15");
    assert_eq!(next["days"][0]["items"][0]["title"], "Sample 2");
    assert_eq!(
        page(&pc(), &data, now(), delta())["days"]
            .as_array()
            .unwrap()
            .len(),
        8
    );
    assert_eq!(
        page(
            &pc1,
            &data,
            now(),
            AgendaQuery {
                tzid: "UTC".into(),
                ..delta()
            }
        )["days"]
            .as_array()
            .unwrap()
            .len(),
        8
    );
    data.personal_events[0].start_date = Some(now().date_naive() + Duration::days(1));
    let moved = page(&pc1, &data, now(), delta());
    assert_eq!(moved["days"].as_array().unwrap().len(), 2);
    assert_eq!(moved["days"][0]["items"], serde_json::json!([]));
    assert_eq!(moved["days"][1]["items"][0]["title"], "Sample 1");
    assert_eq!(
        moved["days"][1]["items"][0]["id"],
        first["days"][0]["items"][0]["id"]
    );
    data.personal_events.remove(0);
    let deleted = page(&pc1, &data, now(), delta());
    assert_eq!(deleted["days"].as_array().unwrap().len(), 1);
    assert_eq!(deleted["days"][0]["total"], 0);
    assert_eq!(deleted["days"][0]["items"], serde_json::json!([]));
}

#[test]
fn bounded_pages_reassemble_and_reject_stale_continuations() {
    let pc = pc();
    let mut data = ScheduleSnapshot {
        personal_events: (1..=150)
            .map(|i| {
                let mut e = event(i, 0);
                e.title = "中\n\"".repeat(80);
                e
            })
            .collect(),
        ..Default::default()
    };
    let mut seen = std::collections::HashSet::new();
    let mut p = page(&pc, &data, now(), query());
    let first = p["next"].as_str().unwrap().to_owned();
    let mut count = 0;
    loop {
        for d in p["days"].as_array().unwrap() {
            if d["date"] == "2026-09-07" {
                assert_eq!(d["offset"], seen.len());
                for item in d["items"].as_array().unwrap() {
                    assert!(seen.insert(item["id"].clone()));
                }
            }
            if d["offset"].as_u64().unwrap() + d["items"].as_array().unwrap().len() as u64
                == d["total"].as_u64().unwrap()
            {
                count += 1;
            }
        }
        let Some(next) = p["next"].as_str() else {
            break;
        };
        p = page(
            &pc,
            &data,
            now(),
            AgendaQuery {
                page: Some(next.into()),
                ..query()
            },
        );
    }
    assert_eq!((seen.len(), count), (150, 8));
    data.personal_events.truncate(1);
    let run = |data: ScheduleSnapshot, q| {
        agenda(data, Source::windows(&pc).unwrap(), now(), q).unwrap_err()
    };
    assert_eq!(
        run(
            data.clone(),
            AgendaQuery {
                page: Some(first),
                ..query()
            }
        ),
        StatusCode::CONFLICT
    );
    assert_eq!(
        run(
            data.clone(),
            AgendaQuery {
                known: Some("bad".into()),
                ..query()
            }
        ),
        StatusCode::BAD_REQUEST
    );
    data.personal_events[0].title = "x".repeat(MAX_BODY);
    assert_eq!(run(data, query()), StatusCode::PAYLOAD_TOO_LARGE);
}

#[test]
fn both_sources_match_rules_and_project_only_public_fields() {
    let start = now().date_naive();
    let day = |n| start + Duration::days(n);
    let sem = Semester::new("Term", start, day(90)).unwrap();
    let mut course = Course::new(sem.id, "CS", "Lab", now()).unwrap();
    let slot = CourseSlot::new(
        course.id,
        CourseComponent::Lecture,
        vec![Weekday::Mon, Weekday::Tue, Weekday::Wed],
        "09:00:00".parse().unwrap(),
        "10:00:00".parse().unwrap(),
        now(),
    )
    .unwrap();
    let id = slot.id;
    course.slots.push(slot);
    let mut all = event(1, 0);
    all.recurrence = Some(RecurrenceRule {
        frequency: RecurrenceFrequency::Daily { interval: 1 },
        end: RecurrenceEnd::Count { count: 3 },
    });
    let mut night = event(2, -1);
    night.is_all_day = false;
    night.start_time = Some("23:45:00".parse().unwrap());
    night.end_time = Some("01:15:00".parse().unwrap());
    let ddl = |i| CanvasDeadline {
        id: Uuid::from_u128(i),
        ics_uid: "PRIVATE".into(),
        title: format!("Task {i}"),
        raw_summary: "PRIVATE".into(),
        course_tag: None,
        due_at_utc: "2026-09-06T16:30:00Z".parse().unwrap(),
        due_local_date: if i == 6 { day(4) } else { day(-1) },
        display_date: (i == 4).then_some(day(3)),
        due_overridden: false,
        is_all_day: i == 6,
        description: Some("PRIVATE".into()),
        source_url: Some("https://example.invalid/PRIVATE".into()),
        is_completed: i == 5,
        completed_at: None,
        manual_override: false,
        reminders_minutes: vec![],
        rev: 1,
        updated_at: now(),
        deleted_at: None,
    };
    let replace = |n, kind| CalendarDayOverride {
        id: Uuid::new_v4(),
        semester_id: Some(sem.id),
        target_date: day(n),
        label: None,
        kind,
        rev: 1,
        updated_at: now(),
        deleted_at: None,
    };
    let exception = |n, kind| CourseInstanceOverride {
        id: Uuid::new_v4(),
        slot_id: id,
        original_date: day(n),
        kind,
        rev: 1,
        updated_at: now(),
        deleted_at: None,
    };
    let data = ScheduleSnapshot {
        day_overrides: vec![
            replace(2, DayOverrideKind::HolidayCancel),
            replace(
                3,
                DayOverrideKind::DaySubstitution {
                    target_weekday: Weekday::Mon,
                    source_semester_week_override: None,
                    replace_original: true,
                },
            ),
        ],
        semesters: vec![sem],
        courses: vec![course],
        instance_overrides: vec![
            exception(
                0,
                InstanceOverrideKind::Cancel {
                    reason: Some("PRIVATE".into()),
                },
            ),
            exception(
                1,
                InstanceOverrideKind::Reschedule {
                    new_date: day(4),
                    new_start_time: "15:00:00".parse().unwrap(),
                    new_end_time: "16:00:00".parse().unwrap(),
                    new_location: Some("R2".into()),
                    reason: Some("PRIVATE".into()),
                },
            ),
        ],
        recurrence_exceptions: vec![RecurrenceException {
            id: Uuid::new_v4(),
            owner_kind: RecurrenceOwnerKind::PersonalEvent,
            owner_id: all.id,
            occurrence_date: day(1),
            action: ExceptionAction::Skip,
            rev: 1,
            updated_at: now(),
            deleted_at: None,
        }],
        personal_events: vec![all, night],
        canvas_deadlines: (3..=6).map(ddl).collect(),
        ..Default::default()
    };
    let pc = pc();
    let win = page(&pc, &data, now(), query());
    let phone =
        ReplicaSyncEngine::new("phone", ScheduleRepository::open_in_memory().unwrap()).unwrap();
    let android: Value = serde_json::from_slice(
        &agenda(data, Source::android(&phone).unwrap(), now(), query()).unwrap(),
    )
    .unwrap();
    for key in ["authority_id", "history_id", "cursor", "synced_at"] {
        assert!(android["source"][key].is_null());
    }
    for i in 0..8 {
        assert_eq!(win["days"][i]["items"], android["days"][i]["items"]);
    }
    let items = |i: usize| win["days"][i]["items"].as_array().unwrap();
    assert_eq!(items(0).len(), 3);
    assert_eq!(items(0)[1]["flags"][0], "continuation");
    assert_eq!(items(0)[2]["start"], "00:30");
    assert_eq!(items(0)[2]["title"], "Task 3");
    assert!(items(1).is_empty());
    assert!(items(2).iter().any(|x| x["kind"] == "no_classes"));
    assert!(!items(2).iter().any(|x| x["kind"] == "course"));
    assert!(items(3).iter().any(|x| x["flags"][0] == "substituted"));
    assert!(items(3)
        .iter()
        .any(|x| x["title"] == "Task 4" && x["flags"][0] == "display_date"));
    assert!(items(4)
        .iter()
        .any(|x| x["location"] == "R2" && x["flags"][0] == "moved"));
    assert!(items(4)
        .iter()
        .any(|x| x["title"] == "Task 6" && x.get("start").is_none()));
    assert!(!win.to_string().contains("Task 5"));
}

#[test]
fn migration_preserves_phone_and_tickets_expire_and_lock() {
    let repo = ScheduleRepository::open_in_memory().unwrap();
    let conn = repo.connection();
    conn.execute_batch("CREATE TABLE paired_devices(device_id TEXT PRIMARY KEY,device_name TEXT,token_sha256 TEXT UNIQUE,paired_at TEXT,last_seen_at TEXT,revoked_at TEXT);
      CREATE TABLE pairing_tickets(code TEXT PRIMARY KEY,expires_at TEXT,failed_attempts INTEGER DEFAULT 0,consumed INTEGER DEFAULT 0);").unwrap();
    conn.execute(
        "INSERT INTO paired_devices VALUES('phone','test',?1,?2,NULL,NULL)",
        [sha256_hex(b"fixture"), now().to_rfc3339()],
    )
    .unwrap();
    init_sync_schema(conn).unwrap();
    init_sync_schema(conn).unwrap();
    let store = PairingStore::new(conn, "pc");
    assert_eq!(
        store.authenticate("fixture", now()).unwrap().role,
        DeviceRole::Sync
    );
    let issue = || {
        store
            .issue(DeviceRole::Display, 30, vec![], "pin", now())
            .unwrap()
            .pairing_code_6digit
    };
    let mut req = PairRequest {
        expected_role: Some(DeviceRole::Display),
        expected_server_id: None,
        device_id: "display".into(),
        device_name: "Desk".into(),
        pairing_code: issue(),
    };
    assert!(matches!(
        store.redeem(&req, "pin", now() + Duration::seconds(30)),
        Err(SyncError::Unauthorized)
    ));
    let code = issue();
    req.pairing_code = "invalid".into();
    for _ in 0..5 {
        assert!(matches!(
            store.redeem(&req, "pin", now()),
            Err(SyncError::Unauthorized)
        ));
    }
    req.pairing_code = code;
    assert!(matches!(
        store.redeem(&req, "pin", now()),
        Err(SyncError::RateLimited)
    ));
    req.pairing_code = issue();
    assert_eq!(
        store.redeem(&req, "pin", now()).unwrap().role,
        DeviceRole::Display
    );
    assert_eq!(store.list().unwrap().len(), 2);
}

#[test]
fn diverged_history_cannot_consume_phone_queue_or_publish_a_new_cursor() {
    let pc = pc();
    let phone =
        ReplicaSyncEngine::new("phone", ScheduleRepository::open_in_memory().unwrap()).unwrap();
    let seed = event(1, 1);
    pc.upsert_authoritative(
        EntityKind::PersonalEvent,
        seed.id,
        &serde_json::to_string(&seed).unwrap(),
        now(),
    )
    .unwrap();
    let initial = pc
        .process_sync_batch(&phone.prepare_sync_request().unwrap(), now())
        .unwrap();
    phone.apply_sync_response(&initial, now()).unwrap();
    let local = event(2, 2);
    phone
        .apply_local_upsert(
            EntityKind::PersonalEvent,
            local.id,
            &serde_json::to_string(&local).unwrap(),
            now(),
        )
        .unwrap();
    let mut request = phone.prepare_sync_request().unwrap();
    assert_eq!(request.history_id, Some(pc.history_id));
    request.history_id = Some(Uuid::new_v4());
    assert!(pc.process_sync_batch(&request, now()).is_err());
    assert_eq!(pc.current_cursor().unwrap(), 1);
    let mut stale = initial;
    stale.history_id = request.history_id.unwrap();
    stale.new_cursor = 2;
    assert!(phone.apply_sync_response(&stale, now()).is_err());
    assert_eq!(phone.pending_ops_count().unwrap(), 1);
    assert_eq!(phone.last_cursor().unwrap(), 1);
}

#[test]
fn byte_budget_counts_escaped_utf8_and_is_bound_to_the_batch() {
    let pc = pc();
    let mut data = ScheduleSnapshot {
        personal_events: (1..=50)
            .map(|i| {
                let mut e = event(i, 0);
                e.title = format!("阅读讨论组 第 {i} 场");
                e.location = Some("教室 \"A\"".into());
                e
            })
            .collect(),
        ..Default::default()
    };
    let run = |limit, token| {
        agenda(
            data.clone(),
            Source::windows(&pc).unwrap(),
            now(),
            AgendaQuery {
                max_bytes: Some(limit),
                page: token,
                ..query()
            },
        )
    };
    for limit in [0, 2047, MAX_BODY + 1] {
        assert_eq!(run(limit, None).unwrap_err(), StatusCode::BAD_REQUEST);
    }
    let mut token = None;
    let mut seen = 0;
    let mut days = 0;
    let mut ids = std::collections::HashSet::new();
    for _ in 0..60 {
        let bytes = run(2048, token.take()).unwrap();
        assert!(bytes.len() <= 2048);
        let body: Value = serde_json::from_slice(&bytes).unwrap();
        for d in body["days"].as_array().unwrap() {
            if d["offset"] == 0 {
                days += 1;
            }
            if d["total"] == 0 {
                continue;
            }
            assert_eq!(d["total"], 50);
            assert_eq!(d["offset"], seen);
            for item in d["items"].as_array().unwrap() {
                assert!(ids.insert(item["id"].as_str().unwrap().to_owned()));
                seen += 1;
            }
        }
        token = body["next"].as_str().map(str::to_owned);
        if token.is_none() {
            break;
        }
        assert_eq!(run(4096, token.clone()).unwrap_err(), StatusCode::CONFLICT);
    }
    assert!(token.is_none());
    assert_eq!((days, seen), (8, 50));
    // A later oversized item may follow one or more valid pages. Here put
    // the oversized item alone on the first page to exercise 413 directly.
    data.personal_events.truncate(1);
    data.personal_events[0].title = "例".repeat(900);
    let limited = AgendaQuery {
        max_bytes: Some(2048),
        ..query()
    };
    assert_eq!(
        agenda(data.clone(), Source::windows(&pc).unwrap(), now(), limited).unwrap_err(),
        StatusCode::PAYLOAD_TOO_LARGE
    );
    assert!(agenda(data, Source::windows(&pc).unwrap(), now(), query()).is_ok());
}
