use std::collections::HashMap;
use std::str::FromStr;

use chrono::{DateTime, NaiveDate, NaiveDateTime, TimeZone, Utc};
use chrono_tz::Tz;
use regex::Regex;
use rusqlite::{params, Connection, OptionalExtension};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::models::{CanvasDeadline, CoreError};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ParsedCanvasEvent {
    pub ics_uid: String,
    pub title: String,
    pub raw_summary: String,
    pub course_tag: Option<String>,
    pub due_at_utc: DateTime<Utc>,
    pub due_local_date: NaiveDate,
    pub is_all_day: bool,
    pub description: Option<String>,
    pub source_url: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct CanvasSyncReport {
    pub total_in_feed: usize,
    pub inserted_count: usize,
    pub updated_count: usize,
    pub unchanged_count: usize,
    pub preserved_completed_count: usize,
}

pub fn init_canvas_schema(conn: &Connection) -> Result<(), CoreError> {
    conn.execute_batch(
        r#"
        CREATE TABLE IF NOT EXISTS canvas_deadlines (
            id TEXT PRIMARY KEY NOT NULL,
            ics_uid TEXT NOT NULL UNIQUE,
            title TEXT NOT NULL,
            raw_summary TEXT NOT NULL,
            course_tag TEXT,
            due_at_utc TEXT NOT NULL,
            due_local_date TEXT NOT NULL,
            display_date TEXT,
            due_overridden INTEGER NOT NULL DEFAULT 0,
            is_all_day INTEGER NOT NULL DEFAULT 0,
            description TEXT,
            source_url TEXT,
            is_completed INTEGER NOT NULL DEFAULT 0,
            completed_at TEXT,
            manual_override INTEGER NOT NULL DEFAULT 0,
            reminders_json TEXT NOT NULL DEFAULT '[]',
            rev INTEGER NOT NULL DEFAULT 1,
            updated_at TEXT NOT NULL,
            deleted_at TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_canvas_deadlines_due_date
            ON canvas_deadlines(due_local_date);
        "#,
    )?;
    let mut has_display_date = false;
    let mut has_due_overridden = false;
    {
        let mut stmt = conn.prepare("PRAGMA table_info(canvas_deadlines)")?;
        let cols = stmt.query_map([], |row| row.get::<_, String>(1))?;
        for col in cols {
            match col?.as_str() {
                "display_date" => has_display_date = true,
                "due_overridden" => has_due_overridden = true,
                _ => {}
            }
        }
    }
    if !has_display_date {
        conn.execute_batch("ALTER TABLE canvas_deadlines ADD COLUMN display_date TEXT;")?;
    }
    if !has_due_overridden {
        conn.execute_batch(
            "ALTER TABLE canvas_deadlines ADD COLUMN due_overridden INTEGER NOT NULL DEFAULT 0;",
        )?;
    }
    conn.execute_batch(
        "CREATE INDEX IF NOT EXISTS idx_canvas_deadlines_display_date
            ON canvas_deadlines(display_date);",
    )?;
    Ok(())
}

/// Unfolds RFC 5545 folded content lines (`CRLF/LF` followed by a single space or tab).
fn unfold_ics_lines(raw: &str) -> Vec<String> {
    let mut lines: Vec<String> = Vec::new();
    for segment in raw.split('\n') {
        let line = segment.strip_suffix('\r').unwrap_or(segment);
        if let Some(rest) = line.strip_prefix(' ').or_else(|| line.strip_prefix('\t')) {
            if let Some(last) = lines.last_mut() {
                last.push_str(rest);
                continue;
            }
        }
        lines.push(line.to_string());
    }
    lines
}

fn unescape_ics_text(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    let mut chars = input.chars().peekable();
    while let Some(c) = chars.next() {
        if c == '\\' {
            match chars.next() {
                Some('n') | Some('N') => out.push('\n'),
                Some(',') => out.push(','),
                Some(';') => out.push(';'),
                Some('\\') => out.push('\\'),
                Some(other) => {
                    out.push('\\');
                    out.push(other);
                }
                None => out.push('\\'),
            }
        } else {
            out.push(c);
        }
    }
    out
}

fn split_ics_property(line: &str) -> Option<(String, HashMap<String, String>, String)> {
    let mut in_quotes = false;
    let mut colon_idx = None;
    for (i, ch) in line.char_indices() {
        match ch {
            '"' => in_quotes = !in_quotes,
            ':' if !in_quotes => {
                colon_idx = Some(i);
                break;
            }
            _ => {}
        }
    }
    let colon_idx = colon_idx?;
    let left = &line[..colon_idx];
    let value = line[colon_idx + 1..].to_string();

    let mut parts = left.split(';');
    let name = parts.next()?.trim().to_ascii_uppercase();
    let mut params = HashMap::new();
    for param in parts {
        if let Some((k, v)) = param.split_once('=') {
            params.insert(
                k.trim().to_ascii_uppercase(),
                v.trim().trim_matches('"').to_string(),
            );
        }
    }
    Some((name, params, value))
}

fn parse_ics_datetime(
    value: &str,
    params: &HashMap<String, String>,
    default_tz: Tz,
) -> Result<(DateTime<Utc>, NaiveDate, bool), CoreError> {
    let trimmed = value.trim();
    let is_date_only = params
        .get("VALUE")
        .map(|v| v.eq_ignore_ascii_case("DATE"))
        .unwrap_or(false)
        || (trimmed.len() == 8 && trimmed.chars().all(|c| c.is_ascii_digit()));

    if is_date_only {
        let date = NaiveDate::parse_from_str(trimmed, "%Y%m%d")
            .map_err(|e| CoreError::Parse(format!("invalid DATE value '{trimmed}': {e}")))?;
        let local_eod = date
            .and_hms_opt(23, 59, 0)
            .ok_or_else(|| CoreError::Parse("failed to build end-of-day time".into()))?;
        let dt_local = default_tz
            .from_local_datetime(&local_eod)
            .earliest()
            .ok_or_else(|| CoreError::Parse(format!("ambiguous local date '{trimmed}'")))?;
        return Ok((dt_local.with_timezone(&Utc), date, true));
    }

    if let Some(utc_str) = trimmed.strip_suffix('Z') {
        let naive = NaiveDateTime::parse_from_str(utc_str, "%Y%m%dT%H%M%S")
            .map_err(|e| CoreError::Parse(format!("invalid UTC datetime '{trimmed}': {e}")))?;
        let dt_utc = DateTime::<Utc>::from_naive_utc_and_offset(naive, Utc);
        let local_date = dt_utc.with_timezone(&default_tz).date_naive();
        return Ok((dt_utc, local_date, false));
    }

    let naive = NaiveDateTime::parse_from_str(trimmed, "%Y%m%dT%H%M%S")
        .map_err(|e| CoreError::Parse(format!("invalid local datetime '{trimmed}': {e}")))?;
    let tz = match params.get("TZID") {
        Some(tzid) => Tz::from_str(tzid)
            .map_err(|_| CoreError::Parse(format!("unknown TZID '{tzid}' in ICS")))?,
        None => default_tz,
    };
    let dt_local = tz
        .from_local_datetime(&naive)
        .earliest()
        .ok_or_else(|| CoreError::Parse(format!("cannot resolve local time '{trimmed}'")))?;
    Ok((dt_local.with_timezone(&Utc), dt_local.date_naive(), false))
}

fn extract_title_and_course_tag(raw_summary: &str) -> (String, Option<String>) {
    let summary = raw_summary.trim();
    let re = Regex::new(r"^(.*?)\s*\[([^\[\]]+)\]\s*$").expect("valid course tag regex");
    if let Some(caps) = re.captures(summary) {
        let title = caps.get(1).map(|m| m.as_str().trim()).unwrap_or(summary);
        let tag = caps.get(2).map(|m| m.as_str().trim()).unwrap_or("");
        if !title.is_empty() && !tag.is_empty() {
            return (title.to_string(), Some(tag.to_string()));
        }
    }
    (summary.to_string(), None)
}

fn extract_first_url(text: &str) -> Option<String> {
    let re = Regex::new(r"https?://[^\s<>]+").expect("valid url regex");
    re.find(text).map(|m| m.as_str().trim_end_matches(&['.', ',', ';', ')'][..]).to_string())
}

pub fn parse_canvas_ics(ics_text: &str, default_tz: Tz) -> Result<Vec<ParsedCanvasEvent>, CoreError> {
    let lines = unfold_ics_lines(ics_text);
    let mut events = Vec::new();
    let mut in_vevent = false;

    let mut uid: Option<String> = None;
    let mut summary: Option<String> = None;
    let mut description: Option<String> = None;
    let mut url: Option<String> = None;
    let mut dtstart: Option<(String, HashMap<String, String>)> = None;
    let mut due: Option<(String, HashMap<String, String>)> = None;

    for line in lines {
        let trimmed = line.trim();
        if trimmed.eq_ignore_ascii_case("BEGIN:VEVENT") {
            in_vevent = true;
            uid = None;
            summary = None;
            description = None;
            url = None;
            dtstart = None;
            due = None;
            continue;
        }
        if trimmed.eq_ignore_ascii_case("END:VEVENT") {
            if in_vevent {
                let ics_uid = uid
                    .take()
                    .filter(|s| !s.is_empty())
                    .ok_or_else(|| CoreError::Parse("VEVENT missing UID".into()))?;
                let raw_summary = summary
                    .take()
                    .map(|s| unescape_ics_text(&s))
                    .unwrap_or_else(|| "(Untitled)".into());
                let (dt_val, dt_params) = due
                    .take()
                    .or_else(|| dtstart.take())
                    .ok_or_else(|| {
                        CoreError::Parse(format!("VEVENT '{ics_uid}' missing DTSTART/DUE"))
                    })?;
                let (due_at_utc, due_local_date, is_all_day) =
                    parse_ics_datetime(&dt_val, &dt_params, default_tz)?;
                let desc_clean = description
                    .take()
                    .map(|s| unescape_ics_text(&s))
                    .filter(|s| !s.trim().is_empty());
                let source_url = url
                    .take()
                    .map(|s| s.trim().to_string())
                    .filter(|s| !s.is_empty())
                    .or_else(|| desc_clean.as_deref().and_then(extract_first_url));
                let (title, course_tag) = extract_title_and_course_tag(&raw_summary);
                events.push(ParsedCanvasEvent {
                    ics_uid,
                    title,
                    raw_summary,
                    course_tag,
                    due_at_utc,
                    due_local_date,
                    is_all_day,
                    description: desc_clean,
                    source_url,
                });
            }
            in_vevent = false;
            continue;
        }
        if !in_vevent || trimmed.is_empty() {
            continue;
        }
        if let Some((name, params, value)) = split_ics_property(&line) {
            match name.as_str() {
                "UID" => uid = Some(value.trim().to_string()),
                "SUMMARY" => summary = Some(value),
                "DESCRIPTION" => description = Some(value),
                "URL" => url = Some(value),
                "DTSTART" => dtstart = Some((value, params)),
                "DUE" => due = Some((value, params)),
                _ => {}
            }
        }
    }

    Ok(events)
}

/// Idempotently synchronizes a Canvas `.ics` feed into SQLite.
///
/// **Hard invariant**: Existing `is_completed`, `completed_at`, and `manual_override` values
/// are NEVER overwritten or cleared by feed refreshes. Unchanged records do not bump `rev`.
pub fn sync_canvas_feed(
    conn: &Connection,
    ics_text: &str,
    default_tz: Tz,
    now: DateTime<Utc>,
) -> Result<CanvasSyncReport, CoreError> {
    init_canvas_schema(conn)?;
    let parsed = parse_canvas_ics(ics_text, default_tz)?;
    let mut report = CanvasSyncReport {
        total_in_feed: parsed.len(),
        ..Default::default()
    };

    let now_str = now.to_rfc3339();
    for event in parsed {
        let existing: Option<(
            String,
            String,
            String,
            Option<String>,
            String,
            String,
            i64,
            Option<String>,
            Option<String>,
            i64,
            i64,
            Option<String>,
            i64,
        )> = conn
            .query_row(
                r#"
                SELECT id, title, raw_summary, course_tag, due_at_utc, due_local_date,
                       is_all_day, description, source_url, is_completed, rev,
                       deleted_at, due_overridden
                FROM canvas_deadlines
                WHERE ics_uid = ?1
                "#,
                params![event.ics_uid],
                |row| {
                    Ok((
                        row.get(0)?,
                        row.get(1)?,
                        row.get(2)?,
                        row.get(3)?,
                        row.get(4)?,
                        row.get(5)?,
                        row.get(6)?,
                        row.get(7)?,
                        row.get(8)?,
                        row.get(9)?,
                        row.get(10)?,
                        row.get(11)?,
                        row.get(12)?,
                    ))
                },
            )
            .optional()?;

        let due_utc_str = event.due_at_utc.to_rfc3339();
        let due_date_str = event.due_local_date.format("%Y-%m-%d").to_string();
        let all_day_int = if event.is_all_day { 1i64 } else { 0i64 };

        match existing {
            None => {
                let id = Uuid::now_v7().to_string();
                conn.execute(
                    r#"
                    INSERT INTO canvas_deadlines (
                        id, ics_uid, title, raw_summary, course_tag, due_at_utc,
                        due_local_date, display_date, due_overridden, is_all_day,
                        description, source_url, is_completed, completed_at,
                        manual_override, reminders_json, rev, updated_at, deleted_at
                    ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, NULL, 0, ?8, ?9, ?10, 0, NULL, 0, '[]', 1, ?11, NULL)
                    "#,
                    params![
                        id,
                        event.ics_uid,
                        event.title,
                        event.raw_summary,
                        event.course_tag,
                        due_utc_str,
                        due_date_str,
                        all_day_int,
                        event.description,
                        event.source_url,
                        now_str,
                    ],
                )?;
                report.inserted_count += 1;
            }
            Some((
                id,
                old_title,
                old_raw_summary,
                old_course_tag,
                old_due_utc,
                old_due_date,
                old_all_day,
                old_description,
                old_source_url,
                is_completed,
                rev,
                deleted_at,
                due_overridden,
            )) => {
                // Never resurrect soft-deleted deadlines on subsequent ICS syncs.
                if deleted_at.is_some() {
                    report.unchanged_count += 1;
                    continue;
                }
                if is_completed != 0 {
                    report.preserved_completed_count += 1;
                }
                let non_due_changed = old_title != event.title
                    || old_raw_summary != event.raw_summary
                    || old_course_tag != event.course_tag
                    || old_description != event.description
                    || old_source_url != event.source_url;
                let due_changed = old_due_utc != due_utc_str
                    || old_due_date != due_date_str
                    || old_all_day != all_day_int;

                if due_overridden != 0 {
                    if non_due_changed {
                        // Preserve manually overridden due dates and display_date.
                        conn.execute(
                            r#"
                            UPDATE canvas_deadlines
                            SET title = ?1,
                                raw_summary = ?2,
                                course_tag = ?3,
                                description = ?4,
                                source_url = ?5,
                                rev = ?6,
                                updated_at = ?7
                            WHERE id = ?8
                            "#,
                            params![
                                event.title,
                                event.raw_summary,
                                event.course_tag,
                                event.description,
                                event.source_url,
                                rev + 1,
                                now_str,
                                id,
                            ],
                        )?;
                        report.updated_count += 1;
                    } else {
                        report.unchanged_count += 1;
                    }
                } else if non_due_changed || due_changed {
                    // Explicitly update ONLY remote metadata columns; never touch is_completed,
                    // completed_at, manual_override, display_date, due_overridden, or deleted_at.
                    conn.execute(
                        r#"
                        UPDATE canvas_deadlines
                        SET title = ?1,
                            raw_summary = ?2,
                            course_tag = ?3,
                            due_at_utc = ?4,
                            due_local_date = ?5,
                            is_all_day = ?6,
                            description = ?7,
                            source_url = ?8,
                            rev = ?9,
                            updated_at = ?10
                        WHERE id = ?11
                        "#,
                        params![
                            event.title,
                            event.raw_summary,
                            event.course_tag,
                            due_utc_str,
                            due_date_str,
                            all_day_int,
                            event.description,
                            event.source_url,
                            rev + 1,
                            now_str,
                            id,
                        ],
                    )?;
                    report.updated_count += 1;
                } else {
                    report.unchanged_count += 1;
                }
            }
        }
    }

    Ok(report)
}

pub fn set_canvas_deadline_completed(
    conn: &Connection,
    id: Uuid,
    completed: bool,
    now: DateTime<Utc>,
) -> Result<(), CoreError> {
    let completed_at = if completed {
        Some(now.to_rfc3339())
    } else {
        None
    };
    let affected = conn.execute(
        r#"
        UPDATE canvas_deadlines
        SET is_completed = ?1,
            completed_at = ?2,
            manual_override = 1,
            rev = rev + 1,
            updated_at = ?3
        WHERE id = ?4
        "#,
        params![
            if completed { 1i64 } else { 0i64 },
            completed_at,
            now.to_rfc3339(),
            id.to_string()
        ],
    )?;
    if affected == 0 {
        return Err(CoreError::NotFound(format!("canvas deadline {id}")));
    }
    Ok(())
}

pub fn list_canvas_deadlines(conn: &Connection) -> Result<Vec<CanvasDeadline>, CoreError> {
    let mut stmt = conn.prepare(
        r#"
        SELECT id, ics_uid, title, raw_summary, course_tag, due_at_utc, due_local_date,
               display_date, due_overridden, is_all_day, description, source_url,
               is_completed, completed_at, manual_override, reminders_json,
               rev, updated_at, deleted_at
        FROM canvas_deadlines
        WHERE deleted_at IS NULL
        ORDER BY due_at_utc ASC, ics_uid ASC
        "#,
    )?;

    let rows = stmt.query_map([], |row| {
        let id_s: String = row.get(0)?;
        let due_utc_s: String = row.get(5)?;
        let due_date_s: String = row.get(6)?;
        let display_date_s: Option<String> = row.get(7)?;
        let due_overridden: bool = row.get::<_, i64>(8)? != 0;
        let completed_at_s: Option<String> = row.get(13)?;
        Ok((
            id_s,
            row.get::<_, String>(1)?,
            row.get::<_, String>(2)?,
            row.get::<_, String>(3)?,
            row.get::<_, Option<String>>(4)?,
            due_utc_s,
            due_date_s,
            display_date_s,
            due_overridden,
            row.get::<_, i64>(9)? != 0,
            row.get::<_, Option<String>>(10)?,
            row.get::<_, Option<String>>(11)?,
            row.get::<_, i64>(12)? != 0,
            completed_at_s,
            row.get::<_, i64>(14)? != 0,
            row.get::<_, String>(15)?,
            row.get::<_, i64>(16)?,
            row.get::<_, String>(17)?,
            row.get::<_, Option<String>>(18)?,
        ))
    })?;

    let mut out = Vec::new();
    for item in rows {
        let (
            id_s,
            ics_uid,
            title,
            raw_summary,
            course_tag,
            due_utc_s,
            due_date_s,
            display_date_s,
            due_overridden,
            is_all_day,
            description,
            source_url,
            is_completed,
            completed_at_s,
            manual_override,
            reminders_json,
            rev,
            updated_at_s,
            deleted_at_s,
        ) = item?;
        out.push(CanvasDeadline {
            id: Uuid::parse_str(&id_s).map_err(|e| CoreError::Parse(e.to_string()))?,
            ics_uid,
            title,
            raw_summary,
            course_tag,
            due_at_utc: DateTime::parse_from_rfc3339(&due_utc_s)
                .map_err(|e| CoreError::Parse(e.to_string()))?
                .with_timezone(&Utc),
            due_local_date: NaiveDate::parse_from_str(&due_date_s, "%Y-%m-%d")
                .map_err(|e| CoreError::Parse(e.to_string()))?,
            display_date: display_date_s
                .map(|s| NaiveDate::parse_from_str(&s, "%Y-%m-%d"))
                .transpose()
                .map_err(|e| CoreError::Parse(e.to_string()))?,
            due_overridden,
            is_all_day,
            description,
            source_url,
            is_completed,
            completed_at: completed_at_s
                .map(|s| DateTime::parse_from_rfc3339(&s).map(|dt| dt.with_timezone(&Utc)))
                .transpose()
                .map_err(|e| CoreError::Parse(e.to_string()))?,
            manual_override,
            reminders_minutes: serde_json::from_str(&reminders_json)?,
            rev,
            updated_at: DateTime::parse_from_rfc3339(&updated_at_s)
                .map_err(|e| CoreError::Parse(e.to_string()))?
                .with_timezone(&Utc),
            deleted_at: deleted_at_s
                .map(|s| DateTime::parse_from_rfc3339(&s).map(|dt| dt.with_timezone(&Utc)))
                .transpose()
                .map_err(|e| CoreError::Parse(e.to_string()))?,
        });
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    const V1: &str = include_str!("../../../fixtures/canvas/canvas_feed_v1.ics");
    const V2: &str = include_str!("../../../fixtures/canvas/canvas_feed_v2_updated.ics");

    #[test]
    fn canvas_ics_parses_folded_lines_all_day_tzid_and_course_tags() {
        let events = parse_canvas_ics(V1, chrono_tz::Asia::Hong_Kong).expect("parse v1");
        assert_eq!(events.len(), 3);

        let pa1 = &events[0];
        assert_eq!(pa1.ics_uid, "event-assignment-1001");
        assert_eq!(pa1.title, "PA1: Dynamic Maze Solver");
        assert_eq!(pa1.course_tag.as_deref(), Some("COMP 2011"));
        assert!(!pa1.is_all_day);
        assert!(pa1
            .description
            .as_deref()
            .unwrap()
            .contains("g++ -std=c++17., No late submissions"));
        assert!(pa1
            .description
            .as_deref()
            .unwrap()
            .contains("https://canvas.ust.hk/courses/101/assignments/1001"));
        assert_eq!(
            pa1.source_url.as_deref(),
            Some("https://canvas.ust.hk/calendar?include_contexts=course_101#assignment_1001")
        );

        let ww3 = &events[1];
        assert!(ww3.is_all_day);
        assert_eq!(ww3.due_local_date, NaiveDate::from_ymd_opt(2026, 10, 18).unwrap());
        assert_eq!(ww3.course_tag.as_deref(), Some("MATH 1013"));

        let essay = &events[2];
        assert!(!essay.is_all_day);
        assert_eq!(essay.due_local_date, NaiveDate::from_ymd_opt(2026, 10, 22).unwrap());
        assert_eq!(essay.course_tag.as_deref(), Some("LANG 1403"));
    }

    #[test]
    fn canvas_sync_is_idempotent_and_preserves_manual_completion() {
        let conn = Connection::open_in_memory().expect("in-memory sqlite");
        let t0 = Utc.with_ymd_and_hms(2026, 10, 1, 10, 0, 0).unwrap();
        let t1 = Utc.with_ymd_and_hms(2026, 10, 2, 12, 0, 0).unwrap();
        let t2 = Utc.with_ymd_and_hms(2026, 10, 10, 9, 0, 0).unwrap();

        let r1 = sync_canvas_feed(&conn, V1, chrono_tz::Asia::Hong_Kong, t0).unwrap();
        assert_eq!(r1.inserted_count, 3);
        assert_eq!(r1.updated_count, 0);
        assert_eq!(r1.unchanged_count, 0);

        // User marks PA1 completed locally.
        let before = list_canvas_deadlines(&conn).unwrap();
        let pa1 = before
            .iter()
            .find(|e| e.ics_uid == "event-assignment-1001")
            .unwrap();
        set_canvas_deadline_completed(&conn, pa1.id, true, t1).unwrap();

        // Re-sync identical v1: strictly idempotent (0 inserted, 0 updated, 3 unchanged).
        let r1_again = sync_canvas_feed(&conn, V1, chrono_tz::Asia::Hong_Kong, t1).unwrap();
        assert_eq!(r1_again.inserted_count, 0);
        assert_eq!(r1_again.updated_count, 0);
        assert_eq!(r1_again.unchanged_count, 3);
        assert_eq!(r1_again.preserved_completed_count, 1);

        // Sync v2 where PA1 deadline is extended & PA2 is added.
        let r2 = sync_canvas_feed(&conn, V2, chrono_tz::Asia::Hong_Kong, t2).unwrap();
        assert_eq!(r2.inserted_count, 1);
        assert_eq!(r2.updated_count, 1);
        assert_eq!(r2.unchanged_count, 2);
        assert_eq!(r2.preserved_completed_count, 1);

        let after = list_canvas_deadlines(&conn).unwrap();
        assert_eq!(after.len(), 4);
        let pa1_after = after
            .iter()
            .find(|e| e.ics_uid == "event-assignment-1001")
            .unwrap();
        assert_eq!(pa1_after.title, "PA1: Dynamic Maze Solver (Extended)");
        assert_eq!(pa1_after.due_local_date, NaiveDate::from_ymd_opt(2026, 10, 17).unwrap());
        // CRITICAL: local completion state must NEVER be reset!
        assert!(pa1_after.is_completed);
        assert_eq!(pa1_after.completed_at, Some(t1));
        assert!(pa1_after.manual_override);
        assert_eq!(pa1_after.rev, 3); // 1 (insert) + 1 (manual complete) + 1 (remote meta update)

        let ww3_after = after
            .iter()
            .find(|e| e.ics_uid == "event-assignment-1002")
            .unwrap();
        assert_eq!(ww3_after.rev, 1); // unchanged record must not bump rev
    }

    #[test]
    fn canvas_sync_respects_soft_delete_and_due_override() {
        let conn = Connection::open_in_memory().expect("in-memory sqlite");
        let t0 = Utc.with_ymd_and_hms(2026, 10, 1, 10, 0, 0).unwrap();
        let t1 = Utc.with_ymd_and_hms(2026, 10, 2, 10, 0, 0).unwrap();
        let t2 = Utc.with_ymd_and_hms(2026, 10, 3, 10, 0, 0).unwrap();

        sync_canvas_feed(&conn, V1, chrono_tz::Asia::Hong_Kong, t0).unwrap();
        let items = list_canvas_deadlines(&conn).unwrap();
        let pa1 = items.iter().find(|e| e.ics_uid == "event-assignment-1001").unwrap();
        let ww3 = items.iter().find(|e| e.ics_uid == "event-assignment-1002").unwrap();

        // Manually override PA1 due date & display_date.
        let custom_due = Utc.with_ymd_and_hms(2026, 10, 25, 12, 0, 0).unwrap();
        conn.execute(
            "UPDATE canvas_deadlines SET due_at_utc = ?1, due_local_date = '2026-10-25', display_date = '2026-10-20', due_overridden = 1, manual_override = 1 WHERE id = ?2",
            params![custom_due.to_rfc3339(), pa1.id.to_string()],
        )
        .unwrap();

        // Soft-delete WW3.
        conn.execute(
            "UPDATE canvas_deadlines SET deleted_at = ?1, rev = rev + 1 WHERE id = ?2",
            params![t1.to_rfc3339(), ww3.id.to_string()],
        )
        .unwrap();

        // Sync v2 (PA1 title & remote due changed, WW3 still present).
        sync_canvas_feed(&conn, V2, chrono_tz::Asia::Hong_Kong, t2).unwrap();

        let after = list_canvas_deadlines(&conn).unwrap();
        // WW3 must stay soft-deleted.
        assert!(after.iter().all(|e| e.ics_uid != "event-assignment-1002"));

        // PA1 title updates, but overridden due date and display_date remain untouched.
        let pa1_after = after.iter().find(|e| e.ics_uid == "event-assignment-1001").unwrap();
        assert_eq!(pa1_after.title, "PA1: Dynamic Maze Solver (Extended)");
        assert_eq!(pa1_after.due_at_utc, custom_due);
        assert_eq!(pa1_after.due_local_date, NaiveDate::from_ymd_opt(2026, 10, 25).unwrap());
        assert_eq!(pa1_after.display_date, Some(NaiveDate::from_ymd_opt(2026, 10, 20).unwrap()));
        assert!(pa1_after.due_overridden);
    }
}
