use std::collections::BTreeSet;
use std::fmt;
use std::str::FromStr;

use chrono::{DateTime, Utc};
use schedule_core::CoreError;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use thiserror::Error;
use uuid::Uuid;

#[derive(Debug, Error)]
pub enum SyncError {
    #[error("pairing code or device token invalid, expired, or revoked")]
    Unauthorized,
    #[error("too many failed pairing attempts")]
    RateLimited,
    #[error("address did not answer as a Scheduler LAN service")]
    WrongService,
    #[error("invalid endpoint: {0}")]
    InvalidEndpoint(String),
    #[error("not found: {0}")]
    NotFound(String),
    #[error("conflict detected on {entity_type:?} ({entity_id})")]
    ConflictDetected {
        entity_type: EntityKind,
        entity_id: Uuid,
    },
    #[error("core error: {0}")]
    Core(#[from] CoreError),
    #[error("database error: {0}")]
    Database(#[from] rusqlite::Error),
    #[error("serialization error: {0}")]
    Serialization(#[from] serde_json::Error),
    #[error("http error: {0}")]
    Http(#[from] reqwest::Error),
    #[error("discovery error: {0}")]
    Discovery(String),
    #[error("certificate pin mismatch: expected {expected}, got {actual}")]
    CertificatePinMismatch { expected: String, actual: String },
    #[error("pairing HMAC verification failed")]
    PairingProofMismatch,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum EntityKind {
    Semester,
    Course,
    CourseSlot,
    Exam,
    Activity,
    PersonalEvent,
    RecurrenceException,
    Holiday,
    CalendarDayOverride,
    CourseInstanceOverride,
    CanvasDeadline,
}

impl EntityKind {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Semester => "SEMESTER",
            Self::Course => "COURSE",
            Self::CourseSlot => "COURSE_SLOT",
            Self::Exam => "EXAM",
            Self::Activity => "ACTIVITY",
            Self::PersonalEvent => "PERSONAL_EVENT",
            Self::RecurrenceException => "RECURRENCE_EXCEPTION",
            Self::Holiday => "HOLIDAY",
            Self::CalendarDayOverride => "CALENDAR_DAY_OVERRIDE",
            Self::CourseInstanceOverride => "COURSE_INSTANCE_OVERRIDE",
            Self::CanvasDeadline => "CANVAS_DEADLINE",
        }
    }

    /// Dependency tier for foreign-key-safe topological apply order.
    pub fn dependency_tier(self) -> u8 {
        match self {
            Self::Semester => 0,
            Self::Course => 1,
            Self::CourseSlot => 2,
            _ => 3,
        }
    }
}

impl fmt::Display for EntityKind {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.as_str())
    }
}

impl FromStr for EntityKind {
    type Err = SyncError;

