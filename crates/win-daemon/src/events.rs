use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "SCREAMING_SNAKE_CASE")]
pub enum DaemonWsEvent {
    DataChanged {
        entity_type: String,
        entity_id: Uuid,
        rev: i64,
        deleted: bool,
        timestamp: DateTime<Utc>,
    },
    CanvasFeedSynced {
        inserted_count: usize,
        updated_count: usize,
        unchanged_count: usize,
        preserved_completed_count: usize,
        timestamp: DateTime<Utc>,
    },
    SyncCompleted {
        device_id: String,
        applied_ops: usize,
        auto_merged_ops: usize,
        queued_conflicts: usize,
        new_cursor: i64,
        timestamp: DateTime<Utc>,
    },
    ConflictDetected {
        conflict_id: Uuid,
        entity_type: String,
        entity_id: Uuid,
        device_id: String,
        timestamp: DateTime<Utc>,
    },
    ConflictResolved {
        conflict_id: Uuid,
        entity_type: String,
        entity_id: Uuid,
        resolution: String,
        timestamp: DateTime<Utc>,
    },
    DevicePaired {
        device_id: String,
        device_name: String,
        timestamp: DateTime<Utc>,
    },
    ProposalCreated {
        proposal_id: Uuid,
        source_type: String,
        trace_id: Option<Uuid>,
        conflict_count: usize,
        timestamp: DateTime<Utc>,
    },
    ProposalReviewed {
        proposal_id: Uuid,
        status: String,
        committed_entity_id: Option<Uuid>,
        timestamp: DateTime<Utc>,
    },
}
