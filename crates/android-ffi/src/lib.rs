use std::collections::HashSet;
use std::str::FromStr;
use std::sync::{Arc, Mutex};
mod sharing;
pub use sharing::{FfiDisplayDevice, FfiDisplayShare};
use std::time::Duration;

use chrono::{DateTime, FixedOffset, NaiveDate, NaiveTime, TimeZone, Utc, Weekday};
use schedule_core::{
    Activity, BannerKind, Course, CourseInstanceOverride, EvalOptions, Exam,
    ExceptionAction, GhostReason, HkustSisParser, InstanceOverrideKind, PersonalEvent,
    RecurrenceEnd, RecurrenceException, RecurrenceFrequency, RecurrenceOwnerKind, RecurrenceRule,
    ScheduleRepository, Semester, ShortMonthStrategy, SisScheduleParser, TimelineItemKind,
    WeekParity,
};
use sync_engine::{
    discover_lan_peers as sync_discover_lan_peers, get_meta, set_meta, EntityKind,
    LanSyncHttpClient, OpApplyStatus, PairRequest, ReplicaSyncEngine, SyncError,
};
use thiserror::Error;
use uuid::Uuid;

uniffi::setup_scaffolding!();

const META_ENDPOINT: &str = "lan_endpoint";
const META_DEVICE_NAME: &str = "lan_device_name";
const META_DEVICE_TOKEN: &str = "lan_device_token";
const META_CERT_FP: &str = "lan_cert_fingerprint_sha256";
const META_SERVER_ID: &str = "lan_server_device_id";
const META_LAST_SYNCED_AT: &str = "lan_last_synced_at";
const META_LAST_SYNC_ERROR: &str = "lan_last_sync_error";
const META_CONFLICTS: &str = "lan_pending_conflicts";
const META_ORIGIN: &str = "replica_origin_id";

#[derive(Debug, Error, uniffi::Error)]
pub enum FfiError {
    #[error("{msg}")]
    InvalidInput { msg: String },
    #[error("{msg}")]
    Validation { msg: String },
    #[error("{msg}")]
    NotFound { msg: String },
    #[error("{msg}")]
    Database { msg: String },
    #[error("{msg}")]
    Network { msg: String },
    #[error("{msg}")]
    Unauthorized { msg: String },
    #[error("{msg}")]
    Core { msg: String },
}

impl From<SyncError> for FfiError {
    fn from(err: SyncError) -> Self {
        match err {
            SyncError::Unauthorized => Self::Unauthorized {
                msg: err.to_string(),
            },
            SyncError::NotFound(m) => Self::NotFound { msg: m },
            SyncError::Database(e) => Self::Database { msg: e.to_string() },
            SyncError::CertificatePinMismatch { .. } | SyncError::PairingProofMismatch =>
                Self::Network { msg: "certificate".into() },
            SyncError::WrongService => Self::Network { msg: "service".into() },
            SyncError::RateLimited => Self::Network { msg: "limited".into() },
            SyncError::InvalidEndpoint(_) => Self::InvalidInput { msg: "address".into() },
            SyncError::Http(e) => Self::Network {
                msg: if e.is_timeout() { "timeout" }
                    else if e.is_status() || e.is_decode() { "service" }
                    else { "unreachable" }.into(),
            },
            SyncError::Core(schedule_core::CoreError::Validation(m)) => {
                Self::Validation { msg: m }
            }
            SyncError::Core(schedule_core::CoreError::NotFound(m)) => Self::NotFound { msg: m },
            other => Self::Core {
                msg: other.to_string(),
            },
        }
    }
}

impl From<schedule_core::CoreError> for FfiError {
    fn from(err: schedule_core::CoreError) -> Self {
        match err {
            schedule_core::CoreError::Validation(m) => Self::Validation { msg: m },
            schedule_core::CoreError::NotFound(m) => Self::NotFound { msg: m },
            schedule_core::CoreError::Database(e) => Self::Database { msg: e.to_string() },
            other => Self::Core {
                msg: other.to_string(),
            },
        }
    }
}

// ----------------------------------------------------------------------
// Existing smoke exports (preserved for backward compatibility)
// ----------------------------------------------------------------------
#[uniffi::export]
pub fn scheduler_core_version() -> String {
    schedule_core::CORE_VERSION.to_string()
}

#[uniffi::export]
pub fn preview_hkust_sis(
    raw_text: String,
    semester_name: String,
    semester_start_iso: String,
    semester_end_iso: String,
) -> Result<String, FfiError> {
    let start = parse_date(&semester_start_iso, "semester_start_iso")?;
    let end = parse_date(&semester_end_iso, "semester_end_iso")?;
    let semester = Semester::new(semester_name, start, end)?;
    let preview = HkustSisParser.parse(&raw_text, &semester)?;
    serde_json::to_string_pretty(&preview).map_err(|e| FfiError::Core { msg: e.to_string() })
}

#[uniffi::export]
pub fn normalize_sync_endpoint(raw: String) -> Result<String, FfiError> {
    sync_engine::parse_manual_endpoint(&raw)
        .map(|ep| ep.base_url)
        .map_err(|e| FfiError::InvalidInput { msg: e.to_string() })
}

#[derive(serde::Deserialize, uniffi::Record)]
pub struct FfiPairingTicket {
    pub code: String,
    pub endpoints: Vec<String>,
    pub fp: String,
}

fn valid_digits(s: &str) -> bool {
    s.len() == 6 && s.bytes().all(|b| b.is_ascii_digit())
}

fn valid_pin(s: &str) -> bool {
    s.len() == 64 && s.bytes().all(|b| b.is_ascii_hexdigit())
}

#[uniffi::export]
pub fn parse_pairing_ticket(raw: String) -> Result<FfiPairingTicket, FfiError> {
    let invalid = || FfiError::InvalidInput { msg: "Invalid Windows pairing QR".into() };
    if raw.len() > 8192 { return Err(invalid()); }
    let qr: serde_json::Value = serde_json::from_str(&raw).map_err(|_| invalid())?;
    if qr.get("role").is_some_and(|role| role != "sync") { return Err(invalid()); }
    let mut ticket: FfiPairingTicket = serde_json::from_str(&raw).map_err(|_| invalid())?;
    if !valid_digits(&ticket.code) || !valid_pin(&ticket.fp) { return Err(invalid()); }
    ticket.endpoints = ticket.endpoints.iter().filter_map(|s| {
        let addr = s.parse::<std::net::SocketAddr>().ok()?;
        let ip = addr.ip();
        (addr.port() > 0 && !ip.is_loopback() && !ip.is_unspecified() && !ip.is_multicast())
            .then(|| addr.to_string())
    }).take(16).collect();
    if ticket.endpoints.is_empty() { return Err(invalid()); }
    Ok(ticket)
}

