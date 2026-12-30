use std::collections::HashMap;
use std::str::FromStr;

use chrono::{DateTime, Utc};
use rusqlite::{params, OptionalExtension};
use schedule_core::{CanvasSyncReport, ScheduleRepository, SisParsePreview};
use uuid::Uuid;

use crate::protocol::{
    compute_differing_fields, evaluate_revision_outcome,
    AuthorityChangeRecord,
    CanvasCompletionPayload, ConflictResolution, ConflictResolutionRequest, EntityKind,
    OpApplyStatus, OpKind, OpLogRecord, RevisionOutcome, SyncBatchRequest, SyncBatchResponse, SyncConflictRecord,
    SyncError,
};
use crate::storage::{get_meta, init_sync_schema, set_meta};

/// Windows authoritative sync engine wrapping a `ScheduleRepository`.
pub struct AuthoritySyncEngine {
    pub server_device_id: String,
    pub history_id: Uuid,
    repo: ScheduleRepository,
}

impl AuthoritySyncEngine {
    pub fn new(repo: ScheduleRepository) -> Result<Self, SyncError> {
        init_sync_schema(repo.connection())?;
        let server_device_id = match get_meta(repo.connection(), "server_device_id")? {
            Some(id) => id,
            None => {
                let id = format!("win-{}", Uuid::now_v7().simple());
                set_meta(repo.connection(), "server_device_id", &id)?;
                id
            }
        };
        let history_id = match get_meta(repo.connection(), "authority_history_id")? {
            Some(raw) => Uuid::parse_str(&raw).map_err(|_| SyncError::NotFound("history id".into()))?,
            None => {
                let id = Uuid::new_v4();
                set_meta(repo.connection(), "authority_history_id", &id.to_string())?;
                id
            }
        };
        let engine = Self {
            history_id,
            server_device_id,
            repo,
        };
        engine.seed_changelog_if_empty(Utc::now())?;
        Ok(engine)
    }

    pub fn repo(&self) -> &ScheduleRepository {
        &self.repo
    }

    fn seed_changelog_if_empty(&self, now: DateTime<Utc>) -> Result<(), SyncError> {
        let count: i64 = self.repo.connection().query_row(
            "SELECT COUNT(*) FROM authority_changelog",
            [],
            |r| r.get(0),
        )?;
        if count > 0 {
            return Ok(());
        }
        for (kind_s, id, rev, json) in self.repo.list_all_active_entity_snapshots()? {
            self.append_changelog(
                EntityKind::from_str(kind_s)?,
                id,
                rev,
                false,
                None,
                &json,
                None,
                now,
            )?;
        }
        Ok(())
    }

