//! Shared, read-only, eight-local-day projection. No domain entity is serialized here.
use crate::{get_meta, sha256_hex, AuthoritySyncEngine, ReplicaSyncEngine, SyncError};
use axum::http::{header, HeaderMap, StatusCode};
use axum::response::{IntoResponse, Response};
use chrono::{DateTime, Duration, NaiveDate, Utc};
use chrono_tz::Tz;
use schedule_core::{
    evaluate_calendar_range, BannerKind, EvalOptions, EvaluatedDay, ScheduleSnapshot,
    TimelineItemKind,
};
use serde::{Deserialize, Serialize};
use std::collections::HashSet;
use uuid::Uuid;

pub const MAX_BODY: usize = 16 * 1024;
pub const PATH: &str = "/lan/v1/display/agenda";

#[derive(Deserialize, Default)]
#[serde(deny_unknown_fields)]
pub struct AgendaQuery {
    pub tzid: String,
    pub known: Option<String>,
    pub page: Option<String>,
    pub max_bytes: Option<usize>,
}

#[derive(Serialize)]
pub struct Source {
    kind: &'static str,
    id: String,
    authority_id: Option<String>,
    history_id: Option<Uuid>,
    cursor: Option<i64>,
    synced_at: Option<DateTime<Utc>>,
    pending: bool,
    conflicts: Option<bool>,
}

impl Source {
    pub fn windows(pc: &AuthoritySyncEngine) -> Result<Self, SyncError> {
        Ok(Self {
            kind: "windows",
            id: pc.server_device_id.clone(),
            authority_id: Some(pc.server_device_id.clone()),
            history_id: Some(pc.history_id),
            cursor: Some(pc.current_cursor()?),
            synced_at: None,
            pending: false,
            conflicts: Some(pc.count_pending_conflicts()? != 0),
        })
    }
    pub fn android(phone: &ReplicaSyncEngine) -> Result<Self, SyncError> {
        let conn = phone.repo().connection();
        let meta = |key| get_meta(conn, key);
        let origin = meta("replica_origin_id")?.or(meta("lan_server_device_id")?);
        let last_id = meta("last_authority_id")?;
        let verified = last_id.is_some() && (origin.is_none() || last_id == origin);
        let history_id = meta("last_authority_history")?
            .and_then(|s| s.parse().ok())
            .filter(|_| verified);
        let cursor = meta("last_authority_cursor")?
            .and_then(|s| s.parse().ok())
            .filter(|v| *v >= 0 && (verified || last_id.is_none() && origin.is_some()));
        let synced_at = meta("last_authority_time")?
            .or(meta("lan_last_synced_at")?)
            .and_then(|s| s.parse().ok())
            .filter(|_| verified || last_id.is_none());
        let conflicts = meta("last_authority_conflicts")?
            .and_then(|s| s.parse::<usize>().ok())
            .map(|n| n != 0)
            .filter(|_| verified);
        Ok(Self {
            kind: "android",
            id: phone.device_id.clone(),
            authority_id: origin.or(last_id),
            history_id,
            cursor,
            synced_at,
            pending: phone.pending_ops_count()? != 0,
            conflicts,
        })
    }
}

#[derive(Serialize)]
struct Item {
    id: String,
    kind: &'static str,
    title: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    start: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    end: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    location: Option<String>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    flags: Vec<&'static str>,
}

fn event_kind(k: TimelineItemKind) -> &'static str {
    match k {
        TimelineItemKind::Course => "course",
        TimelineItemKind::Exam => "exam",
        TimelineItemKind::Activity => "activity",
        TimelineItemKind::PersonalEvent => "personal",
    }
}

impl Item {
    fn new(
        kind: &'static str,
        id: Uuid,
        occurrence: Option<NaiveDate>,
        title: String,
        location: Option<String>,
    ) -> Self {
        let id = sha256_hex(format!("{kind}/{id}/{occurrence:?}").as_bytes())[..32].to_owned();
        Self {
            id,
            kind,
            title,
            start: None,
            end: None,
            location,
            flags: vec![],
        }
    }
    fn flag(&mut self, condition: bool, flag: &'static str) {
        if condition {
            self.flags.push(flag);
        }
    }
}

