pub mod authority;
pub mod discovery;
pub mod display;
pub mod lan_client;
pub mod protocol;
pub mod pairing;
pub use pairing::PairingStore;
pub mod replica;
pub mod storage;

pub use authority::AuthoritySyncEngine;
pub use discovery::{
    discover_lan_peers, list_local_lan_ips, parse_manual_endpoint, DiscoveredPeer,
    LanMdnsAdvertiser, ResolvedSyncEndpoint, MDNS_SERVICE_TYPE,
};
pub use lan_client::LanSyncHttpClient;
pub use protocol::{
    compute_differing_fields, compute_pairing_hmac_sha256, evaluate_revision_outcome,
    hmac_sha256_hex, sha256_hex, AuthorityChangeRecord, CanvasCompletionPayload,
    ConflictResolution, ConflictResolutionRequest, DeviceRole, EntityKind, OpApplyStatus, OpKind,
    OpLogRecord, PairRequest, PairResponse, PairedDeviceInfo, PairingTicketInfo, RevisionOutcome,
    SyncBatchRequest, SyncBatchResponse, SyncConflictRecord, SyncError,
};
pub use replica::ReplicaSyncEngine;
pub use storage::{get_meta, init_sync_schema, set_meta};

#[cfg(test)]
mod tests {
    use chrono::Utc;
    use uuid::Uuid;

    use super::*;

    #[test]
    fn revision_evaluation_routes_concurrent_edits_to_conflict_except_canvas_completion() {
        assert_eq!(
            evaluate_revision_outcome(EntityKind::PersonalEvent, OpKind::Upsert, 3, 3),
            RevisionOutcome::ApplyClean
        );
        assert_eq!(
            evaluate_revision_outcome(EntityKind::PersonalEvent, OpKind::Upsert, 3, 4),
            RevisionOutcome::EnqueueConflict
        );
        assert_eq!(
            evaluate_revision_outcome(
                EntityKind::CanvasDeadline,
                OpKind::CanvasMarkCompleted,
                1,
                2
            ),
            RevisionOutcome::AutoMergeCanvasCompletion
        );
    }

    #[test]
    fn oplog_roundtrips_json_with_uuid_v7() {
        let op = OpLogRecord::new(
            "android-pixel",
            EntityKind::Activity,
            Uuid::now_v7(),
            OpKind::Upsert,
            2,
            r#"{"title":"Robotics Club"}"#,
            Utc::now(),
        );
        assert_eq!(op.op_id.get_version_num(), 7);
        let json = serde_json::to_string(&op).unwrap();
        let decoded: OpLogRecord = serde_json::from_str(&json).unwrap();
        assert_eq!(op, decoded);
    }
}
