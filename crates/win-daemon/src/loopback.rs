use std::collections::HashMap;
use std::sync::{Arc, Mutex};

use axum::extract::ws::{Message, WebSocket, WebSocketUpgrade};
use axum::extract::{Path, Query, State};
use axum::http::{header, HeaderMap, StatusCode};
use axum::response::IntoResponse;
use axum::routing::{delete, get, post};
use axum::{Json, Router};
use base64::{engine::general_purpose::STANDARD, Engine};
use chrono::{NaiveDate, Utc};
use futures_util::{SinkExt, StreamExt};
use schedule_core::{
    Activity, CalendarDayOverride, Course, CourseInstanceOverride, CourseSlot, EvalOptions,
    EvaluatedDay, Exam, HkustSisParser, Holiday, PersonalEvent, RecurrenceException, Semester,
    SisParsePreview, SisScheduleParser,
};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use sync_engine::{
    list_local_lan_ips, AuthoritySyncEngine, ConflictResolutionRequest, EntityKind,
    PairedDeviceInfo, PairingTicketInfo, SyncConflictRecord, SyncError,
};
use tokio::sync::broadcast;
use uuid::Uuid;
use win_ai_mail::{
    AiInvocationRecord, AiInvocationSummary, AiMailError, AiMailService, AiProposal, CleanupReport,
    CreateMailAccountRequest, IngestEmailOutcome, LlmProviderConfig, M365InteractiveOAuthRequest,
    MailAccountInfo, MailPreFilterConfig, ProposalActionPayload, SyncMailOutcome, SystemLogEntry,
};

use crate::events::DaemonWsEvent;
use crate::modules;

#[derive(Clone)]
pub struct DaemonAppState {
    pub modules: modules::ModulePolicy,
    pub auth_token: String,
    pub version: String,
    pub lan_port: u16,
    pub cert_fingerprint_sha256: String,
    pub authority: Arc<Mutex<AuthoritySyncEngine>>,
    pub ai_mail: Arc<AiMailService>,
    pub events_tx: broadcast::Sender<DaemonWsEvent>,
    pub http_client: reqwest::Client,
}

const MAX_CANVAS_ICS_BYTES: usize = 16 * 1024 * 1024;