fn project(day: EvaluatedDay, zone: Tz, series: &HashSet<Uuid>) -> Vec<Item> {
    let mut items = Vec::new();
    for b in day.banners {
        let kind = match b.kind {
            BannerKind::Holiday => "holiday",
            BannerKind::HolidayCancel => "no_classes",
            BannerKind::DaySubstitution => "substitution",
        };
        items.push(Item::new(kind, b.source_id, Some(day.date), b.label, None));
    }
    for a in day.all_day_items {
        let mut item = Item::new(
            event_kind(a.kind),
            a.entity_id,
            series.contains(&a.entity_id).then_some(a.original_date),
            a.title,
            a.location,
        );
        item.flag(a.is_modified, "modified");
        items.push(item);
    }
    for t in day.timeline_items.into_iter().filter(|t| !t.is_ghost) {
        let mut item = Item::new(
            event_kind(t.kind),
            t.slot_id.unwrap_or(t.entity_id),
            (t.slot_id.is_some() || series.contains(&t.entity_id)).then_some(t.original_date),
            t.title,
            t.location,
        );
        item.start = Some(t.start_time.format("%H:%M").to_string());
        item.end = Some(if t.ends_at_midnight {
            "24:00".into()
        } else {
            t.end_time.format("%H:%M").to_string()
        });
        item.flag(t.is_continuation, "continuation");
        item.flag(t.is_moved_in, "moved");
        item.flag(t.is_modified, "modified");
        item.flag(t.substituted_from_weekday.is_some(), "substituted");
        items.push(item);
    }
    for d in day.deadlines.into_iter().filter(|d| !d.is_completed) {
        let mut item = Item::new("deadline", d.id, None, d.title, None);
        if !d.is_all_day {
            item.start = Some(
                d.due_at_utc
                    .with_timezone(&zone)
                    .format("%H:%M")
                    .to_string(),
            );
        }
        item.flag(d.due_local_date != day.date, "display_date");
        items.push(item);
    }
    // Query order and HashMap iteration may differ between the two databases.
    items.sort_by(|a, b| (&a.start, &a.kind, &a.id).cmp(&(&b.start, &b.kind, &b.id)));
    items
}

#[derive(Serialize)]
struct Day<'a> {
    date: NaiveDate,
    version: &'a str,
    offset: usize,
    total: usize,
    items: &'a [Item],
}

#[derive(Serialize)]
struct Page<'a> {
    protocol: u8,
    source: &'a Source,
    tzid: &'a str,
    start: NaiveDate,
    end: NaiveDate,
    full: bool,
    snapshot: &'a str,
    days: Vec<Day<'a>>,
    next: Option<String>,
}

fn encode(value: &impl Serialize) -> Result<Vec<u8>, StatusCode> {
    serde_json::to_vec(value).map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)
}

fn known_days(raw: &str) -> Result<Vec<(NaiveDate, &str)>, StatusCode> {
    if raw.is_empty() {
        return Ok(vec![]);
    }
    let mut known = vec![];
    for entry in raw.split(',') {
        let (date, hash) = entry.split_once(':').ok_or(StatusCode::BAD_REQUEST)?;
        let date = date
            .parse::<NaiveDate>()
            .map_err(|_| StatusCode::BAD_REQUEST)?;
        if known.len() >= 8
            || hash.len() != 64
            || !hash.bytes().all(|b| b.is_ascii_hexdigit())
            || known.iter().any(|(d, _)| *d == date)
        {
            return Err(StatusCode::BAD_REQUEST);
        }
        known.push((date, hash));
    }
    Ok(known)
}