    fn from_str(s: &str) -> Result<Self, Self::Err> {
        match s {
            "SEMESTER" => Ok(Self::Semester),
            "COURSE" => Ok(Self::Course),
            "COURSE_SLOT" => Ok(Self::CourseSlot),
            "EXAM" => Ok(Self::Exam),
            "ACTIVITY" => Ok(Self::Activity),
            "PERSONAL_EVENT" => Ok(Self::PersonalEvent),
            "RECURRENCE_EXCEPTION" => Ok(Self::RecurrenceException),
            "HOLIDAY" => Ok(Self::Holiday),
            "CALENDAR_DAY_OVERRIDE" => Ok(Self::CalendarDayOverride),
            "COURSE_INSTANCE_OVERRIDE" => Ok(Self::CourseInstanceOverride),
            "CANVAS_DEADLINE" => Ok(Self::CanvasDeadline),
            other => Err(SyncError::NotFound(format!("unknown entity kind '{other}'"))),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum OpKind {
    Upsert,
    Delete,
    CanvasMarkCompleted,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CanvasCompletionPayload {
    pub is_completed: bool,
    pub completed_at: Option<DateTime<Utc>>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct OpLogRecord {
    pub op_id: Uuid,
    pub device_id: String,
    pub entity_type: EntityKind,
    pub entity_id: Uuid,
    pub op_kind: OpKind,
    pub base_rev: i64,
    pub payload_json: String,
    pub created_at: DateTime<Utc>,
}

impl OpLogRecord {
    pub fn new(
        device_id: impl Into<String>,
        entity_type: EntityKind,
        entity_id: Uuid,
        op_kind: OpKind,
        base_rev: i64,
        payload_json: impl Into<String>,
        created_at: DateTime<Utc>,
    ) -> Self {
        Self {
            op_id: Uuid::now_v7(),
            device_id: device_id.into(),
            entity_type,
            entity_id,
            op_kind,
            base_rev,
            payload_json: payload_json.into(),
            created_at,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "status", rename_all = "SCREAMING_SNAKE_CASE")]
pub enum OpApplyStatus {
    Applied {
        op_id: Uuid,
        new_rev: i64,
        sync_seq: i64,
    },
    AutoMerged {
        op_id: Uuid,
        new_rev: i64,
        sync_seq: i64,
    },
    ConflictQueued {
        op_id: Uuid,
        conflict_id: Uuid,
        windows_rev: i64,
    },
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct AuthorityChangeRecord {
    pub sync_seq: i64,
    pub entity_type: EntityKind,
    pub entity_id: Uuid,
    pub rev: i64,
    pub is_deleted: bool,
    pub deleted_at: Option<DateTime<Utc>>,
    pub snapshot_json: String,
    pub updated_at: DateTime<Utc>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SyncBatchRequest {
    pub history_id: Option<Uuid>,
    pub device_id: String,
    pub since_cursor: i64,
    pub ops: Vec<OpLogRecord>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SyncBatchResponse {
    pub history_id: Uuid,
    pub server_device_id: String,
    pub new_cursor: i64,
    pub op_statuses: Vec<OpApplyStatus>,
    pub changes: Vec<AuthorityChangeRecord>,
    pub pending_conflicts: usize,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum ConflictResolution {
    Pending,
    KeepWindows,
    KeepAndroid,
    MergedFields,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "strategy", rename_all = "SCREAMING_SNAKE_CASE")]
pub enum ConflictResolutionRequest {
    KeepWindows,
    KeepAndroid,
    MergedFields { merged_payload_json: String },
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SyncConflictRecord {
    pub conflict_id: Uuid,
    pub source_op_id: Uuid,
    pub device_id: String,
    pub entity_type: EntityKind,
    pub entity_id: Uuid,
    pub windows_rev: i64,
    pub android_base_rev: i64,
    pub windows_snapshot_json: String,
    pub android_op_kind: OpKind,
    pub android_payload_json: String,
    pub differing_fields: Vec<String>,
    pub resolution: ConflictResolution,
    pub resolved_payload_json: Option<String>,
    pub created_at: DateTime<Utc>,
    pub resolved_at: Option<DateTime<Utc>>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum DeviceRole {
    Sync,
    Display,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PairingTicketInfo {
    pub role: DeviceRole,
    pub pairing_code_6digit: String,
    pub host_endpoints: Vec<String>,
    pub cert_fingerprint_sha256: String,
    pub expires_at: DateTime<Utc>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PairRequest {
    /// Optional client constraints, never used to assign permissions.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expected_role: Option<DeviceRole>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expected_server_id: Option<String>,
    pub pairing_code: String,
    pub device_id: String,
    pub device_name: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PairResponse {
    pub role: DeviceRole,
    pub server_device_id: String,
    pub device_token: String,
    pub cert_fingerprint_sha256: String,
    pub hmac_proof_hex: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PairedDeviceInfo {
    pub role: DeviceRole,
    pub device_id: String,
    pub device_name: String,
    pub paired_at: DateTime<Utc>,
    pub last_seen_at: Option<DateTime<Utc>>,
    pub revoked_at: Option<DateTime<Utc>>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RevisionOutcome {
    ApplyClean,
    AutoMergeCanvasCompletion,
    EnqueueConflict,
}

/// Evaluates whether an incoming Android operation applies cleanly, auto-merges
/// (for Canvas DDL completion protection), or must enter the Windows conflict queue.
pub fn evaluate_revision_outcome(
    entity_type: EntityKind,
    op_kind: OpKind,
    android_base_rev: i64,
    authority_rev: i64,
) -> RevisionOutcome {
    if android_base_rev == authority_rev {
        return RevisionOutcome::ApplyClean;
    }
    if entity_type == EntityKind::CanvasDeadline && op_kind == OpKind::CanvasMarkCompleted {
        return RevisionOutcome::AutoMergeCanvasCompletion;
    }
    RevisionOutcome::EnqueueConflict
}

/// Returns sorted top-level JSON field names that differ between Windows and Android snapshots,
/// excluding bookkeeping fields `rev` and `updated_at`.
pub fn compute_differing_fields(windows_json: &str, android_json: &str) -> Vec<String> {
    let win_val: serde_json::Value =
        serde_json::from_str(windows_json).unwrap_or(serde_json::Value::Null);
    let and_val: serde_json::Value =
        serde_json::from_str(android_json).unwrap_or(serde_json::Value::Null);

    let (Some(win_map), Some(and_map)) = (win_val.as_object(), and_val.as_object()) else {
        return vec!["*".to_string()];
    };

    let mut keys = BTreeSet::new();
    for k in win_map.keys().chain(and_map.keys()) {
        if k == "rev" || k == "updated_at" {
            continue;
        }
        keys.insert(k.as_str());
    }

    keys.into_iter()
        .filter(|k| win_map.get(*k) != and_map.get(*k))
        .map(str::to_string)
        .collect()
}

pub fn sha256_hex(input: &[u8]) -> String {
    let digest = Sha256::digest(input);
    bytes_to_hex(&digest)
}

/// Pure RFC 2104 HMAC-SHA256 over `sha2::Sha256`, binding a pairing proof to the server's TLS cert.
pub fn compute_pairing_hmac_sha256(
    pairing_code: &str,
    cert_fingerprint_sha256: &str,
    device_token: &str,
) -> String {
    let msg = format!("{cert_fingerprint_sha256}:{device_token}");
    hmac_sha256_hex(pairing_code.as_bytes(), msg.as_bytes())
}

pub fn hmac_sha256_hex(key: &[u8], message: &[u8]) -> String {
    const BLOCK_SIZE: usize = 64;
    let mut padded_key = [0u8; BLOCK_SIZE];
    if key.len() > BLOCK_SIZE {
        let h = Sha256::digest(key);
        padded_key[..h.len()].copy_from_slice(&h);
    } else {
        padded_key[..key.len()].copy_from_slice(key);
    }

    let mut ipad = [0x36u8; BLOCK_SIZE];
    let mut opad = [0x5cu8; BLOCK_SIZE];
    for i in 0..BLOCK_SIZE {
        ipad[i] ^= padded_key[i];
        opad[i] ^= padded_key[i];
    }

    let mut inner = Sha256::new();
    inner.update(ipad);
    inner.update(message);
    let inner_hash = inner.finalize();

    let mut outer = Sha256::new();
    outer.update(opad);
    outer.update(inner_hash);
    bytes_to_hex(&outer.finalize())
}

pub(crate) fn bytes_to_hex(bytes: &[u8]) -> String {
    let mut s = String::with_capacity(bytes.len() * 2);
    for b in bytes {
        use std::fmt::Write;
        let _ = write!(&mut s, "{b:02x}");
    }
    s
}

pub(crate) fn generate_random_hex_token() -> String {
    format!("{}{}", Uuid::new_v4().simple(), Uuid::new_v4().simple())
}

pub(crate) fn generate_6digit_code() -> String {
    let bytes = *Uuid::new_v4().as_bytes();
    let val = u32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]) % 1_000_000;
    format!("{val:06}")
}
