use std::collections::HashSet;
use std::str::FromStr;

use chrono::{DateTime, Utc};
use rusqlite::params;
use schedule_core::ScheduleRepository;
use uuid::Uuid;

use crate::protocol::{
    CanvasCompletionPayload, EntityKind, OpApplyStatus, OpKind, OpLogRecord, SyncBatchRequest,
    SyncBatchResponse, SyncError,
};
use crate::storage::{get_meta, init_sync_schema, set_meta};

/// Android offline-editable replica sync engine wrapping a local `ScheduleRepository`.
pub struct ReplicaSyncEngine {
    pub device_id: String,
    repo: ScheduleRepository,
}

impl ReplicaSyncEngine {
    pub fn new(device_id: impl Into<String>, repo: ScheduleRepository) -> Result<Self, SyncError> {
        init_sync_schema(repo.connection())?;
        let device_id = device_id.into();
        set_meta(repo.connection(), "replica_device_id", &device_id)?;
        Ok(Self { device_id, repo })
    }

    pub fn repo(&self) -> &ScheduleRepository {
        &self.repo
    }

    pub fn last_cursor(&self) -> Result<i64, SyncError> {
        let val = get_meta(self.repo.connection(), "last_authority_cursor")?;
        Ok(val.and_then(|s| s.parse().ok()).unwrap_or(0))
    }

    /// Applies a local upsert immediately (offline-first) and records an `OpLogRecord`
    /// carrying the entity's pre-edit `base_rev`.
    pub fn apply_local_upsert(
        &self,
        entity_type: EntityKind,
        entity_id: Uuid,
        payload_json: &str,
        now: DateTime<Utc>,
    ) -> Result<OpLogRecord, SyncError> {
        let tx = self.repo.connection().unchecked_transaction()?;
        let existing = self
            .repo
            .get_entity_snapshot(entity_type.as_str(), entity_id)?;
        let base_rev = existing.map(|(rev, _, _)| rev).unwrap_or(0);
        let local_rev = base_rev + 1;
        let canonical = self.repo.apply_entity_snapshot(
            entity_type.as_str(),
            entity_id,
            local_rev,
            None,
            payload_json,
            now,
        )?;
        let op = OpLogRecord::new(
            &self.device_id,
            entity_type,
            entity_id,
            OpKind::Upsert,
            base_rev,
            canonical,
            now,
        );
        self.insert_oplog(&op)?;
        tx.commit()?;
        Ok(op)
    }

    pub fn apply_local_delete(
        &self,
        entity_type: EntityKind,
        entity_id: Uuid,
        now: DateTime<Utc>,
    ) -> Result<OpLogRecord, SyncError> {
        let tx = self.repo.connection().unchecked_transaction()?;
        let (base_rev, _, snapshot_json) = self
            .repo
            .get_entity_snapshot(entity_type.as_str(), entity_id)?
            .ok_or_else(|| SyncError::NotFound(format!("{entity_type} {entity_id}")))?;
        let local_rev = base_rev + 1;
        let canonical = self.repo.apply_entity_snapshot(
            entity_type.as_str(),
            entity_id,
            local_rev,
            Some(now),
            &snapshot_json,
            now,
        )?;
        let op = OpLogRecord::new(
            &self.device_id,
            entity_type,
            entity_id,
            OpKind::Delete,
            base_rev,
            canonical,
            now,
        );
        self.insert_oplog(&op)?;
        tx.commit()?;
        Ok(op)
    }

    pub fn apply_local_canvas_complete(
        &self,
        deadline_id: Uuid,
        completed: bool,
        now: DateTime<Utc>,
    ) -> Result<OpLogRecord, SyncError> {
        let tx = self.repo.connection().unchecked_transaction()?;
        let (base_rev, _, _) = self
            .repo
            .get_entity_snapshot("CANVAS_DEADLINE", deadline_id)?
            .ok_or_else(|| SyncError::NotFound(format!("canvas_deadline {deadline_id}")))?;
        let local_rev = base_rev + 1;
        self.repo.merge_canvas_completion_only(
            deadline_id,
            completed,
            completed.then_some(now),
            local_rev,
            now,
        )?;
        let payload = serde_json::to_string(&CanvasCompletionPayload {
            is_completed: completed,
            completed_at: completed.then_some(now),
        })?;
        let op = OpLogRecord::new(
            &self.device_id,
            EntityKind::CanvasDeadline,
            deadline_id,
            OpKind::CanvasMarkCompleted,
            base_rev,
            payload,
            now,
        );
        self.insert_oplog(&op)?;
        tx.commit()?;
        Ok(op)
    }

    fn insert_oplog(&self, op: &OpLogRecord) -> Result<(), SyncError> {
        self.repo.connection().execute(
            r#"
            INSERT INTO client_oplog (
                op_id, device_id, entity_type, entity_id, op_kind, base_rev, payload_json, created_at, synced_at
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, NULL)
            "#,
            params![
                op.op_id.to_string(),
                op.device_id,
                op.entity_type.as_str(),
                op.entity_id.to_string(),
                serde_json::to_string(&op.op_kind)?,
                op.base_rev,
                op.payload_json,
                op.created_at.to_rfc3339(),
            ],
        )?;
        Ok(())
    }

    pub fn pending_ops_count(&self) -> Result<usize, SyncError> {
        let count: i64 = self.repo.connection().query_row(
            "SELECT COUNT(*) FROM client_oplog WHERE synced_at IS NULL",
            [],
            |r| r.get(0),
        )?;
        Ok(count as usize)
    }