    #[allow(clippy::too_many_arguments)]
    fn append_changelog(
        &self,
        entity_type: EntityKind,
        entity_id: Uuid,
        rev: i64,
        is_deleted: bool,
        deleted_at: Option<DateTime<Utc>>,
        snapshot_json: &str,
        source_op_id: Option<Uuid>,
        now: DateTime<Utc>,
    ) -> Result<i64, SyncError> {
        self.repo.connection().execute(
            r#"
            INSERT INTO authority_changelog (
                entity_type, entity_id, rev, is_deleted, deleted_at, snapshot_json, source_op_id, updated_at
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
            "#,
            params![
                entity_type.as_str(),
                entity_id.to_string(),
                rev,
                if is_deleted { 1i64 } else { 0i64 },
                deleted_at.map(|d| d.to_rfc3339()),
                snapshot_json,
                source_op_id.map(|u| u.to_string()),
                now.to_rfc3339(),
            ],
        )?;
        Ok(self.repo.connection().last_insert_rowid())
    }

    pub fn current_cursor(&self) -> Result<i64, SyncError> {
        let max_seq: Option<i64> = self.repo.connection().query_row(
            "SELECT MAX(sync_seq) FROM authority_changelog",
            [],
            |r| r.get(0),
        )?;
        Ok(max_seq.unwrap_or(0))
    }

    // ------------------------------------------------------------------
    // Authoritative local mutations (always append to authority_changelog)
    // ------------------------------------------------------------------
    pub fn upsert_authoritative(
        &self,
        entity_type: EntityKind,
        entity_id: Uuid,
        payload_json: &str,
        now: DateTime<Utc>,
    ) -> Result<(i64, i64, String), SyncError> {
        let existing = self
            .repo
            .get_entity_snapshot(entity_type.as_str(), entity_id)?;
        let new_rev = existing.map(|(rev, _, _)| rev + 1).unwrap_or(1);
        let canonical = self.repo.apply_entity_snapshot(
            entity_type.as_str(),
            entity_id,
            new_rev,
            None,
            payload_json,
            now,
        )?;
        let sync_seq = self.append_changelog(
            entity_type,
            entity_id,
            new_rev,
            false,
            None,
            &canonical,
            None,
            now,
        )?;
        Ok((new_rev, sync_seq, canonical))
    }

    pub fn delete_authoritative(
        &self,
        entity_type: EntityKind,
        entity_id: Uuid,
        now: DateTime<Utc>,
    ) -> Result<(i64, i64), SyncError> {
        let (rev, _, snapshot_json) = self
            .repo
            .get_entity_snapshot(entity_type.as_str(), entity_id)?
            .ok_or_else(|| SyncError::NotFound(format!("{entity_type} {entity_id}")))?;
        let new_rev = rev + 1;
        let canonical = self.repo.apply_entity_snapshot(
            entity_type.as_str(),
            entity_id,
            new_rev,
            Some(now),
            &snapshot_json,
            now,
        )?;
        let sync_seq = self.append_changelog(
            entity_type,
            entity_id,
            new_rev,
            true,
            Some(now),
            &canonical,
            None,
            now,
        )?;
        Ok((new_rev, sync_seq))
    }

    pub fn mark_canvas_completed_authoritative(
        &self,
        id: Uuid,
        completed: bool,
        now: DateTime<Utc>,
    ) -> Result<(i64, i64), SyncError> {
        let (rev, is_del, _) = self
            .repo
            .get_entity_snapshot("CANVAS_DEADLINE", id)?
            .ok_or_else(|| SyncError::NotFound(format!("canvas_deadline {id}")))?;
        if is_del {
            return Err(SyncError::NotFound(format!("canvas_deadline {id} deleted")));
        }
        let new_rev = rev + 1;
        let merged = self.repo.merge_canvas_completion_only(
            id,
            completed,
            completed.then_some(now),
            new_rev,
            now,
        )?;
        let canonical = serde_json::to_string(&merged)?;
        let seq = self.append_changelog(
            EntityKind::CanvasDeadline,
            id,
            new_rev,
            false,
            None,
            &canonical,
            None,
            now,
        )?;
        Ok((new_rev, seq))
    }

    pub fn sync_canvas_ics_authoritative(
        &self,
        ics_text: &str,
        default_tz: chrono_tz::Tz,
        now: DateTime<Utc>,
    ) -> Result<CanvasSyncReport, SyncError> {
        let before: HashMap<Uuid, i64> = schedule_core::list_canvas_deadlines(self.repo.connection())?
            .into_iter()
            .map(|d| (d.id, d.rev))
            .collect();
        let report = self.repo.sync_canvas_ics(ics_text, default_tz, now)?;
        let after = schedule_core::list_canvas_deadlines(self.repo.connection())?;
        for item in after {
            let changed = match before.get(&item.id) {
                None => true,
                Some(&old_rev) => item.rev > old_rev,
            };
            if changed {
                let json = serde_json::to_string(&item)?;
                self.append_changelog(
                    EntityKind::CanvasDeadline,
                    item.id,
                    item.rev,
                    false,
                    None,
                    &json,
                    None,
                    now,
                )?;
            }
        }
        Ok(report)
    }

    pub fn import_sis_authoritative(
        &self,
        semester_id: Uuid,
        preview: &SisParsePreview,
        replace_existing: bool,
        now: DateTime<Utc>,
    ) -> Result<Vec<schedule_core::Course>, SyncError> {
        // Tombstones, new classes and their sync cursor must commit as one change.
        let transaction = self.repo.connection().unchecked_transaction()?;
        let semester = self
            .repo
            .get_semester(semester_id)?
            .ok_or_else(|| SyncError::NotFound(format!("semester {semester_id}")))?;
        if preview.semester_id != semester_id.to_string()
            || preview.semester_bounds != (semester.start_date, semester.end_date)
        {
            return Err(schedule_core::CoreError::Validation(
                "Semester changed. Preview the schedule again.".into(),
            )
            .into());
        }
        if preview.courses.is_empty()
            || preview.courses.iter().any(|course| {
                course.slots.is_empty()
                    || course.slots.iter().any(|slot| {
                        slot.weekdays.is_empty() || slot.start_time.is_none() || slot.end_time.is_none()
                    })
            })
        {
            return Err(schedule_core::CoreError::Validation(
                "Resolve missing class times or remove incomplete rows before importing.".into(),
            )
            .into());
        }
        if replace_existing {
            for existing in self.repo.list_courses(Some(semester_id))? {
                self.delete_authoritative(EntityKind::Course, existing.id, now)?;
            }
        }
        let imported = self
            .repo
            .import_sis_preview(semester_id, preview, false, now)?;
        for course in &imported {
            let json = serde_json::to_string(course)?;
            self.append_changelog(
                EntityKind::Course,
                course.id,
                course.rev,
                false,
                None,
                &json,
                None,
                now,
            )?;
        }
        transaction.commit()?;
        Ok(imported)
    }

    // ------------------------------------------------------------------
    // Pairing & device authentication
    // ------------------------------------------------------------------
    pub fn pairing(&self) -> crate::PairingStore<'_> {
        crate::PairingStore::new(self.repo.connection(), &self.server_device_id)
    }