pub fn build_canvas_http_client() -> anyhow::Result<reqwest::Client> {
    Ok(reqwest::Client::builder()
        .user_agent("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36")
        .timeout(std::time::Duration::from_secs(30))
        .build()?)
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct HealthResponse {
    pub status: String,
    pub service: String,
    pub version: String,
    pub core_version: String,
    pub lan_port: u16,
    pub cert_fingerprint_sha256: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SyncStatusResponse {
    pub server_device_id: String,
    pub current_cursor: i64,
    pub pending_conflicts: usize,
    pub paired_devices_count: usize,
    pub lan_endpoints: Vec<String>,
    pub cert_fingerprint_sha256: String,
}

#[derive(Debug, Deserialize)]
pub struct RangeQuery {
    pub start: NaiveDate,
    pub end: NaiveDate,
    pub canvas_tzid: Option<String>,
    pub include_ghosts: Option<bool>,
    pub ghosts_in_lanes: Option<bool>,
}

#[derive(Debug, Deserialize)]
pub struct WsAuthQuery {
    pub token: Option<String>,
}

#[derive(Debug, Deserialize)]
pub struct CanvasSyncIcsRequest {
    pub ics_text: String,
    pub tzid: Option<String>,
}

#[derive(Debug, Deserialize)]
pub struct CanvasSyncUrlRequest {
    pub feed_url: String,
    pub tzid: Option<String>,
}

#[derive(Debug, Deserialize)]
pub struct CanvasCompleteRequest {
    pub is_completed: bool,
}

#[derive(Debug, Deserialize)]
pub struct UpdateCanvasDeadlineRequest {
    pub expected_rev: i64,
    pub display_date: Option<NaiveDate>,
    pub due: Option<CanvasDueChange>,
}

#[derive(Debug, Deserialize)]
pub struct CanvasDueChange {
    pub due_at_utc: chrono::DateTime<Utc>,
    pub due_local_date: NaiveDate,
    pub is_all_day: bool,
}

#[derive(Debug, Deserialize)]
pub struct SisPreviewRequest {
    pub html: String,
    pub semester_id: Uuid,
}

#[derive(Debug, Deserialize)]
pub struct SisImportRequest {
    #[serde(default)]
    pub html: String,
    pub semester_id: Uuid,
    #[serde(default)]
    pub replace_existing: bool,
    pub preview_override: Option<SisParsePreview>,
    pub expected_semester_rev: Option<i64>,
    pub expected_course_revisions: Option<std::collections::BTreeMap<Uuid, i64>>,
    pub expected_module_digest: Option<String>,
}

#[derive(Debug, Deserialize)]
pub struct PairingTicketRequest {
    pub role: sync_engine::DeviceRole,
    pub ttl_secs: Option<i64>,
}

#[derive(Debug, Deserialize)]
pub struct ConflictsQuery {
    #[serde(default)]
    pub pending_only: bool,
}

fn check_bearer(headers: &HeaderMap, expected_token: &str) -> Result<(), StatusCode> {
    let auth = headers
        .get("authorization")
        .and_then(|v| v.to_str().ok())
        .unwrap_or("");
    if auth == format!("Bearer {expected_token}") {
        Ok(())
    } else {
        Err(StatusCode::UNAUTHORIZED)
    }
}

fn map_sync_err(err: SyncError) -> (StatusCode, String) {
    let code = match err {
        SyncError::Unauthorized => StatusCode::UNAUTHORIZED,
        SyncError::RateLimited => StatusCode::TOO_MANY_REQUESTS,
        SyncError::NotFound(_) => StatusCode::NOT_FOUND,
        SyncError::Core(schedule_core::CoreError::Validation(_))
        | SyncError::InvalidEndpoint(_)
        | SyncError::Serialization(_) => StatusCode::BAD_REQUEST,
        SyncError::Core(schedule_core::CoreError::NotFound(_)) => StatusCode::NOT_FOUND,
        _ => StatusCode::INTERNAL_SERVER_ERROR,
    };
    (code, err.to_string())
}

fn map_core_err(err: schedule_core::CoreError) -> (StatusCode, String) {
    let code = match err {
        schedule_core::CoreError::Validation(_)
        | schedule_core::CoreError::Parse(_)
        | schedule_core::CoreError::Serialization(_) => StatusCode::BAD_REQUEST,
        schedule_core::CoreError::NotFound(_) => StatusCode::NOT_FOUND,
        schedule_core::CoreError::Database(_) => StatusCode::INTERNAL_SERVER_ERROR,
    };
    (code, err.to_string())
}

async fn require_module(
    State((state, id)): State<(DaemonAppState, &'static str)>,
    request: axum::extract::Request,
    next: axum::middleware::Next,
) -> Result<axum::response::Response, StatusCode> {
    check_bearer(request.headers(), &state.auth_token)?;
    if !state.modules.enabled(id).await {
        return Err(StatusCode::SERVICE_UNAVAILABLE);
    }
    Ok(next.run(request).await)
}

pub fn build_loopback_router(state: DaemonAppState) -> Router {
    // Only subscription refresh belongs to the Canvas module. Existing deadlines are user data.
    let canvas = Router::new()
        .route("/api/v1/canvas/sync-ics", post(sync_canvas_ics).layer(axum::extract::DefaultBodyLimit::max(16 * 1024 * 1024)))
        .route("/api/v1/canvas/sync-url", post(sync_canvas_url))
        .route_layer(axum::middleware::from_fn_with_state(
            (state.clone(), modules::CANVAS), require_module,
        ));
    let mail = Router::new()
        // AI Mail, Provider, Proposals, Maintenance & Audit Logs
        .route(
            "/api/v1/ai/provider-config",
            get(get_ai_provider_config).put(put_ai_provider_config),
        )
        .route(
            "/api/v1/mail/accounts",
            get(list_mail_accounts).post(create_mail_account),
        )
        .route(
            "/api/v1/mail/accounts/m365-oauth",
            post(connect_m365_oauth_account),
        )
        .route("/api/v1/mail/accounts/{id}", delete(delete_mail_account))
        .route("/api/v1/mail/accounts/{id}/sync", post(sync_mail_account))
        .route("/api/v1/mail/accounts/{id}/filter", get(get_account_filter).put(put_account_filter))
        .route("/api/v1/mail/messages", get(inbox_messages))
        .route("/api/v1/mail/messages/{id}/content", get(get_inbox_message_content))
        .route(
            "/api/v1/mail/messages/{id}/attachments/{index}",
            get(get_inbox_message_attachment),
        )
        .route("/api/v1/mail/messages/{id}/send", post(send_mail_to_ai))
        .route("/api/v1/mail/messages/{id}/exclude", post(exclude_message))
        .route("/api/v1/mail/messages/{id}/restore", post(restore_message))
        .route("/api/v1/mail/filtered", get(filtered_messages))
        .route(
            "/api/v1/mail/filter",
            get(get_mail_filter).put(put_mail_filter),
        )
        .route("/api/v1/ai/ingest-raw-email", post(ingest_raw_email).layer(axum::extract::DefaultBodyLimit::max(32 * 1024 * 1024)))
        .route("/api/v1/ai/parse-calendar-pdf", post(parse_calendar_pdf).layer(axum::extract::DefaultBodyLimit::max(32 * 1024 * 1024)))
        .route("/api/v1/ai/proposals", get(list_ai_proposals))
        .route(
            "/api/v1/ai/proposals/{id}/approve",
            post(approve_ai_proposal),
        )
        .route(
            "/api/v1/ai/proposals/{id}/edit-approve",
            post(edit_approve_ai_proposal),
        )
        .route("/api/v1/ai/proposals/{id}/reject", post(reject_ai_proposal))
        .route("/api/v1/maintenance/cleanup", post(maintenance_cleanup))
        .route("/api/v1/logs/ai", get(get_ai_logs))
        .route("/api/v1/logs/ai/{trace_id}", get(get_ai_log_detail))
        .route(
            "/api/v1/logs/ai/{trace_id}/files/{file_id}",
            get(get_ai_log_file_bytes),
        )
        .route_layer(axum::middleware::from_fn_with_state(
            (state.clone(), modules::MAIL), require_module,
        ));
    Router::new()
        .route("/api/v1/health", get(health_handler))
        .route("/api/v1/desktop/snapshot", get(desktop_snapshot))
        .route("/ws/events", get(ws_events_handler))
        .route("/api/v1/calendar/range", get(calendar_range_handler))
        // Entity CRUD routes
        .route("/api/v1/semesters", get(list_semesters).post(create_semester))
        .route(
            "/api/v1/semesters/{id}",
            axum::routing::put(update_semester).delete(delete_semester),
        )
        .route("/api/v1/courses", get(list_courses).post(create_course))
        .route(
            "/api/v1/courses/{id}",
            axum::routing::put(update_course).delete(delete_course),
        )
        .route(
            "/api/v1/course-slots/{id}",
            axum::routing::put(update_course_slot).delete(delete_course_slot),
        )
        .route("/api/v1/exams", get(list_exams).post(create_exam))
        .route(
            "/api/v1/exams/{id}",
            axum::routing::put(update_exam).delete(delete_exam),
        )
        .route(
            "/api/v1/activities",
            get(list_activities).post(create_activity),
        )
        .route(
            "/api/v1/activities/{id}",
            axum::routing::put(update_activity).delete(delete_activity),
        )
        .route(
            "/api/v1/personal-events",
            get(list_personal_events).post(create_personal_event),
        )
        .route(
            "/api/v1/personal-events/{id}",
            axum::routing::put(update_personal_event).delete(delete_personal_event),
        )
        .route(
            "/api/v1/recurrence-exceptions",
            get(list_recurrence_exceptions).post(upsert_recurrence_exception),
        )
        .route(
            "/api/v1/recurrence-exceptions/{id}",
            axum::routing::put(update_recurrence_exception).delete(delete_recurrence_exception),
        )
        .route(
            "/api/v1/holidays",
            get(list_holidays).post(create_holiday),
        )
        .route(
            "/api/v1/holidays/{id}",
            axum::routing::put(update_holiday).delete(delete_holiday),
        )
        .route(
            "/api/v1/overrides/day",
            get(list_day_overrides).post(create_day_override),
        )
        .route(
            "/api/v1/overrides/day/{id}",
            axum::routing::put(update_day_override).delete(delete_day_override),
        )
        .route(
            "/api/v1/overrides/instance",
            get(list_instance_overrides).post(create_instance_override),
        )
        .route(
            "/api/v1/overrides/instance/{id}",
            axum::routing::put(update_instance_override).delete(delete_instance_override),
        )
        // Canvas DDL
        .route("/api/v1/canvas/deadlines", get(list_canvas_deadlines))
        .route(
            "/api/v1/canvas/deadlines/{id}",
            axum::routing::put(update_canvas_deadline).delete(delete_canvas_deadline),
        )
        .route(
            "/api/v1/canvas/deadlines/{id}/complete",
            post(complete_canvas_deadline),
        )
        // SIS Import
        .route("/api/v1/sis/preview", post(sis_preview).layer(axum::extract::DefaultBodyLimit::max(8 * 1024 * 1024)))
        .route("/api/v1/sis/import", post(sis_import).layer(axum::extract::DefaultBodyLimit::max(8 * 1024 * 1024)))
        // Sync management & conflict resolution
        .route("/api/v1/sync/status", get(sync_status))
        .route("/api/v1/sync/pairing-ticket", post(create_pairing_ticket))
        .route("/api/v1/sync/devices", get(list_paired_devices))
        .route("/api/v1/sync/devices/{device_id}", delete(revoke_device))
        .route("/api/v1/sync/conflicts", get(list_conflicts))
        .route(
            "/api/v1/sync/conflicts/{conflict_id}/resolve",
            post(resolve_conflict),
        )
        .route("/api/v1/logs/system", get(get_system_logs))
        .merge(canvas)
        .merge(mail)
        .with_state(state)
}

async fn health_handler(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
) -> Result<Json<HealthResponse>, StatusCode> {
    check_bearer(&headers, &state.auth_token)?;
    Ok(Json(HealthResponse {
        status: "ok".into(),
        service: "win-daemon".into(),
        version: state.version,
        core_version: schedule_core::CORE_VERSION.to_string(),
        lan_port: state.lan_port,
        cert_fingerprint_sha256: state.cert_fingerprint_sha256,
    }))
}

async fn ws_events_handler(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Query(query): Query<WsAuthQuery>,
    ws: WebSocketUpgrade,
) -> Result<impl IntoResponse, StatusCode> {
    let header_ok = check_bearer(&headers, &state.auth_token).is_ok();
    let query_ok = query
        .token
        .as_deref()
        .map(|t| t == state.auth_token)
        .unwrap_or(false);
    if !header_ok && !query_ok {
        return Err(StatusCode::UNAUTHORIZED);
    }
    let rx = state.events_tx.subscribe();
    Ok(ws.on_upgrade(move |socket| pump_ws_events(socket, rx)))
}

async fn pump_ws_events(socket: WebSocket, mut rx: broadcast::Receiver<DaemonWsEvent>) {
    let (mut sender, mut receiver) = socket.split();
    loop {
        tokio::select! {
            recv = rx.recv() => {
                match recv {
                    Ok(evt) => {
                        if let Ok(text) = serde_json::to_string(&evt) {
                            if sender.send(Message::Text(text.into())).await.is_err() {
                                break;
                            }
                        }
                    }
                    Err(broadcast::error::RecvError::Lagged(_)) => {
                        // Force client reconnect + catch-up refresh when broadcast events are dropped.
                        let _ = sender.send(Message::Close(None)).await;
                        break;
                    }
                    Err(broadcast::error::RecvError::Closed) => break,
                }
            }
            msg = receiver.next() => {
                match msg {
                    Some(Ok(Message::Close(_))) | Some(Err(_)) | None => break,
                    Some(Ok(_)) => {}
                }
            }
        }
    }
}

#[derive(Serialize)]
struct DesktopSnapshot {
    semesters: Vec<Semester>,
    courses: Vec<Course>,
    exams: Vec<Exam>,
    activities: Vec<Activity>,
    personal_events: Vec<PersonalEvent>,
    holidays: Vec<Holiday>,
    day_overrides: Vec<CalendarDayOverride>,
    instance_overrides: Vec<CourseInstanceOverride>,
    recurrence_exceptions: Vec<RecurrenceException>,
    canvas_deadlines: Vec<schedule_core::CanvasDeadline>,
    pending_proposal_count: usize,
    pending_pdf_count: usize,
    pending_conflict_count: usize,
}

async fn desktop_snapshot(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
) -> Result<Json<DesktopSnapshot>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    // Do not nest the mail and schedule locks. Read all schedule entities under
    // one authority guard so concurrent sync cannot split a semester and its courses.
    let (pending_proposal_count, pending_pdf_count) = if state.modules.enabled(modules::MAIL).await {
        state.ai_mail.pending_proposal_counts().map_err(map_ai_err)?
    } else {
        (0, 0)
    };
    let guard = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
    let repo = guard.repo();
    Ok(Json(DesktopSnapshot {
        semesters: repo.list_semesters().map_err(map_core_err)?,
        courses: repo.list_courses(None).map_err(map_core_err)?,
        exams: repo.list_exams().map_err(map_core_err)?,
        activities: repo.list_activities().map_err(map_core_err)?,
        personal_events: repo.list_personal_events().map_err(map_core_err)?,
        holidays: repo.list_holidays().map_err(map_core_err)?,
        day_overrides: repo.list_day_overrides().map_err(map_core_err)?,
        instance_overrides: repo.list_instance_overrides().map_err(map_core_err)?,
        recurrence_exceptions: repo.list_recurrence_exceptions().map_err(map_core_err)?,
        canvas_deadlines: schedule_core::list_canvas_deadlines(repo.connection()).map_err(map_core_err)?,
        pending_proposal_count,
        pending_pdf_count,
        pending_conflict_count: guard.count_pending_conflicts().map_err(map_sync_err)?,
    }))
}

async fn calendar_range_handler(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Query(q): Query<RangeQuery>,
) -> Result<Json<Vec<EvaluatedDay>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let opts = EvalOptions {
        include_ghost_items: q.include_ghosts.unwrap_or(true),
        include_ghosts_in_lanes: q.ghosts_in_lanes.unwrap_or(false),
    };
    let zone = q.canvas_tzid.as_deref()
        .map(str::parse::<chrono_tz::Tz>)
        .transpose()
        .map_err(|_| (StatusCode::BAD_REQUEST, "invalid canvas_tzid".into()))?;
    let mut snapshot = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?
        .repo()
        .load_snapshot()
        .map_err(map_core_err)?;
    // Project before filtering the range so a deadline can cross either boundary.
    // The evaluator still gives an explicit display date precedence.
    if let Some(zone) = zone {
        for item in &mut snapshot.canvas_deadlines {
            if !item.is_all_day {
                item.due_local_date = item.due_at_utc.with_timezone(&zone).date_naive();
            }
        }
    }
    let days = schedule_core::evaluate_calendar_range(&snapshot, q.start, q.end, &opts)
        .map_err(map_core_err)?;
    Ok(Json(days))
}

fn upsert_and_broadcast<T: Serialize>(
    state: &DaemonAppState,
    entity_type: EntityKind,
    id: Uuid,
    body: &T,
) -> Result<Json<Value>, (StatusCode, String)> {
    let guard = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
    upsert_locked(&guard, &state.events_tx, entity_type, id, body)
}

fn upsert_locked<T: Serialize>(
    authority: &AuthoritySyncEngine,
    events: &broadcast::Sender<DaemonWsEvent>,
    entity_type: EntityKind,
    id: Uuid,
    body: &T,
) -> Result<Json<Value>, (StatusCode, String)> {
    let payload = serde_json::to_string(body)
        .map_err(|e| (StatusCode::BAD_REQUEST, e.to_string()))?;
    let now = Utc::now();
    let (rev, _seq, canonical) = authority
        .upsert_authoritative(entity_type, id, &payload, now)
        .map_err(map_sync_err)?;
    let _ = events.send(DaemonWsEvent::DataChanged {
        entity_type: entity_type.as_str().to_string(),
        entity_id: id,
        rev,
        deleted: false,
        timestamp: now,
    });
    let val: Value = serde_json::from_str(&canonical)
        .map_err(|e| (StatusCode::INTERNAL_SERVER_ERROR, e.to_string()))?;
    Ok(Json(val))
}

fn delete_and_broadcast(
    state: &DaemonAppState,
    entity_type: EntityKind,
    id: Uuid,
) -> Result<StatusCode, (StatusCode, String)> {
    let now = Utc::now();
    let (rev, _seq) = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?
        .delete_authoritative(entity_type, id, now)
        .map_err(map_sync_err)?;
    let _ = state.events_tx.send(DaemonWsEvent::DataChanged {
        entity_type: entity_type.as_str().to_string(),
        entity_id: id,
        rev,
        deleted: true,
        timestamp: now,
    });
    Ok(StatusCode::NO_CONTENT)
}

macro_rules! crud_handlers {
    ($list_fn:ident, $create_fn:ident, $update_fn:ident, $delete_fn:ident, $ty:ty, $kind:expr, $repo_list:ident) => {
        async fn $list_fn(
            State(state): State<DaemonAppState>,
            headers: HeaderMap,
        ) -> Result<Json<Vec<$ty>>, (StatusCode, String)> {
            check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
            let guard = state
                .authority
                .lock()
                .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
            let items = guard.repo().$repo_list().map_err(map_core_err)?;
            Ok(Json(items))
        }

        async fn $create_fn(
            State(state): State<DaemonAppState>,
            headers: HeaderMap,
            Json(item): Json<$ty>,
        ) -> Result<Json<Value>, (StatusCode, String)> {
            check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
            upsert_and_broadcast(&state, $kind, item.id, &item)
        }

        async fn $update_fn(
            State(state): State<DaemonAppState>,
            headers: HeaderMap,
            Path(id): Path<Uuid>,
            Json(item): Json<$ty>,
        ) -> Result<Json<Value>, (StatusCode, String)> {
            check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
            upsert_and_broadcast(&state, $kind, id, &item)
        }

        async fn $delete_fn(
            State(state): State<DaemonAppState>,
            headers: HeaderMap,
            Path(id): Path<Uuid>,
        ) -> Result<StatusCode, (StatusCode, String)> {
            check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
            delete_and_broadcast(&state, $kind, id)
        }
    };
}

crud_handlers!(
    list_semesters,
    create_semester,
    update_semester,
    delete_semester,
    Semester,
    EntityKind::Semester,
    list_semesters
);
crud_handlers!(
    list_exams,
    create_exam,
    update_exam,
    delete_exam,
    Exam,
    EntityKind::Exam,
    list_exams
);
crud_handlers!(
    list_activities,
    create_activity,
    update_activity,
    delete_activity,
    Activity,
    EntityKind::Activity,
    list_activities
);
crud_handlers!(
    list_personal_events,
    create_personal_event,
    update_personal_event,
    delete_personal_event,
    PersonalEvent,
    EntityKind::PersonalEvent,
    list_personal_events
);

async fn list_courses(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Query(q): Query<HashMap<String, String>>,
) -> Result<Json<Vec<Course>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let sem_id = q
        .get("semester_id")
        .map(|s| Uuid::parse_str(s).map_err(|e| (StatusCode::BAD_REQUEST, e.to_string())))
        .transpose()?;
    let guard = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
    let items = guard.repo().list_courses(sem_id).map_err(map_core_err)?;
    Ok(Json(items))
}