    pub fn prepare_sync_request(&self) -> Result<SyncBatchRequest, SyncError> {
        let since_cursor = self.last_cursor()?;
        let mut stmt = self.repo.connection().prepare(
            r#"
            SELECT op_id, device_id, entity_type, entity_id, op_kind, base_rev, payload_json, created_at
            FROM client_oplog
            WHERE synced_at IS NULL
            ORDER BY local_seq ASC
            "#,
        )?;
        let rows = stmt.query_map([], |r| {
            Ok((
                r.get::<_, String>(0)?,
                r.get::<_, String>(1)?,
                r.get::<_, String>(2)?,
                r.get::<_, String>(3)?,
                r.get::<_, String>(4)?,
                r.get::<_, i64>(5)?,
                r.get::<_, String>(6)?,
                r.get::<_, String>(7)?,
            ))
        })?;
        let mut ops = Vec::new();
        for item in rows {
            let (op_id_s, dev, et_s, eid_s, ok_s, base_rev, payload_json, ca_s) = item?;
            ops.push(OpLogRecord {
                op_id: Uuid::parse_str(&op_id_s).map_err(|e| SyncError::NotFound(e.to_string()))?,
                device_id: dev,
                entity_type: EntityKind::from_str(&et_s)?,
                entity_id: Uuid::parse_str(&eid_s)
                    .map_err(|e| SyncError::NotFound(e.to_string()))?,
                op_kind: serde_json::from_str(&ok_s)?,
                base_rev,
                payload_json,
                created_at: DateTime::parse_from_rfc3339(&ca_s)
                    .map(|dt| dt.with_timezone(&Utc))
                    .map_err(|e| SyncError::NotFound(e.to_string()))?,
            });
        }
        let history_id = get_meta(self.repo.connection(), "last_authority_history")?
            .map(|raw| Uuid::parse_str(&raw).map_err(|_| SyncError::InvalidEndpoint("invalid history id".into())))
            .transpose()?;
        Ok(SyncBatchRequest {
            history_id,
            device_id: self.device_id.clone(),
            since_cursor,
            ops,
        })
    }

    /// Marks acknowledged ops as synced, applies authoritative changes in dependency order
    /// (preserving any newer unsynced local edits made concurrently), and advances cursor.
    pub fn apply_sync_response(
        &self,
        resp: &SyncBatchResponse,
        now: DateTime<Utc>,
    ) -> Result<(), SyncError> {
        let conn = self.repo.connection();
        let tx = conn.unchecked_transaction()?;
        if resp.new_cursor < self.last_cursor()? {
            return Err(SyncError::InvalidEndpoint("stale authority cursor".into()));
        }
        if self.last_cursor()? > 0 && get_meta(conn, "last_authority_history")?
            .is_some_and(|id| id != resp.history_id.to_string()) {
            return Err(SyncError::InvalidEndpoint("authority history changed".into()));
        }
        for status in &resp.op_statuses {
            let op_id = match status {
                OpApplyStatus::Applied { op_id, .. }
                | OpApplyStatus::AutoMerged { op_id, .. }
                | OpApplyStatus::ConflictQueued { op_id, .. } => op_id,
            };
            conn.execute(
                "UPDATE client_oplog SET synced_at = ?1 WHERE op_id = ?2",
                params![now.to_rfc3339(), op_id.to_string()],
            )?;
        }

        // Entities that still have unsynced local ops must not be clobbered before those push.
        let mut dirty_entities: HashSet<(EntityKind, Uuid)> = HashSet::new();
        {
            let mut stmt = conn.prepare(
                "SELECT entity_type, entity_id FROM client_oplog WHERE synced_at IS NULL",
            )?;
            let rows = stmt.query_map([], |r| Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?)))?;
            for item in rows {
                let (et_s, eid_s) = item?;
                dirty_entities.insert((
                    EntityKind::from_str(&et_s)?,
                    Uuid::parse_str(&eid_s).map_err(|e| SyncError::NotFound(e.to_string()))?,
                ));
            }
        }

        let mut changes = resp.changes.clone();
        changes.sort_by_key(|c| (c.entity_type.dependency_tier(), c.sync_seq));

        conn.execute_batch("PRAGMA defer_foreign_keys = ON;")?;
        for change in changes {
            if dirty_entities.contains(&(change.entity_type, change.entity_id)) {
                continue;
            }
            // Upgrade an in-flight batch from a PC that has not restarted
            // since the v4 log migration was installed.
            let upgraded = crate::storage::upgrade_slot_days(change.entity_type, &change.snapshot_json)?;
            self.repo.apply_entity_snapshot(
                change.entity_type.as_str(),
                change.entity_id,
                change.rev,
                change.deleted_at,
                upgraded.as_deref().unwrap_or(&change.snapshot_json),
                change.updated_at,
            )?;
        }

        // Keep the verified display provenance in the same transaction as
        // replay. Pairing, disconnection and failed pulls cannot advance it.
        set_meta(conn, "last_authority_id", &resp.server_device_id)?;
        set_meta(conn, "last_authority_history", &resp.history_id.to_string())?;
        set_meta(conn, "last_authority_time", &now.to_rfc3339())?;
        set_meta(conn, "last_authority_conflicts", &resp.pending_conflicts.to_string())?;
        set_meta(conn, "last_authority_cursor", &resp.new_cursor.to_string())?;
        tx.commit()?;
        Ok(())
    }
}
