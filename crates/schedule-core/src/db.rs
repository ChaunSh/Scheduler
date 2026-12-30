use rusqlite::Connection;

use crate::models::CoreError;

pub const CURRENT_SCHEMA_VERSION: i64 = 4;

/// Runs idempotent, versioned SQLite migrations and enables `PRAGMA foreign_keys = ON`.
pub fn run_migrations(conn: &Connection) -> Result<(), CoreError> {
    conn.execute_batch("PRAGMA foreign_keys = ON;")?;
    conn.execute_batch(
        r#"
        CREATE TABLE IF NOT EXISTS schema_migrations (
            version INTEGER PRIMARY KEY NOT NULL,
            applied_at TEXT NOT NULL
        );
        "#,
    )?;

    let applied_v1: bool = conn
        .query_row(
            "SELECT EXISTS(SELECT 1 FROM schema_migrations WHERE version = 1)",
            [],
            |row| row.get(0),
        )?;

    if !applied_v1 {
        conn.execute_batch(
            r#"
            CREATE TABLE IF NOT EXISTS semesters (
                id TEXT PRIMARY KEY NOT NULL,
                name TEXT NOT NULL,
                start_date TEXT NOT NULL,
                end_date TEXT NOT NULL,
                week_start_day TEXT NOT NULL,
                rev INTEGER NOT NULL DEFAULT 1,
                updated_at TEXT NOT NULL,
                deleted_at TEXT
            );

            CREATE TABLE IF NOT EXISTS courses (
                id TEXT PRIMARY KEY NOT NULL,
                semester_id TEXT NOT NULL,
                code TEXT NOT NULL,
                title TEXT NOT NULL,
                instructor TEXT,
                color_hex TEXT,
                notes TEXT,
                reminders_json TEXT NOT NULL DEFAULT '[]',
                rev INTEGER NOT NULL DEFAULT 1,
                updated_at TEXT NOT NULL,
                deleted_at TEXT,
                FOREIGN KEY (semester_id) REFERENCES semesters(id) ON DELETE RESTRICT
            );
            CREATE INDEX IF NOT EXISTS idx_courses_semester_id ON courses(semester_id);

            CREATE TABLE IF NOT EXISTS course_slots (
                id TEXT PRIMARY KEY NOT NULL,
                course_id TEXT NOT NULL,
                class_nbr TEXT,
                section TEXT,
                component_json TEXT NOT NULL,
                weekdays_json TEXT NOT NULL,
                start_time TEXT NOT NULL,
                end_time TEXT NOT NULL,
                start_date TEXT,
                end_date TEXT,
                week_range_start INTEGER,
                week_range_end INTEGER,
                explicit_weeks_json TEXT,
                week_parity TEXT NOT NULL DEFAULT 'ALL',
                location TEXT,
                color_hex TEXT,
                rev INTEGER NOT NULL DEFAULT 1,
                updated_at TEXT NOT NULL,
                deleted_at TEXT,
                FOREIGN KEY (course_id) REFERENCES courses(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_course_slots_course_id ON course_slots(course_id);

            CREATE TABLE IF NOT EXISTS exams (
                id TEXT PRIMARY KEY NOT NULL,
                course_id TEXT,
                title TEXT NOT NULL,
                exam_kind TEXT,
                exam_date TEXT NOT NULL,
                start_time TEXT NOT NULL,
                end_time TEXT NOT NULL,
                location TEXT,
                seat TEXT,
                notes TEXT,
                reminders_json TEXT NOT NULL DEFAULT '[]',
                rev INTEGER NOT NULL DEFAULT 1,
                updated_at TEXT NOT NULL,
                deleted_at TEXT,
                FOREIGN KEY (course_id) REFERENCES courses(id) ON DELETE SET NULL
            );
            CREATE INDEX IF NOT EXISTS idx_exams_date ON exams(exam_date);

            CREATE TABLE IF NOT EXISTS activities (
                id TEXT PRIMARY KEY NOT NULL,
                semester_id TEXT,
                title TEXT NOT NULL,
                location TEXT,
                notes TEXT,
                color_hex TEXT,
                start_date TEXT,
                is_all_day INTEGER NOT NULL DEFAULT 0,
                start_time TEXT,
                end_time TEXT,
                recurrence_json TEXT,
                skip_on_holiday INTEGER NOT NULL DEFAULT 0,
                allow_cross_semester INTEGER NOT NULL DEFAULT 0,
                reminders_json TEXT NOT NULL DEFAULT '[]',
                rev INTEGER NOT NULL DEFAULT 1,
                updated_at TEXT NOT NULL,
                deleted_at TEXT,
                FOREIGN KEY (semester_id) REFERENCES semesters(id) ON DELETE SET NULL
            );

            CREATE TABLE IF NOT EXISTS personal_events (
                id TEXT PRIMARY KEY NOT NULL,
                semester_id TEXT,
                title TEXT NOT NULL,
                location TEXT,
                notes TEXT,
                color_hex TEXT,
                start_date TEXT,
                is_all_day INTEGER NOT NULL DEFAULT 0,
                start_time TEXT,
                end_time TEXT,
                recurrence_json TEXT,
                skip_on_holiday INTEGER NOT NULL DEFAULT 0,
                allow_cross_semester INTEGER NOT NULL DEFAULT 0,
                reminders_json TEXT NOT NULL DEFAULT '[]',
                rev INTEGER NOT NULL DEFAULT 1,
                updated_at TEXT NOT NULL,
                deleted_at TEXT,
                FOREIGN KEY (semester_id) REFERENCES semesters(id) ON DELETE SET NULL
            );

            CREATE TABLE IF NOT EXISTS recurrence_exceptions (
                id TEXT PRIMARY KEY NOT NULL,
                owner_kind TEXT NOT NULL,
                owner_id TEXT NOT NULL,
                occurrence_date TEXT NOT NULL,
                action_json TEXT NOT NULL,
                rev INTEGER NOT NULL DEFAULT 1,
                updated_at TEXT NOT NULL,
                deleted_at TEXT,
                UNIQUE(owner_kind, owner_id, occurrence_date)
            );
            CREATE INDEX IF NOT EXISTS idx_rec_exc_owner
                ON recurrence_exceptions(owner_kind, owner_id);

            CREATE TABLE IF NOT EXISTS holidays (
                id TEXT PRIMARY KEY NOT NULL,
                name TEXT NOT NULL,
                start_date TEXT NOT NULL,
                end_date TEXT NOT NULL,
                notes TEXT,
                rev INTEGER NOT NULL DEFAULT 1,
                updated_at TEXT NOT NULL,
                deleted_at TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_holidays_range ON holidays(start_date, end_date);

            CREATE TABLE IF NOT EXISTS calendar_day_overrides (
                id TEXT PRIMARY KEY NOT NULL,
                target_date TEXT NOT NULL,
                semester_id TEXT,
                label TEXT,
                kind_json TEXT NOT NULL,
                rev INTEGER NOT NULL DEFAULT 1,
                updated_at TEXT NOT NULL,
                deleted_at TEXT,
                FOREIGN KEY (semester_id) REFERENCES semesters(id) ON DELETE SET NULL
            );
            CREATE INDEX IF NOT EXISTS idx_day_overrides_target
                ON calendar_day_overrides(target_date);

            CREATE TABLE IF NOT EXISTS course_instance_overrides (
                id TEXT PRIMARY KEY NOT NULL,
                slot_id TEXT NOT NULL,
                original_date TEXT NOT NULL,
                kind_json TEXT NOT NULL,
                rev INTEGER NOT NULL DEFAULT 1,
                updated_at TEXT NOT NULL,
                deleted_at TEXT,
                FOREIGN KEY (slot_id) REFERENCES course_slots(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_inst_overrides_slot_date
                ON course_instance_overrides(slot_id, original_date);

            CREATE TABLE IF NOT EXISTS canvas_deadlines (
                id TEXT PRIMARY KEY NOT NULL,
                ics_uid TEXT NOT NULL UNIQUE,
                title TEXT NOT NULL,
                raw_summary TEXT NOT NULL,
                course_tag TEXT,
                due_at_utc TEXT NOT NULL,
                due_local_date TEXT NOT NULL,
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

            INSERT INTO schema_migrations (version, applied_at)
            VALUES (1, datetime('now'));
            "#,
        )?;
    }

    // Preserve distinct teachers for each SIS meeting, including labs and tutorials.
    let tx = conn.unchecked_transaction()?;
    let applied_v2: bool = tx.query_row(
        "SELECT EXISTS(SELECT 1 FROM schema_migrations WHERE version = 2)",
        [],
        |row| row.get(0),
    )?;
    if !applied_v2 {
        tx.execute_batch(
            "ALTER TABLE course_slots ADD COLUMN instructor TEXT;
             INSERT INTO schema_migrations (version, applied_at) VALUES (2, datetime('now'));",
        )?;
    }
    let applied_v3: bool = tx.query_row(
        "SELECT EXISTS(SELECT 1 FROM schema_migrations WHERE version = 3)",
        [],
        |row| row.get(0),
    )?;
    if !applied_v3 {
        let mut has_display_date = false;
        let mut has_due_overridden = false;
        {
            let mut stmt = tx.prepare("PRAGMA table_info(canvas_deadlines)")?;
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
            tx.execute_batch("ALTER TABLE canvas_deadlines ADD COLUMN display_date TEXT;")?;
        }
        if !has_due_overridden {
            tx.execute_batch(
                "ALTER TABLE canvas_deadlines ADD COLUMN due_overridden INTEGER NOT NULL DEFAULT 0;",
            )?;
        }
        tx.execute_batch(
            "CREATE INDEX IF NOT EXISTS idx_canvas_deadlines_display_date
                 ON canvas_deadlines(display_date);
             INSERT INTO schema_migrations (version, applied_at) VALUES (3, datetime('now'));",
        )?;
    }

    let applied_v4: bool = tx.query_row(
        "SELECT EXISTS(SELECT 1 FROM schema_migrations WHERE version = 4)",
        [],
        |row| row.get(0),
    )?;
    if !applied_v4 {
        let mut has_weekday = false;
        let mut has_weekdays_json = false;
        {
            let mut stmt = tx.prepare("PRAGMA table_info(course_slots)")?;
            let cols = stmt.query_map([], |row| row.get::<_, String>(1))?;
            for col in cols {
                match col?.as_str() {
                    "weekday" => has_weekday = true,
                    "weekdays_json" => has_weekdays_json = true,
                    _ => {}
                }
            }
        }
        if !has_weekdays_json {
            tx.execute_batch("ALTER TABLE course_slots ADD COLUMN weekdays_json TEXT;")?;
        }
        if has_weekday {
            tx.execute_batch(
                "UPDATE course_slots
                 SET weekdays_json = CASE UPPER(TRIM(weekday))
                     WHEN 'MON' THEN '[\"Mon\"]'
                     WHEN 'TUE' THEN '[\"Tue\"]'
                     WHEN 'WED' THEN '[\"Wed\"]'
                     WHEN 'THU' THEN '[\"Thu\"]'
                     WHEN 'FRI' THEN '[\"Fri\"]'
                     WHEN 'SAT' THEN '[\"Sat\"]'
                     WHEN 'SUN' THEN '[\"Sun\"]'
                     ELSE '[\"Mon\"]'
                 END
                 WHERE weekdays_json IS NULL OR TRIM(weekdays_json) = '';
                 ALTER TABLE course_slots DROP COLUMN weekday;",
            )?;
        }
        tx.execute_batch(
            "INSERT INTO schema_migrations (version, applied_at) VALUES (4, datetime('now'));",
        )?;
    }
    tx.commit()?;
    Ok(())
}