async fn create_course(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(item): Json<Course>,
) -> Result<Json<Value>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    upsert_and_broadcast(&state, EntityKind::Course, item.id, &item)
}

async fn update_course(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
    Json(item): Json<Course>,
) -> Result<Json<Value>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    upsert_and_broadcast(&state, EntityKind::Course, id, &item)
}

async fn delete_course(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    delete_and_broadcast(&state, EntityKind::Course, id)
}

async fn update_course_slot(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
    Json(item): Json<CourseSlot>,
) -> Result<Json<Value>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    upsert_and_broadcast(&state, EntityKind::CourseSlot, id, &item)
}

async fn delete_course_slot(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    delete_and_broadcast(&state, EntityKind::CourseSlot, id)
}

async fn list_recurrence_exceptions(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
) -> Result<Json<Vec<RecurrenceException>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let guard = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
    Ok(Json(
        guard
            .repo()
            .list_recurrence_exceptions()
            .map_err(map_core_err)?,
    ))
}

async fn upsert_recurrence_exception(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(mut item): Json<RecurrenceException>,
) -> Result<Json<Value>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let guard = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
    // Restoring the series soft-deletes its exception. The unique occurrence
    // key still belongs to that row, so the next edit must reuse its sync ID.
    let owner = match item.owner_kind {
        schedule_core::RecurrenceOwnerKind::Activity => "ACTIVITY",
        schedule_core::RecurrenceOwnerKind::PersonalEvent => "PERSONAL_EVENT",
    };
    let previous: Option<String> = guard.repo().connection().query_row(
        "SELECT (SELECT id FROM recurrence_exceptions
         WHERE owner_kind = ?1 AND owner_id = ?2 AND occurrence_date = ?3)",
        [owner, &item.owner_id.to_string(), &item.occurrence_date.to_string()],
        |row| row.get(0),
    ).map_err(|e| map_core_err(e.into()))?;
    if let Some(id) = previous {
        item.id = Uuid::parse_str(&id)
            .map_err(|e| (StatusCode::INTERNAL_SERVER_ERROR, e.to_string()))?;
    }
    upsert_locked(&guard, &state.events_tx, EntityKind::RecurrenceException, item.id, &item)
}

