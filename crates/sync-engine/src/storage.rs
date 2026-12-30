use rusqlite::{params, Connection, OptionalExtension};

use crate::protocol::{EntityKind, SyncError};

pub fn init_sync_schema(conn: &Connection) -> Result<(), SyncError> {
    conn.execute_batch(
        r#"
        CREATE TABLE IF NOT EXISTS sync_meta (
            key TEXT PRIMARY KEY NOT NULL,
            value TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS client_oplog (
            local_seq INTEGER PRIMARY KEY AUTOINCREMENT,
            op_id TEXT NOT NULL UNIQUE,
            device_id TEXT NOT NULL,
            entity_type TEXT NOT NULL,
            entity_id TEXT NOT NULL,
            op_kind TEXT NOT NULL,
            base_rev INTEGER NOT NULL,
            payload_json TEXT NOT NULL,
            created_at TEXT NOT NULL,
            synced_at TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_client_oplog_unsynced
            ON client_oplog(synced_at, local_seq);

        CREATE TABLE IF NOT EXISTS authority_changelog (
            sync_seq INTEGER PRIMARY KEY AUTOINCREMENT,
            entity_type TEXT NOT NULL,
            entity_id TEXT NOT NULL,
            rev INTEGER NOT NULL,
            is_deleted INTEGER NOT NULL DEFAULT 0,
            deleted_at TEXT,
            snapshot_json TEXT NOT NULL,
            source_op_id TEXT,
            updated_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_authority_changelog_seq
            ON authority_changelog(sync_seq);

        CREATE TABLE IF NOT EXISTS processed_ops (
            op_id TEXT PRIMARY KEY NOT NULL,
            status_json TEXT NOT NULL,
            processed_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS sync_conflicts (
            conflict_id TEXT PRIMARY KEY NOT NULL,
            source_op_id TEXT NOT NULL UNIQUE,
            device_id TEXT NOT NULL,
            entity_type TEXT NOT NULL,
            entity_id TEXT NOT NULL,
            windows_rev INTEGER NOT NULL,
            android_base_rev INTEGER NOT NULL,
            windows_snapshot_json TEXT NOT NULL,
            android_op_kind TEXT NOT NULL,
            android_payload_json TEXT NOT NULL,
            differing_fields_json TEXT NOT NULL,
            resolution TEXT NOT NULL,
            resolved_payload_json TEXT,
            created_at TEXT NOT NULL,
            resolved_at TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_sync_conflicts_resolution
            ON sync_conflicts(resolution, created_at);

        CREATE TABLE IF NOT EXISTS pairing_tickets (
            code TEXT PRIMARY KEY NOT NULL,
            expires_at TEXT NOT NULL,
            failed_attempts INTEGER NOT NULL DEFAULT 0,
            consumed INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS paired_devices (
            device_id TEXT PRIMARY KEY NOT NULL,
            device_name TEXT NOT NULL,
            token_sha256 TEXT NOT NULL UNIQUE,
            paired_at TEXT NOT NULL,
            last_seen_at TEXT,
            revoked_at TEXT
        );
        "#,
    )?;
    // Existing grants/tickets were all for two-way phone sync. Persist grants
    // locally only. Neither this table nor sync_meta enters the change log.
    let tx = conn.unchecked_transaction()?;
    for table in ["pairing_tickets", "paired_devices"] {
        if !tx.column_exists(None, table, "role")? {
            tx.execute(&format!("ALTER TABLE {table} ADD COLUMN role TEXT NOT NULL DEFAULT 'sync' CHECK(role IN ('sync','display'))"), [])?;
        }
    }
    tx.commit()?;
    migrate_weekday_logs(conn)
}

// Schema v4 changed the course_slots table but not the serialized snapshots
// already queued for sync. Never regenerate historical snapshots from today's
// course rows: that would mix revisions and can resurrect deleted classes.
pub(crate) fn upgrade_slot_days(kind: EntityKind, raw: &str) -> Result<Option<String>, SyncError> {
    if !matches!(kind, EntityKind::Course | EntityKind::CourseSlot) || !raw.contains("\"weekday\"") {
        return Ok(None);
    }
    let mut data: serde_json::Value = serde_json::from_str(raw)?;
    let mut changed = false;
    let mut upgrade = |slot: &mut serde_json::Value| {
        let Some(fields) = slot.as_object_mut() else { return };
        if let Some(day) = fields.remove("weekday") {
            fields.entry("weekdays").or_insert_with(|| serde_json::Value::Array(vec![day]));
            changed = true;
        }
    };
    if kind == EntityKind::CourseSlot {
        upgrade(&mut data);
    } else if let Some(slots) = data.get_mut("slots").and_then(|v| v.as_array_mut()) {
        slots.iter_mut().for_each(upgrade);
    }
    Ok(changed.then(|| data.to_string()))
}

fn migrate_weekday_logs(conn: &Connection) -> Result<(), SyncError> {
    const KEY: &str = "course_snapshot_weekdays_v4";
    if get_meta(conn, KEY)?.is_some() { return Ok(()); }
    let tx = conn.unchecked_transaction()?;
    for (table, column) in [
        ("authority_changelog", "snapshot_json"),
        ("client_oplog", "payload_json"),
        ("sync_conflicts", "windows_snapshot_json"),
        ("sync_conflicts", "android_payload_json"),
        ("sync_conflicts", "resolved_payload_json"),
    ] {
        let mut query = tx.prepare(&format!(
            "SELECT rowid, entity_type, {column} FROM {table}
             WHERE entity_type IN ('COURSE', 'COURSE_SLOT')
             AND instr({column}, '\"weekday\"') > 0 AND json_valid({column})"
        ))?;
        let rows = query.query_map([], |row| Ok((
            row.get::<_, i64>(0)?, row.get::<_, String>(1)?, row.get::<_, String>(2)?,
        )))?.collect::<Result<Vec<_>, _>>()?;
        let mut update = tx.prepare(&format!("UPDATE {table} SET {column} = ?1 WHERE rowid = ?2"))?;
        for (rowid, kind, raw) in rows {
            if let Some(snapshot) = upgrade_slot_days(kind.parse()?, &raw)? {
                update.execute(params![snapshot, rowid])?;
            }
        }
    }
    set_meta(&tx, KEY, "1")?;
    tx.commit()?;
    Ok(())
}

pub fn get_meta(conn: &Connection, key: &str) -> Result<Option<String>, SyncError> {
    let val = conn
        .query_row(
            "SELECT value FROM sync_meta WHERE key = ?1",
            params![key],
            |r| r.get(0),
        )
        .optional()?;
    Ok(val)
}

pub fn set_meta(conn: &Connection, key: &str, value: &str) -> Result<(), SyncError> {
    conn.execute(
        r#"
        INSERT INTO sync_meta (key, value) VALUES (?1, ?2)
        ON CONFLICT(key) DO UPDATE SET value = excluded.value
        "#,
        params![key, value],
    )?;
    Ok(())
}