    // ------------------------------------------------------------------
    // Batch sync merge & conflict queue
    // ------------------------------------------------------------------
    pub fn process_sync_batch(
        &self,
        req: &SyncBatchRequest,
        now: DateTime<Utc>,
    ) -> Result<SyncBatchResponse, SyncError> {
        let tx = self.repo.connection().unchecked_transaction()?;
        if req.history_id.is_some_and(|id| id != self.history_id) {
            return Err(SyncError::InvalidEndpoint("authority history changed".into()));
        }
        if req.since_cursor < 0 || req.since_cursor > self.current_cursor()? {
            return Err(SyncError::InvalidEndpoint("invalid replica cursor".into()));
        }
        let mut op_statuses = Vec::with_capacity(req.ops.len());

        // Apply ops ordered by dependency tier first so parents precede dependents cleanly.
        let mut indexed_ops: Vec<(usize, &OpLogRecord)> = req.ops.iter().enumerate().collect();
        // Preserve device sequence within a tier even after a phone clock change.
        indexed_ops.sort_by_key(|(_, op)| op.entity_type.dependency_tier());
        let mut results_by_idx: Vec<(usize, OpApplyStatus)> = Vec::with_capacity(req.ops.len());

        for (idx, op) in indexed_ops {
            let status = self.apply_single_op(op, now)?;
            results_by_idx.push((idx, status));
        }
        results_by_idx.sort_by_key(|(idx, _)| *idx);
        for (_, status) in results_by_idx {
            op_statuses.push(status);
        }

        let changes = self.list_changes_since(req.since_cursor)?;
        let new_cursor = self.current_cursor()?;
        let pending_conflicts = self.count_pending_conflicts()?;
        tx.commit()?;

        Ok(SyncBatchResponse {
            history_id: self.history_id,
            server_device_id: self.server_device_id.clone(),
            new_cursor,
            op_statuses,
            changes,
            pending_conflicts,
        })
    }