async fn update_recurrence_exception(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
    Json(item): Json<RecurrenceException>,
) -> Result<Json<Value>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    upsert_and_broadcast(&state, EntityKind::RecurrenceException, id, &item)
}

async fn delete_recurrence_exception(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    delete_and_broadcast(&state, EntityKind::RecurrenceException, id)
}

async fn list_holidays(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
) -> Result<Json<Vec<Holiday>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let guard = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
    Ok(Json(guard.repo().list_holidays().map_err(map_core_err)?))
}

async fn create_holiday(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(item): Json<Holiday>,
) -> Result<Json<Value>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    upsert_and_broadcast(&state, EntityKind::Holiday, item.id, &item)
}

async fn update_holiday(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
    Json(item): Json<Holiday>,
) -> Result<Json<Value>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    upsert_and_broadcast(&state, EntityKind::Holiday, id, &item)
}

async fn delete_holiday(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    delete_and_broadcast(&state, EntityKind::Holiday, id)
}

async fn list_day_overrides(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
) -> Result<Json<Vec<CalendarDayOverride>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let guard = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
    Ok(Json(
        guard.repo().list_day_overrides().map_err(map_core_err)?,
    ))
}

async fn create_day_override(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(item): Json<CalendarDayOverride>,
) -> Result<Json<Value>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    upsert_and_broadcast(&state, EntityKind::CalendarDayOverride, item.id, &item)
}

async fn update_day_override(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
    Json(item): Json<CalendarDayOverride>,
) -> Result<Json<Value>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    upsert_and_broadcast(&state, EntityKind::CalendarDayOverride, id, &item)
}

async fn delete_day_override(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    delete_and_broadcast(&state, EntityKind::CalendarDayOverride, id)
}

async fn list_instance_overrides(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
) -> Result<Json<Vec<CourseInstanceOverride>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let guard = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
    Ok(Json(
        guard
            .repo()
            .list_instance_overrides()
            .map_err(map_core_err)?,
    ))
}

async fn create_instance_override(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(item): Json<CourseInstanceOverride>,
) -> Result<Json<Value>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    upsert_and_broadcast(&state, EntityKind::CourseInstanceOverride, item.id, &item)
}

async fn update_instance_override(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
    Json(item): Json<CourseInstanceOverride>,
) -> Result<Json<Value>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    upsert_and_broadcast(&state, EntityKind::CourseInstanceOverride, id, &item)
}