// ----------------------------------------------------------------------
// Typed UniFFI Records (mirroring schedule-core & sync-engine semantics)
// ----------------------------------------------------------------------
#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiSemester {
    pub id: String,
    pub name: String,
    pub start_date_iso: String,
    pub end_date_iso: String,
    pub week_start_day: String,
    pub total_teaching_weeks: u32,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiCourseSlotSummary {
    pub id: String,
    pub course_id: String,
    pub section: Option<String>,
    pub component: String,
    pub weekdays: Vec<String>,
    pub start_time: String,
    pub end_time: String,
    pub start_date_iso: Option<String>,
    pub end_date_iso: Option<String>,
    pub location: Option<String>,
    pub week_parity: String,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiCourseSummary {
    pub id: String,
    pub semester_id: String,
    pub code: String,
    pub title: String,
    pub instructor: Option<String>,
    pub color_hex: Option<String>,
    pub reminders_minutes: Vec<i32>,
    pub slots: Vec<FfiCourseSlotSummary>,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiBanner {
    pub kind: String,
    pub label: String,
    pub source_id: String,
    pub target_weekday: Option<String>,
    pub week_override: Option<u32>,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiAllDayItem {
    pub kind: String,
    pub entity_id: String,
    pub semester_id: Option<String>,
    pub teaching_week: Option<u32>,
    pub title: String,
    pub location: Option<String>,
    pub notes: Option<String>,
    pub color_hex: Option<String>,
    pub date_iso: String,
    pub original_date_iso: String,
    pub is_modified: bool,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiTimelineItem {
    pub kind: String,
    pub entity_id: String,
    pub slot_id: Option<String>,
    pub course_id: Option<String>,
    pub course_code: Option<String>,
    pub semester_id: Option<String>,
    pub teaching_week: Option<u32>,
    pub title: String,
    pub subtitle: Option<String>,
    pub date_iso: String,
    pub original_date_iso: String,
    pub start_time: String,
    pub end_time: String,
    pub start_minutes: u32,
    pub end_minutes: u32,
    pub location: Option<String>,
    pub notes: Option<String>,
    pub color_hex: Option<String>,
    pub is_ghost: bool,
    pub ghost_kind: Option<String>,
    pub ghost_detail: Option<String>,
    pub is_moved_in: bool,
    pub moved_from_date_iso: Option<String>,
    pub substituted_from_weekday: Option<String>,
    pub is_modified: bool,
    pub lane_index: u32,
    pub total_lanes: u32,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiCanvasDeadline {
    pub id: String,
    pub ics_uid: String,
    pub title: String,
    pub course_tag: Option<String>,
    pub due_at_utc_rfc3339: String,
    pub due_local_date_iso: String,
    pub is_all_day: bool,
    pub description: Option<String>,
    pub source_url: Option<String>,
    pub is_completed: bool,
    pub reminders_minutes: Vec<i32>,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiEvaluatedDay {
    pub date_iso: String,
    pub teaching_week: Option<u32>,
    pub busy_minutes: u32,
    pub has_course: bool,
    pub has_exam: bool,
    pub has_ddl: bool,
    pub has_activity_or_personal: bool,
    pub banners: Vec<FfiBanner>,
    pub all_day_items: Vec<FfiAllDayItem>,
    pub timeline_items: Vec<FfiTimelineItem>,
    pub deadlines: Vec<FfiCanvasDeadline>,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiL2UpsertRequest {
    pub id: Option<String>,
    pub semester_id: Option<String>,
    pub title: String,
    pub location: Option<String>,
    pub notes: Option<String>,
    pub color_hex: Option<String>,
    pub start_date_iso: Option<String>,
    pub is_all_day: bool,
    pub start_time: Option<String>,
    pub end_time: Option<String>,
    /// NONE | DAILY | WEEKLY | ODD_WEEK | EVEN_WEEK | MONTHLY_DAY | MONTHLY_WEEKDAY
    pub recurrence_kind: String,
    pub interval: u32,
    pub weekdays: Vec<String>,
    pub day_of_month: Option<u32>,
    pub ordinal: Option<i32>,
    /// NEVER | UNTIL | COUNT
    pub end_kind: String,
    pub until_date_iso: Option<String>,
    pub count: Option<u32>,
    pub skip_on_holiday: bool,
    pub allow_cross_semester: bool,
    pub reminders_minutes: Vec<i32>,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiExamUpsertRequest {
    pub id: Option<String>,
    pub course_id: Option<String>,
    pub title: String,
    pub exam_kind: Option<String>,
    pub exam_date_iso: String,
    pub start_time: String,
    pub end_time: String,
    pub location: Option<String>,
    pub seat: Option<String>,
    pub notes: Option<String>,
    pub reminders_minutes: Vec<i32>,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiInstanceOverrideRequest {
    pub id: Option<String>,
    pub slot_id: String,
    pub original_date_iso: String,
    /// CANCEL | RESCHEDULE | MODIFY_LOCATION
    pub override_kind: String,
    pub reason: Option<String>,
    pub new_date_iso: Option<String>,
    pub new_start_time: Option<String>,
    pub new_end_time: Option<String>,
    pub new_location: Option<String>,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiAdjustment {
    pub id: String,
    pub entity_kind: String,
    pub kind: String,
    pub title: String,
    pub original_date_iso: String,
    pub target_date_iso: Option<String>,
    pub instance: Option<FfiInstanceOverrideRequest>,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiDueReminder {
    pub trigger_epoch_millis: i64,
    pub notification_id: i32,
    pub key: String,
    pub kind: String,
    pub entity_id: String,
    pub title: String,
    pub body: String,
    pub occurrence_date_iso: String,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiDiscoveredPeer {
    pub instance_name: String,
    pub host_name: String,
    pub addresses: Vec<String>,
    pub port: u32,
    pub server_device_id: Option<String>,
    pub cert_fingerprint_prefix: Option<String>,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiSyncStatus {
    pub is_paired: bool,
    pub device_id: String,
    pub device_name: String,
    pub endpoint: Option<String>,
    pub server_device_id: Option<String>,
    pub cert_fingerprint_prefix: Option<String>,
    pub pending_ops_count: u32,
    pub pending_conflicts: u32,
    pub last_cursor: i64,
    pub last_synced_at_rfc3339: Option<String>,
    pub last_error: Option<String>,
}

#[derive(Debug, Clone, uniffi::Record)]
pub struct FfiSyncOutcome {
    pub applied_ops: u32,
    pub auto_merged_ops: u32,
    pub queued_conflicts: u32,
    pub received_changes: u32,
    pub new_cursor: i64,
    pub pending_conflicts_on_windows: u32,
}

// ----------------------------------------------------------------------
// Stateful UniFFI Engine Object
// ----------------------------------------------------------------------
#[derive(uniffi::Object)]
pub struct AndroidScheduleEngine {
    engine: Arc<Mutex<ReplicaSyncEngine>>,
    sharing: Mutex<Option<Arc<sharing::Session>>>,
    network: Mutex<()>,
    rt: tokio::runtime::Runtime,
}

#[uniffi::export]
impl AndroidScheduleEngine {
    #[uniffi::constructor]
    pub fn open(db_path: String, device_id: String) -> Result<Self, FfiError> {
        let repo = ScheduleRepository::open_path(&db_path)?;
        let engine = ReplicaSyncEngine::new(device_id, repo)?;
        let rt = tokio::runtime::Builder::new_multi_thread()
            .worker_threads(2)
            .enable_all()
            .build()
            .map_err(|e| FfiError::Core { msg: e.to_string() })?;
        Ok(Self {
            engine: Arc::new(Mutex::new(engine)),
            sharing: Mutex::new(None),
            network: Mutex::new(()),
            rt,
        })
    }

    #[uniffi::constructor]
    pub fn open_in_memory(device_id: String) -> Result<Self, FfiError> {
        let repo = ScheduleRepository::open_in_memory()?;
        let engine = ReplicaSyncEngine::new(device_id, repo)?;
        let rt = tokio::runtime::Builder::new_multi_thread().worker_threads(2)
            .enable_all()
            .build()
            .map_err(|e| FfiError::Core { msg: e.to_string() })?;
        Ok(Self {
            engine: Arc::new(Mutex::new(engine)),
            sharing: Mutex::new(None),
            network: Mutex::new(()),
            rt,
        })
    }

    pub fn evaluate_range(
        &self,
        start_iso: String,
        end_iso: String,
        include_ghosts: bool,
    ) -> Result<Vec<FfiEvaluatedDay>, FfiError> {
        let start = parse_date(&start_iso, "start_iso")?;
        let end = parse_date(&end_iso, "end_iso")?;
        let guard = self.lock_engine()?;
        let semesters = guard.repo().list_semesters()?;
        let opts = EvalOptions {
            include_ghost_items: include_ghosts,
            include_ghosts_in_lanes: false,
        };
        let days = guard.repo().evaluate_range(start, end, &opts)?;

        Ok(days
            .into_iter()
            .map(|d| {
                let teaching_week = d
                    .timeline_items
                    .iter()
                    .find_map(|x| x.teaching_week)
                    .or_else(|| semesters.iter().find_map(|s| s.week_index_for_date(d.date)));

                let busy_minutes: u32 = d
                    .timeline_items
                    .iter()
                    .filter(|it| !it.is_ghost)
                    .map(|it| {
                        let s = time_to_minutes(it.start_time);
                        let e = if it.ends_at_midnight { 1440 } else { time_to_minutes(it.end_time) };
                        e.saturating_sub(s)
                    })
                    .sum();

                let has_course = d
                    .timeline_items
                    .iter()
                    .any(|it| !it.is_ghost && it.kind == TimelineItemKind::Course);
                let has_exam = d
                    .timeline_items
                    .iter()
                    .any(|it| !it.is_ghost && it.kind == TimelineItemKind::Exam);
                let has_ddl = d.deadlines.iter().any(|dl| !dl.is_completed);
                let has_activity_or_personal = d.timeline_items.iter().any(|it| {
                    !it.is_ghost
                        && matches!(
                            it.kind,
                            TimelineItemKind::Activity | TimelineItemKind::PersonalEvent
                        )
                }) || !d.all_day_items.is_empty();

                let banners = d
                    .banners
                    .into_iter()
                    .map(|b| FfiBanner {
                        kind: match b.kind {
                            BannerKind::Holiday => "HOLIDAY",
                            BannerKind::HolidayCancel => "HOLIDAY_CANCEL",
                            BannerKind::DaySubstitution => "DAY_SUBSTITUTION",
                        }
                        .to_string(),
                        label: b.label,
                        source_id: b.source_id.to_string(),
                        target_weekday: b.target_weekday.map(weekday_to_str),
                        week_override: b.week_override,
                    })
                    .collect();

                let all_day_items = d
                    .all_day_items
                    .into_iter()
                    .map(|a| FfiAllDayItem {
                        kind: timeline_kind_to_str(a.kind),
                        entity_id: a.entity_id.to_string(),
                        semester_id: a.semester_id.map(|u| u.to_string()),
                        teaching_week: a.teaching_week,
                        title: a.title,
                        location: a.location,
                        notes: a.notes,
                        color_hex: a.color_hex,
                        date_iso: a.date.format("%Y-%m-%d").to_string(),
                        original_date_iso: a.original_date.format("%Y-%m-%d").to_string(),
                        is_modified: a.is_modified,
                    })
                    .collect();

                let timeline_items = d
                    .timeline_items
                    .into_iter()
                    .map(|it| {
                        let (ghost_kind, ghost_detail) = match it.ghost_reason {
                            Some(GhostReason::HolidayCancelled { label }) => {
                                (Some("HOLIDAY_CANCELLED".to_string()), label)
                            }
                            Some(GhostReason::SubstitutedOut { target_weekday }) => (
                                Some("SUBSTITUTED_OUT".to_string()),
                                Some(weekday_to_str(target_weekday)),
                            ),
                            Some(GhostReason::Cancelled { reason }) => {
                                (Some("CANCELLED".to_string()), reason)
                            }
                            Some(GhostReason::MovedOut { new_date, reason }) => (
                                Some("MOVED_OUT".to_string()),
                                Some(match reason {
                                    Some(r) if !r.trim().is_empty() => {
                                        format!("{}|{r}", new_date.format("%m/%d"))
                                    }
                                    _ => new_date.format("%m/%d").to_string(),
                                }),
                            ),
                            None => (None, None),
                        };
                        FfiTimelineItem {
                            kind: timeline_kind_to_str(it.kind),
                            entity_id: it.entity_id.to_string(),
                            slot_id: it.slot_id.map(|u| u.to_string()),
                            course_id: it.course_id.map(|u| u.to_string()),
                            course_code: it.course_code,
                            semester_id: it.semester_id.map(|u| u.to_string()),
                            teaching_week: it.teaching_week,
                            title: it.title,
                            subtitle: it.subtitle,
                            date_iso: it.date.format("%Y-%m-%d").to_string(),
                            original_date_iso: it.original_date.format("%Y-%m-%d").to_string(),
                            start_time: it.start_time.format("%H:%M").to_string(),
                            end_time: if it.ends_at_midnight { "24:00".into() } else { it.end_time.format("%H:%M").to_string() },
                            start_minutes: time_to_minutes(it.start_time),
                            end_minutes: if it.ends_at_midnight { 1440 } else { time_to_minutes(it.end_time) },
                            location: it.location,
                            notes: it.notes,
                            color_hex: it.color_hex,
                            is_ghost: it.is_ghost,
                            ghost_kind,
                            ghost_detail,
                            is_moved_in: it.is_moved_in,
                            moved_from_date_iso: it
                                .moved_from_date
                                .map(|dt| dt.format("%Y-%m-%d").to_string()),
                            substituted_from_weekday: it
                                .substituted_from_weekday
                                .map(weekday_to_str),
                            is_modified: it.is_modified,
                            lane_index: it.lane_index as u32,
                            total_lanes: it.total_lanes.max(1) as u32,
                        }
                    })
                    .collect();

                let deadlines = d
                    .deadlines
                    .into_iter()
                    .map(|dl| FfiCanvasDeadline {
                        id: dl.id.to_string(),
                        ics_uid: dl.ics_uid,
                        title: dl.title,
                        course_tag: dl.course_tag,
                        due_at_utc_rfc3339: dl.due_at_utc.to_rfc3339(),
                        due_local_date_iso: dl.due_local_date.format("%Y-%m-%d").to_string(),
                        is_all_day: dl.is_all_day,
                        description: dl.description,
                        source_url: dl.source_url,
                        is_completed: dl.is_completed,
                        reminders_minutes: dl.reminders_minutes,
                    })
                    .collect();

                FfiEvaluatedDay {
                    date_iso: d.date.format("%Y-%m-%d").to_string(),
                    teaching_week,
                    busy_minutes,
                    has_course,
                    has_exam,
                    has_ddl,
                    has_activity_or_personal,
                    banners,
                    all_day_items,
                    timeline_items,
                    deadlines,
                }
            })
            .collect())
    }

    pub fn list_semesters(&self) -> Result<Vec<FfiSemester>, FfiError> {
        let guard = self.lock_engine()?;
        let items = guard.repo().list_semesters()?;
        Ok(items
            .into_iter()
            .map(|s| FfiSemester {
                id: s.id.to_string(),
                total_teaching_weeks: s.total_teaching_weeks(),
                name: s.name,
                start_date_iso: s.start_date.format("%Y-%m-%d").to_string(),
                end_date_iso: s.end_date.format("%Y-%m-%d").to_string(),
                week_start_day: weekday_to_str(s.week_start_day),
            })
            .collect())
    }

    pub fn upsert_semester(
        &self,
        id: Option<String>,
        name: String,
        start_date_iso: String,
        end_date_iso: String,
    ) -> Result<FfiSemester, FfiError> {
        let sem_id = match id.as_deref().filter(|s| !s.trim().is_empty()) {
            Some(s) => parse_uuid(s, "semester id")?,
            None => Uuid::now_v7(),
        };
        let start = parse_date(&start_date_iso, "start_date_iso")?;
        let end = parse_date(&end_date_iso, "end_date_iso")?;
        let sem = Semester {
            id: sem_id,
            name,
            start_date: start,
            end_date: end,
            week_start_day: Weekday::Mon,
            rev: 1,
            updated_at: Utc::now(),
            deleted_at: None,
        };
        sem.validate()?;
        let json = serde_json::to_string(&sem).map_err(|e| FfiError::Core { msg: e.to_string() })?;
        let guard = self.lock_engine()?;
        guard.apply_local_upsert(EntityKind::Semester, sem_id, &json, Utc::now())?;
        Ok(FfiSemester {
            id: sem.id.to_string(),
            total_teaching_weeks: sem.total_teaching_weeks(),
            name: sem.name,
            start_date_iso: sem.start_date.format("%Y-%m-%d").to_string(),
            end_date_iso: sem.end_date.format("%Y-%m-%d").to_string(),
            week_start_day: weekday_to_str(sem.week_start_day),
        })
    }

    pub fn list_courses(&self, semester_id: Option<String>) -> Result<Vec<FfiCourseSummary>, FfiError> {
        let sem_uuid = match semester_id.as_deref().filter(|s| !s.trim().is_empty()) {
            Some(s) => Some(parse_uuid(s, "semester_id")?),
            None => None,
        };
        let guard = self.lock_engine()?;
        let courses = guard.repo().list_courses(sem_uuid)?;
        Ok(courses
            .into_iter()
            .map(|c: Course| FfiCourseSummary {
                id: c.id.to_string(),
                semester_id: c.semester_id.to_string(),
                code: c.code,
                title: c.title,
                instructor: c.instructor,
                color_hex: c.color_hex,
                reminders_minutes: c.reminders_minutes,
                slots: c
                    .slots
                    .into_iter()
                    .map(|sl| FfiCourseSlotSummary {
                        id: sl.id.to_string(),
                        course_id: sl.course_id.to_string(),
                        section: sl.section,
                        component: sl.component.display_label().to_string(),
                        weekdays: sl.weekdays.into_iter().map(weekday_to_str).collect(),
                        start_time: sl.start_time.format("%H:%M").to_string(),
                        end_time: sl.end_time.format("%H:%M").to_string(),
                        start_date_iso: sl.start_date.map(|d| d.format("%Y-%m-%d").to_string()),
                        end_date_iso: sl.end_date.map(|d| d.format("%Y-%m-%d").to_string()),
                        location: sl.location,
                        week_parity: match sl.week_parity {
                            WeekParity::All => "ALL",
                            WeekParity::Odd => "ODD",
                            WeekParity::Even => "EVEN",
                        }
                        .to_string(),
                    })
                    .collect(),
            })
            .collect())
    }

    pub fn upsert_personal_event_form(&self, req: FfiL2UpsertRequest) -> Result<String, FfiError> {
        let (id, json) = build_personal_event_json(req, Utc::now())?;
        let guard = self.lock_engine()?;
        guard.apply_local_upsert(EntityKind::PersonalEvent, id, &json, Utc::now())?;
        Ok(id.to_string())
    }

    pub fn get_personal_event_form(&self, id: String) -> Result<Option<FfiL2UpsertRequest>, FfiError> {
        let uuid = parse_uuid(&id, "personal_event id")?;
        let guard = self.lock_engine()?;
        let Some((_, is_del, json)) = guard.repo().get_entity_snapshot("PERSONAL_EVENT", uuid)? else {
            return Ok(None);
        };
        if is_del {
            return Ok(None);
        }
        let ev: PersonalEvent =
            serde_json::from_str(&json).map_err(|e| FfiError::Core { msg: e.to_string() })?;
        Ok(Some(l2_to_form(
            Some(ev.id),
            ev.semester_id,
            ev.title,
            ev.location,
            ev.notes,
            ev.color_hex,
            ev.start_date,
            ev.is_all_day,
            ev.start_time,
            ev.end_time,
            ev.recurrence,
            ev.skip_on_holiday,
            ev.allow_cross_semester,
            ev.reminders_minutes,
        )))
    }

    pub fn upsert_activity_form(&self, req: FfiL2UpsertRequest) -> Result<String, FfiError> {
        let (id, json) = build_activity_json(req, Utc::now())?;
        let guard = self.lock_engine()?;
        guard.apply_local_upsert(EntityKind::Activity, id, &json, Utc::now())?;
        Ok(id.to_string())
    }

    pub fn get_activity_form(&self, id: String) -> Result<Option<FfiL2UpsertRequest>, FfiError> {
        let uuid = parse_uuid(&id, "activity id")?;
        let guard = self.lock_engine()?;
        let Some((_, is_del, json)) = guard.repo().get_entity_snapshot("ACTIVITY", uuid)? else {
            return Ok(None);
        };
        if is_del {
            return Ok(None);
        }
        let act: Activity =
            serde_json::from_str(&json).map_err(|e| FfiError::Core { msg: e.to_string() })?;
        Ok(Some(l2_to_form(
            Some(act.id),
            act.semester_id,
            act.title,
            act.location,
            act.notes,
            act.color_hex,
            act.start_date,
            act.is_all_day,
            act.start_time,
            act.end_time,
            act.recurrence,
            act.skip_on_holiday,
            act.allow_cross_semester,
            act.reminders_minutes,
        )))
    }

    pub fn upsert_exam_form(&self, req: FfiExamUpsertRequest) -> Result<String, FfiError> {
        let id = match req.id.as_deref().filter(|s| !s.trim().is_empty()) {
            Some(s) => parse_uuid(s, "exam id")?,
            None => Uuid::now_v7(),
        };
        let course_id = match req.course_id.as_deref().filter(|s| !s.trim().is_empty()) {
            Some(s) => Some(parse_uuid(s, "course_id")?),
            None => None,
        };
        let exam = Exam {
            id,
            course_id,
            title: req.title,
            exam_kind: req.exam_kind.filter(|s| !s.trim().is_empty()),
            exam_date: parse_date(&req.exam_date_iso, "exam_date_iso")?,
            start_time: parse_time(&req.start_time, "start_time")?,
            end_time: parse_time(&req.end_time, "end_time")?,
            location: req.location.filter(|s| !s.trim().is_empty()),
            seat: req.seat.filter(|s| !s.trim().is_empty()),
            notes: req.notes.filter(|s| !s.trim().is_empty()),
            reminders_minutes: req.reminders_minutes,
            rev: 1,
            updated_at: Utc::now(),
            deleted_at: None,
        };
        exam.validate()?;
        let json = serde_json::to_string(&exam).map_err(|e| FfiError::Core { msg: e.to_string() })?;
        let guard = self.lock_engine()?;
        guard.apply_local_upsert(EntityKind::Exam, id, &json, Utc::now())?;
        Ok(id.to_string())
    }

    pub fn get_exam_form(&self, id: String) -> Result<Option<FfiExamUpsertRequest>, FfiError> {
        let uuid = parse_uuid(&id, "exam id")?;
        let guard = self.lock_engine()?;
        let Some((_, is_del, json)) = guard.repo().get_entity_snapshot("EXAM", uuid)? else {
            return Ok(None);
        };
        if is_del {
            return Ok(None);
        }
        let ex: Exam =
            serde_json::from_str(&json).map_err(|e| FfiError::Core { msg: e.to_string() })?;
        Ok(Some(FfiExamUpsertRequest {
            id: Some(ex.id.to_string()),
            course_id: ex.course_id.map(|u| u.to_string()),
            title: ex.title,
            exam_kind: ex.exam_kind,
            exam_date_iso: ex.exam_date.format("%Y-%m-%d").to_string(),
            start_time: ex.start_time.format("%H:%M").to_string(),
            end_time: ex.end_time.format("%H:%M").to_string(),
            location: ex.location,
            seat: ex.seat,
            notes: ex.notes,
            reminders_minutes: ex.reminders_minutes,
        }))
    }

    pub fn list_adjustments(&self) -> Result<Vec<FfiAdjustment>, FfiError> {
        let guard = self.lock_engine()?;
        let repo = guard.repo();
        let mut rows = Vec::new();
        for day in repo.list_day_overrides()? {
            rows.push(FfiAdjustment {
                id: day.id.to_string(), entity_kind: EntityKind::CalendarDayOverride.as_str().into(),
                kind: match day.kind {
                    schedule_core::DayOverrideKind::DaySubstitution { .. } => "DAY_SUBSTITUTION",
                    _ => "HOLIDAY_CANCEL",
                }.into(),
                title: day.label.unwrap_or_default(), original_date_iso: day.target_date.to_string(),
                target_date_iso: None, instance: None,
            });
        }
        for holiday in repo.list_holidays()? {
            rows.push(FfiAdjustment {
                id: holiday.id.to_string(), entity_kind: EntityKind::Holiday.as_str().into(),
                kind: "HOLIDAY".into(), title: holiday.name, original_date_iso: holiday.start_date.to_string(),
                target_date_iso: Some(holiday.end_date.to_string()), instance: None,
            });
        }
        let courses = repo.list_courses(None)?;
        for ov in repo.list_instance_overrides()? {
            let Some(course) = courses.iter().find(|c| c.slots.iter().any(|s| s.id == ov.slot_id)) else { continue };
            let mut form = FfiInstanceOverrideRequest {
                id: Some(ov.id.to_string()), slot_id: ov.slot_id.to_string(),
                original_date_iso: ov.original_date.to_string(), override_kind: "CANCEL".into(),
                reason: None, new_date_iso: None, new_start_time: None, new_end_time: None, new_location: None,
            };
            match ov.kind {
                InstanceOverrideKind::Cancel { reason } => form.reason = reason,
                InstanceOverrideKind::ModifyLocation { new_location, notes } => {
                    form.override_kind = "MODIFY_LOCATION".into();
                    form.new_location = Some(new_location);
                    form.reason = notes;
                }
                InstanceOverrideKind::Reschedule { new_date, new_start_time, new_end_time, new_location, reason } => {
                    form.override_kind = "RESCHEDULE".into();
                    form.new_date_iso = Some(new_date.to_string());
                    form.new_start_time = Some(new_start_time.format("%H:%M").to_string());
                    form.new_end_time = Some(new_end_time.format("%H:%M").to_string());
                    form.new_location = new_location;
                    form.reason = reason;
                }
            }
            rows.push(FfiAdjustment {
                id: ov.id.to_string(), entity_kind: EntityKind::CourseInstanceOverride.as_str().into(),
                kind: form.override_kind.clone(), title: format!("{} {}", course.code, course.title),
                original_date_iso: ov.original_date.to_string(), target_date_iso: form.new_date_iso.clone(),
                instance: Some(form),
            });
        }
        let activities = repo.list_activities()?;
        let personal = repo.list_personal_events()?;
        for exc in repo.list_recurrence_exceptions()? {
            let title = match exc.owner_kind {
                RecurrenceOwnerKind::Activity => activities.iter().find(|a| a.id == exc.owner_id).map(|a| &a.title),
                RecurrenceOwnerKind::PersonalEvent => personal.iter().find(|p| p.id == exc.owner_id).map(|p| &p.title),
            };
            let Some(title) = title else { continue };
            let (kind, target) = match exc.action {
                ExceptionAction::Skip => ("SKIP", None),
                ExceptionAction::Modify { override_date, .. } => ("MODIFY", override_date),
            };
            rows.push(FfiAdjustment {
                id: exc.id.to_string(), entity_kind: EntityKind::RecurrenceException.as_str().into(),
                kind: kind.into(), title: title.clone(), original_date_iso: exc.occurrence_date.to_string(),
                target_date_iso: target.map(|d| d.to_string()), instance: None,
            });
        }
        rows.sort_by(|a,b| b.original_date_iso.cmp(&a.original_date_iso));
        Ok(rows)
    }

    pub fn upsert_instance_override_form(
        &self,
        req: FfiInstanceOverrideRequest,
    ) -> Result<String, FfiError> {
        let id = match req.id.as_deref().filter(|s| !s.trim().is_empty()) {
            Some(s) => parse_uuid(s, "override id")?,
            None => Uuid::now_v7(),
        };
        let slot_id = parse_uuid(&req.slot_id, "slot_id")?;
        let original_date = parse_date(&req.original_date_iso, "original_date_iso")?;
        let kind = match req.override_kind.trim().to_ascii_uppercase().as_str() {
            "CANCEL" => InstanceOverrideKind::Cancel {
                reason: req.reason.filter(|s| !s.trim().is_empty()),
            },
            "RESCHEDULE" => InstanceOverrideKind::Reschedule {
                new_date: parse_date(
                    req.new_date_iso.as_deref().unwrap_or(&req.original_date_iso),
                    "new_date_iso",
                )?,
                new_start_time: parse_time(
                    req.new_start_time.as_deref().unwrap_or("14:00"),
                    "new_start_time",
                )?,
                new_end_time: parse_time(
                    req.new_end_time.as_deref().unwrap_or("15:20"),
                    "new_end_time",
                )?,
                new_location: req.new_location.filter(|s| !s.trim().is_empty()),
                reason: req.reason.filter(|s| !s.trim().is_empty()),
            },
            "MODIFY_LOCATION" => InstanceOverrideKind::ModifyLocation {
                new_location: req
                    .new_location
                    .filter(|s| !s.trim().is_empty())
                    .ok_or_else(|| FfiError::Validation {
                        msg: "new_location is required for MODIFY_LOCATION".into(),
                    })?,
                notes: req.reason.filter(|s| !s.trim().is_empty()),
            },
            other => {
                return Err(FfiError::InvalidInput {
                    msg: format!("unknown override_kind '{other}'"),
                });
            }
        };
        let guard = self.lock_engine()?;
        let id = if req.id.is_none() {
            guard.repo().list_instance_overrides()?.iter().rev()
                .find(|v| v.slot_id == slot_id && v.original_date == original_date).map_or(id, |v| v.id)
        } else { id };
        let ov = CourseInstanceOverride {
            id,
            slot_id,
            original_date,
            kind,
            rev: 1,
            updated_at: Utc::now(),
            deleted_at: None,
        };
        ov.validate()?;
        let json = serde_json::to_string(&ov).map_err(|e| FfiError::Core { msg: e.to_string() })?;
        guard.apply_local_upsert(EntityKind::CourseInstanceOverride, id, &json, Utc::now())?;
        Ok(id.to_string())
    }

    pub fn skip_recurrence_occurrence(
        &self,
        owner_kind: String,
        owner_id: String,
        occurrence_date_iso: String,
    ) -> Result<String, FfiError> {
        let kind = match owner_kind.trim().to_ascii_uppercase().as_str() {
            "ACTIVITY" => RecurrenceOwnerKind::Activity,
            "PERSONAL_EVENT" => RecurrenceOwnerKind::PersonalEvent,
            other => {
                return Err(FfiError::InvalidInput {
                    msg: format!("unknown owner_kind '{other}'"),
                });
            }
        };
        let guard = self.lock_engine()?;
        let previous: Option<String> = guard.repo().connection().query_row(
            "SELECT (SELECT id FROM recurrence_exceptions WHERE owner_kind=?1 AND owner_id=?2 AND occurrence_date=?3)",
            [owner_kind.trim().to_ascii_uppercase(), owner_id.clone(), occurrence_date_iso.clone()],
            |r| r.get(0),
        ).map_err(SyncError::from)?;
        let exc = RecurrenceException {
            id: previous.map(|s| parse_uuid(&s, "exception id")).transpose()?.unwrap_or_else(Uuid::now_v7),
            owner_kind: kind,
            owner_id: parse_uuid(&owner_id, "owner_id")?,
            occurrence_date: parse_date(&occurrence_date_iso, "occurrence_date_iso")?,
            action: ExceptionAction::Skip,
            rev: 1,
            updated_at: Utc::now(),
            deleted_at: None,
        };
        exc.validate()?;
        let json = serde_json::to_string(&exc).map_err(|e| FfiError::Core { msg: e.to_string() })?;
        guard.apply_local_upsert(EntityKind::RecurrenceException, exc.id, &json, Utc::now())?;
        Ok(exc.id.to_string())
    }

    pub fn set_canvas_deadline_completed(
        &self,
        deadline_id: String,
        is_completed: bool,
    ) -> Result<(), FfiError> {
        let id = parse_uuid(&deadline_id, "deadline_id")?;
        let guard = self.lock_engine()?;
        guard.apply_local_canvas_complete(id, is_completed, Utc::now())?;
        Ok(())
    }

    pub fn delete_entity(&self, entity_kind: String, entity_id: String) -> Result<(), FfiError> {
        let kind = EntityKind::from_str(&entity_kind)?;
        let id = parse_uuid(&entity_id, "entity_id")?;
        let guard = self.lock_engine()?;
        guard.apply_local_delete(kind, id, Utc::now())?;
        Ok(())
    }

    pub fn upsert_entity_json(
        &self,
        entity_kind: String,
        entity_id: String,
        payload_json: String,
    ) -> Result<(), FfiError> {
        let kind = EntityKind::from_str(&entity_kind)?;
        let id = parse_uuid(&entity_id, "entity_id")?;
        let guard = self.lock_engine()?;
        guard.apply_local_upsert(kind, id, &payload_json, Utc::now())?;
        Ok(())
    }

    pub fn get_entity_json(
        &self,
        entity_kind: String,
        entity_id: String,
    ) -> Result<Option<String>, FfiError> {
        let kind = EntityKind::from_str(&entity_kind)?;
        let id = parse_uuid(&entity_id, "entity_id")?;
        let guard = self.lock_engine()?;
        Ok(guard
            .repo()
            .get_entity_snapshot(kind.as_str(), id)?
            .filter(|(_, is_del, _)| !*is_del)
            .map(|(_, _, json)| json))
    }

    pub fn compute_upcoming_reminders(
        &self,
        now_epoch_millis: i64,
        horizon_days: u32,
        tz_offset_minutes: i32,
    ) -> Result<Vec<FfiDueReminder>, FfiError> {
        let offset = FixedOffset::east_opt(tz_offset_minutes * 60)
            .unwrap_or_else(|| FixedOffset::east_opt(0).expect("utc offset"));
        let now_utc = DateTime::from_timestamp_millis(now_epoch_millis)
            .unwrap_or_else(Utc::now);
        let now_local = now_utc.with_timezone(&offset);
        let today = now_local.date_naive();
        let end = today + chrono::Duration::days(horizon_days.clamp(1, 31) as i64);

        let guard = self.lock_engine()?;
        let snapshot = guard.repo().load_snapshot()?;
        let days = guard.repo().evaluate_range(
            today,
            end,
            &EvalOptions {
                include_ghost_items: false,
                include_ghosts_in_lanes: false,
            },
        )?;

        let course_rem: std::collections::HashMap<Uuid, Vec<i32>> = snapshot
            .courses
            .into_iter()
            .filter(|c| c.deleted_at.is_none())
            .map(|c| (c.id, c.reminders_minutes))
            .collect();
        let exam_rem: std::collections::HashMap<Uuid, Vec<i32>> = snapshot
            .exams
            .into_iter()
            .filter(|e| e.deleted_at.is_none())
            .map(|e| (e.id, e.reminders_minutes))
            .collect();
        let act_rem: std::collections::HashMap<Uuid, Vec<i32>> = snapshot
            .activities
            .into_iter()
            .filter(|a| a.deleted_at.is_none())
            .map(|a| (a.id, a.reminders_minutes))
            .collect();
        let per_rem: std::collections::HashMap<Uuid, Vec<i32>> = snapshot
            .personal_events
            .into_iter()
            .filter(|p| p.deleted_at.is_none())
            .map(|p| (p.id, p.reminders_minutes))
            .collect();

        let mut seen = HashSet::new();
        let mut out = Vec::new();
        for day in days {
            for event in day.all_day_items {
                let offsets = match event.kind {
                    TimelineItemKind::Activity => act_rem.get(&event.entity_id),
                    TimelineItemKind::PersonalEvent => per_rem.get(&event.entity_id),
                    _ => None,
                };
                let Some(at) = offset.from_local_datetime(&day.date.and_hms_opt(9,0,0).unwrap()).single() else {continue};
                for &min in offsets.into_iter().flatten().filter(|m| **m >= 0) {
                    let trigger = at.timestamp_millis() - i64::from(min) * 60_000;
                    let key = format!("{}:{}:{min}", event.entity_id, event.original_date);
                    if trigger <= now_epoch_millis || !seen.insert(key.clone()) { continue; }
                    out.push(FfiDueReminder {
                        trigger_epoch_millis: trigger, notification_id: stable_notification_id(&key), key,
                        kind: timeline_kind_to_str(event.kind), entity_id: event.entity_id.to_string(),
                        title: event.title.clone(), body: format!("{} · 09:00", day.date),
                        occurrence_date_iso: day.date.to_string(),
                    });
                }
            }
            for item in day.timeline_items {
                if item.is_ghost || item.is_continuation {
                    continue;
                }
                let offsets = match item.kind {
                    TimelineItemKind::Course => course_rem
                        .get(&item.entity_id)
                        .cloned()
                        .unwrap_or_else(|| vec![15]),
                    TimelineItemKind::Exam => exam_rem
                        .get(&item.entity_id)
                        .cloned()
                        .unwrap_or_else(|| vec![10080, 1440, 120]),
                    TimelineItemKind::Activity => act_rem
                        .get(&item.entity_id)
                        .cloned()
                        .unwrap_or_else(|| vec![30]),
                    TimelineItemKind::PersonalEvent => per_rem
                        .get(&item.entity_id)
                        .cloned()
                        .unwrap_or_else(|| vec![15]),
                };
                let naive_start = day.date.and_time(item.start_time);
                let Some(start_local) = offset.from_local_datetime(&naive_start).single() else {
                    continue;
                };
                for min in offsets {
                    if min < 0 {
                        continue;
                    }
                    let trigger_ms =
                        start_local.timestamp_millis() - (min as i64) * 60_000;
                    if trigger_ms <= now_epoch_millis {
                        continue;
                    }
                    let key = format!("{}:{:?}:{}:{}:{min}", item.entity_id, item.slot_id, item.original_date, item.start_time);
                    if !seen.insert(key.clone()) {
                        continue;
                    }
                    let loc = item
                        .location
                        .as_deref()
                        .filter(|s| !s.trim().is_empty())
                        .map(|s| format!(" · {s}"))
                        .unwrap_or_default();
                    out.push(FfiDueReminder {
                        trigger_epoch_millis: trigger_ms,
                        notification_id: stable_notification_id(&key),
                        key,
                        kind: timeline_kind_to_str(item.kind),
                        entity_id: item.entity_id.to_string(),
                        title: item.title.clone(),
                        body: format!(
                            "{} {}{loc} (-{})",
                            day.date.format("%m/%d"),
                            item.start_time.format("%H:%M"),
                            format_offset_short(min)
                        ),
                        occurrence_date_iso: day.date.format("%Y-%m-%d").to_string(),
                    });
                }
            }

            for ddl in day.deadlines {
                if ddl.is_completed {
                    continue;
                }
                let offsets = if ddl.reminders_minutes.is_empty() {
                    vec![1440, 120]
                } else {
                    ddl.reminders_minutes
                };
                let due_ms = ddl.due_at_utc.timestamp_millis();
                let due_local = ddl.due_at_utc.with_timezone(&offset);
                for min in offsets {
                    if min < 0 {
                        continue;
                    }
                    let trigger_ms = due_ms - (min as i64) * 60_000;
                    if trigger_ms <= now_epoch_millis {
                        continue;
                    }
                    let key = format!("ddl:{}:{min}", ddl.id);
                    if !seen.insert(key.clone()) {
                        continue;
                    }
                    out.push(FfiDueReminder {
                        trigger_epoch_millis: trigger_ms,
                        notification_id: stable_notification_id(&key),
                        key,
                        kind: "CANVAS_DEADLINE".to_string(),
                        entity_id: ddl.id.to_string(),
                        title: format!("Canvas DDL: {}", ddl.title),
                        body: format!(
                            "{} (-{})",
                            due_local.format("%m/%d %H:%M"),
                            format_offset_short(min)
                        ),
                        occurrence_date_iso: day.date.format("%Y-%m-%d").to_string(),
                    });
                }
            }
        }

        out.sort_by_key(|r| r.trigger_epoch_millis);
        out.truncate(64);
        Ok(out)
    }

    // ------------------------------------------------------------------
    // LAN Discovery, Pairing & Bidirectional OpLog Sync
    // ------------------------------------------------------------------
    pub fn get_sync_status(&self) -> Result<FfiSyncStatus, FfiError> {
        let guard = self.lock_engine()?;
        let conn = guard.repo().connection();
        let endpoint = get_meta(conn, META_ENDPOINT)?;
        let token = get_meta(conn, META_DEVICE_TOKEN)?;
        let fp = get_meta(conn, META_CERT_FP)?;
        let server_id = get_meta(conn, META_SERVER_ID)?;
        let device_name = get_meta(conn, META_DEVICE_NAME)?.unwrap_or_else(|| "Android".to_string());
        let last_synced = get_meta(conn, META_LAST_SYNCED_AT)?;
        let last_error = get_meta(conn, META_LAST_SYNC_ERROR)?.filter(|s| !s.is_empty());

        Ok(FfiSyncStatus {
            is_paired: endpoint.is_some() && token.is_some() && fp.is_some(),
            device_id: guard.device_id.clone(),
            device_name,
            endpoint,
            server_device_id: server_id,
            cert_fingerprint_prefix: fp.map(|s| s.chars().take(16).collect()),
            pending_ops_count: guard.pending_ops_count()? as u32,
            pending_conflicts: get_meta(conn, META_CONFLICTS)?.and_then(|s| s.parse().ok()).unwrap_or(0),
            last_cursor: guard.last_cursor()?,
            last_synced_at_rfc3339: last_synced,
            last_error,
        })
    }

    pub fn discover_lan_peers(&self, timeout_ms: u64) -> Result<Vec<FfiDiscoveredPeer>, FfiError> {
        let peers = sync_discover_lan_peers(Duration::from_millis(timeout_ms.clamp(300, 8000)))?;
        Ok(peers
            .into_iter()
            .map(|p| FfiDiscoveredPeer {
                instance_name: p.instance_name,
                host_name: p.host_name,
                addresses: p.addresses,
                port: p.port as u32,
                server_device_id: p.server_device_id,
                cert_fingerprint_prefix: p.cert_fingerprint_prefix,
            })
            .collect())
    }

    pub fn pair_with_windows(
        &self,
        endpoint: String,
        pairing_code: String,
        device_name: String,
    ) -> Result<FfiSyncStatus, FfiError> {
        self.pair_verified(endpoint, pairing_code, device_name, None)
    }

    pub fn pair_verified(
        &self, endpoint: String, pairing_code: String, device_name: String, fingerprint: Option<String>,
    ) -> Result<FfiSyncStatus, FfiError> {
        let _gate = self.lock_network()?;
        if !valid_digits(pairing_code.trim()) || device_name.trim().is_empty()
            || fingerprint.as_deref().is_some_and(|p| !valid_pin(p))
        {
            return Err(FfiError::InvalidInput { msg: "Invalid pairing details".into() });
        }
        let normalized = sync_engine::parse_manual_endpoint(&endpoint)?.base_url;
        let (device_id, expected_server_id) = {
            let guard = self.lock_engine()?;
            let conn = guard.repo().connection();
            let bound = guard.last_cursor()? > 0 || guard.pending_ops_count()? > 0;
            let expected = if bound {
                get_meta(conn, META_ORIGIN)?.or(get_meta(conn, META_SERVER_ID)?)
                    .or(get_meta(conn, "last_authority_id")?)
            } else {
                None
            };
            (guard.device_id.clone(), expected)
        };
        let req = PairRequest {
            expected_role: Some(sync_engine::DeviceRole::Sync),
            expected_server_id,
            pairing_code: pairing_code.trim().to_string(),
            device_id,
            device_name: device_name.trim().to_string(),
        };

        let (client, pair_resp) = self
            .rt
            .block_on(LanSyncHttpClient::pair_with_pin(&normalized, &req, fingerprint))
            .map_err(|err| match err {
                SyncError::Http(ref e) if e.status().map(|s| s.as_u16()) == Some(409) =>
                    FfiError::Validation { msg: "different_authority".into() },
                other => other.into(),
            })?;

        if pair_resp.role != sync_engine::DeviceRole::Sync {
            return Err(FfiError::Unauthorized { msg: "display-only ticket".into() });
        }
        let guard = self.lock_engine()?;
        let tx = guard.repo().connection().unchecked_transaction().map_err(SyncError::from)?;
        let conn = &tx;
        let origin = get_meta(conn, META_ORIGIN)?.or(get_meta(conn, META_SERVER_ID)?);
        let last = get_meta(conn, "last_authority_id")?;
        let changed = origin.as_ref().is_some_and(|id| id != &pair_resp.server_device_id)
            || last.as_ref().is_some_and(|id| id != &pair_resp.server_device_id);
        // Recheck in the write transaction: edits can arrive during pairing.
        // A successful sync with an empty PC has a history ID even at cursor 0.
        if changed {
            if guard.last_cursor()? != 0 || guard.pending_ops_count()? != 0 {
                return Err(FfiError::Validation { msg: "different_authority".into() });
            }
            for key in [
                "last_authority_id", "last_authority_history", "last_authority_time",
                "last_authority_conflicts", "last_authority_cursor",
                META_LAST_SYNCED_AT, META_CONFLICTS,
            ] {
                conn.execute("DELETE FROM sync_meta WHERE key = ?1", [key]).map_err(SyncError::from)?;
            }
        }
        set_meta(conn, META_ORIGIN, &pair_resp.server_device_id)?;
        set_meta(conn, META_ENDPOINT, &normalized)?;
        set_meta(conn, META_DEVICE_NAME, &req.device_name)?;
        set_meta(conn, META_DEVICE_TOKEN, &pair_resp.device_token)?;
        set_meta(conn, META_CERT_FP, &client.pinned_cert_sha256)?;
        set_meta(conn, META_SERVER_ID, &pair_resp.server_device_id)?;
        set_meta(conn, META_LAST_SYNC_ERROR, "")?;
        tx.commit().map_err(SyncError::from)?;
        drop(guard);

        self.get_sync_status()
    }

    pub fn unpair_windows(&self) -> Result<(), FfiError> {
        let _gate = self.lock_network()?;
        let guard = self.lock_engine()?;
        let tx = guard.repo().connection().unchecked_transaction().map_err(SyncError::from)?;
        let conn = &tx;
        if let Some(id) = get_meta(conn, META_SERVER_ID)? {
            set_meta(conn, META_ORIGIN, &id)?;
        }
        for key in [
            META_ENDPOINT,
            META_DEVICE_TOKEN,
            META_CERT_FP,
            META_SERVER_ID,
            META_LAST_SYNC_ERROR,
            META_LAST_SYNCED_AT,
            META_CONFLICTS,
        ] {
            conn.execute("DELETE FROM sync_meta WHERE key = ?1", rusqlite::params![key])
                .map_err(|e| FfiError::Database { msg: e.to_string() })?;
        }
        tx.commit().map_err(SyncError::from)?;
        Ok(())
    }

    /// No credentials are sent to alternate QR addresses. Only a service
    /// with the exact scanned certificate can be chosen for the single POST.
    pub fn locate_pairing_host(&self, endpoints: Vec<String>, fingerprint: String) -> Result<String, FfiError> {
        if !valid_pin(&fingerprint) || endpoints.is_empty() || endpoints.len() > 16 {
            return Err(FfiError::InvalidInput { msg: "Invalid pairing ticket".into() });
        }
        let _gate = self.lock_network()?;
        self.rt.block_on(async {
            let mut probes = tokio::task::JoinSet::new();
            for endpoint in endpoints {
                let pin = fingerprint.clone();
                probes.spawn(async move {
                    LanSyncHttpClient::probe(&endpoint, Some(pin)).await.map(|_| endpoint)
                });
            }
            let mut failure = None;
            while let Some(result) = probes.join_next().await {
                match result {
                    Ok(Ok(endpoint)) => return Ok(endpoint),
                    Ok(Err(error)) => {
                        if failure.is_none() || matches!(error, SyncError::CertificatePinMismatch { .. }) {
                            failure = Some(error);
                        }
                    }
                    Err(_) => {}
                }
            }
            Err(failure.unwrap_or(SyncError::WrongService).into())
        })
    }

    pub fn sync_now(&self) -> Result<FfiSyncOutcome, FfiError> {
        self.sync_at(None)
    }

    // Discovery is a hint only. A new address must pass the existing full
    // certificate pin and authority ID before it can replace the saved URL.
    pub fn sync_at(&self, candidate: Option<String>) -> Result<FfiSyncOutcome, FfiError> {
        let _gate = self.lock_network()?;
        let saved = candidate.is_none();
        let result = self.exchange(candidate);
        if let Err(err) = &result {
            // Never store raw errors, calendar payloads or temporary probe failures.
            if saved {
                let reason = match err {
                    FfiError::Unauthorized { .. } => "unauthorized",
                    FfiError::Network { msg } => msg.as_str(),
                    FfiError::Validation { msg } if msg == "different_authority" => "different_authority",
                    _ => "apply",
                };
                if let Ok(guard) = self.lock_engine() {
                    let _ = set_meta(guard.repo().connection(), META_LAST_SYNC_ERROR, reason);
                }
            }
        }
        result
    }
}

impl AndroidScheduleEngine {
    fn exchange(&self, candidate: Option<String>) -> Result<FfiSyncOutcome, FfiError> {
        let (endpoint, token, fp, batch, server_id) = {
            let guard = self.lock_engine()?;
            let conn = guard.repo().connection();
            let ep = get_meta(conn, META_ENDPOINT)?.ok_or_else(|| FfiError::Unauthorized {
                msg: "device is not paired with Windows authority".into(),
            })?;
            let tok = get_meta(conn, META_DEVICE_TOKEN)?.ok_or_else(|| FfiError::Unauthorized {
                msg: "missing device token".into(),
            })?;
            let fp = get_meta(conn, META_CERT_FP)?.ok_or_else(|| FfiError::Unauthorized {
                msg: "missing pinned TLS fingerprint".into(),
            })?;
            let req = guard.prepare_sync_request()?;
            let address = match candidate {
                Some(s) => sync_engine::parse_manual_endpoint(&s)?.base_url,
                None => ep,
            };
            (address, tok, fp, req, get_meta(conn, META_SERVER_ID)?)
        };

        let client = LanSyncHttpClient::new(&endpoint, token, fp)?;
        let resp = self.rt.block_on(client.sync(&batch)).map_err(|err| match err {
            SyncError::Http(ref e) if e.status().map(|s| s.as_u16()) == Some(409) =>
                FfiError::Validation { msg: "different_authority".into() },
            other => other.into(),
        })?;

        if server_id.as_ref() != Some(&resp.server_device_id) {
            return Err(FfiError::Validation { msg: "different_authority".into() });
        }
        let mut applied_ops = 0u32;
        let mut auto_merged_ops = 0u32;
        let mut queued_conflicts = 0u32;
        for st in &resp.op_statuses {
            match st {
                OpApplyStatus::Applied { .. } => applied_ops += 1,
                OpApplyStatus::AutoMerged { .. } => auto_merged_ops += 1,
                OpApplyStatus::ConflictQueued { .. } => queued_conflicts += 1,
            }
        }
        let received_changes = resp.changes.len() as u32;
        let new_cursor = resp.new_cursor;
        let pending_conflicts_on_windows = resp.pending_conflicts as u32;

        let now = Utc::now();
        let guard = self.lock_engine()?;
        guard.apply_sync_response(&resp, now).map_err(|_| FfiError::Validation {
            msg: "apply".into(),
        })?;
        set_meta(guard.repo().connection(), META_ENDPOINT, &endpoint)?;
        set_meta(guard.repo().connection(), META_CONFLICTS, &pending_conflicts_on_windows.to_string())?;
        set_meta(guard.repo().connection(), META_LAST_SYNCED_AT, &now.to_rfc3339())?;
        set_meta(guard.repo().connection(), META_LAST_SYNC_ERROR, "")?;

        Ok(FfiSyncOutcome {
            applied_ops,
            auto_merged_ops,
            queued_conflicts,
            received_changes,
            new_cursor,
            pending_conflicts_on_windows,
        })
    }
}

impl AndroidScheduleEngine {
    fn lock_network(&self) -> Result<std::sync::MutexGuard<'_, ()>, FfiError> {
        self.network.lock().map_err(|_| FfiError::Core { msg: "network mutex poisoned".into() })
    }

    fn lock_engine(&self) -> Result<std::sync::MutexGuard<'_, ReplicaSyncEngine>, FfiError> {
        self.engine.lock().map_err(|_| FfiError::Core {
            msg: "engine mutex poisoned".into(),
        })
    }
}

// ----------------------------------------------------------------------
// Internal conversion & validation helpers
// ----------------------------------------------------------------------
fn build_l2_core_fields(
    req: FfiL2UpsertRequest,
) -> Result<
    (
        Uuid,
        Option<Uuid>,
        String,
        Option<String>,
        Option<String>,
        Option<String>,
        Option<NaiveDate>,
        bool,
        Option<NaiveTime>,
        Option<NaiveTime>,
        Option<RecurrenceRule>,
        bool,
        bool,
        Vec<i32>,
    ),
    FfiError,
> {
    let id = match req.id.as_deref().filter(|s| !s.trim().is_empty()) {
        Some(s) => parse_uuid(s, "entity id")?,
        None => Uuid::now_v7(),
    };
    let semester_id = match req.semester_id.as_deref().filter(|s| !s.trim().is_empty()) {
        Some(s) => Some(parse_uuid(s, "semester_id")?),
        None => None,
    };
    let start_date = match req.start_date_iso.as_deref().filter(|s| !s.trim().is_empty()) {
        Some(s) => Some(parse_date(s, "start_date_iso")?),
        None => None,
    };
    let (start_time, end_time) = if req.is_all_day {
        (None, None)
    } else {
        (
            req.start_time
                .as_deref()
                .filter(|s| !s.trim().is_empty())
                .map(|s| parse_time(s, "start_time"))
                .transpose()?,
            req.end_time
                .as_deref()
                .filter(|s| !s.trim().is_empty())
                .map(|s| parse_time(s, "end_time"))
                .transpose()?,
        )
    };
    let recurrence = build_recurrence(&req)?;
    let reminders = req.reminders_minutes;

    Ok((
        id,
        semester_id,
        req.title,
        req.location.filter(|s| !s.trim().is_empty()),
        req.notes.filter(|s| !s.trim().is_empty()),
        req.color_hex.filter(|s| !s.trim().is_empty()),
        start_date,
        req.is_all_day,
        start_time,
        end_time,
        recurrence,
        req.skip_on_holiday,
        req.allow_cross_semester,
        reminders,
    ))
}

fn build_activity_json(req: FfiL2UpsertRequest, now: DateTime<Utc>) -> Result<(Uuid, String), FfiError> {
    let (
        id,
        semester_id,
        title,
        location,
        notes,
        color_hex,
        start_date,
        is_all_day,
        start_time,
        end_time,
        recurrence,
        skip_on_holiday,
        allow_cross_semester,
        reminders_minutes,
    ) = build_l2_core_fields(req)?;
    let item = Activity {
        id,
        semester_id,
        title,
        location,
        notes,
        color_hex,
        start_date,
        is_all_day,
        start_time,
        end_time,
        recurrence,
        skip_on_holiday,
        allow_cross_semester,
        reminders_minutes,
        rev: 1,
        updated_at: now,
        deleted_at: None,
    };
    item.validate()?;
    let json = serde_json::to_string(&item).map_err(|e| FfiError::Core { msg: e.to_string() })?;
    Ok((id, json))
}

fn build_personal_event_json(
    req: FfiL2UpsertRequest,
    now: DateTime<Utc>,
) -> Result<(Uuid, String), FfiError> {
    let (
        id,
        semester_id,
        title,
        location,
        notes,
        color_hex,
        start_date,
        is_all_day,
        start_time,
        end_time,
        recurrence,
        skip_on_holiday,
        allow_cross_semester,
        reminders_minutes,
    ) = build_l2_core_fields(req)?;
    let item = PersonalEvent {
        id,
        semester_id,
        title,
        location,
        notes,
        color_hex,
        start_date,
        is_all_day,
        start_time,
        end_time,
        recurrence,
        skip_on_holiday,
        allow_cross_semester,
        reminders_minutes,
        rev: 1,
        updated_at: now,
        deleted_at: None,
    };
    item.validate()?;
    let json = serde_json::to_string(&item).map_err(|e| FfiError::Core { msg: e.to_string() })?;
    Ok((id, json))
}

fn build_recurrence(req: &FfiL2UpsertRequest) -> Result<Option<RecurrenceRule>, FfiError> {
    let kind = req.recurrence_kind.trim().to_ascii_uppercase();
    if kind.is_empty() || kind == "NONE" {
        return Ok(None);
    }
    let interval = req.interval.max(1);
    let wds: Vec<Weekday> = req
        .weekdays
        .iter()
        .map(|s| parse_weekday(s))
        .collect::<Result<Vec<_>, _>>()?;
    let frequency = match kind.as_str() {
        "DAILY" => RecurrenceFrequency::Daily { interval },
        "WEEKLY" => RecurrenceFrequency::Weekly {
            interval,
            weekdays: wds,
        },
        "ODD_WEEK" => RecurrenceFrequency::SemesterWeekParity {
            parity: WeekParity::Odd,
            weekdays: wds,
        },
        "EVEN_WEEK" => RecurrenceFrequency::SemesterWeekParity {
            parity: WeekParity::Even,
            weekdays: wds,
        },
        "MONTHLY_DAY" => RecurrenceFrequency::MonthlyByMonthday {
            interval,
            day_of_month: req.day_of_month.unwrap_or(1),
            short_month_strategy: ShortMonthStrategy::ClampToMonthEnd,
        },
        "MONTHLY_WEEKDAY" => RecurrenceFrequency::MonthlyByWeekday {
            interval,
            ordinal: req.ordinal.unwrap_or(1),
            weekday: wds.first().copied().unwrap_or(Weekday::Mon),
        },
        other => {
            return Err(FfiError::InvalidInput {
                msg: format!("unknown recurrence_kind '{other}'"),
            });
        }
    };
    let end = match req.end_kind.trim().to_ascii_uppercase().as_str() {
        "UNTIL" => RecurrenceEnd::Until {
            date: parse_date(
                req.until_date_iso.as_deref().unwrap_or(""),
                "until_date_iso",
            )?,
        },
        "COUNT" => RecurrenceEnd::Count {
            count: req.count.unwrap_or(10),
        },
        _ => RecurrenceEnd::Never,
    };
    Ok(Some(RecurrenceRule { frequency, end }))
}

#[allow(clippy::too_many_arguments)]
fn l2_to_form(
    id: Option<Uuid>,
    semester_id: Option<Uuid>,
    title: String,
    location: Option<String>,
    notes: Option<String>,
    color_hex: Option<String>,
    start_date: Option<NaiveDate>,
    is_all_day: bool,
    start_time: Option<NaiveTime>,
    end_time: Option<NaiveTime>,
    recurrence: Option<RecurrenceRule>,
    skip_on_holiday: bool,
    allow_cross_semester: bool,
    reminders_minutes: Vec<i32>,
) -> FfiL2UpsertRequest {
    let (rec_kind, interval, weekdays, day_of_month, ordinal, end_kind, until_date_iso, count) =
        match recurrence {
            None => (
                "NONE".to_string(),
                1,
                Vec::new(),
                None,
                None,
                "NEVER".to_string(),
                None,
                None,
            ),
            Some(r) => {
                let (rk, iv, wds, dom, ord) = match r.frequency {
                    RecurrenceFrequency::Daily { interval } => {
                        ("DAILY".to_string(), interval, Vec::new(), None, None)
                    }
                    RecurrenceFrequency::Weekly { interval, weekdays } => (
                        "WEEKLY".to_string(),
                        interval,
                        weekdays.into_iter().map(weekday_to_str).collect(),
                        None,
                        None,
                    ),
                    RecurrenceFrequency::SemesterWeekParity { parity, weekdays } => (
                        if parity == WeekParity::Even {
                            "EVEN_WEEK"
                        } else {
                            "ODD_WEEK"
                        }
                        .to_string(),
                        1,
                        weekdays.into_iter().map(weekday_to_str).collect(),
                        None,
                        None,
                    ),
                    RecurrenceFrequency::MonthlyByMonthday {
                        interval,
                        day_of_month,
                        ..
                    } => (
                        "MONTHLY_DAY".to_string(),
                        interval,
                        Vec::new(),
                        Some(day_of_month),
                        None,
                    ),
                    RecurrenceFrequency::MonthlyByWeekday {
                        interval,
                        ordinal,
                        weekday,
                    } => (
                        "MONTHLY_WEEKDAY".to_string(),
                        interval,
                        vec![weekday_to_str(weekday)],
                        None,
                        Some(ordinal),
                    ),
                };
                let (ek, until, cnt) = match r.end {
                    RecurrenceEnd::Never => ("NEVER".to_string(), None, None),
                    RecurrenceEnd::Until { date } => (
                        "UNTIL".to_string(),
                        Some(date.format("%Y-%m-%d").to_string()),
                        None,
                    ),
                    RecurrenceEnd::Count { count } => ("COUNT".to_string(), None, Some(count)),
                };
                (rk, iv, wds, dom, ord, ek, until, cnt)
            }
        };

    FfiL2UpsertRequest {
        id: id.map(|u| u.to_string()),
        semester_id: semester_id.map(|u| u.to_string()),
        title,
        location,
        notes,
        color_hex,
        start_date_iso: start_date.map(|d| d.format("%Y-%m-%d").to_string()),
        is_all_day,
        start_time: start_time.map(|t| t.format("%H:%M").to_string()),
        end_time: end_time.map(|t| t.format("%H:%M").to_string()),
        recurrence_kind: rec_kind,
        interval,
        weekdays,
        day_of_month,
        ordinal,
        end_kind,
        until_date_iso,
        count,
        skip_on_holiday,
        allow_cross_semester,
        reminders_minutes,
    }
}

fn parse_date(s: &str, field: &str) -> Result<NaiveDate, FfiError> {
    NaiveDate::parse_from_str(s.trim(), "%Y-%m-%d").map_err(|e| FfiError::InvalidInput {
        msg: format!("invalid {field} '{s}': {e}"),
    })
}

fn parse_time(s: &str, field: &str) -> Result<NaiveTime, FfiError> {
    NaiveTime::parse_from_str(s.trim(), "%H:%M")
        .or_else(|_| NaiveTime::parse_from_str(s.trim(), "%H:%M:%S"))
        .map_err(|e| FfiError::InvalidInput {
            msg: format!("invalid {field} '{s}': {e}"),
        })
}

fn parse_uuid(s: &str, field: &str) -> Result<Uuid, FfiError> {
    Uuid::parse_str(s.trim()).map_err(|e| FfiError::InvalidInput {
        msg: format!("invalid {field} '{s}': {e}"),
    })
}

fn parse_weekday(s: &str) -> Result<Weekday, FfiError> {
    match s.trim().to_ascii_uppercase().as_str() {
        "MON" | "MONDAY" | "MO" => Ok(Weekday::Mon),
        "TUE" | "TUESDAY" | "TU" => Ok(Weekday::Tue),
        "WED" | "WEDNESDAY" | "WE" => Ok(Weekday::Wed),
        "THU" | "THURSDAY" | "TH" => Ok(Weekday::Thu),
        "FRI" | "FRIDAY" | "FR" => Ok(Weekday::Fri),
        "SAT" | "SATURDAY" | "SA" => Ok(Weekday::Sat),
        "SUN" | "SUNDAY" | "SU" => Ok(Weekday::Sun),
        other => Err(FfiError::InvalidInput {
            msg: format!("invalid weekday '{other}'"),
        }),
    }
}

fn weekday_to_str(w: Weekday) -> String {
    match w {
        Weekday::Mon => "MON",
        Weekday::Tue => "TUE",
        Weekday::Wed => "WED",
        Weekday::Thu => "THU",
        Weekday::Fri => "FRI",
        Weekday::Sat => "SAT",
        Weekday::Sun => "SUN",
    }
    .to_string()
}

fn timeline_kind_to_str(k: TimelineItemKind) -> String {
    match k {
        TimelineItemKind::Course => "COURSE",
        TimelineItemKind::Exam => "EXAM",
        TimelineItemKind::Activity => "ACTIVITY",
        TimelineItemKind::PersonalEvent => "PERSONAL_EVENT",
    }
    .to_string()
}

fn time_to_minutes(t: NaiveTime) -> u32 {
    use chrono::Timelike;
    t.hour() * 60 + t.minute()
}

fn format_offset_short(min: i32) -> String {
    if min >= 1440 && min % 1440 == 0 {
        format!("{}d", min / 1440)
    } else if min >= 60 && min % 60 == 0 {
        format!("{}h", min / 60)
    } else {
        format!("{min}m")
    }
}

fn stable_notification_id(key: &str) -> i32 {
    let mut hash: u32 = 2166136261;
    for b in key.bytes() {
        hash ^= b as u32;
        hash = hash.wrapping_mul(16777619);
    }
    (hash & 0x7FFF_FFFF) as i32
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ffi_smoke_exports_parse_hkust_fixture() {
        assert!(!scheduler_core_version().is_empty());
        let fixture = include_str!("../../../fixtures/sis/hkust_schedule.html");
        let json = preview_hkust_sis(
            fixture.to_string(),
            "Fall 2026".to_string(),
            "2026-09-01".to_string(),
            "2026-12-05".to_string(),
        )
        .unwrap();
        assert!(json.contains("COMP 2011"));
        assert!(json.contains("MATH 1013"));
        assert_eq!(
            normalize_sync_endpoint("100.64.1.2:9443".to_string()).unwrap(),
            "https://100.64.1.2:9443"
        );
    }
}