    fn apply_single_op(&self, op: &OpLogRecord, now: DateTime<Utc>) -> Result<OpApplyStatus, SyncError> {
        if let Some(prev_json) = self.repo.connection().query_row(
            "SELECT status_json FROM processed_ops WHERE op_id = ?1",
            params![op.op_id.to_string()],
            |r| r.get::<_, String>(0),
        ).optional()? {
            return Ok(serde_json::from_str(&prev_json)?);
        }

        let current = self
            .repo
            .get_entity_snapshot(op.entity_type.as_str(), op.entity_id)?;

        let status = match current {
            None => {
                if op.base_rev == 0 && op.op_kind == OpKind::Upsert {
                    let canonical = self.repo.apply_entity_snapshot(
                        op.entity_type.as_str(),
                        op.entity_id,
                        1,
                        None,
                        &op.payload_json,
                        now,
                    )?;
                    let seq = self.append_changelog(
                        op.entity_type,
                        op.entity_id,
                        1,
                        false,
                        None,
                        &canonical,
                        Some(op.op_id),
                        now,
                    )?;
                    OpApplyStatus::Applied {
                        op_id: op.op_id,
                        new_rev: 1,
                        sync_seq: seq,
                    }
                } else {
                    self.enqueue_conflict(op, 0, "null", now)?
                }
            }
            Some((win_rev, win_deleted, win_snapshot_json)) => {
                match evaluate_revision_outcome(op.entity_type, op.op_kind, op.base_rev, win_rev) {
                    RevisionOutcome::ApplyClean => {
                        if win_deleted {
                            self.enqueue_conflict(op, win_rev, &win_snapshot_json, now)?
                        } else if op.op_kind == OpKind::CanvasMarkCompleted {
                            let p: CanvasCompletionPayload =
                                serde_json::from_str(&op.payload_json)?;
                            let new_rev = win_rev + 1;
                            let merged = self.repo.merge_canvas_completion_only(
                                op.entity_id,
                                p.is_completed,
                                p.completed_at,
                                new_rev,
                                now,
                            )?;
                            let canonical = serde_json::to_string(&merged)?;
                            let seq = self.append_changelog(
                                op.entity_type,
                                op.entity_id,
                                new_rev,
                                false,
                                None,
                                &canonical,
                                Some(op.op_id),
                                now,
                            )?;
                            OpApplyStatus::Applied {
                                op_id: op.op_id,
                                new_rev,
                                sync_seq: seq,
                            }
                        } else {
                            let new_rev = win_rev + 1;
                            let (del_at, is_del, payload) = if op.op_kind == OpKind::Delete {
                                (Some(now), true, win_snapshot_json.as_str())
                            } else {
                                (None, false, op.payload_json.as_str())
                            };
                            let canonical = self.repo.apply_entity_snapshot(
                                op.entity_type.as_str(),
                                op.entity_id,
                                new_rev,
                                del_at,
                                payload,
                                now,
                            )?;
                            let seq = self.append_changelog(
                                op.entity_type,
                                op.entity_id,
                                new_rev,
                                is_del,
                                del_at,
                                &canonical,
                                Some(op.op_id),
                                now,
                            )?;
                            OpApplyStatus::Applied {
                                op_id: op.op_id,
                                new_rev,
                                sync_seq: seq,
                            }
                        }
                    }
                    RevisionOutcome::AutoMergeCanvasCompletion => {
                        if win_deleted {
                            self.enqueue_conflict(op, win_rev, &win_snapshot_json, now)?
                        } else {
                            let p: CanvasCompletionPayload =
                                serde_json::from_str(&op.payload_json)?;
                            let new_rev = win_rev + 1;
                            let merged = self.repo.merge_canvas_completion_only(
                                op.entity_id,
                                p.is_completed,
                                p.completed_at,
                                new_rev,
                                now,
                            )?;
                            let canonical = serde_json::to_string(&merged)?;
                            let seq = self.append_changelog(
                                op.entity_type,
                                op.entity_id,
                                new_rev,
                                false,
                                None,
                                &canonical,
                                Some(op.op_id),
                                now,
                            )?;
                            OpApplyStatus::AutoMerged {
                                op_id: op.op_id,
                                new_rev,
                                sync_seq: seq,
                            }
                        }
                    }
                    RevisionOutcome::EnqueueConflict => {
                        self.enqueue_conflict(op, win_rev, &win_snapshot_json, now)?
                    }
                }
            }
        };

        self.repo.connection().execute(
            "INSERT INTO processed_ops (op_id, status_json, processed_at) VALUES (?1, ?2, ?3)",
            params![
                op.op_id.to_string(),
                serde_json::to_string(&status)?,
                now.to_rfc3339()
            ],
        )?;
        Ok(status)
    }

    fn enqueue_conflict(
        &self,
        op: &OpLogRecord,
        windows_rev: i64,
        windows_snapshot_json: &str,
        now: DateTime<Utc>,
    ) -> Result<OpApplyStatus, SyncError> {
        let conflict_id = Uuid::now_v7();
        let diff_fields = if op.op_kind == OpKind::Delete {
            vec!["deleted_at".to_string()]
        } else {
            compute_differing_fields(windows_snapshot_json, &op.payload_json)
        };
        let op_kind_s = serde_json::to_string(&op.op_kind)?;
        let res_s = serde_json::to_string(&ConflictResolution::Pending)?;
        self.repo.connection().execute(
            r#"
            INSERT INTO sync_conflicts (
                conflict_id, source_op_id, device_id, entity_type, entity_id,
                windows_rev, android_base_rev, windows_snapshot_json,
                android_op_kind, android_payload_json, differing_fields_json,
                resolution, resolved_payload_json, created_at, resolved_at
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, NULL, ?13, NULL)
            "#,
            params![
                conflict_id.to_string(),
                op.op_id.to_string(),
                op.device_id,
                op.entity_type.as_str(),
                op.entity_id.to_string(),
                windows_rev,
                op.base_rev,
                windows_snapshot_json,
                op_kind_s,
                op.payload_json,
                serde_json::to_string(&diff_fields)?,
                res_s,
                now.to_rfc3339(),
            ],
        )?;
        Ok(OpApplyStatus::ConflictQueued {
            op_id: op.op_id,
            conflict_id,
            windows_rev,
        })
    }

