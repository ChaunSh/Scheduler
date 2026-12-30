//! Generate synthetic, credential-free protocol fixtures with the actual encoder.
use chrono::{DateTime, Duration, Utc};
use schedule_core::{PersonalEvent, ScheduleRepository};
use serde_json::{json, Value};
use sync_engine::{display::*, *};
use uuid::Uuid;

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let at: DateTime<Utc> = "2026-09-07T08:00:00Z".parse()?;
    let db = ScheduleRepository::open_in_memory()?;
    init_sync_schema(db.connection())?;
    set_meta(db.connection(), "server_device_id", "win-example")?;
    set_meta(
        db.connection(),
        "authority_history_id",
        "00000000-0000-4000-8000-000000000001",
    )?;
    let pc = AuthoritySyncEngine::new(db)?;
    let phone = ReplicaSyncEngine::new("phone-example", ScheduleRepository::open_in_memory()?)?;
    let mut item = PersonalEvent {
        id: Uuid::from_u128(1),
        semester_id: None,
        title: "Reading group".into(),
        location: Some("Room 2".into()),
        notes: None,
        color_hex: None,
        start_date: Some(at.date_naive()),
        is_all_day: false,
        start_time: Some("17:00:00".parse()?),
        end_time: Some("18:00:00".parse()?),
        recurrence: None,
        skip_on_holiday: false,
        allow_cross_semester: false,
        reminders_minutes: vec![],
        rev: 1,
        updated_at: at,
        deleted_at: None,
    };
    pc.upsert_authoritative(
        EntityKind::PersonalEvent,
        item.id,
        &serde_json::to_string(&item)?,
        at,
    )?;
    let batch = pc.process_sync_batch(&phone.prepare_sync_request()?, at)?;
    phone.apply_sync_response(&batch, at)?;
    let read = |db: &ScheduleRepository,
                source,
                instant,
                known|
     -> Result<Value, Box<dyn std::error::Error>> {
        let query = AgendaQuery {
            tzid: "Asia/Hong_Kong".into(),
            known,
            page: None,
            max_bytes: None,
        };
        Ok(serde_json::from_slice(
            &agenda(db.load_snapshot()?, source, instant, query).unwrap(),
        )?)
    };
    if std::env::args().nth(1).as_deref() == Some("--pages") {
        let mut data = pc.repo().load_snapshot()?;
        data.personal_events = (1..=16)
            .map(|i| {
                let mut e = item.clone();
                e.id = Uuid::from_u128(i);
                e.title = format!("阅读讨论组 第 {i} 场");
                e.location = Some("教学楼 \"A\"".into());
                e
            })
            .collect();
        let mut page = None;
        let mut pages = Vec::new();
        loop {
            let query = AgendaQuery {
                tzid: "Asia/Hong_Kong".into(),
                known: None,
                page: page.clone(),
                max_bytes: Some(2048),
            };
            let bytes = agenda(data.clone(), Source::windows(&pc)?, at, query).unwrap();
            let body: Value = serde_json::from_slice(&bytes)?;
            pages.push(json!({"page": page, "bytes": bytes.len(), "body": body}));
            page = body["next"].as_str().map(str::to_owned);
            if page.is_none() {
                break;
            }
        }
        println!(
            "{}",
            serde_json::to_string_pretty(&json!({
                "tzid": "Asia/Hong_Kong", "max_bytes": 2048, "pages": pages
            }))?
        );
        return Ok(());
    }
    let windows = read(pc.repo(), Source::windows(&pc)?, at, None)?;
    let known = windows["days"]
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
        .join(",");
    let delta = |time| read(pc.repo(), Source::windows(&pc)?, time, Some(known.clone()));
    let unchanged = delta(at)?;
    let rolled = delta(at + Duration::days(1))?;
    pc.delete_authoritative(EntityKind::PersonalEvent, item.id, at)?;
    let deleted = delta(at)?;
    let old = read(phone.repo(), Source::android(&phone)?, at, None)?;
    item.title = "Local reading group".into();
    phone.apply_local_upsert(
        EntityKind::PersonalEvent,
        item.id,
        &serde_json::to_string(&item)?,
        at,
    )?;
    let pending = read(phone.repo(), Source::android(&phone)?, at, None)?;
    println!(
        "{}",
        serde_json::to_string_pretty(&json!({
            "windows":windows,"known":known,"unchanged":unchanged,"rollover_without_edit":rolled,
            "after_delete":deleted,"android_before_delete_sync":old,"android_pending":pending
        }))?
    );
    Ok(())
}