pub fn agenda(
    mut data: ScheduleSnapshot,
    source: Source,
    now: DateTime<Utc>,
    query: AgendaQuery,
) -> Result<Vec<u8>, StatusCode> {
    let zone = query
        .tzid
        .parse::<Tz>()
        .map_err(|_| StatusCode::BAD_REQUEST)?;
    let budget = query.max_bytes.unwrap_or(MAX_BODY);
    if !(2048..=MAX_BODY).contains(&budget) {
        return Err(StatusCode::BAD_REQUEST);
    }
    let known = known_days(query.known.as_deref().unwrap_or(""))?;
    let start = now.with_timezone(&zone).date_naive();
    let end = start + Duration::days(7);
    for d in &mut data.canvas_deadlines {
        if !d.is_all_day {
            d.due_local_date = d.due_at_utc.with_timezone(&zone).date_naive();
        }
    }
    let days = evaluate_calendar_range(
        &data,
        start,
        end,
        &EvalOptions {
            include_ghost_items: false,
            include_ghosts_in_lanes: false,
        },
    )
    .map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?;
    // Single events keep their ID when edited to another date. Only repeating
    // series need the original occurrence date to distinguish instances.
    let series: HashSet<_> = data
        .activities
        .iter()
        .filter(|a| a.recurrence.is_some())
        .map(|a| a.id)
        .chain(
            data.personal_events
                .iter()
                .filter(|p| p.recurrence.is_some())
                .map(|p| p.id),
        )
        .collect();
    let mut changed = vec![];
    let mut versions = vec![];
    for day in days {
        let date = day.date;
        let items = project(day, zone, &series);
        let version = sha256_hex(&encode(&(&source.id, zone.name(), date, &items))?);
        if !known.contains(&(date, version.as_str())) {
            changed.push((date, version.clone(), items));
        }
        versions.push(version);
    }
    // Keep the original v1 default token and bind smaller pages to their budget.
    let state = (&source, start, zone.name(), versions, &known);
    let snapshot = if budget == MAX_BODY {
        sha256_hex(&encode(&state)?)
    } else {
        sha256_hex(&encode(&(state, budget))?)
    };
    let (index, offset) = if let Some(page) = query.page {
        let mut parts = page.split(':');
        if parts.next() != Some(snapshot.as_str()) {
            return Err(StatusCode::CONFLICT);
        }
        let mut number = || {
            parts
                .next()
                .and_then(|s| s.parse::<usize>().ok())
                .ok_or(StatusCode::BAD_REQUEST)
        };
        let pair = (number()?, number()?);
        if parts.next().is_some()
            || pair.0 >= changed.len()
            || pair.1 >= changed[pair.0].2.len().max(1)
        {
            return Err(StatusCode::BAD_REQUEST);
        }
        pair
    } else {
        (0, 0)
    };
    let mut page = Page {
        protocol: 1,
        source: &source,
        tzid: zone.name(),
        start,
        end,
        full: known.is_empty(),
        snapshot: &snapshot,
        days: vec![],
        next: None,
    };
    // Reserve the continuation token and account for the actual escaped JSON
    // length of each item. Never acknowledge a partial day as complete.
    let mut remaining = budget.saturating_sub(encode(&page)?.len() + 96);
    for (i, (date, version, items)) in changed.iter().enumerate().skip(index) {
        let first = if index == i { offset } else { 0 };
        let mut day = Day {
            date: *date,
            version,
            offset: first,
            total: items.len(),
            items: &[],
        };
        let overhead = encode(&day)?.len() + 1;
        let mut pos = first;
        if remaining >= overhead {
            remaining -= overhead;
            for item in &items[first..] {
                let size = encode(item)?.len() + 1;
                if size > remaining {
                    break;
                }
                remaining -= size;
                pos += 1;
            }
            if pos > first || items.is_empty() {
                day.items = &items[first..pos];
                page.days.push(day);
                if pos == items.len() {
                    continue;
                }
            }
        }
        if page.days.is_empty() {
            return Err(StatusCode::PAYLOAD_TOO_LARGE);
        }
        page.next = Some(format!("{snapshot}:{i}:{pos}"));
        break;
    }
    let bytes = encode(&page)?;
    if bytes.len() > budget {
        return Err(StatusCode::PAYLOAD_TOO_LARGE);
    }
    Ok(bytes)
}

pub fn bearer(headers: &HeaderMap) -> Result<&str, StatusCode> {
    headers
        .get(header::AUTHORIZATION)
        .and_then(|h| h.to_str().ok())
        .and_then(|s| s.strip_prefix("Bearer "))
        .filter(|s| !s.trim().is_empty())
        .ok_or(StatusCode::UNAUTHORIZED)
}

pub fn status(e: SyncError) -> StatusCode {
    match e {
        SyncError::Unauthorized => StatusCode::UNAUTHORIZED,
        SyncError::RateLimited => StatusCode::TOO_MANY_REQUESTS,
        SyncError::InvalidEndpoint(_) => StatusCode::CONFLICT,
        _ => StatusCode::INTERNAL_SERVER_ERROR,
    }
}

pub async fn respond(
    headers: HeaderMap,
    query: AgendaQuery,
    read: impl FnOnce(&str) -> Result<(Source, ScheduleSnapshot), StatusCode> + Send + 'static,
) -> Result<Response, StatusCode> {
    // Never queue unbounded copies of a calendar on a phone or desktop.
    static READS: tokio::sync::Semaphore = tokio::sync::Semaphore::const_new(2);
    let token = bearer(&headers)?.to_owned();
    let permit = READS
        .try_acquire()
        .map_err(|_| StatusCode::TOO_MANY_REQUESTS)?;
    let bytes = tokio::task::spawn_blocking(move || {
        let _permit = permit;
        let (source, data) = read(&token)?;
        agenda(data, source, Utc::now(), query)
    })
    .await
    .map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)??;
    Ok((
        [
            (header::CONTENT_TYPE, "application/json"),
            (header::CACHE_CONTROL, "no-store"),
        ],
        bytes,
    )
        .into_response())
}