    pub fn list_changes_since(&self, since_cursor: i64) -> Result<Vec<AuthorityChangeRecord>, SyncError> {
        let mut stmt = self.repo.connection().prepare(
            r#"
            SELECT sync_seq, entity_type, entity_id, rev, is_deleted, deleted_at, snapshot_json, updated_at
            FROM authority_changelog
            WHERE sync_seq > ?1
            ORDER BY sync_seq ASC
            "#,
        )?;
        let rows = stmt.query_map(params![since_cursor], |r| {
            Ok((
                r.get::<_, i64>(0)?,
                r.get::<_, String>(1)?,
                r.get::<_, String>(2)?,
                r.get::<_, i64>(3)?,
                r.get::<_, i64>(4)? != 0,
                r.get::<_, Option<String>>(5)?,
                r.get::<_, String>(6)?,
                r.get::<_, String>(7)?,
            ))
        })?;

        // Deduplicate to latest snapshot per (entity_type, entity_id).
        let mut latest: HashMap<(EntityKind, Uuid), AuthorityChangeRecord> = HashMap::new();
        for item in rows {
            let (sync_seq, et_s, eid_s, rev, is_deleted, da_s, snapshot_json, ua_s) = item?;
            let entity_type = EntityKind::from_str(&et_s)?;
            let entity_id = Uuid::parse_str(&eid_s)
                .map_err(|e| SyncError::NotFound(format!("invalid uuid: {e}")))?;
            latest.insert(
                (entity_type, entity_id),
                AuthorityChangeRecord {
                    sync_seq,
                    entity_type,
                    entity_id,
                    rev,
                    is_deleted,
                    deleted_at: da_s.as_deref().map(parse_dt).transpose()?,
                    snapshot_json,
                    updated_at: parse_dt(&ua_s)?,
                },
            );
        }

        let mut changes: Vec<AuthorityChangeRecord> = latest.into_values().collect();
        changes.sort_by_key(|c| (c.entity_type.dependency_tier(), c.sync_seq));
        Ok(changes)
    }

    pub fn count_pending_conflicts(&self) -> Result<usize, SyncError> {
        let pending_s = serde_json::to_string(&ConflictResolution::Pending)?;
        let count: i64 = self.repo.connection().query_row(
            "SELECT COUNT(*) FROM sync_conflicts WHERE resolution = ?1",
            params![pending_s],
            |r| r.get(0),
        )?;
        Ok(count as usize)
    }

    pub fn list_conflicts(&self, pending_only: bool) -> Result<Vec<SyncConflictRecord>, SyncError> {
        let pending_s = serde_json::to_string(&ConflictResolution::Pending)?;
        let sql = if pending_only {
            "SELECT conflict_id, source_op_id, device_id, entity_type, entity_id, windows_rev, android_base_rev, windows_snapshot_json, android_op_kind, android_payload_json, differing_fields_json, resolution, resolved_payload_json, created_at, resolved_at FROM sync_conflicts WHERE resolution = ?1 ORDER BY created_at ASC"
        } else {
            "SELECT conflict_id, source_op_id, device_id, entity_type, entity_id, windows_rev, android_base_rev, windows_snapshot_json, android_op_kind, android_payload_json, differing_fields_json, resolution, resolved_payload_json, created_at, resolved_at FROM sync_conflicts ORDER BY created_at DESC"
        };
        let mut stmt = self.repo.connection().prepare(sql)?;
        let rows = if pending_only {
            stmt.query_map(params![pending_s], read_conflict_tuple)?
                .collect::<rusqlite::Result<Vec<_>>>()?
        } else {
            stmt.query_map([], read_conflict_tuple)?
                .collect::<rusqlite::Result<Vec<_>>>()?
        };
        rows.into_iter().map(conflict_from_tuple).collect()
    }