async fn delete_instance_override(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    delete_and_broadcast(&state, EntityKind::CourseInstanceOverride, id)
}

async fn list_canvas_deadlines(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
) -> Result<Json<Vec<schedule_core::CanvasDeadline>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let guard = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
    let items = schedule_core::list_canvas_deadlines(guard.repo().connection())
        .map_err(map_core_err)?;
    Ok(Json(items))
}

async fn sync_canvas_ics(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(req): Json<CanvasSyncIcsRequest>,
) -> Result<Json<schedule_core::CanvasSyncReport>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let tz: chrono_tz::Tz = req
        .tzid
        .as_deref()
        .unwrap_or("Asia/Hong_Kong")
        .parse()
        .map_err(|_| (StatusCode::BAD_REQUEST, "invalid tzid".into()))?;
    let now = Utc::now();
    let report = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?
        .sync_canvas_ics_authoritative(&req.ics_text, tz, now)
        .map_err(map_sync_err)?;
    let _ = state.events_tx.send(DaemonWsEvent::CanvasFeedSynced {
        inserted_count: report.inserted_count,
        updated_count: report.updated_count,
        unchanged_count: report.unchanged_count,
        preserved_completed_count: report.preserved_completed_count,
        timestamp: now,
    });
    Ok(Json(report))
}

async fn sync_canvas_url(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(req): Json<CanvasSyncUrlRequest>,
) -> Result<Json<schedule_core::CanvasSyncReport>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let trimmed_url = normalize_canvas_feed_url(&req.feed_url)?;
    let tz: chrono_tz::Tz = req
        .tzid
        .as_deref()
        .unwrap_or("Asia/Hong_Kong")
        .parse()
        .map_err(|_| (StatusCode::BAD_REQUEST, "invalid tzid".into()))?;
    let ics_text = fetch_canvas_feed(&state.http_client, &trimmed_url).await?;
    let now = Utc::now();
    let report = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?
        .sync_canvas_ics_authoritative(&ics_text, tz, now)
        .map_err(map_sync_err)?;
    let _ = state.events_tx.send(DaemonWsEvent::CanvasFeedSynced {
        inserted_count: report.inserted_count,
        updated_count: report.updated_count,
        unchanged_count: report.unchanged_count,
        preserved_completed_count: report.preserved_completed_count,
        timestamp: now,
    });
    Ok(Json(report))
}

async fn complete_canvas_deadline(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
    Json(req): Json<CanvasCompleteRequest>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let now = Utc::now();
    let (rev, _) = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?
        .mark_canvas_completed_authoritative(id, req.is_completed, now)
        .map_err(map_sync_err)?;
    let _ = state.events_tx.send(DaemonWsEvent::DataChanged {
        entity_type: EntityKind::CanvasDeadline.as_str().to_string(),
        entity_id: id,
        rev,
        deleted: false,
        timestamp: now,
    });
    Ok(StatusCode::OK)
}

async fn update_canvas_deadline(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
    Json(req): Json<UpdateCanvasDeadlineRequest>,
) -> Result<Json<Value>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    // A feed refresh, deletion or completion must not slip between this read and write.
    let guard = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
    let Some((rev, false, json)) = guard
        .repo()
        .get_entity_snapshot("CANVAS_DEADLINE", id)
        .map_err(map_core_err)?
    else {
        return Err((StatusCode::NOT_FOUND, "canvas deadline not found".into()));
    };
    if rev != req.expected_rev {
        return Err((StatusCode::CONFLICT, "canvas deadline changed".into()));
    }
    let mut item: schedule_core::CanvasDeadline = serde_json::from_str(&json)
        .map_err(|e| (StatusCode::INTERNAL_SERVER_ERROR, e.to_string()))?;
    if let Some(due) = req.due {
        item.due_at_utc = due.due_at_utc;
        item.due_local_date = due.due_local_date;
        item.is_all_day = due.is_all_day;
        item.due_overridden = true;
    }
    item.display_date = req.display_date;
    item.manual_override = true;
    upsert_locked(&guard, &state.events_tx, EntityKind::CanvasDeadline, id, &item)
}

async fn delete_canvas_deadline(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    delete_and_broadcast(&state, EntityKind::CanvasDeadline, id)
}

async fn sis_preview(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(req): Json<SisPreviewRequest>,
) -> Result<Json<SisParsePreview>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state.modules.require_importer(modules::HKUST, None).await?;
    let guard = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
    let sem = guard
        .repo()
        .get_semester(req.semester_id)
        .map_err(map_core_err)?
        .ok_or_else(|| (StatusCode::NOT_FOUND, "semester not found".into()))?;
    drop(guard);
    let preview = HkustSisParser.parse(&req.html, &sem).map_err(map_core_err)?;
    Ok(Json(preview))
}

async fn sis_import(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(req): Json<SisImportRequest>,
) -> Result<Json<Vec<Course>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let adapter = req.preview_override.as_ref().map_or(modules::HKUST, |p| p.parser_id.as_str());
    state.modules.require_importer(adapter, req.expected_module_digest.as_deref()).await?;
    let now = Utc::now();
    let imported = {
        let guard = state
            .authority
            .lock()
            .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
        let sem = guard
            .repo()
            .get_semester(req.semester_id)
            .map_err(map_core_err)?
            .ok_or_else(|| (StatusCode::NOT_FOUND, "semester not found".into()))?;
        // Compare the exact set the user saw at confirmation, under the same authority
        // lock as the import. A phone edit, new class or changed week start invalidates it.
        if req.expected_semester_rev.is_some_and(|rev| sem.rev != rev) {
            return Err((StatusCode::CONFLICT, "semester changed".into()));
        }
        if req.replace_existing {
            let current = guard.repo().list_courses(Some(req.semester_id))
                .map_err(map_core_err)?
                .into_iter().map(|course| (course.id, course.rev)).collect();
            if req.expected_semester_rev.is_none() || req.expected_course_revisions.as_ref() != Some(&current) {
                return Err((StatusCode::CONFLICT, "courses changed".into()));
            }
        }
        let preview = match req.preview_override {
            Some(p) => p,
            None => HkustSisParser
                .parse(&req.html, &sem)
                .map_err(map_core_err)?,
        };
        guard
            .import_sis_authoritative(req.semester_id, &preview, req.replace_existing, now)
            .map_err(map_sync_err)?
    };
    for c in &imported {
        let _ = state.events_tx.send(DaemonWsEvent::DataChanged {
            entity_type: EntityKind::Course.as_str().to_string(),
            entity_id: c.id,
            rev: c.rev,
            deleted: false,
            timestamp: now,
        });
    }
    Ok(Json(imported))
}

