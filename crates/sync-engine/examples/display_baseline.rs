//! Reproducible synthetic first pull. Only the generated fixture goes to stdout.
use chrono::{Duration, TimeZone, Utc};
use schedule_core::{EvalOptions, PersonalEvent, ScheduleRepository};
use sync_engine::{AuthoritySyncEngine, EntityKind, ReplicaSyncEngine};
use uuid::Uuid;

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let now = Utc.with_ymd_and_hms(2026, 1, 1, 0, 0, 0).unwrap();
    let pc = AuthoritySyncEngine::new(ScheduleRepository::open_in_memory()?)?;
    let phone = ReplicaSyncEngine::new("example", ScheduleRepository::open_in_memory()?)?;
    for i in 0..1000 {
        let event = PersonalEvent {
            id: Uuid::from_u128(i + 1),
            semester_id: None,
            title: format!("Sample {i}"),
            location: Some("R101".into()),
            notes: Some("x".repeat(512)),
            color_hex: None,
            start_date: Some(now.date_naive() + Duration::days(i as i64 % 365)),
            is_all_day: false,
            start_time: Some("09:00:00".parse()?),
            end_time: Some("10:00:00".parse()?),
            recurrence: None,
            skip_on_holiday: false,
            allow_cross_semester: false,
            reminders_minutes: vec![],
            rev: 1,
            updated_at: now,
            deleted_at: None,
        };
        pc.upsert_authoritative(
            EntityKind::PersonalEvent,
            event.id,
            &serde_json::to_string(&event)?,
            now,
        )?;
    }
    let response = pc.process_sync_batch(&phone.prepare_sync_request()?, now)?;
    let wire = serde_json::to_vec(&response)?;
    let timer = std::time::Instant::now();
    phone.apply_sync_response(&serde_json::from_slice(&wire)?, now)?;
    let replay = timer.elapsed();
    let days = phone.repo().evaluate_range(
        now.date_naive(),
        now.date_naive() + Duration::days(7),
        &EvalOptions::default(),
    )?;
    eprintln!(
        "wire={} bytes, decode+replay={replay:?}, evaluate={:?}, items={}",
        wire.len(),
        timer.elapsed() - replay,
        days.iter().map(|d| d.timeline_items.len()).sum::<usize>()
    );
    let bytes = sync_engine::display::agenda(
        pc.repo().load_snapshot()?,
        sync_engine::display::Source::windows(&pc)?,
        now,
        sync_engine::display::AgendaQuery {
            tzid: "Asia/Hong_Kong".into(),
            ..Default::default()
        },
    )
    .unwrap();
    eprintln!("agenda={} bytes", bytes.len());
    std::io::Write::write_all(&mut std::io::stdout(), &wire)?;
    Ok(())
}