    pub fn resolve_conflict(
        &self,
        conflict_id: Uuid,
        req: &ConflictResolutionRequest,
        now: DateTime<Utc>,
    ) -> Result<SyncConflictRecord, SyncError> {
        let record = self
            .list_conflicts(false)?
            .into_iter()
            .find(|c| c.conflict_id == conflict_id)
            .ok_or_else(|| SyncError::NotFound(format!("conflict {conflict_id}")))?;
        let current = self
            .repo
            .get_entity_snapshot(record.entity_type.as_str(), record.entity_id)?;
        let new_rev = current.as_ref().map(|(r, _, _)| r + 1).unwrap_or(1);

        let (resolution, final_json, is_del) = match req {
            ConflictResolutionRequest::KeepWindows => {
                let (_, win_del, win_json) = current.ok_or_else(|| {
                    SyncError::NotFound(format!("entity {} missing", record.entity_id))
                })?;
                let canonical = self.repo.apply_entity_snapshot(
                    record.entity_type.as_str(),
                    record.entity_id,
                    new_rev,
                    win_del.then_some(now),
                    &win_json,
                    now,
                )?;
                (ConflictResolution::KeepWindows, canonical, win_del)
            }
            ConflictResolutionRequest::KeepAndroid => {
                let is_del = record.android_op_kind == OpKind::Delete;
                let payload = if is_del {
                    &record.windows_snapshot_json
                } else {
                    &record.android_payload_json
                };
                let canonical = self.repo.apply_entity_snapshot(
                    record.entity_type.as_str(),
                    record.entity_id,
                    new_rev,
                    is_del.then_some(now),
                    payload,
                    now,
                )?;
                (ConflictResolution::KeepAndroid, canonical, is_del)
            }
            ConflictResolutionRequest::MergedFields {
                merged_payload_json,
            } => {
                let canonical = self.repo.apply_entity_snapshot(
                    record.entity_type.as_str(),
                    record.entity_id,
                    new_rev,
                    None,
                    merged_payload_json,
                    now,
                )?;
                (ConflictResolution::MergedFields, canonical, false)
            }
        };

        self.append_changelog(
            record.entity_type,
            record.entity_id,
            new_rev,
            is_del,
            is_del.then_some(now),
            &final_json,
            Some(record.source_op_id),
            now,
        )?;

        self.repo.connection().execute(
            "UPDATE sync_conflicts SET resolution = ?1, resolved_payload_json = ?2, resolved_at = ?3 WHERE conflict_id = ?4",
            params![
                serde_json::to_string(&resolution)?,
                final_json,
                now.to_rfc3339(),
                conflict_id.to_string(),
            ],
        )?;

        Ok(SyncConflictRecord {
            resolution,
            resolved_payload_json: Some(final_json),
            resolved_at: Some(now),
            ..record
        })
    }
}

#[allow(clippy::type_complexity)]
type ConflictTuple = (
    String,
    String,
    String,
    String,
    String,
    i64,
    i64,
    String,
    String,
    String,
    String,
    String,
    Option<String>,
    String,
    Option<String>,
);

fn read_conflict_tuple(r: &rusqlite::Row<'_>) -> rusqlite::Result<ConflictTuple> {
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

fn conflict_from_tuple(t: ConflictTuple) -> Result<SyncConflictRecord, SyncError> {
    let (
        cid,
        op_id,
        device_id,
        et_s,
        eid_s,
        win_rev,
        and_rev,
        win_json,
        and_op_s,
        and_json,
        diff_json,
        res_s,
        resolved_json,
        ca_s,
        ra_s,
    ) = t;
    Ok(SyncConflictRecord {
        conflict_id: Uuid::parse_str(&cid).map_err(|e| SyncError::NotFound(e.to_string()))?,
        source_op_id: Uuid::parse_str(&op_id).map_err(|e| SyncError::NotFound(e.to_string()))?,
        device_id,
        entity_type: EntityKind::from_str(&et_s)?,
        entity_id: Uuid::parse_str(&eid_s).map_err(|e| SyncError::NotFound(e.to_string()))?,
        windows_rev: win_rev,
        android_base_rev: and_rev,
        windows_snapshot_json: win_json,
        android_op_kind: serde_json::from_str(&and_op_s)?,
        android_payload_json: and_json,
        differing_fields: serde_json::from_str(&diff_json)?,
        resolution: serde_json::from_str(&res_s)?,
        resolved_payload_json: resolved_json,
        created_at: parse_dt(&ca_s)?,
        resolved_at: ra_s.as_deref().map(parse_dt).transpose()?,
    })
}

fn parse_dt(s: &str) -> Result<DateTime<Utc>, SyncError> {
    DateTime::parse_from_rfc3339(s)
        .map(|dt| dt.with_timezone(&Utc))
        .map_err(|e| SyncError::NotFound(format!("invalid datetime '{s}': {e}")))
}