async fn sync_status(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
) -> Result<Json<SyncStatusResponse>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let guard = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
    let endpoints: Vec<String> = list_local_lan_ips()
        .into_iter()
        .map(|ip| format!("{ip}:{}", state.lan_port))
        .collect();
    let devices = guard.pairing().list().map_err(map_sync_err)?;
    Ok(Json(SyncStatusResponse {
        server_device_id: guard.server_device_id.clone(),
        current_cursor: guard.current_cursor().map_err(map_sync_err)?,
        pending_conflicts: guard.count_pending_conflicts().map_err(map_sync_err)?,
        paired_devices_count: devices.iter().filter(|d| d.revoked_at.is_none()).count(),
        lan_endpoints: endpoints,
        cert_fingerprint_sha256: state.cert_fingerprint_sha256,
    }))
}

async fn create_pairing_ticket(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(req): Json<PairingTicketRequest>,
) -> Result<Json<PairingTicketInfo>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    if req.role == sync_engine::DeviceRole::Display && !state.modules.enabled(modules::DISPLAY).await {
        return Err(modules::disabled());
    }
    let ttl = req.ttl_secs.unwrap_or(300).clamp(30, 1800);
    let mut endpoints: Vec<String> = list_local_lan_ips()
        .into_iter()
        .map(|ip| format!("{ip}:{}", state.lan_port))
        .collect();
    endpoints.push(format!("127.0.0.1:{}", state.lan_port));
    let ticket = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?
        .pairing().issue(req.role, ttl, endpoints, &state.cert_fingerprint_sha256, Utc::now())
        .map_err(map_sync_err)?;
    Ok(Json(ticket))
}

async fn list_paired_devices(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
) -> Result<Json<Vec<PairedDeviceInfo>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let devices = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?
        .pairing().list()
        .map_err(map_sync_err)?;
    Ok(Json(devices))
}

async fn revoke_device(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(device_id): Path<String>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?
        .pairing().revoke(&device_id, Utc::now())
        .map_err(map_sync_err)?;
    Ok(StatusCode::NO_CONTENT)
}

async fn list_conflicts(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Query(q): Query<ConflictsQuery>,
) -> Result<Json<Vec<SyncConflictRecord>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let conflicts = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?
        .list_conflicts(q.pending_only)
        .map_err(map_sync_err)?;
    Ok(Json(conflicts))
}

async fn resolve_conflict(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(conflict_id): Path<Uuid>,
    Json(req): Json<ConflictResolutionRequest>,
) -> Result<Json<SyncConflictRecord>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let now = Utc::now();
    let resolved = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?
        .resolve_conflict(conflict_id, &req, now)
        .map_err(map_sync_err)?;
    let _ = state.events_tx.send(DaemonWsEvent::ConflictResolved {
        conflict_id: resolved.conflict_id,
        entity_type: resolved.entity_type.as_str().to_string(),
        entity_id: resolved.entity_id,
        resolution: serde_json::to_string(&resolved.resolution).unwrap_or_default(),
        timestamp: now,
    });
    Ok(Json(resolved))
}

// ----------------------------------------------------------------------
// AI Mail, Provider, Proposal Queue, Maintenance & Log Viewer Handlers
// ----------------------------------------------------------------------
#[derive(Debug, Deserialize)]
struct PutProviderConfigRequest {
    config: LlmProviderConfig,
    api_key: Option<String>,
}

#[derive(Debug, Deserialize)]
struct IngestRawEmailRequest {
    raw_eml: Option<String>,
    eml_base64: Option<String>,
    #[serde(default = "default_manual_source")]
    account_key: String,
    message_key: Option<String>,
}

fn default_manual_source() -> String {
    "manual-ingest".into()
}

#[derive(Debug, Deserialize)]
struct ParseCalendarPdfRequest {
    pdf_name: String,
    pdf_base64: String,
}

#[derive(Debug, Deserialize)]
struct ProposalsQuery {
    status: Option<String>,
}

#[derive(Debug, Deserialize)]
struct EditApproveProposalRequest {
    action: ProposalActionPayload,
}

#[derive(Debug, Deserialize)]
struct CleanupRequest {
    #[serde(default = "default_retention_days")]
    retention_days: i64,
}

fn default_retention_days() -> i64 {
    14
}

#[derive(Debug, Deserialize)]
struct SystemLogsQuery {
    level: Option<String>,
    module: Option<String>,
    search: Option<String>,
    limit: Option<usize>,
}

#[derive(Debug, Deserialize)]
struct AiLogsQuery {
    source_kind: Option<String>,
    search: Option<String>,
    limit: Option<usize>,
}

fn map_ai_err(err: AiMailError) -> (StatusCode, String) {
    let code = match err {
        AiMailError::MessageUnavailable => StatusCode::CONFLICT,
        AiMailError::MissingApiKey => StatusCode::PRECONDITION_FAILED,
        AiMailError::LlmHttp { status: 401 | 403, .. } => StatusCode::PRECONDITION_FAILED,
        AiMailError::LlmHttp { status: 429, .. } => StatusCode::TOO_MANY_REQUESTS,
        AiMailError::Http(_) => StatusCode::SERVICE_UNAVAILABLE,
        AiMailError::NotFound(_) => StatusCode::NOT_FOUND,
        AiMailError::Validation(_)
        | AiMailError::Capability(_)
        | AiMailError::Serialization(_)
        | AiMailError::Mime(_)
        | AiMailError::Pdf(_) => StatusCode::BAD_REQUEST,
        _ => StatusCode::INTERNAL_SERVER_ERROR,
    };
    (code, err.to_string())
}

async fn get_ai_provider_config(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
) -> Result<Json<LlmProviderConfig>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state
        .ai_mail
        .get_provider_config()
        .map(Json)
        .map_err(map_ai_err)
}

async fn put_ai_provider_config(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(req): Json<PutProviderConfigRequest>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state
        .ai_mail
        .set_provider_config(&req.config, req.api_key.as_deref())
        .map_err(map_ai_err)?;
    Ok(StatusCode::NO_CONTENT)
}

async fn list_mail_accounts(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
) -> Result<Json<Vec<MailAccountInfo>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state
        .ai_mail
        .list_mail_accounts()
        .map(Json)
        .map_err(map_ai_err)
}

async fn create_mail_account(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(req): Json<CreateMailAccountRequest>,
) -> Result<Json<MailAccountInfo>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state
        .ai_mail
        .add_mail_account(&req, Utc::now())
        .map(Json)
        .map_err(map_ai_err)
}

async fn connect_m365_oauth_account(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(req): Json<M365InteractiveOAuthRequest>,
) -> Result<Json<MailAccountInfo>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state
        .ai_mail
        .connect_m365_oauth_account(&req, Utc::now())
        .await
        .map(Json)
        .map_err(map_ai_err)
}

async fn delete_mail_account(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state.ai_mail.delete_mail_account(id).map_err(map_ai_err)?;
    Ok(StatusCode::NO_CONTENT)
}

#[derive(Deserialize)]
struct SyncWindow {
    days: u32,
}

async fn sync_mail_account(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Query(window): Query<SyncWindow>,
    Path(id): Path<Uuid>,
) -> Result<Json<SyncMailOutcome>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let out = state.ai_mail.sync_mail_account(id, window.days)
        .await
        .map_err(map_ai_err)?;
    Ok(Json(out))
}

async fn get_account_filter(
    State(state): State<DaemonAppState>, headers: HeaderMap, Path(id): Path<Uuid>,
) -> Result<Json<MailPreFilterConfig>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state.ai_mail.account_filter(id).map(Json).map_err(map_ai_err)
}

