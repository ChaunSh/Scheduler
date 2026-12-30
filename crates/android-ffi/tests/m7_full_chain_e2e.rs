use std::sync::Arc;

use android_ffi::{
    AndroidScheduleEngine, FfiInstanceOverrideRequest, FfiL2UpsertRequest,
};
use axum::routing::post;
use axum::{Json, Router};
use chrono::NaiveDate;
use schedule_core::{
    CalendarDayOverride, DayOverrideKind, EvaluatedDay, PersonalEvent, ScheduleRepository, Semester,
};
use serde_json::{json, Value};
use sync_engine::{ConflictResolution, PairingTicketInfo, SyncConflictRecord};
use win_ai_mail::{
    AiMailService, AiProposal, InMemorySecretStore, LlmPresetKind, LlmProviderConfig,
    RegionEndpoint,
};
use win_daemon::spawn_daemon_servers_with_services;

async fn mock_email_llm_handler() -> Json<Value> {
    let extraction = json!({
        "summary": "Advisor meeting confirmation",
        "proposals": [{
            "category": "PERSONAL_EVENT",
            "title": "Advisor Meeting",
            "date": "2026-09-17",
            "start_time": "14:00",
            "end_time": "15:00",
            "location": "Room 3000",
            "evidence_quote": "Advisor Meeting on 2026-09-17 14:00-15:00 in Room 3000"
        }]
    });
    Json(json!({
        "choices": [{ "message": { "content": extraction.to_string() } }],
        "usage": { "prompt_tokens": 80, "completion_tokens": 40, "total_tokens": 120 }
    }))
}

