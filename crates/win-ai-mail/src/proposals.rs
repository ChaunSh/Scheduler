use chrono::{DateTime, NaiveDate, NaiveTime, Utc, Weekday};
use rusqlite::{params, Connection, OptionalExtension};
use schedule_core::{
    detect_time_conflicts, Activity, CalendarDayOverride, CourseInstanceOverride, DayOverrideKind,
    EvalOptions, Exam, Holiday, InstanceOverrideKind, PersonalEvent, ScheduleRepository,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sync_engine::{AuthoritySyncEngine, EntityKind};
use uuid::Uuid;

use crate::audit_log::{AiMailError, AiSourceKind};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum ProposalStatus {
    Pending,
    Approved,
    EditedAndApproved,
    Rejected,
}

impl ProposalStatus {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Pending => "PENDING",
            Self::Approved => "APPROVED",
            Self::EditedAndApproved => "EDITED_AND_APPROVED",
            Self::Rejected => "REJECTED",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "action_type", rename_all = "SCREAMING_SNAKE_CASE")]
pub enum ProposalActionPayload {
    CreateExam {
        course_code_hint: Option<String>,
        exam: Exam,
    },
    CreateActivity {
        activity: Activity,
    },
    CreatePersonalEvent {
        event: PersonalEvent,
    },
    SingleClassOverride {
        course_code_hint: Option<String>,
        section_hint: Option<String>,
        slot_id: Option<Uuid>,
        original_date: NaiveDate,
        kind: InstanceOverrideKind,
    },
    AcademicCalendarRule {
        holiday: Option<Holiday>,
        day_override: Option<CalendarDayOverride>,
    },
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ProposalConflictWarning {
    pub date: NaiveDate,
    pub conflicting_title: String,
    pub conflicting_kind: String,
    pub start_time: NaiveTime,
    pub end_time: NaiveTime,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiProposal {
    pub id: Uuid,
    pub trace_id: Option<Uuid>,
    pub source_type: AiSourceKind,
    pub source_ref: String,
    #[serde(default)]
    pub source_sender: Option<String>,
    pub source_summary: String,
    pub pdf_page_number: Option<u32>,
    pub evidence_quote: Option<String>,
    pub status: ProposalStatus,
    pub action: ProposalActionPayload,
    pub conflicts: Vec<ProposalConflictWarning>,
    pub committed_entity_id: Option<Uuid>,
    pub created_at: DateTime<Utc>,
    pub reviewed_at: Option<DateTime<Utc>>,
}

// ----------------------------------------------------------------------
// Strict LLM extraction JSON DTOs & Schemas
// ----------------------------------------------------------------------
#[derive(Debug, Clone, Deserialize)]
pub struct LlmEmailProposalItem {
    pub category: String, // EXAM | ACTIVITY | PERSONAL_EVENT | CLASS_CANCEL | CLASS_RESCHEDULE | CLASS_MODIFY_LOCATION
    pub title: String,
    pub course_code: Option<String>,
    pub section: Option<String>,
    pub date: String, // YYYY-MM-DD
    pub start_time: Option<String>, // HH:MM
    pub end_time: Option<String>,   // HH:MM
    pub new_date: Option<String>,
    pub new_start_time: Option<String>,
    pub new_end_time: Option<String>,
    pub location: Option<String>,
    pub reason: Option<String>,
    pub evidence_quote: String,
}

#[derive(Debug, Clone, Deserialize)]
pub struct LlmEmailExtractionResponse {
    pub summary: String,
    pub proposals: Vec<LlmEmailProposalItem>,
}

#[derive(Debug, Clone, Deserialize)]
pub struct LlmCalendarRuleItem {
    pub kind: String, // HOLIDAY | HOLIDAY_CANCEL | DAY_SUBSTITUTION
    pub label: String,
    pub start_date: String, // YYYY-MM-DD
    pub end_date: String,   // YYYY-MM-DD
    pub follows_weekday: Option<String>, // MON..SUN
    pub week_override: Option<u32>,
    pub replace_original: Option<bool>,
    pub page_number: u32,
    pub evidence_quote: String,
}

#[derive(Debug, Clone, Deserialize)]
pub struct LlmCalendarPdfExtractionResponse {
    pub summary: String,
    pub rules: Vec<LlmCalendarRuleItem>,
}

pub fn email_extraction_json_schema() -> Value {
    json!({
        "type": "object",
        "properties": {
            "summary": { "type": "string" },
            "proposals": {
                "type": "array",
                "items": {
                    "type": "object",
                    "properties": {
                        "category": { "type": "string" },
                        "title": { "type": "string" },
                        "course_code": { "type": ["string", "null"] },
                        "section": { "type": ["string", "null"] },
                        "date": { "type": "string" },
                        "start_time": { "type": ["string", "null"] },
                        "end_time": { "type": ["string", "null"] },
                        "new_date": { "type": ["string", "null"] },
                        "new_start_time": { "type": ["string", "null"] },
                        "new_end_time": { "type": ["string", "null"] },
                        "location": { "type": ["string", "null"] },
                        "reason": { "type": ["string", "null"] },
                        "evidence_quote": { "type": "string" }
                    },
                    "required": ["category", "title", "date", "evidence_quote"],
                    "additionalProperties": false
                }
            }
        },
        "required": ["summary", "proposals"],
        "additionalProperties": false
    })
}

pub fn calendar_pdf_extraction_json_schema() -> Value {
    json!({
        "type": "object",
        "properties": {
            "summary": { "type": "string" },
            "rules": {
                "type": "array",
                "items": {
                    "type": "object",
                    "properties": {
                        "kind": { "type": "string" },
                        "label": { "type": "string" },
                        "start_date": { "type": "string" },
                        "end_date": { "type": "string" },
                        "follows_weekday": { "type": ["string", "null"] },
                        "week_override": { "type": ["integer", "null"] },
                        "replace_original": { "type": ["boolean", "null"] },
                        "page_number": { "type": "integer" },
                        "evidence_quote": { "type": "string" }
                    },
                    "required": ["kind", "label", "start_date", "end_date", "page_number", "evidence_quote"],
                    "additionalProperties": false
                }
            }
        },
        "required": ["summary", "rules"],
        "additionalProperties": false
    })
}

fn non_empty(opt: Option<&str>) -> Option<&str> {
    opt.map(str::trim).filter(|s| !s.is_empty())
}

pub fn convert_email_item_to_action(
    item: &LlmEmailProposalItem,
    repo: &ScheduleRepository,
    now: DateTime<Utc>,
) -> Result<ProposalActionPayload, AiMailError> {
    let date = parse_date_flex(&item.date)?;
    let cat = item.category.trim().to_ascii_uppercase();
    let course_code = non_empty(item.course_code.as_deref()).map(str::to_string);
    let section = non_empty(item.section.as_deref()).map(str::to_string);
    let location = non_empty(item.location.as_deref()).map(str::to_string);
    let reason = non_empty(item.reason.as_deref()).map(str::to_string);

    let required_time = |value: Option<&str>| {
        parse_time_flex(non_empty(value).ok_or_else(||
            AiMailError::Validation(format!("{} requires explicit times", item.title)))?)
    };
    if matches!(cat.as_str(), "EXAM" | "CLASS_CANCEL" | "CLASS_RESCHEDULE" | "CLASS_MODIFY_LOCATION")
        && course_code.is_none() {
        return Err(AiMailError::Validation("Missing course code".into()));
    }
    match cat.as_str() {
        "EXAM" => {
            let st = required_time(item.start_time.as_deref())?;
            let et = required_time(item.end_time.as_deref())?;
            let course_id = resolve_course_id(repo, course_code.as_deref())?;
            let mut exam = Exam::new(course_id, &item.title, date, st, et, now)?;
            exam.location = location;
            exam.notes = reason;
            Ok(ProposalActionPayload::CreateExam {
                course_code_hint: course_code,
                exam,
            })
        }
        "ACTIVITY" => {
            let (st, et, is_all_day) = match (
                non_empty(item.start_time.as_deref()),
                non_empty(item.end_time.as_deref()),
            ) {
                (Some(s), Some(e)) => (Some(parse_time_flex(s)?), Some(parse_time_flex(e)?), false),
                (None, None) => (None, None, true),
                _ => return Err(AiMailError::Validation("Incomplete time range".into())),
            };
            let activity = Activity {
                id: Uuid::now_v7(),
                semester_id: None,
                title: item.title.clone(),
                location,
                notes: reason,
                color_hex: None,
                start_date: Some(date),
                is_all_day,
                start_time: st,
                end_time: et,
                recurrence: None,
                skip_on_holiday: false,
                allow_cross_semester: false,
                reminders_minutes: vec![30],
                rev: 1,
                updated_at: now,
                deleted_at: None,
            };
            activity.validate()?;
            Ok(ProposalActionPayload::CreateActivity { activity })
        }
        "PERSONAL_EVENT" => {
            let (st, et, is_all_day) = match (
                non_empty(item.start_time.as_deref()),
                non_empty(item.end_time.as_deref()),
            ) {
                (Some(s), Some(e)) => (Some(parse_time_flex(s)?), Some(parse_time_flex(e)?), false),
                (None, None) => (None, None, true),
                _ => return Err(AiMailError::Validation("Incomplete time range".into())),
            };
            let event = PersonalEvent {
                id: Uuid::now_v7(),
                semester_id: None,
                title: item.title.clone(),
                location,
                notes: reason,
                color_hex: None,
                start_date: Some(date),
                is_all_day,
                start_time: st,
                end_time: et,
                recurrence: None,
                skip_on_holiday: false,
                allow_cross_semester: false,
                reminders_minutes: vec![15],
                rev: 1,
                updated_at: now,
                deleted_at: None,
            };
            event.validate()?;
            Ok(ProposalActionPayload::CreatePersonalEvent { event })
        }
        "CLASS_CANCEL" => {
            let slot_id = resolve_slot_id(repo, course_code.as_deref(), section.as_deref(), date)?;
            Ok(ProposalActionPayload::SingleClassOverride {
                course_code_hint: course_code,
                section_hint: section,
                slot_id,
                original_date: date,
                kind: InstanceOverrideKind::Cancel {
                    reason: reason.or_else(|| Some(item.title.clone())),
                },
            })
        }
        "CLASS_RESCHEDULE" => {
            let new_date = parse_date_flex(non_empty(item.new_date.as_deref())
                .ok_or_else(||AiMailError::Validation("Missing rescheduled date".into()))?)?;
            let new_st = required_time(item.new_start_time.as_deref())?;
            let new_et = required_time(item.new_end_time.as_deref())?;
            if new_et <= new_st {
                return Err(AiMailError::Validation("Invalid rescheduled time range".into()));
            }
            let slot_id = resolve_slot_id(repo, course_code.as_deref(), section.as_deref(), date)?;
            Ok(ProposalActionPayload::SingleClassOverride {
                course_code_hint: course_code,
                section_hint: section,
                slot_id,
                original_date: date,
                kind: InstanceOverrideKind::Reschedule {
                    new_date,
                    new_start_time: new_st,
                    new_end_time: new_et,
                    new_location: location,
                    reason,
                },
            })
        }
        "CLASS_MODIFY_LOCATION" => {
            let slot_id = resolve_slot_id(repo, course_code.as_deref(), section.as_deref(), date)?;
            Ok(ProposalActionPayload::SingleClassOverride {
                course_code_hint: course_code,
                section_hint: section,
                slot_id,
                original_date: date,
                kind: InstanceOverrideKind::ModifyLocation {
                    new_location: location.ok_or_else(||AiMailError::Validation("Missing new location".into()))?,
                    notes: reason,
                },
            })
        }
        other => Err(AiMailError::Validation(format!(
            "unsupported proposal category '{other}'"
        ))),
    }
}

pub fn convert_calendar_rule_to_actions(
    rule: &LlmCalendarRuleItem,
    now: DateTime<Utc>,
) -> Result<Vec<(NaiveDate, ProposalActionPayload)>, AiMailError> {
    let start = parse_date_flex(&rule.start_date)?;
    let end = parse_date_flex(&rule.end_date)?;
    let kind_up = rule.kind.trim().to_ascii_uppercase();
    let mut out = Vec::new();

    match kind_up.as_str() {
        "HOLIDAY" => {
            let holiday = Holiday::new(&rule.label, start, end, now)?;
            out.push((
                start,
                ProposalActionPayload::AcademicCalendarRule {
                    holiday: Some(holiday),
                    day_override: None,
                },
            ));
        }
        "HOLIDAY_CANCEL" => {
            let holiday = Holiday::new(&rule.label, start, end, now)?;
            let mut cur = start;
            let mut first = true;
            while cur <= end {
                let ov = CalendarDayOverride {
                    id: Uuid::now_v7(),
                    target_date: cur,
                    semester_id: None,
                    label: Some(rule.label.clone()),
                    kind: DayOverrideKind::HolidayCancel,
                    rev: 1,
                    updated_at: now,
                    deleted_at: None,
                };
                out.push((
                    cur,
                    ProposalActionPayload::AcademicCalendarRule {
                        holiday: if first { Some(holiday.clone()) } else { None },
                        day_override: Some(ov),
                    },
                ));
                first = false;
                cur += chrono::Duration::days(1);
            }
        }
        "DAY_SUBSTITUTION" => {
            let wd = parse_weekday_flex(non_empty(rule.follows_weekday.as_deref()).unwrap_or("WED"))?;
            let ov = CalendarDayOverride {
                id: Uuid::now_v7(),
                target_date: start,
                semester_id: None,
                label: Some(rule.label.clone()),
                kind: DayOverrideKind::DaySubstitution {
                    target_weekday: wd,
                    source_semester_week_override: rule.week_override,
                    replace_original: rule.replace_original.unwrap_or(true),
                },
                rev: 1,
                updated_at: now,
                deleted_at: None,
            };
            out.push((
                start,
                ProposalActionPayload::AcademicCalendarRule {
                    holiday: None,
                    day_override: Some(ov),
                },
            ));
        }
        other => {
            return Err(AiMailError::Validation(format!(
                "unsupported calendar rule kind '{other}'"
            )));
        }
    }
    Ok(out)
}

pub fn compute_proposal_conflicts(
    repo: &ScheduleRepository,
    action: &ProposalActionPayload,
) -> Result<Vec<ProposalConflictWarning>, AiMailError> {
    let check_window: Option<(NaiveDate, NaiveTime, NaiveTime)> = match action {
        ProposalActionPayload::CreateExam { exam, .. } => {
            Some((exam.exam_date, exam.start_time, exam.end_time))
        }
        ProposalActionPayload::CreateActivity { activity } => {
            match (activity.start_date, activity.start_time, activity.end_time) {
                (Some(d), Some(st), Some(et)) if !activity.is_all_day => Some((d, st, et)),
                _ => None,
            }
        }
        ProposalActionPayload::CreatePersonalEvent { event } => {
            match (event.start_date, event.start_time, event.end_time) {
                (Some(d), Some(st), Some(et)) if !event.is_all_day => Some((d, st, et)),
                _ => None,
            }
        }
        ProposalActionPayload::SingleClassOverride {
            kind:
                InstanceOverrideKind::Reschedule {
                    new_date,
                    new_start_time,
                    new_end_time,
                    ..
                },
            ..
        } => Some((*new_date, *new_start_time, *new_end_time)),
        _ => None,
    };

    let Some((date, st, et)) = check_window else {
        return Ok(Vec::new());
    };
    let last = if et < st && et != NaiveTime::MIN {
        date.succ_opt().unwrap_or(date)
    } else {
        date
    };
    let days = repo.evaluate_range(date, last, &EvalOptions::default())?;
    let mut conflicts = Vec::new();
    for day in days {
        let start = if day.date == date { st } else { NaiveTime::MIN };
        let end = if day.date == date && et < st {
            NaiveTime::from_hms_opt(23, 59, 59).unwrap()
        } else {
            et
        };
        for it in detect_time_conflicts(&day, start, end) {
            conflicts.push(ProposalConflictWarning {
                date: day.date,
                conflicting_title: it.title,
                conflicting_kind: format!("{:?}", it.kind),
                start_time: it.start_time,
                end_time: it.end_time,
            });
        }
    }
    Ok(conflicts)
}

pub fn insert_proposal(conn: &Connection, p: &AiProposal) -> Result<(), AiMailError> {
    conn.execute(
        r#"
        INSERT INTO ai_proposals (
            id, trace_id, source_type, source_ref, source_summary,
            pdf_page_number, evidence_quote, status, action_json,
            conflicts_json, committed_entity_id, created_at, reviewed_at
        ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13)
        "#,
        params![
            p.id.to_string(),
            p.trace_id.map(|u| u.to_string()),
            p.source_type.as_str(),
            p.source_ref,
            p.source_summary,
            p.pdf_page_number.map(|n| n as i64),
            p.evidence_quote,
            p.status.as_str(),
            serde_json::to_string(&p.action)?,
            serde_json::to_string(&p.conflicts)?,
            p.committed_entity_id.map(|u| u.to_string()),
            p.created_at.to_rfc3339(),
            p.reviewed_at.map(|d| d.to_rfc3339()),
        ],
    )?;
    Ok(())
}

pub fn list_proposals(
    conn: &Connection,
    status_filter: Option<&str>,
) -> Result<Vec<AiProposal>, AiMailError> {
    let mut stmt = conn.prepare(
        r#"
        SELECT p.id, p.trace_id, p.source_type, p.source_ref, p.source_summary,
               p.pdf_page_number, p.evidence_quote, p.status, p.action_json,
               p.conflicts_json, p.committed_entity_id, p.created_at, p.reviewed_at,
               (SELECT m.sender FROM mail_processed_messages m WHERE m.trace_id = p.trace_id LIMIT 1),
               (SELECT l.source_ref FROM ai_invocation_logs l WHERE l.trace_id = p.trace_id LIMIT 1)
        FROM active_ai_proposals p
        WHERE (?1 IS NULL OR p.status = ?1)
        ORDER BY p.created_at DESC
        "#,
    )?;
    let rows = stmt
        .query_map(params![status_filter.filter(|s| !s.trim().is_empty())], read_proposal_tuple)?
        .collect::<rusqlite::Result<Vec<_>>>()?;
    rows.into_iter().map(proposal_from_tuple).collect()
}

pub fn get_proposal(conn: &Connection, id: Uuid) -> Result<Option<AiProposal>, AiMailError> {
    let row = conn
        .query_row(
            r#"
            SELECT p.id, p.trace_id, p.source_type, p.source_ref, p.source_summary,
                   p.pdf_page_number, p.evidence_quote, p.status, p.action_json,
                   p.conflicts_json, p.committed_entity_id, p.created_at, p.reviewed_at,
                   (SELECT m.sender FROM mail_processed_messages m WHERE m.trace_id = p.trace_id LIMIT 1),
                   (SELECT l.source_ref FROM ai_invocation_logs l WHERE l.trace_id = p.trace_id LIMIT 1)
            FROM active_ai_proposals p WHERE p.id = ?1
            "#,
            params![id.to_string()],
            read_proposal_tuple,
        )
        .optional()?;
    row.map(proposal_from_tuple).transpose()
}

/// Commits an approved (optionally edited) proposal into the formal `AuthoritySyncEngine`.
pub fn commit_proposal_to_authority(
    ai_conn: &Connection,
    proposal_id: Uuid,
    edited_action: Option<ProposalActionPayload>,
    authority: &AuthoritySyncEngine,
    now: DateTime<Utc>,
) -> Result<AiProposal, AiMailError> {
    let mut proposal = get_proposal(ai_conn, proposal_id)?
        .ok_or_else(|| AiMailError::NotFound(format!("proposal {proposal_id}")))?;
    if proposal.status != ProposalStatus::Pending {
        return Err(AiMailError::Validation(format!(
            "proposal {proposal_id} already reviewed ({:?})",
            proposal.status
        )));
    }

    let status = if let Some(new_action) = edited_action {
        proposal.action = new_action;
        ProposalStatus::EditedAndApproved
    } else {
        ProposalStatus::Approved
    };

    let committed_id = match &proposal.action {
        ProposalActionPayload::CreateExam { exam, .. } => {
            authority.upsert_authoritative(
                EntityKind::Exam,
                exam.id,
                &serde_json::to_string(exam)?,
                now,
            )?;
            exam.id
        }
        ProposalActionPayload::CreateActivity { activity } => {
            authority.upsert_authoritative(
                EntityKind::Activity,
                activity.id,
                &serde_json::to_string(activity)?,
                now,
            )?;
            activity.id
        }
        ProposalActionPayload::CreatePersonalEvent { event } => {
            authority.upsert_authoritative(
                EntityKind::PersonalEvent,
                event.id,
                &serde_json::to_string(event)?,
                now,
            )?;
            event.id
        }
        ProposalActionPayload::SingleClassOverride {
            slot_id,
            original_date,
            kind,
            ..
        } => {
            let sid = slot_id.ok_or_else(|| {
                AiMailError::Validation(
                    "SingleClassOverride requires resolved slot_id before approval".into(),
                )
            })?;
            let ov = CourseInstanceOverride {
                id: Uuid::now_v7(),
                slot_id: sid,
                original_date: *original_date,
                kind: kind.clone(),
                rev: 1,
                updated_at: now,
                deleted_at: None,
            };
            authority.upsert_authoritative(
                EntityKind::CourseInstanceOverride,
                ov.id,
                &serde_json::to_string(&ov)?,
                now,
            )?;
            ov.id
        }
        ProposalActionPayload::AcademicCalendarRule {
            holiday,
            day_override,
        } => {
            let mut last_id = None;
            if let Some(h) = holiday {
                authority.upsert_authoritative(
                    EntityKind::Holiday,
                    h.id,
                    &serde_json::to_string(h)?,
                    now,
                )?;
                last_id = Some(h.id);
            }
            if let Some(ov) = day_override {
                authority.upsert_authoritative(
                    EntityKind::CalendarDayOverride,
                    ov.id,
                    &serde_json::to_string(ov)?,
                    now,
                )?;
                last_id = Some(ov.id);
            }
            last_id.ok_or_else(|| {
                AiMailError::Validation("AcademicCalendarRule has neither holiday nor day_override".into())
            })?
        }
    };

    proposal.status = status;
    proposal.committed_entity_id = Some(committed_id);
    proposal.reviewed_at = Some(now);

    ai_conn.execute(
        r#"
        UPDATE ai_proposals
        SET status = ?1, action_json = ?2, committed_entity_id = ?3, reviewed_at = ?4
        WHERE id = ?5
        "#,
        params![
            proposal.status.as_str(),
            serde_json::to_string(&proposal.action)?,
            committed_id.to_string(),
            now.to_rfc3339(),
            proposal.id.to_string(),
        ],
    )?;

    Ok(proposal)
}

pub fn reject_proposal(
    ai_conn: &Connection,
    proposal_id: Uuid,
    now: DateTime<Utc>,
) -> Result<AiProposal, AiMailError> {
    let mut proposal = get_proposal(ai_conn, proposal_id)?
        .ok_or_else(|| AiMailError::NotFound(format!("proposal {proposal_id}")))?;
    if proposal.status != ProposalStatus::Pending {
        return Err(AiMailError::Validation(format!(
            "proposal {proposal_id} already reviewed ({:?})",
            proposal.status
        )));
    }
    proposal.status = ProposalStatus::Rejected;
    proposal.reviewed_at = Some(now);
    ai_conn.execute(
        "UPDATE ai_proposals SET status = 'REJECTED', reviewed_at = ?1 WHERE id = ?2",
        params![now.to_rfc3339(), proposal_id.to_string()],
    )?;
    Ok(proposal)
}

fn resolve_course_id(
    repo: &ScheduleRepository,
    course_code_hint: Option<&str>,
) -> Result<Option<Uuid>, AiMailError> {
    let Some(hint) = course_code_hint.map(str::trim).filter(|s| !s.is_empty()) else {
        return Ok(None);
    };
    let norm = hint.replace(' ', "").to_ascii_uppercase();
    for c in repo.list_courses(None)? {
        if c.code.replace(' ', "").to_ascii_uppercase() == norm {
            return Ok(Some(c.id));
        }
    }
    Ok(None)
}

fn resolve_slot_id(
    repo: &ScheduleRepository,
    course_code_hint: Option<&str>,
    section_hint: Option<&str>,
    original_date: NaiveDate,
) -> Result<Option<Uuid>, AiMailError> {
    use chrono::Datelike;
    let Some(cid) = resolve_course_id(repo, course_code_hint)? else {
        return Ok(None);
    };
    let courses = repo.list_courses(None)?;
    let Some(course) = courses.into_iter().find(|c| c.id == cid) else {
        return Ok(None);
    };
    let wd = original_date.weekday();
    let matching: Vec<_> = course
        .slots
        .into_iter()
        .filter(|s| s.weekdays.contains(&wd))
        .filter(|s| match section_hint {
            Some(sec) if !sec.trim().is_empty() => {
                s.section.as_deref().map(|x| x.eq_ignore_ascii_case(sec.trim())).unwrap_or(false)
            }
            _ => true,
        })
        .collect();
    if matching.len() == 1 {
        Ok(Some(matching[0].id))
    } else {
        Ok(None)
    }
}

fn parse_date_flex(s: &str) -> Result<NaiveDate, AiMailError> {
    NaiveDate::parse_from_str(s.trim(), "%Y-%m-%d")
        .or_else(|_| NaiveDate::parse_from_str(s.trim(), "%d/%m/%Y"))
        .map_err(|e| AiMailError::Validation(format!("invalid date '{s}': {e}")))
}

fn parse_time_flex(s: &str) -> Result<NaiveTime, AiMailError> {
    NaiveTime::parse_from_str(s.trim(), "%H:%M")
        .or_else(|_| NaiveTime::parse_from_str(s.trim(), "%H:%M:%S"))
        .map_err(|e| AiMailError::Validation(format!("invalid time '{s}': {e}")))
}

fn parse_weekday_flex(s: &str) -> Result<Weekday, AiMailError> {
    match s.trim().to_ascii_uppercase().as_str() {
        "MON" | "MONDAY" | "MO" | "周一" | "星期一" => Ok(Weekday::Mon),
        "TUE" | "TUESDAY" | "TU" | "周二" | "星期二" => Ok(Weekday::Tue),
        "WED" | "WEDNESDAY" | "WE" | "周三" | "星期三" => Ok(Weekday::Wed),
        "THU" | "THURSDAY" | "TH" | "周四" | "星期四" => Ok(Weekday::Thu),
        "FRI" | "FRIDAY" | "FR" | "周五" | "星期五" => Ok(Weekday::Fri),
        "SAT" | "SATURDAY" | "SA" | "周六" | "星期六" => Ok(Weekday::Sat),
        "SUN" | "SUNDAY" | "SU" | "周日" | "星期日" => Ok(Weekday::Sun),
        other => Err(AiMailError::Validation(format!("invalid weekday '{other}'"))),
    }
}

#[allow(clippy::type_complexity)]
type ProposalTuple = (
    String,
    Option<String>,
    String,
    String,
    String,
    Option<i64>,
    Option<String>,
    String,
    String,
    String,
    Option<String>,
    String,
    Option<String>,
    Option<String>,
    Option<String>,
);

fn read_proposal_tuple(r: &rusqlite::Row<'_>) -> rusqlite::Result<ProposalTuple> {
    Ok((
        r.get(0)?,
        r.get(1)?,
        r.get(2)?,
        r.get(3)?,
        r.get(4)?,
        r.get(5)?,
        r.get(6)?,
        r.get(7)?,
        r.get(8)?,
        r.get(9)?,
        r.get(10)?,
        r.get(11)?,
        r.get(12)?,
        r.get(13)?,
        r.get(14)?,
    ))
}

fn resolve_sender_from_invocation_ref(inv_ref: &str, subject: &str) -> Option<String> {
    let suffix = format!(": {subject}");
    if !subject.is_empty() {
        if let Some(prefix) = inv_ref.strip_suffix(&suffix) {
            let trimmed = prefix.trim();
            if !trimmed.is_empty() {
                return Some(trimmed.to_string());
            }
        }
    }
    inv_ref
        .split_once(": ")
        .map(|(sender, _)| sender.trim())
        .filter(|s| !s.is_empty())
        .map(str::to_string)
}

fn proposal_from_tuple(t: ProposalTuple) -> Result<AiProposal, AiMailError> {
    let (
        id_s,
        tid_s,
        st_s,
        sref,
        ssum,
        pg,
        quote,
        stat_s,
        act_json,
        conf_json,
        cid_s,
        ca_s,
        ra_s,
        mail_sender,
        inv_source_ref,
    ) = t;
    let source_type = match st_s.as_str() {
        "ACADEMIC_CALENDAR_PDF" => AiSourceKind::AcademicCalendarPdf,
        _ => AiSourceKind::Email,
    };
    let source_sender = match source_type {
        AiSourceKind::Email => non_empty(mail_sender.as_deref())
            .map(str::to_string)
            .or_else(|| {
                inv_source_ref
                    .as_deref()
                    .and_then(|r| resolve_sender_from_invocation_ref(r, &sref))
            }),
        AiSourceKind::AcademicCalendarPdf => None,
    };
    let status = match stat_s.as_str() {
        "APPROVED" => ProposalStatus::Approved,
        "EDITED_AND_APPROVED" => ProposalStatus::EditedAndApproved,
        "REJECTED" => ProposalStatus::Rejected,
        _ => ProposalStatus::Pending,
    };
    let parse_u = |s: &str| {
        Uuid::parse_str(s).map_err(|e| AiMailError::Validation(format!("invalid uuid '{s}': {e}")))
    };
    let parse_dt = |s: &str| {
        DateTime::parse_from_rfc3339(s)
            .map(|dt| dt.with_timezone(&Utc))
            .map_err(|e| AiMailError::Validation(format!("invalid datetime '{s}': {e}")))
    };
    Ok(AiProposal {
        id: parse_u(&id_s)?,
        trace_id: tid_s.as_deref().map(parse_u).transpose()?,
        source_type,
        source_ref: sref,
        source_sender,
        source_summary: ssum,
        pdf_page_number: pg.map(|n| n as u32),
        evidence_quote: quote,
        status,
        action: serde_json::from_str(&act_json)?,
        conflicts: serde_json::from_str(&conf_json)?,
        committed_entity_id: cid_s.as_deref().map(parse_u).transpose()?,
        created_at: parse_dt(&ca_s)?,
        reviewed_at: ra_s.as_deref().map(parse_dt).transpose()?,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn convert_email_item_treats_empty_strings_as_none() {
        let repo = ScheduleRepository::open_in_memory().unwrap();
        let now = Utc::now();

        let exam_item = LlmEmailProposalItem {
            category: "EXAM".into(),
            title: "Quiz 1".into(),
            course_code: Some("".into()),
            section: Some("  ".into()),
            date: "2026-10-20".into(),
            start_time: Some("".into()),
            end_time: Some("   ".into()),
            new_date: Some("".into()),
            new_start_time: Some("".into()),
            new_end_time: Some("".into()),
            location: Some("".into()),
            reason: Some("".into()),
            evidence_quote: "Quiz 1 on 2026-10-20".into(),
        };
        assert!(convert_email_item_to_action(&exam_item, &repo, now).is_err());
        let mut without_times = exam_item;
        without_times.course_code = Some("COMP 2011".into());
        assert!(convert_email_item_to_action(&without_times, &repo, now).is_err());

        let act_item = LlmEmailProposalItem {
            category: "ACTIVITY".into(),
            title: "Open Day".into(),
            course_code: Some("".into()),
            section: None,
            date: "2026-11-01".into(),
            start_time: Some("".into()),
            end_time: Some("".into()),
            new_date: None,
            new_start_time: None,
            new_end_time: None,
            location: Some("".into()),
            reason: Some("".into()),
            evidence_quote: "Open Day 2026-11-01".into(),
        };
        let act_action = convert_email_item_to_action(&act_item, &repo, now).unwrap();
        match act_action {
            ProposalActionPayload::CreateActivity { activity } => {
                assert!(activity.is_all_day);
                assert_eq!(activity.start_time, None);
                assert_eq!(activity.end_time, None);
                assert_eq!(activity.location, None);
                assert_eq!(activity.notes, None);
            }
            _ => panic!("expected CreateActivity"),
        }
    }

    #[test]
    fn resolve_sender_from_invocation_ref_parses_sender_prefix() {
        assert_eq!(
            resolve_sender_from_invocation_ref("prof@ust.hk: Midterm: Details", "Midterm: Details"),
            Some("prof@ust.hk".into())
        );
        assert_eq!(
            resolve_sender_from_invocation_ref("prof@ust.hk: Notice", "Other"),
            Some("prof@ust.hk".into())
        );
    }
}