async fn put_account_filter(
    State(state): State<DaemonAppState>, headers: HeaderMap, Path(id): Path<Uuid>,
    Json(cfg): Json<MailPreFilterConfig>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state.ai_mail.set_account_filter(id, &cfg).map_err(map_ai_err)?;
    Ok(StatusCode::NO_CONTENT)
}

#[derive(Deserialize)]
struct FilterPage {
    limit: Option<i64>,
    offset: Option<i64>,
}

async fn filtered_messages(
    State(state): State<DaemonAppState>, headers: HeaderMap, Query(q): Query<FilterPage>,
) -> Result<Json<Vec<win_ai_mail::service::FilteredMessage>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state.ai_mail.filtered_messages(q.offset.unwrap_or(0), q.limit.unwrap_or(50))
        .map(Json).map_err(map_ai_err)
}

async fn get_mail_filter(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
) -> Result<Json<MailPreFilterConfig>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state.ai_mail.get_filter_config().map(Json).map_err(map_ai_err)
}

async fn put_mail_filter(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(cfg): Json<MailPreFilterConfig>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state.ai_mail.set_filter_config(&cfg).map_err(map_ai_err)?;
    Ok(StatusCode::NO_CONTENT)
}

async fn ingest_raw_email(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(req): Json<IngestRawEmailRequest>,
) -> Result<Json<IngestEmailOutcome>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let bytes = match (req.raw_eml, req.eml_base64) {
        (Some(text), None) => text.into_bytes(),
        (None, Some(encoded)) => decode_base64_simple(&encoded)
            .map_err(|e| (StatusCode::BAD_REQUEST, format!("invalid eml_base64: {e}")))?,
        _ => return Err((StatusCode::BAD_REQUEST, "Expected a single email".into())),
    };
    let key = req.message_key.unwrap_or_else(|| Uuid::now_v7().to_string());
    state.ai_mail.ingest_raw_email(&bytes, &req.account_key, &key).map(Json).map_err(map_ai_err)
}

async fn inbox_messages(
    State(state): State<DaemonAppState>, headers: HeaderMap,
) -> Result<Json<Vec<win_ai_mail::service::InboxMessage>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state.ai_mail.inbox_messages().map(Json).map_err(map_ai_err)
}

async fn get_inbox_message_content(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
) -> Result<Json<win_ai_mail::InboxMessageContent>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state.ai_mail.message_content(id).map(Json).map_err(map_ai_err)
}

async fn get_inbox_message_attachment(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path((id, index)): Path<(Uuid, usize)>,
) -> Result<impl IntoResponse, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let (bytes, mime_type, _name) = state
        .ai_mail
        .message_attachment_bytes(id, index)
        .map_err(map_ai_err)?;
    Ok((
        StatusCode::OK,
        [
            (header::CONTENT_TYPE, mime_type),
            (header::X_CONTENT_TYPE_OPTIONS, "nosniff".to_string()),
        ],
        bytes,
    ))
}

async fn restore_message(
    State(state): State<DaemonAppState>, headers: HeaderMap, Path(id): Path<Uuid>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state.ai_mail.restore_message(id).map_err(map_ai_err)?;
    Ok(StatusCode::NO_CONTENT)
}

async fn exclude_message(
    State(state): State<DaemonAppState>, headers: HeaderMap, Path(id): Path<Uuid>,
) -> Result<StatusCode, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state.ai_mail.exclude_message(id).map_err(map_ai_err)?;
    Ok(StatusCode::NO_CONTENT)
}

#[derive(Deserialize)]
struct SendMode {
    #[serde(default)]
    retry: bool,
}

async fn send_mail_to_ai(
    State(state): State<DaemonAppState>, headers: HeaderMap, Path(id): Path<Uuid>,
    Query(mode): Query<SendMode>,
) -> Result<Json<IngestEmailOutcome>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let snapshot = {
        let auth = state
            .authority
            .lock()
            .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
        auth.repo().load_snapshot().map_err(map_core_err)?
    };
    let outcome = state.ai_mail.send_mail_to_ai(id, &snapshot, mode.retry).await.map_err(map_ai_err)?;
    for p in &outcome.proposals {
        let _ = state.events_tx.send(DaemonWsEvent::ProposalCreated {
            proposal_id: p.id,
            source_type: p.source_type.as_str().to_string(),
            trace_id: p.trace_id,
            conflict_count: p.conflicts.len(),
            timestamp: Utc::now(),
        });
    }
    Ok(Json(outcome))
}

async fn parse_calendar_pdf(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(req): Json<ParseCalendarPdfRequest>,
) -> Result<Json<Value>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let pdf_bytes = decode_base64_simple(&req.pdf_base64)
        .map_err(|e| (StatusCode::BAD_REQUEST, format!("invalid pdf_base64: {e}")))?;
    let (trace_id, proposals) = state
        .ai_mail
        .parse_calendar_pdf(&req.pdf_name, &pdf_bytes)
        .await
        .map_err(map_ai_err)?;
    for p in &proposals {
        let _ = state.events_tx.send(DaemonWsEvent::ProposalCreated {
            proposal_id: p.id,
            source_type: p.source_type.as_str().to_string(),
            trace_id: p.trace_id,
            conflict_count: p.conflicts.len(),
            timestamp: Utc::now(),
        });
    }
    Ok(Json(serde_json::json!({
        "trace_id": trace_id,
        "proposals": proposals,
    })))
}

async fn list_ai_proposals(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Query(q): Query<ProposalsQuery>,
) -> Result<Json<Vec<AiProposal>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state
        .ai_mail
        .list_proposals(q.status.as_deref())
        .map(Json)
        .map_err(map_ai_err)
}

async fn approve_ai_proposal(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
) -> Result<Json<AiProposal>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let now = Utc::now();
    let p = {
        let auth = state
            .authority
            .lock()
            .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
        state
            .ai_mail
            .approve_proposal(id, None, &auth, now)
            .map_err(map_ai_err)?
    };
    let _ = state.events_tx.send(DaemonWsEvent::ProposalReviewed {
        proposal_id: p.id,
        status: p.status.as_str().to_string(),
        committed_entity_id: p.committed_entity_id,
        timestamp: now,
    });
    Ok(Json(p))
}

async fn edit_approve_ai_proposal(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
    Json(req): Json<EditApproveProposalRequest>,
) -> Result<Json<AiProposal>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let now = Utc::now();
    let p = {
        let auth = state
            .authority
            .lock()
            .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
        state
            .ai_mail
            .approve_proposal(id, Some(req.action), &auth, now)
            .map_err(map_ai_err)?
    };
    let _ = state.events_tx.send(DaemonWsEvent::ProposalReviewed {
        proposal_id: p.id,
        status: p.status.as_str().to_string(),
        committed_entity_id: p.committed_entity_id,
        timestamp: now,
    });
    Ok(Json(p))
}