#[test]
fn m7_full_chain_dual_end_lan_sync_parity_and_conflict_resolution() {
    let rt = tokio::runtime::Runtime::new().unwrap();
    let tmp = tempfile::tempdir().unwrap();

    // 1. Start mock OpenAI-compatible multimodal endpoint + live win-daemon (Loopback HTTP + LAN TLS HTTPS).
    let mock_addr = rt.block_on(async {
        let router = Router::new().route("/chat/completions", post(mock_email_llm_handler));
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        tokio::spawn(async move {
            axum::serve(listener, router).await.unwrap();
        });
        addr
    });

    let ai_mail = AiMailService::open_in_memory(
        tmp.path().join("ai_cache"),
        Arc::new(InMemorySecretStore::default()),
    )
    .unwrap();
    let handle = rt
        .block_on(spawn_daemon_servers_with_services(
            ScheduleRepository::open_in_memory().unwrap(),
            ai_mail,
            "127.0.0.1:0".parse().unwrap(),
            "127.0.0.1:0".parse().unwrap(),
            false,
        ))
        .unwrap();

    let base = format!("http://{}", handle.loopback_addr);
    let token = handle.auth_token.clone();
    let http = reqwest::Client::new();

    // 2. Windows creates Semester (2026-09-07 .. 2026-11-29).
    let mut sem = Semester::new(
        "Fall 2026",
        NaiveDate::from_ymd_opt(2026, 9, 7).unwrap(),
        NaiveDate::from_ymd_opt(2026, 11, 29).unwrap(),
    )
    .unwrap();
    let sem_resp: Semester = rt
        .block_on(async {
            http.post(format!("{base}/api/v1/semesters"))
                .bearer_auth(&token)
                .json(&sem)
                .send()
                .await
                .unwrap()
                .error_for_status()
                .unwrap()
                .json()
                .await
                .unwrap()
        });
    sem = sem_resp;

    // 3. Windows imports HKUST SIS timetable with unbounded slot dates (NULL -> dynamically inherits semester bounds).
    let sis_html = include_str!("../../../fixtures/sis/hkust_unbounded.html");
    let imported_courses: Value = rt.block_on(async {
        let mut preview: Value = http.post(format!("{base}/api/v1/sis/preview"))
            .bearer_auth(&token)
            .json(&json!({ "html": sis_html, "semester_id": sem.id }))
            .send().await.unwrap().error_for_status().unwrap().json().await.unwrap();
        // Explicitly clear the dates during review to opt into semester inheritance.
        for slot in preview["courses"][0]["slots"].as_array_mut().unwrap() {
            slot["start_date"] = Value::Null;
            slot["end_date"] = Value::Null;
        }
        http.post(format!("{base}/api/v1/sis/import"))
            .bearer_auth(&token)
            .json(&json!({
                "preview_override": preview,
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
            .unwrap()
    });
    let slot_id = imported_courses[0]["slots"][0]["id"]
        .as_str()
        .unwrap()
        .to_string();
    assert!(
        imported_courses[0]["slots"][0]["start_date"].is_null()
            && imported_courses[0]["slots"][0]["end_date"].is_null(),
        "SIS imported slot dates must remain NULL for dynamic semester fallback"
    );

    // 4. Windows syncs Canvas .ics v1.
    let ics_v1 = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:m7-ddl-1\r\nSUMMARY:Assignment 1 [COMP2011]\r\nDTSTART:20260910T155900Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
    rt.block_on(async {
        http.post(format!("{base}/api/v1/canvas/sync-ics"))
            .bearer_auth(&token)
            .json(&json!({ "ics_text": ics_v1, "tzid": "Asia/Hong_Kong" }))
            .send()
            .await
            .unwrap()
            .error_for_status()
            .unwrap();
    });

    // 5. Windows ingests raw email -> AI Proposal Queue -> Approves proposal into PersonalEvent.
    let provider_cfg = LlmProviderConfig::from_preset(
        LlmPresetKind::Kimi,
        RegionEndpoint::CustomUrl(format!("http://{mock_addr}")),
    );
    rt.block_on(async {
        http.put(format!("{base}/api/v1/ai/provider-config"))
            .bearer_auth(&token)
            .json(&json!({ "config": provider_cfg, "api_key": "sk-m7-test" }))
            .send()
            .await
            .unwrap()
            .error_for_status()
            .unwrap();
    });
    let raw_eml = "From: advisor@ust.hk\r\nTo: student@ust.hk\r\nSubject: Advisor Meeting Confirmation\r\nDate: Tue, 08 Sep 2026 09:00:00 +0800\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nConfirmed: Advisor Meeting on 2026-09-17 14:00-15:00 in Room 3000.\r\n";
    let ingest_json: Value = rt.block_on(async {
        http.post(format!("{base}/api/v1/ai/ingest-raw-email"))
            .bearer_auth(&token)
            .json(&json!({
                "raw_eml": raw_eml,
                "account_key": "m365-main",
                "message_key": "msg-m7-1"
            }))
            .send()
            .await
            .unwrap()
            .error_for_status()
            .unwrap()
            .json()
            .await
            .unwrap()
    });
    let message_id = ingest_json["message_id"].as_str().unwrap();
    let sent: Value = rt.block_on(async {
        http.post(format!("{base}/api/v1/mail/messages/{message_id}/send"))
            .bearer_auth(&token).send().await.unwrap().error_for_status().unwrap().json().await.unwrap()
    });
    let proposal_id = sent["proposals"][0]["id"].as_str().unwrap().to_string();
    let approved_proposal: AiProposal = rt.block_on(async {
        http.post(format!("{base}/api/v1/ai/proposals/{proposal_id}/approve"))
            .bearer_auth(&token)
            .send()
            .await
            .unwrap()
            .error_for_status()
            .unwrap()
            .json()
            .await
            .unwrap()
    });
    let meeting_id = approved_proposal.committed_entity_id.unwrap();

    // 6. Windows issues 6-digit pairing ticket; Android pairs over pinned TLS HTTPS and performs initial pull.
    let ticket: PairingTicketInfo = rt.block_on(async {
        http.post(format!("{base}/api/v1/sync/pairing-ticket"))
            .bearer_auth(&token)
            .json(&json!({ "ttl_secs": 300, "role": "sync" }))
            .send()
            .await
            .unwrap()
            .error_for_status()
            .unwrap()
            .json()
            .await
            .unwrap()
    });

    let android = AndroidScheduleEngine::open(
        tmp.path().join("android.db").to_string_lossy().to_string(),
        "android-m7-e2e".to_string(),
    )
    .unwrap();
    let pair_status = android
        .pair_with_windows(
            handle.lan_addr.to_string(),
            ticket.pairing_code_6digit,
            "Pixel M7".to_string(),
        )
        .unwrap();
    assert!(pair_status.is_paired);

    let initial_sync = android.sync_now().unwrap();
    assert!(initial_sync.received_changes >= 4);

    // 7. Assert deterministic parity across Windows Loopback evaluation & Android UniFFI evaluation.
    let win_days_initial: Vec<EvaluatedDay> = rt.block_on(async {
        http.get(format!(
            "{base}/api/v1/calendar/range?start=2026-09-07&end=2026-09-20&include_ghosts=true"
        ))
        .bearer_auth(&token)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap()
    });
    let android_days_initial = android
        .evaluate_range("2026-09-07".to_string(), "2026-09-20".to_string(), true)
        .unwrap();
    assert_eq!(win_days_initial.len(), android_days_initial.len());
    for (wd, ad) in win_days_initial.iter().zip(android_days_initial.iter()) {
        assert_eq!(wd.date.to_string(), ad.date_iso);
        assert_eq!(wd.timeline_items.len(), ad.timeline_items.len());
        assert_eq!(wd.deadlines.len(), ad.deadlines.len());
        for (wi, ai) in wd.timeline_items.iter().zip(ad.timeline_items.iter()) {
            assert_eq!(wi.title, ai.title);
            assert_eq!(wi.start_time.format("%H:%M").to_string(), ai.start_time);
            assert_eq!(wi.end_time.format("%H:%M").to_string(), ai.end_time);
            assert_eq!(wi.lane_index as u32, ai.lane_index);
            assert_eq!(wi.total_lanes as u32, ai.total_lanes);
        }
    }

    // 8. Android offline edits:
    //    (a) Odd-week Activity bound to the Semester
    android
        .upsert_activity_form(FfiL2UpsertRequest {
            id: None,
            semester_id: Some(sem.id.to_string()),
            title: "Robotics Odd-Week Lab".to_string(),
            location: Some("Lab 4210".to_string()),
            notes: None,
            color_hex: Some("#0F766E".to_string()),
            start_date_iso: None,
            is_all_day: false,
            start_time: Some("18:00".to_string()),
            end_time: Some("19:30".to_string()),
            recurrence_kind: "ODD_WEEK".to_string(),
            interval: 1,
            weekdays: vec!["SAT".to_string()],
            day_of_month: None,
            ordinal: None,
            end_kind: "NEVER".to_string(),
            until_date_iso: None,
            count: None,
            skip_on_holiday: false,
            allow_cross_semester: false,
            reminders_minutes: vec![30],
        })
        .unwrap();

    //    (b) L4 RESCHEDULE moving 2026-09-07 lecture to 2026-09-11
    android
        .upsert_instance_override_form(FfiInstanceOverrideRequest {
            id: None,
            slot_id,
            original_date_iso: "2026-09-07".to_string(),
            override_kind: "RESCHEDULE".to_string(),
            reason: Some("Room maintenance".to_string()),
            new_date_iso: Some("2026-09-11".to_string()),
            new_start_time: Some("14:00".to_string()),
            new_end_time: Some("15:20".to_string()),
            new_location: Some("Rm 3201".to_string()),
        })
        .unwrap();

    //    (c) Mark Canvas DDL completed
    let ddl_id = android_days_initial
        .iter()
        .find(|d| d.date_iso == "2026-09-10")
        .unwrap()
        .deadlines[0]
        .id
        .clone();
    android.set_canvas_deadline_completed(ddl_id, true).unwrap();

    //    (d) Edit shared PersonalEvent on Android
    let mut android_meeting_form = android
        .get_personal_event_form(meeting_id.to_string())
        .unwrap()
        .unwrap();
    android_meeting_form.title = "Advisor Meeting (Android)".to_string();
    android_meeting_form.location = Some("Room 3501".to_string());
    android.upsert_personal_event_form(android_meeting_form).unwrap();

    // 9. Concurrent Windows edits:
    //    (a) Refresh Canvas .ics v2 (metadata title update)
    let ics_v2 = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:m7-ddl-1\r\nSUMMARY:Assignment 1 (Revised) [COMP2011]\r\nDTSTART:20260910T155900Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
    rt.block_on(async {
        http.post(format!("{base}/api/v1/canvas/sync-ics"))
            .bearer_auth(&token)
            .json(&json!({ "ics_text": ics_v2, "tzid": "Asia/Hong_Kong" }))
            .send()
            .await
            .unwrap()
            .error_for_status()
            .unwrap();
    });

    //    (b) Extend Semester end_date -> unbounded SIS slot must automatically expand to 2026-12-07
    sem.end_date = NaiveDate::from_ymd_opt(2026, 12, 13).unwrap();
    rt.block_on(async {
        http.put(format!("{base}/api/v1/semesters/{}", sem.id))
            .bearer_auth(&token)
            .json(&sem)
            .send()
            .await
            .unwrap()
            .error_for_status()
            .unwrap();
    });

    //    (c) Add L3 DAY_SUBSTITUTION on Saturday 2026-09-12 (follows Monday L1 classes; odd-week activity must NOT drift)
    let day_sub = CalendarDayOverride {
        id: uuid::Uuid::now_v7(),
        target_date: NaiveDate::from_ymd_opt(2026, 9, 12).unwrap(),
        semester_id: Some(sem.id),
        label: Some("Makeup Mon".to_string()),
        kind: DayOverrideKind::DaySubstitution {
            target_weekday: chrono::Weekday::Mon,
            source_semester_week_override: None,
            replace_original: true,
        },
        rev: 1,
        updated_at: chrono::Utc::now(),
        deleted_at: None,
    };
    rt.block_on(async {
        http.post(format!("{base}/api/v1/overrides/day"))
            .bearer_auth(&token)
            .json(&day_sub)
            .send()
            .await
            .unwrap()
            .error_for_status()
            .unwrap();
    });

    //    (d) Edit the same shared PersonalEvent on Windows
    let win_events: Vec<PersonalEvent> = rt.block_on(async {
        http.get(format!("{base}/api/v1/personal-events"))
            .bearer_auth(&token)
            .send()
            .await
            .unwrap()
            .error_for_status()
            .unwrap()
            .json()
            .await
            .unwrap()
    });
    let mut win_meeting = win_events.into_iter().find(|e| e.id == meeting_id).unwrap();
    win_meeting.title = "Advisor Meeting (Win)".to_string();
    win_meeting.notes = Some("Bring slides".to_string());
    rt.block_on(async {
        http.put(format!("{base}/api/v1/personal-events/{}", win_meeting.id))
            .bearer_auth(&token)
            .json(&win_meeting)
            .send()
            .await
            .unwrap()
            .error_for_status()
            .unwrap();
    });

    // 10. Android reconnects and syncs -> Canvas DDL auto-merges; PersonalEvent conflict queues on Windows.
    let sync2 = android.sync_now().unwrap();
    assert_eq!(sync2.applied_ops, 2, "Activity + L4 reschedule should apply cleanly");
    assert_eq!(sync2.auto_merged_ops, 1, "Canvas DDL completion should auto-merge");
    assert_eq!(sync2.queued_conflicts, 1, "Concurrent PersonalEvent edit must queue conflict");

    // Verify Canvas DDL kept completion + updated title on Android
    let android_ddl_day = android
        .evaluate_range("2026-09-10".to_string(), "2026-09-10".to_string(), true)
        .unwrap();
    assert!(android_ddl_day[0].deadlines[0].is_completed);
    assert!(android_ddl_day[0].deadlines[0].title.contains("Revised"));

    // Verify dynamic semester end_date inheritance on 2026-12-07 (Monday) on BOTH ends
    let win_dec: Vec<EvaluatedDay> = rt.block_on(async {
        http.get(format!(
            "{base}/api/v1/calendar/range?start=2026-12-07&end=2026-12-07&include_ghosts=false"
        ))
        .bearer_auth(&token)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap()
    });
    let and_dec = android
        .evaluate_range("2026-12-07".to_string(), "2026-12-07".to_string(), false)
        .unwrap();
    assert_eq!(win_dec[0].timeline_items.len(), 1);
    assert_eq!(and_dec[0].timeline_items.len(), 1);
    assert!(and_dec[0].timeline_items[0].title.contains("COMP 2011"));

    // Verify Saturday 2026-09-12 shows L3 substitution banner + Monday lecture AND keeps Odd-Week Saturday Activity intact
    let and_sat = android
        .evaluate_range("2026-09-12".to_string(), "2026-09-12".to_string(), false)
        .unwrap();
    assert!(and_sat[0].banners.iter().any(|b| b.kind == "DAY_SUBSTITUTION"));
    assert!(and_sat[0].timeline_items.iter().any(|i| i.title.contains("COMP 2011")));
    assert!(and_sat[0].timeline_items.iter().any(|i| i.title == "Robotics Odd-Week Lab"));

    // 11. Windows lists conflicts, resolves via MERGED_FIELDS, Android pulls merged truth.
    let conflicts: Vec<SyncConflictRecord> = rt.block_on(async {
        http.get(format!("{base}/api/v1/sync/conflicts?pending_only=true"))
            .bearer_auth(&token)
            .send()
            .await
            .unwrap()
            .error_for_status()
            .unwrap()
            .json()
            .await
            .unwrap()
    });
    assert_eq!(conflicts.len(), 1);
    let conflict = &conflicts[0];
    assert_eq!(conflict.resolution, ConflictResolution::Pending);

    let mut merged: Value = serde_json::from_str(&conflict.windows_snapshot_json).unwrap();
    merged["title"] = json!("Advisor Meeting (Merged)");
    merged["location"] = json!("Room 3501");
    merged["notes"] = json!("Bring slides");
    let resolved: SyncConflictRecord = rt.block_on(async {
        http.post(format!(
            "{base}/api/v1/sync/conflicts/{}/resolve",
            conflict.conflict_id
        ))
        .bearer_auth(&token)
        .json(&json!({
            "strategy": "MERGED_FIELDS",
            "merged_payload_json": merged.to_string()
        }))
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap()
    });
    assert_eq!(resolved.resolution, ConflictResolution::MergedFields);

    // Final Android sync -> converges cleanly with 0 pending conflicts!
    let sync3 = android.sync_now().unwrap();
    assert_eq!(sync3.pending_conflicts_on_windows, 0);
    let android_meeting_final = android
        .get_personal_event_form(meeting_id.to_string())
        .unwrap()
        .unwrap();
    assert_eq!(android_meeting_final.title, "Advisor Meeting (Merged)");
    assert_eq!(android_meeting_final.location.as_deref(), Some("Room 3501"));
    assert_eq!(android_meeting_final.notes.as_deref(), Some("Bring slides"));

    let win_meeting_day: Vec<EvaluatedDay> = rt.block_on(async {
        http.get(format!(
            "{base}/api/v1/calendar/range?start=2026-09-17&end=2026-09-17&include_ghosts=false"
        ))
        .bearer_auth(&token)
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap()
        .json()
        .await
        .unwrap()
    });
    assert_eq!(win_meeting_day[0].timeline_items[0].title, "Advisor Meeting (Merged)");
    assert_eq!(
        win_meeting_day[0].timeline_items[0].location.as_deref(),
        Some("Room 3501")
    );

    rt.block_on(handle.shutdown());
}