async fn reject_ai_proposal(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(id): Path<Uuid>,
) -> Result<Json<AiProposal>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let now = Utc::now();
    let p = state.ai_mail.reject_proposal(id, now).map_err(map_ai_err)?;
    let _ = state.events_tx.send(DaemonWsEvent::ProposalReviewed {
        proposal_id: p.id,
        status: p.status.as_str().to_string(),
        committed_entity_id: None,
        timestamp: now,
    });
    Ok(Json(p))
}

async fn maintenance_cleanup(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(req): Json<CleanupRequest>,
) -> Result<Json<CleanupReport>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state
        .ai_mail
        .run_cleanup(req.retention_days, Utc::now())
        .map(Json)
        .map_err(map_ai_err)
}

async fn get_system_logs(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Query(q): Query<SystemLogsQuery>,
) -> Result<Json<Vec<SystemLogEntry>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state
        .ai_mail
        .query_system_logs(
            q.level.as_deref(),
            q.module.as_deref(),
            q.search.as_deref(),
            q.limit.unwrap_or(100),
        )
        .map(Json)
        .map_err(map_ai_err)
}

async fn get_ai_logs(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Query(q): Query<AiLogsQuery>,
) -> Result<Json<Vec<AiInvocationSummary>>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state
        .ai_mail
        .list_ai_traces(
            q.source_kind.as_deref(),
            q.search.as_deref(),
            q.limit.unwrap_or(50),
        )
        .map(Json)
        .map_err(map_ai_err)
}

async fn get_ai_log_detail(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path(trace_id): Path<Uuid>,
) -> Result<Json<AiInvocationRecord>, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    state
        .ai_mail
        .get_ai_trace(trace_id)
        .map_err(map_ai_err)?
        .map(Json)
        .ok_or_else(|| (StatusCode::NOT_FOUND, "ai trace not found".into()))
}

async fn get_ai_log_file_bytes(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Path((trace_id, file_id)): Path<(Uuid, Uuid)>,
) -> Result<impl IntoResponse, (StatusCode, String)> {
    check_bearer(&headers, &state.auth_token).map_err(|s| (s, "unauthorized".into()))?;
    let meta = state
        .ai_mail
        .get_ai_trace_file(trace_id, file_id)
        .map_err(map_ai_err)?
        .ok_or_else(|| (StatusCode::NOT_FOUND, "ai logged file not found".into()))?;
    let bytes = tokio::fs::read(&meta.local_cache_path)
        .await
        .map_err(|e| (StatusCode::NOT_FOUND, format!("cached file missing: {e}")))?;
    Ok(([(header::CONTENT_TYPE, meta.mime_type)], bytes))
}

fn decode_base64_simple(input: &str) -> Result<Vec<u8>, String> {
    // Accept MIME line breaks for compatibility, but reject truncated or invalid padding.
    let mut cleaned;
    let encoded = if input.bytes().any(|b| b.is_ascii_whitespace()) {
        cleaned = input.to_owned();
        cleaned.retain(|c| !c.is_ascii_whitespace());
        cleaned.as_str()
    } else {
        input
    };
    STANDARD.decode(encoded).map_err(|e| e.to_string())
}

fn normalize_canvas_feed_url(raw: &str) -> Result<String, (StatusCode, String)> {
    let trimmed = raw.trim();
    let lower = trimmed.to_ascii_lowercase();
    let normalized = if lower.starts_with("webcals://") {
        format!("https://{}", &trimmed["webcals://".len()..])
    } else if lower.starts_with("webcal://") {
        format!("https://{}", &trimmed["webcal://".len()..])
    } else {
        trimmed.to_string()
    };
    let norm_lower = normalized.to_ascii_lowercase();
    if !norm_lower.starts_with("https://") && !norm_lower.starts_with("http://") {
        return Err((
            StatusCode::BAD_REQUEST,
            "feed_url must start with http:// or https://".into(),
        ));
    }
    Ok(normalized)
}

async fn fetch_canvas_feed(http: &reqwest::Client, url: &str) -> Result<String, (StatusCode, String)> {
    let mut resp = http
        .get(url)
        .header(header::ACCEPT, "text/calendar, text/plain;q=0.9, */*;q=0.8")
        .header(header::ACCEPT_LANGUAGE, "en-US,en;q=0.9,zh-CN;q=0.8")
        .header(header::CACHE_CONTROL, "no-cache")
        .send()
        .await
        .map_err(|e| (StatusCode::BAD_GATEWAY, format!("canvas feed fetch failed: {}", e.without_url())))?;
    if !resp.status().is_success() {
        return Err((
            StatusCode::BAD_GATEWAY,
            format!("canvas feed returned HTTP {}", resp.status().as_u16()),
        ));
    }
    let mut buf = Vec::new();
    while let Some(chunk) = resp
        .chunk()
        .await
        .map_err(|e| (StatusCode::BAD_GATEWAY, format!("failed reading feed body: {}", e.without_url())))?
    {
        if buf.len().saturating_add(chunk.len()) > MAX_CANVAS_ICS_BYTES {
            return Err((
                StatusCode::PAYLOAD_TOO_LARGE,
                "canvas feed exceeds 16 MB limit".into(),
            ));
        }
        buf.extend_from_slice(&chunk);
    }
    String::from_utf8(buf)
        .map_err(|_| (StatusCode::BAD_GATEWAY, "canvas feed is not valid UTF-8".into()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pdf_payload_preserves_bytes_and_rejects_truncation() {
        assert_eq!(decode_base64_simple("JVBE\r\nRg==").unwrap(), b"%PDF");
        assert!(decode_base64_simple("JVBER").is_err());
        assert!(decode_base64_simple("JVBERg=A").is_err());
        let bytes = vec![0xFE; 2 * 1024 * 1024];
        assert_eq!(decode_base64_simple(&STANDARD.encode(&bytes)).unwrap(), bytes);
    }

    #[tokio::test]
    async fn canvas_feed_fetch_sends_user_agent_and_normalizes_webcal() {
        assert_eq!(
            normalize_canvas_feed_url("webcal://canvas.ust.hk/feeds/calendars/u.ics").unwrap(),
            "https://canvas.ust.hk/feeds/calendars/u.ics"
        );
        assert_eq!(
            normalize_canvas_feed_url("WEBCALS://canvas.ust.hk/feeds/calendars/u.ics").unwrap(),
            "https://canvas.ust.hk/feeds/calendars/u.ics"
        );

        let app = Router::new().route(
            "/feed.ics",
            get(|headers: HeaderMap| async move {
                let ua = headers.get(header::USER_AGENT).and_then(|v| v.to_str().ok()).unwrap_or("");
                let accept = headers.get(header::ACCEPT).and_then(|v| v.to_str().ok()).unwrap_or("");
                if ua.is_empty() || !accept.contains("text/calendar") {
                    return (StatusCode::FORBIDDEN, "missing browser headers".to_string());
                }
                (StatusCode::OK, "BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n".to_string())
            }),
        );
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        let server = tokio::spawn(async move {
            axum::serve(listener, app).await.unwrap();
        });

        let http = build_canvas_http_client().unwrap();
        let body = fetch_canvas_feed(&http, &format!("http://{addr}/feed.ics")).await.unwrap();
        assert!(body.contains("BEGIN:VCALENDAR"));
        server.abort();
    }
}
