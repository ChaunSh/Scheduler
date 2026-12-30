use chrono::{DateTime, NaiveDate, NaiveTime, Utc, Weekday};
use rusqlite::{params, OptionalExtension};
use uuid::Uuid;

use crate::models::{
    Activity, CalendarDayOverride, CanvasDeadline, CoreError, Course, CourseComponent,
    CourseInstanceOverride, CourseSlot, DayOverrideKind, Exam, ExceptionAction, Holiday,
    InstanceOverrideKind, PersonalEvent, RecurrenceException, RecurrenceOwnerKind, Semester,
    WeekParity,
};
use crate::recurrence::RecurrenceRule;
use crate::repository::ScheduleRepository;

impl ScheduleRepository {
    /// Reads the current snapshot of any synced entity (INCLUDING soft-deleted tombstones)
    /// returning `(rev, is_deleted, canonical_json)`.
    pub fn get_entity_snapshot(
        &self,
        kind: &str,
        id: Uuid,
    ) -> Result<Option<(i64, bool, String)>, CoreError> {
        let id_s = id.to_string();
        match kind {
            "SEMESTER" => {
                let row = self
                    .connection()
                    .query_row(
                        "SELECT id, name, start_date, end_date, week_start_day, rev, updated_at, deleted_at FROM semesters WHERE id = ?1",
                        params![id_s],
                        |r| {
                            Ok((
                                r.get::<_, String>(0)?,
                                r.get::<_, String>(1)?,
                                r.get::<_, String>(2)?,
                                r.get::<_, String>(3)?,
                                r.get::<_, String>(4)?,
                                r.get::<_, i64>(5)?,
                                r.get::<_, String>(6)?,
                                r.get::<_, Option<String>>(7)?,
                            ))
                        },
                    )
                    .optional()?;
                let Some((id_s, name, sd, ed, wd, rev, ua, da)) = row else {
                    return Ok(None);
                };
                let is_del = da.is_some();
                let item = Semester {
                    id: p_uuid(&id_s)?,
                    name,
                    start_date: p_date(&sd)?,
                    end_date: p_date(&ed)?,
                    week_start_day: p_weekday(&wd)?,
                    rev,
                    updated_at: p_dt(&ua)?,
                    deleted_at: da.as_deref().map(p_dt).transpose()?,
                };
                Ok(Some((rev, is_del, serde_json::to_string(&item)?)))
            }
            "COURSE" => {
                let row = self
                    .connection()
                    .query_row(
                        "SELECT id, semester_id, code, title, instructor, color_hex, notes, reminders_json, rev, updated_at, deleted_at FROM courses WHERE id = ?1",
                        params![id_s],
                        |r| {
                            Ok((
                                r.get::<_, String>(0)?,
                                r.get::<_, String>(1)?,
                                r.get::<_, String>(2)?,
                                r.get::<_, String>(3)?,
                                r.get::<_, Option<String>>(4)?,
                                r.get::<_, Option<String>>(5)?,
                                r.get::<_, Option<String>>(6)?,
                                r.get::<_, String>(7)?,
                                r.get::<_, i64>(8)?,
                                r.get::<_, String>(9)?,
                                r.get::<_, Option<String>>(10)?,
                            ))
                        },
                    )
                    .optional()?;
                let Some((cid_s, sid_s, code, title, inst, col, notes, rem, rev, ua, da)) = row
                else {
                    return Ok(None);
                };
                let cid = p_uuid(&cid_s)?;
                let slots = self.get_all_slots_including_deleted(cid)?;
                let is_del = da.is_some();
                let item = Course {
                    id: cid,
                    semester_id: p_uuid(&sid_s)?,
                    code,
                    title,
                    instructor: inst,
                    color_hex: col,
                    notes,
                    reminders_minutes: serde_json::from_str(&rem)?,
                    slots,
                    rev,
                    updated_at: p_dt(&ua)?,
                    deleted_at: da.as_deref().map(p_dt).transpose()?,
                };
                Ok(Some((rev, is_del, serde_json::to_string(&item)?)))
            }
            "COURSE_SLOT" => {
                let row = self
                    .connection()
                    .query_row(
                        r#"
                        SELECT id, course_id, class_nbr, section, component_json, weekdays_json,
                               start_time, end_time, start_date, end_date,
                               week_range_start, week_range_end, explicit_weeks_json,
                               week_parity, location, color_hex, rev, updated_at, deleted_at, instructor
                        FROM course_slots WHERE id = ?1
                        "#,
                        params![id_s],
                        read_slot_tuple,
                    )
                    .optional()?;
                let Some(tuple) = row else {
                    return Ok(None);
                };
                let slot = slot_from_tuple(tuple)?;
                let is_del = slot.deleted_at.is_some();
                Ok(Some((slot.rev, is_del, serde_json::to_string(&slot)?)))
            }
            "EXAM" => {
                let row = self
                    .connection()
                    .query_row(
                        "SELECT id, course_id, title, exam_kind, exam_date, start_time, end_time, location, seat, notes, reminders_json, rev, updated_at, deleted_at FROM exams WHERE id = ?1",
                        params![id_s],
                        |r| {
                            Ok((
                                r.get::<_, String>(0)?,
                                r.get::<_, Option<String>>(1)?,
                                r.get::<_, String>(2)?,
                                r.get::<_, Option<String>>(3)?,
                                r.get::<_, String>(4)?,
                                r.get::<_, String>(5)?,
                                r.get::<_, String>(6)?,
                                r.get::<_, Option<String>>(7)?,
                                r.get::<_, Option<String>>(8)?,
                                r.get::<_, Option<String>>(9)?,
                                r.get::<_, String>(10)?,
                                r.get::<_, i64>(11)?,
                                r.get::<_, String>(12)?,
                                r.get::<_, Option<String>>(13)?,
                            ))
                        },
                    )
                    .optional()?;
                let Some((id_s, cid_s, title, kind, ed, st, et, loc, seat, notes, rem, rev, ua, da)) = row else {
                    return Ok(None);
                };
                let is_del = da.is_some();
                let item = Exam {
                    id: p_uuid(&id_s)?,
                    course_id: cid_s.as_deref().map(p_uuid).transpose()?,
                    title,
                    exam_kind: kind,
                    exam_date: p_date(&ed)?,
                    start_time: p_time(&st)?,
                    end_time: p_time(&et)?,
                    location: loc,
                    seat,
                    notes,
                    reminders_minutes: serde_json::from_str(&rem)?,
                    rev,
                    updated_at: p_dt(&ua)?,
                    deleted_at: da.as_deref().map(p_dt).transpose()?,
                };
                Ok(Some((rev, is_del, serde_json::to_string(&item)?)))
            }
            "ACTIVITY" => {
                let Some((rev, is_del, item)) = self.get_l2_activity_any(id)? else {
                    return Ok(None);
                };
                Ok(Some((rev, is_del, serde_json::to_string(&item)?)))
            }
            "PERSONAL_EVENT" => {
                let Some((rev, is_del, item)) = self.get_l2_personal_any(id)? else {
                    return Ok(None);
                };
                Ok(Some((rev, is_del, serde_json::to_string(&item)?)))
            }
            "RECURRENCE_EXCEPTION" => {
                let row = self
                    .connection()
                    .query_row(
                        "SELECT id, owner_kind, owner_id, occurrence_date, action_json, rev, updated_at, deleted_at FROM recurrence_exceptions WHERE id = ?1",
                        params![id_s],
                        |r| {
                            Ok((
                                r.get::<_, String>(0)?,
                                r.get::<_, String>(1)?,
                                r.get::<_, String>(2)?,
                                r.get::<_, String>(3)?,
                                r.get::<_, String>(4)?,
                                r.get::<_, i64>(5)?,
                                r.get::<_, String>(6)?,
                                r.get::<_, Option<String>>(7)?,
                            ))
                        },
                    )
                    .optional()?;
                let Some((id_s, ok_s, oid_s, occ, act_json, rev, ua, da)) = row else {
                    return Ok(None);
                };
                let owner_kind = match ok_s.as_str() {
                    "ACTIVITY" => RecurrenceOwnerKind::Activity,
                    "PERSONAL_EVENT" => RecurrenceOwnerKind::PersonalEvent,
                    other => return Err(CoreError::Parse(format!("unknown owner_kind '{other}'"))),
                };
                let is_del = da.is_some();
                let item = RecurrenceException {
                    id: p_uuid(&id_s)?,
                    owner_kind,
                    owner_id: p_uuid(&oid_s)?,
                    occurrence_date: p_date(&occ)?,
                    action: serde_json::from_str::<ExceptionAction>(&act_json)?,
                    rev,
                    updated_at: p_dt(&ua)?,
                    deleted_at: da.as_deref().map(p_dt).transpose()?,
                };
                Ok(Some((rev, is_del, serde_json::to_string(&item)?)))
            }
            "HOLIDAY" => {
                let row = self
                    .connection()
                    .query_row(
                        "SELECT id, name, start_date, end_date, notes, rev, updated_at, deleted_at FROM holidays WHERE id = ?1",
                        params![id_s],
                        |r| {
                            Ok((
                                r.get::<_, String>(0)?,
                                r.get::<_, String>(1)?,
                                r.get::<_, String>(2)?,
                                r.get::<_, String>(3)?,
                                r.get::<_, Option<String>>(4)?,
                                r.get::<_, i64>(5)?,
                                r.get::<_, String>(6)?,
                                r.get::<_, Option<String>>(7)?,
                            ))
                        },
                    )
                    .optional()?;
                let Some((id_s, name, sd, ed, notes, rev, ua, da)) = row else {
                    return Ok(None);
                };
                let is_del = da.is_some();
                let item = Holiday {
                    id: p_uuid(&id_s)?,
                    name,
                    start_date: p_date(&sd)?,
                    end_date: p_date(&ed)?,
                    notes,
                    rev,
                    updated_at: p_dt(&ua)?,
                    deleted_at: da.as_deref().map(p_dt).transpose()?,
                };
                Ok(Some((rev, is_del, serde_json::to_string(&item)?)))
            }
            "CALENDAR_DAY_OVERRIDE" => {
                let row = self
                    .connection()
                    .query_row(
                        "SELECT id, target_date, semester_id, label, kind_json, rev, updated_at, deleted_at FROM calendar_day_overrides WHERE id = ?1",
                        params![id_s],
                        |r| {
                            Ok((
                                r.get::<_, String>(0)?,
                                r.get::<_, String>(1)?,
                                r.get::<_, Option<String>>(2)?,
                                r.get::<_, Option<String>>(3)?,
                                r.get::<_, String>(4)?,
                                r.get::<_, i64>(5)?,
                                r.get::<_, String>(6)?,
                                r.get::<_, Option<String>>(7)?,
                            ))
                        },
                    )
                    .optional()?;
                let Some((id_s, td, sid, label, kind_json, rev, ua, da)) = row else {
                    return Ok(None);
                };
                let is_del = da.is_some();
                let item = CalendarDayOverride {
                    id: p_uuid(&id_s)?,
                    target_date: p_date(&td)?,
                    semester_id: sid.as_deref().map(p_uuid).transpose()?,
                    label,
                    kind: serde_json::from_str::<DayOverrideKind>(&kind_json)?,
                    rev,
                    updated_at: p_dt(&ua)?,
                    deleted_at: da.as_deref().map(p_dt).transpose()?,
                };
                Ok(Some((rev, is_del, serde_json::to_string(&item)?)))
            }
            "COURSE_INSTANCE_OVERRIDE" => {
                let row = self
                    .connection()
                    .query_row(
                        "SELECT id, slot_id, original_date, kind_json, rev, updated_at, deleted_at FROM course_instance_overrides WHERE id = ?1",
                        params![id_s],
                        |r| {
                            Ok((
                                r.get::<_, String>(0)?,
                                r.get::<_, String>(1)?,
                                r.get::<_, String>(2)?,
                                r.get::<_, String>(3)?,
                                r.get::<_, i64>(4)?,
                                r.get::<_, String>(5)?,
                                r.get::<_, Option<String>>(6)?,
                            ))
                        },
                    )
                    .optional()?;
                let Some((id_s, slot_s, od, kind_json, rev, ua, da)) = row else {
                    return Ok(None);
                };
                let is_del = da.is_some();
                let item = CourseInstanceOverride {
                    id: p_uuid(&id_s)?,
                    slot_id: p_uuid(&slot_s)?,
                    original_date: p_date(&od)?,
                    kind: serde_json::from_str::<InstanceOverrideKind>(&kind_json)?,
                    rev,
                    updated_at: p_dt(&ua)?,
                    deleted_at: da.as_deref().map(p_dt).transpose()?,
                };
                Ok(Some((rev, is_del, serde_json::to_string(&item)?)))
            }
            "CANVAS_DEADLINE" => {
                let row = self
                    .connection()
                    .query_row(
                        r#"
                        SELECT id, ics_uid, title, raw_summary, course_tag, due_at_utc, due_local_date,
                               display_date, due_overridden, is_all_day, description, source_url,
                               is_completed, completed_at, manual_override, reminders_json,
                               rev, updated_at, deleted_at
                        FROM canvas_deadlines WHERE id = ?1
                        "#,
                        params![id_s],
                        |r| {
                            Ok((
                                r.get::<_, String>(0)?,
                                r.get::<_, String>(1)?,
                                r.get::<_, String>(2)?,
                                r.get::<_, String>(3)?,
                                r.get::<_, Option<String>>(4)?,
                                r.get::<_, String>(5)?,
                                r.get::<_, String>(6)?,
                                r.get::<_, Option<String>>(7)?,
                                r.get::<_, i64>(8)? != 0,
                                r.get::<_, i64>(9)? != 0,
                                r.get::<_, Option<String>>(10)?,
                                r.get::<_, Option<String>>(11)?,
                                r.get::<_, i64>(12)? != 0,
                                r.get::<_, Option<String>>(13)?,
                                r.get::<_, i64>(14)? != 0,
                                r.get::<_, String>(15)?,
                                r.get::<_, i64>(16)?,
                                r.get::<_, String>(17)?,
                                r.get::<_, Option<String>>(18)?,
                            ))
                        },
                    )
                    .optional()?;
                let Some((
                    id_s,
                    ics_uid,
                    title,
                    raw_summary,
                    course_tag,
                    due_utc,
                    due_date,
                    display_date,
                    due_overridden,
                    is_all_day,
                    description,
                    source_url,
                    is_completed,
                    completed_at,
                    manual_override,
                    rem_json,
                    rev,
                    ua,
                    da,
                )) = row
                else {
                    return Ok(None);
                };
                let is_del = da.is_some();
                let item = CanvasDeadline {
                    id: p_uuid(&id_s)?,
                    ics_uid,
                    title,
                    raw_summary,
                    course_tag,
                    due_at_utc: p_dt(&due_utc)?,
                    due_local_date: p_date(&due_date)?,
                    display_date: display_date.as_deref().map(p_date).transpose()?,
                    due_overridden,
                    is_all_day,
                    description,
                    source_url,
                    is_completed,
                    completed_at: completed_at.as_deref().map(p_dt).transpose()?,
                    manual_override,
                    reminders_minutes: serde_json::from_str(&rem_json)?,
                    rev,
                    updated_at: p_dt(&ua)?,
                    deleted_at: da.as_deref().map(p_dt).transpose()?,
                };
                Ok(Some((rev, is_del, serde_json::to_string(&item)?)))
            }
            other => Err(CoreError::Validation(format!("unknown entity kind '{other}'"))),
        }
    }

    /// Applies an entity snapshot (upsert or tombstone delete), stamping `(id, rev, updated_at, deleted_at)`,
    /// validating domain invariants, preserving SQL `NULL` on omitted `CourseSlot` dates, and returning
    /// the canonical persisted JSON string.
    pub fn apply_entity_snapshot(
        &self,
        kind: &str,
        id: Uuid,
        rev: i64,
        deleted_at: Option<DateTime<Utc>>,
        payload_json: &str,
        now: DateTime<Utc>,
    ) -> Result<String, CoreError> {
        let now_s = now.to_rfc3339();
        let del_s = deleted_at.map(|d| d.to_rfc3339());
        match kind {
            "SEMESTER" => {
                let mut item: Semester = serde_json::from_str(payload_json)?;
                item.id = id;
                item.rev = rev;
                item.updated_at = now;
                item.deleted_at = deleted_at;
                if deleted_at.is_none() {
                    item.validate()?;
                }
                self.connection().execute(
                    r#"
                    INSERT INTO semesters (id, name, start_date, end_date, week_start_day, rev, updated_at, deleted_at)
                    VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
                    ON CONFLICT(id) DO UPDATE SET
                        name = excluded.name,
                        start_date = excluded.start_date,
                        end_date = excluded.end_date,
                        week_start_day = excluded.week_start_day,
                        rev = excluded.rev,
                        updated_at = excluded.updated_at,
                        deleted_at = excluded.deleted_at
                    "#,
                    params![
                        id.to_string(),
                        item.name,
                        f_date(item.start_date),
                        f_date(item.end_date),
                        f_weekday(item.week_start_day),
                        rev,
                        now_s,
                        del_s,
                    ],
                )?;
                Ok(serde_json::to_string(&item)?)
            }
            "COURSE" => {
                let mut item: Course = serde_json::from_str(payload_json)?;
                item.id = id;
                item.rev = rev;
                item.updated_at = now;
                item.deleted_at = deleted_at;
                if deleted_at.is_none() {
                    item.validate()?;
                }
                let rem_json = serde_json::to_string(&item.reminders_minutes)?;
                self.connection().execute(
                    r#"
                    INSERT INTO courses (id, semester_id, code, title, instructor, color_hex, notes, reminders_json, rev, updated_at, deleted_at)
                    VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)
                    ON CONFLICT(id) DO UPDATE SET
                        semester_id = excluded.semester_id,
                        code = excluded.code,
                        title = excluded.title,
                        instructor = excluded.instructor,
                        color_hex = excluded.color_hex,
                        notes = excluded.notes,
                        reminders_json = excluded.reminders_json,
                        rev = excluded.rev,
                        updated_at = excluded.updated_at,
                        deleted_at = excluded.deleted_at
                    "#,
                    params![
                        id.to_string(),
                        item.semester_id.to_string(),
                        item.code,
                        item.title,
                        item.instructor,
                        item.color_hex,
                        item.notes,
                        rem_json,
                        rev,
                        now_s,
                        del_s,
                    ],
                )?;
                // Upsert slots in place by slot.id to preserve foreign keys from course_instance_overrides.
                for slot in &mut item.slots {
                    slot.course_id = id;
                    slot.updated_at = now;
                    self.upsert_slot_row(slot)?;
                }
                Ok(serde_json::to_string(&item)?)
            }
            "COURSE_SLOT" => {
                let mut slot: CourseSlot = serde_json::from_str(payload_json)?;
                slot.id = id;
                slot.rev = rev;
                slot.updated_at = now;
                slot.deleted_at = deleted_at;
                if deleted_at.is_none() {
                    slot.validate()?;
                }
                self.upsert_slot_row(&slot)?;
                Ok(serde_json::to_string(&slot)?)
            }
            "EXAM" => {
                let mut item: Exam = serde_json::from_str(payload_json)?;
                item.id = id;
                item.rev = rev;
                item.updated_at = now;
                item.deleted_at = deleted_at;
                if deleted_at.is_none() {
                    item.validate()?;
                }
                let rem_json = serde_json::to_string(&item.reminders_minutes)?;
                self.connection().execute(
                    r#"
                    INSERT INTO exams (id, course_id, title, exam_kind, exam_date, start_time, end_time, location, seat, notes, reminders_json, rev, updated_at, deleted_at)
                    VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14)
                    ON CONFLICT(id) DO UPDATE SET
                        course_id = excluded.course_id,
                        title = excluded.title,
                        exam_kind = excluded.exam_kind,
                        exam_date = excluded.exam_date,
                        start_time = excluded.start_time,
                        end_time = excluded.end_time,
                        location = excluded.location,
                        seat = excluded.seat,
                        notes = excluded.notes,
                        reminders_json = excluded.reminders_json,
                        rev = excluded.rev,
                        updated_at = excluded.updated_at,
                        deleted_at = excluded.deleted_at
                    "#,
                    params![
                        id.to_string(),
                        item.course_id.map(|c| c.to_string()),
                        item.title,
                        item.exam_kind,
                        f_date(item.exam_date),
                        f_time(item.start_time),
                        f_time(item.end_time),
                        item.location,
                        item.seat,
                        item.notes,
                        rem_json,
                        rev,
                        now_s,
                        del_s,
                    ],
                )?;
                Ok(serde_json::to_string(&item)?)
            }
            "ACTIVITY" => {
                let mut item: Activity = serde_json::from_str(payload_json)?;
                item.id = id;
                item.rev = rev;
                item.updated_at = now;
                item.deleted_at = deleted_at;
                if deleted_at.is_none() {
                    item.validate()?;
                }
                self.upsert_l2_row(
                    "activities",
                    id,
                    item.semester_id,
                    &item.title,
                    item.location.as_deref(),
                    item.notes.as_deref(),
                    item.color_hex.as_deref(),
                    item.start_date,
                    item.is_all_day,
                    item.start_time,
                    item.end_time,
                    item.recurrence.as_ref(),
                    item.skip_on_holiday,
                    item.allow_cross_semester,
                    &item.reminders_minutes,
                    rev,
                    &now_s,
                    del_s.as_deref(),
                )?;
                Ok(serde_json::to_string(&item)?)
            }
            "PERSONAL_EVENT" => {
                let mut item: PersonalEvent = serde_json::from_str(payload_json)?;
                item.id = id;
                item.rev = rev;
                item.updated_at = now;
                item.deleted_at = deleted_at;
                if deleted_at.is_none() {
                    item.validate()?;
                }
                self.upsert_l2_row(
                    "personal_events",
                    id,
                    item.semester_id,
                    &item.title,
                    item.location.as_deref(),
                    item.notes.as_deref(),
                    item.color_hex.as_deref(),
                    item.start_date,
                    item.is_all_day,
                    item.start_time,
                    item.end_time,
                    item.recurrence.as_ref(),
                    item.skip_on_holiday,
                    item.allow_cross_semester,
                    &item.reminders_minutes,
                    rev,
                    &now_s,
                    del_s.as_deref(),
                )?;
                Ok(serde_json::to_string(&item)?)
            }
            "RECURRENCE_EXCEPTION" => {
                let mut item: RecurrenceException = serde_json::from_str(payload_json)?;
                item.id = id;
                item.rev = rev;
                item.updated_at = now;
                item.deleted_at = deleted_at;
                if deleted_at.is_none() {
                    item.validate()?;
                }
                let ok_s = match item.owner_kind {
                    RecurrenceOwnerKind::Activity => "ACTIVITY",
                    RecurrenceOwnerKind::PersonalEvent => "PERSONAL_EVENT",
                };
                let action_json = serde_json::to_string(&item.action)?;
                self.connection().execute(
                    r#"
                    INSERT INTO recurrence_exceptions (id, owner_kind, owner_id, occurrence_date, action_json, rev, updated_at, deleted_at)
                    VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
                    ON CONFLICT(id) DO UPDATE SET
                        owner_kind = excluded.owner_kind,
                        owner_id = excluded.owner_id,
                        occurrence_date = excluded.occurrence_date,
                        action_json = excluded.action_json,
                        rev = excluded.rev,
                        updated_at = excluded.updated_at,
                        deleted_at = excluded.deleted_at
                    "#,
                    params![
                        id.to_string(),
                        ok_s,
                        item.owner_id.to_string(),
                        f_date(item.occurrence_date),
                        action_json,
                        rev,
                        now_s,
                        del_s,
                    ],
                )?;
                Ok(serde_json::to_string(&item)?)
            }
            "HOLIDAY" => {
                let mut item: Holiday = serde_json::from_str(payload_json)?;
                item.id = id;
                item.rev = rev;
                item.updated_at = now;
                item.deleted_at = deleted_at;
                if deleted_at.is_none() {
                    item.validate()?;
                }
                self.connection().execute(
                    r#"
                    INSERT INTO holidays (id, name, start_date, end_date, notes, rev, updated_at, deleted_at)
                    VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
                    ON CONFLICT(id) DO UPDATE SET
                        name = excluded.name,
                        start_date = excluded.start_date,
                        end_date = excluded.end_date,
                        notes = excluded.notes,
                        rev = excluded.rev,
                        updated_at = excluded.updated_at,
                        deleted_at = excluded.deleted_at
                    "#,
                    params![
                        id.to_string(),
                        item.name,
                        f_date(item.start_date),
                        f_date(item.end_date),
                        item.notes,
                        rev,
                        now_s,
                        del_s,
                    ],
                )?;
                Ok(serde_json::to_string(&item)?)
            }
            "CALENDAR_DAY_OVERRIDE" => {
                let mut item: CalendarDayOverride = serde_json::from_str(payload_json)?;
                item.id = id;
                item.rev = rev;
                item.updated_at = now;
                item.deleted_at = deleted_at;
                let kind_json = serde_json::to_string(&item.kind)?;
                self.connection().execute(
                    r#"
                    INSERT INTO calendar_day_overrides (id, target_date, semester_id, label, kind_json, rev, updated_at, deleted_at)
                    VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
                    ON CONFLICT(id) DO UPDATE SET
                        target_date = excluded.target_date,
                        semester_id = excluded.semester_id,
                        label = excluded.label,
                        kind_json = excluded.kind_json,
                        rev = excluded.rev,
                        updated_at = excluded.updated_at,
                        deleted_at = excluded.deleted_at
                    "#,
                    params![
                        id.to_string(),
                        f_date(item.target_date),
                        item.semester_id.map(|s| s.to_string()),
                        item.label,
                        kind_json,
                        rev,
                        now_s,
                        del_s,
                    ],
                )?;
                Ok(serde_json::to_string(&item)?)
            }
            "COURSE_INSTANCE_OVERRIDE" => {
                let mut item: CourseInstanceOverride = serde_json::from_str(payload_json)?;
                item.id = id;
                item.rev = rev;
                item.updated_at = now;
                item.deleted_at = deleted_at;
                if deleted_at.is_none() {
                    item.validate()?;
                }
                let kind_json = serde_json::to_string(&item.kind)?;
                self.connection().execute(
                    r#"
                    INSERT INTO course_instance_overrides (id, slot_id, original_date, kind_json, rev, updated_at, deleted_at)
                    VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)
                    ON CONFLICT(id) DO UPDATE SET
                        slot_id = excluded.slot_id,
                        original_date = excluded.original_date,
                        kind_json = excluded.kind_json,
                        rev = excluded.rev,
                        updated_at = excluded.updated_at,
                        deleted_at = excluded.deleted_at
                    "#,
                    params![
                        id.to_string(),
                        item.slot_id.to_string(),
                        f_date(item.original_date),
                        kind_json,
                        rev,
                        now_s,
                        del_s,
                    ],
                )?;
                Ok(serde_json::to_string(&item)?)
            }
            "CANVAS_DEADLINE" => {
                let mut item: CanvasDeadline = serde_json::from_str(payload_json)?;
                item.id = id;
                item.rev = rev;
                item.updated_at = now;
                item.deleted_at = deleted_at;
                let rem_json = serde_json::to_string(&item.reminders_minutes)?;
                self.connection().execute(
                    r#"
                    INSERT INTO canvas_deadlines (
                        id, ics_uid, title, raw_summary, course_tag, due_at_utc,
                        due_local_date, display_date, due_overridden, is_all_day,
                        description, source_url, is_completed, completed_at,
                        manual_override, reminders_json, rev, updated_at, deleted_at
                    ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19)
                    ON CONFLICT(id) DO UPDATE SET
                        ics_uid = excluded.ics_uid,
                        title = excluded.title,
                        raw_summary = excluded.raw_summary,
                        course_tag = excluded.course_tag,
                        due_at_utc = excluded.due_at_utc,
                        due_local_date = excluded.due_local_date,
                        display_date = excluded.display_date,
                        due_overridden = excluded.due_overridden,
                        is_all_day = excluded.is_all_day,
                        description = excluded.description,
                        source_url = excluded.source_url,
                        is_completed = CASE WHEN canvas_deadlines.is_completed = 1 THEN 1 ELSE excluded.is_completed END,
                        completed_at = COALESCE(canvas_deadlines.completed_at, excluded.completed_at),
                        manual_override = CASE WHEN canvas_deadlines.manual_override = 1 THEN 1 ELSE excluded.manual_override END,
                        reminders_json = excluded.reminders_json,
                        rev = excluded.rev,
                        updated_at = excluded.updated_at,
                        deleted_at = excluded.deleted_at
                    "#,
                    params![
                        id.to_string(),
                        item.ics_uid,
                        item.title,
                        item.raw_summary,
                        item.course_tag,
                        item.due_at_utc.to_rfc3339(),
                        f_date(item.due_local_date),
                        item.display_date.map(f_date),
                        if item.due_overridden { 1i64 } else { 0i64 },
                        if item.is_all_day { 1i64 } else { 0i64 },
                        item.description,
                        item.source_url,
                        if item.is_completed { 1i64 } else { 0i64 },
                        item.completed_at.map(|d| d.to_rfc3339()),
                        if item.manual_override { 1i64 } else { 0i64 },
                        rem_json,
                        rev,
                        now_s,
                        del_s,
                    ],
                )?;
                let (_, _, canonical) = self
                    .get_entity_snapshot("CANVAS_DEADLINE", id)?
                    .ok_or_else(|| CoreError::NotFound(format!("canvas_deadline {id}")))?;
                Ok(canonical)
            }
            other => Err(CoreError::Validation(format!("unknown entity kind '{other}'"))),
        }
    }

    /// Auto-merges a Canvas DDL completion update without overwriting remote `.ics` metadata.
    pub fn merge_canvas_completion_only(
        &self,
        id: Uuid,
        is_completed: bool,
        completed_at: Option<DateTime<Utc>>,
        new_rev: i64,
        now: DateTime<Utc>,
    ) -> Result<CanvasDeadline, CoreError> {
        let completed_at_str = if is_completed {
            Some(completed_at.unwrap_or(now).to_rfc3339())
        } else {
            None
        };
        let affected = self.connection().execute(
            r#"
            UPDATE canvas_deadlines
            SET is_completed = ?1,
                completed_at = ?2,
                manual_override = 1,
                rev = ?3,
                updated_at = ?4
            WHERE id = ?5 AND deleted_at IS NULL
            "#,
            params![
                if is_completed { 1i64 } else { 0i64 },
                completed_at_str,
                new_rev,
                now.to_rfc3339(),
                id.to_string(),
            ],
        )?;
        if affected == 0 {
            return Err(CoreError::NotFound(format!("canvas_deadline {id}")));
        }
        let (_, _, json) = self
            .get_entity_snapshot("CANVAS_DEADLINE", id)?
            .ok_or_else(|| CoreError::NotFound(format!("canvas_deadline {id}")))?;
        Ok(serde_json::from_str(&json)?)
    }

    /// Lists all active entities in topological dependency order (`Semester -> Course -> dependents`)
    /// so an authority changelog can be seeded cleanly.
    pub fn list_all_active_entity_snapshots(
        &self,
    ) -> Result<Vec<(&'static str, Uuid, i64, String)>, CoreError> {
        let mut out = Vec::new();
        for s in self.list_semesters()? {
            out.push(("SEMESTER", s.id, s.rev, serde_json::to_string(&s)?));
        }
        for c in self.list_courses(None)? {
            out.push(("COURSE", c.id, c.rev, serde_json::to_string(&c)?));
        }
        for e in self.list_exams()? {
            out.push(("EXAM", e.id, e.rev, serde_json::to_string(&e)?));
        }
        for a in self.list_activities()? {
            out.push(("ACTIVITY", a.id, a.rev, serde_json::to_string(&a)?));
        }
        for p in self.list_personal_events()? {
            out.push(("PERSONAL_EVENT", p.id, p.rev, serde_json::to_string(&p)?));
        }
        for ex in self.list_recurrence_exceptions()? {
            out.push((
                "RECURRENCE_EXCEPTION",
                ex.id,
                ex.rev,
                serde_json::to_string(&ex)?,
            ));
        }
        for h in self.list_holidays()? {
            out.push(("HOLIDAY", h.id, h.rev, serde_json::to_string(&h)?));
        }
        for d in self.list_day_overrides()? {
            out.push((
                "CALENDAR_DAY_OVERRIDE",
                d.id,
                d.rev,
                serde_json::to_string(&d)?,
            ));
        }
        for i in self.list_instance_overrides()? {
            out.push((
                "COURSE_INSTANCE_OVERRIDE",
                i.id,
                i.rev,
                serde_json::to_string(&i)?,
            ));
        }
        for c in crate::canvas_ics::list_canvas_deadlines(self.connection())? {
            out.push(("CANVAS_DEADLINE", c.id, c.rev, serde_json::to_string(&c)?));
        }
        Ok(out)
    }

    fn upsert_slot_row(&self, slot: &CourseSlot) -> Result<(), CoreError> {
        let comp_json = serde_json::to_string(&slot.component)?;
        let weekdays_json = serde_json::to_string(&slot.weekdays)?;
        let weeks_json = slot
            .explicit_weeks
            .as_ref()
            .map(serde_json::to_string)
            .transpose()?;
        let parity_str = match slot.week_parity {
            WeekParity::All => "ALL",
            WeekParity::Odd => "ODD",
            WeekParity::Even => "EVEN",
        };
        self.connection().execute(
            r#"
            INSERT INTO course_slots (
                id, course_id, class_nbr, section, component_json, weekdays_json,
                start_time, end_time, start_date, end_date,
                week_range_start, week_range_end, explicit_weeks_json,
                week_parity, location, color_hex, rev, updated_at, deleted_at, instructor
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19, ?20)
            ON CONFLICT(id) DO UPDATE SET
                course_id = excluded.course_id,
                class_nbr = excluded.class_nbr,
                instructor = excluded.instructor,
                section = excluded.section,
                component_json = excluded.component_json,
                weekdays_json = excluded.weekdays_json,
                start_time = excluded.start_time,
                end_time = excluded.end_time,
                start_date = excluded.start_date,
                end_date = excluded.end_date,
                week_range_start = excluded.week_range_start,
                week_range_end = excluded.week_range_end,
                explicit_weeks_json = excluded.explicit_weeks_json,
                week_parity = excluded.week_parity,
                location = excluded.location,
                color_hex = excluded.color_hex,
                rev = excluded.rev,
                updated_at = excluded.updated_at,
                deleted_at = excluded.deleted_at
            "#,
            params![
                slot.id.to_string(),
                slot.course_id.to_string(),
                slot.class_nbr,
                slot.section,
                comp_json,
                weekdays_json,
                f_time(slot.start_time),
                f_time(slot.end_time),
                slot.start_date.map(f_date),
                slot.end_date.map(f_date),
                slot.week_range.map(|(s, _)| s as i64),
                slot.week_range.map(|(_, e)| e as i64),
                weeks_json,
                parity_str,
                slot.location,
                slot.color_hex,
                slot.rev,
                slot.updated_at.to_rfc3339(),
                slot.deleted_at.map(|d| d.to_rfc3339()),
                slot.instructor,
            ],
        )?;
        Ok(())
    }

    fn get_all_slots_including_deleted(&self, course_id: Uuid) -> Result<Vec<CourseSlot>, CoreError> {
        let mut stmt = self.connection().prepare(
            r#"
            SELECT id, course_id, class_nbr, section, component_json, weekdays_json,
                   start_time, end_time, start_date, end_date,
                   week_range_start, week_range_end, explicit_weeks_json,
                   week_parity, location, color_hex, rev, updated_at, deleted_at, instructor
            FROM course_slots WHERE course_id = ?1 ORDER BY section ASC, start_time ASC
            "#,
        )?;
        let rows = stmt
            .query_map(params![course_id.to_string()], read_slot_tuple)?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        rows.into_iter().map(slot_from_tuple).collect()
    }

    fn get_l2_activity_any(&self, id: Uuid) -> Result<Option<(i64, bool, Activity)>, CoreError> {
        let sql = "SELECT id, semester_id, title, location, notes, color_hex, start_date, is_all_day, start_time, end_time, recurrence_json, skip_on_holiday, allow_cross_semester, reminders_json, rev, updated_at, deleted_at FROM activities WHERE id = ?1";
        let row = self
            .connection()
            .query_row(sql, params![id.to_string()], read_l2_tuple)
            .optional()?;
        let Some((
            id_s,
            sid,
            title,
            location,
            notes,
            color_hex,
            sd,
            is_all_day,
            st,
            et,
            rec_json,
            skip_h,
            cross_sem,
            rem_json,
            rev,
            ua,
            da,
        )) = row
        else {
            return Ok(None);
        };
        let is_del = da.is_some();
        let item = Activity {
            id: p_uuid(&id_s)?,
            semester_id: sid.as_deref().map(p_uuid).transpose()?,
            title,
            location,
            notes,
            color_hex,
            start_date: sd.as_deref().map(p_date).transpose()?,
            is_all_day,
            start_time: st.as_deref().map(p_time).transpose()?,
            end_time: et.as_deref().map(p_time).transpose()?,
            recurrence: rec_json
                .as_deref()
                .map(serde_json::from_str::<RecurrenceRule>)
                .transpose()?,
            skip_on_holiday: skip_h,
            allow_cross_semester: cross_sem,
            reminders_minutes: serde_json::from_str(&rem_json)?,
            rev,
            updated_at: p_dt(&ua)?,
            deleted_at: da.as_deref().map(p_dt).transpose()?,
        };
        Ok(Some((rev, is_del, item)))
    }

    fn get_l2_personal_any(&self, id: Uuid) -> Result<Option<(i64, bool, PersonalEvent)>, CoreError> {
        let sql = "SELECT id, semester_id, title, location, notes, color_hex, start_date, is_all_day, start_time, end_time, recurrence_json, skip_on_holiday, allow_cross_semester, reminders_json, rev, updated_at, deleted_at FROM personal_events WHERE id = ?1";
        let row = self
            .connection()
            .query_row(sql, params![id.to_string()], read_l2_tuple)
            .optional()?;
        let Some((
            id_s,
            sid,
            title,
            location,
            notes,
            color_hex,
            sd,
            is_all_day,
            st,
            et,
            rec_json,
            skip_h,
            cross_sem,
            rem_json,
            rev,
            ua,
            da,
        )) = row
        else {
            return Ok(None);
        };
        let is_del = da.is_some();
        let item = PersonalEvent {
            id: p_uuid(&id_s)?,
            semester_id: sid.as_deref().map(p_uuid).transpose()?,
            title,
            location,
            notes,
            color_hex,
            start_date: sd.as_deref().map(p_date).transpose()?,
            is_all_day,
            start_time: st.as_deref().map(p_time).transpose()?,
            end_time: et.as_deref().map(p_time).transpose()?,
            recurrence: rec_json
                .as_deref()
                .map(serde_json::from_str::<RecurrenceRule>)
                .transpose()?,
            skip_on_holiday: skip_h,
            allow_cross_semester: cross_sem,
            reminders_minutes: serde_json::from_str(&rem_json)?,
            rev,
            updated_at: p_dt(&ua)?,
            deleted_at: da.as_deref().map(p_dt).transpose()?,
        };
        Ok(Some((rev, is_del, item)))
    }

    #[allow(clippy::too_many_arguments)]
    fn upsert_l2_row(
        &self,
        table: &str,
        id: Uuid,
        semester_id: Option<Uuid>,
        title: &str,
        location: Option<&str>,
        notes: Option<&str>,
        color_hex: Option<&str>,
        start_date: Option<NaiveDate>,
        is_all_day: bool,
        start_time: Option<NaiveTime>,
        end_time: Option<NaiveTime>,
        recurrence: Option<&RecurrenceRule>,
        skip_on_holiday: bool,
        allow_cross_semester: bool,
        reminders_minutes: &[i32],
        rev: i64,
        now_s: &str,
        del_s: Option<&str>,
    ) -> Result<(), CoreError> {
        let rec_json = recurrence.map(serde_json::to_string).transpose()?;
        let rem_json = serde_json::to_string(reminders_minutes)?;
        let sql = format!(
            r#"
            INSERT INTO {table} (
                id, semester_id, title, location, notes, color_hex, start_date,
                is_all_day, start_time, end_time, recurrence_json,
                skip_on_holiday, allow_cross_semester, reminders_json, rev, updated_at, deleted_at
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17)
            ON CONFLICT(id) DO UPDATE SET
                semester_id = excluded.semester_id,
                title = excluded.title,
                location = excluded.location,
                notes = excluded.notes,
                color_hex = excluded.color_hex,
                start_date = excluded.start_date,
                is_all_day = excluded.is_all_day,
                start_time = excluded.start_time,
                end_time = excluded.end_time,
                recurrence_json = excluded.recurrence_json,
                skip_on_holiday = excluded.skip_on_holiday,
                allow_cross_semester = excluded.allow_cross_semester,
                reminders_json = excluded.reminders_json,
                rev = excluded.rev,
                updated_at = excluded.updated_at,
                deleted_at = excluded.deleted_at
            "#
        );
        self.connection().execute(
            &sql,
            params![
                id.to_string(),
                semester_id.map(|s| s.to_string()),
                title,
                location,
                notes,
                color_hex,
                start_date.map(f_date),
                if is_all_day { 1i64 } else { 0i64 },
                start_time.map(f_time),
                end_time.map(f_time),
                rec_json,
                if skip_on_holiday { 1i64 } else { 0i64 },
                if allow_cross_semester { 1i64 } else { 0i64 },
                rem_json,
                rev,
                now_s,
                del_s,
            ],
        )?;
        Ok(())
    }
}

#[allow(clippy::type_complexity)]
type SlotTuple = (
    String,
    String,
    Option<String>,
    Option<String>,
    String,
    String,
    String,
    String,
    Option<String>,
    Option<String>,
    Option<i64>,
    Option<i64>,
    Option<String>,
    String,
    Option<String>,
    Option<String>,
    i64,
    String,
    Option<String>,
    Option<String>,
);

fn read_slot_tuple(r: &rusqlite::Row<'_>) -> rusqlite::Result<SlotTuple> {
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
        r.get(15)?,
        r.get(16)?,
        r.get(17)?,
        r.get(18)?,
        r.get(19)?,
    ))
}

fn slot_from_tuple(t: SlotTuple) -> Result<CourseSlot, CoreError> {
    let (
        id_s,
        cid_s,
        class_nbr,
        section,
        comp_json,
        wds_json,
        st,
        et,
        sd,
        ed,
        wr_s,
        wr_e,
        ew_json,
        parity_s,
        location,
        color_hex,
        rev,
        ua,
        da,
        instructor,
    ) = t;
    let week_range = match (wr_s, wr_e) {
        (Some(a), Some(b)) => Some((a as u32, b as u32)),
        _ => None,
    };
    let explicit_weeks = ew_json
        .as_deref()
        .map(serde_json::from_str::<Vec<u32>>)
        .transpose()?;
    let week_parity = match parity_s.as_str() {
        "ODD" => WeekParity::Odd,
        "EVEN" => WeekParity::Even,
        _ => WeekParity::All,
    };
    Ok(CourseSlot {
        id: p_uuid(&id_s)?,
        course_id: p_uuid(&cid_s)?,
        class_nbr,
        section,
        instructor,
        component: serde_json::from_str::<CourseComponent>(&comp_json)?,
        weekdays: crate::repository::parse_weekdays_json(&wds_json)?,
        start_time: p_time(&st)?,
        end_time: p_time(&et)?,
        start_date: sd.as_deref().map(p_date).transpose()?,
        end_date: ed.as_deref().map(p_date).transpose()?,
        week_range,
        explicit_weeks,
        week_parity,
        location,
        color_hex,
        rev,
        updated_at: p_dt(&ua)?,
        deleted_at: da.as_deref().map(p_dt).transpose()?,
    })
}

#[allow(clippy::type_complexity)]
fn read_l2_tuple(
    r: &rusqlite::Row<'_>,
) -> rusqlite::Result<(
    String,
    Option<String>,
    String,
    Option<String>,
    Option<String>,
    Option<String>,
    Option<String>,
    bool,
    Option<String>,
    Option<String>,
    Option<String>,
    bool,
    bool,
    String,
    i64,
    String,
    Option<String>,
)> {
    Ok((
        r.get(0)?,
        r.get(1)?,
        r.get(2)?,
        r.get(3)?,
        r.get(4)?,
        r.get(5)?,
        r.get(6)?,
        r.get::<_, i64>(7)? != 0,
        r.get(8)?,
        r.get(9)?,
        r.get(10)?,
        r.get::<_, i64>(11)? != 0,
        r.get::<_, i64>(12)? != 0,
        r.get(13)?,
        r.get(14)?,
        r.get(15)?,
        r.get(16)?,
    ))
}

fn f_date(d: NaiveDate) -> String {
    d.format("%Y-%m-%d").to_string()
}
fn p_date(s: &str) -> Result<NaiveDate, CoreError> {
    NaiveDate::parse_from_str(s, "%Y-%m-%d").map_err(|e| CoreError::Parse(e.to_string()))
}
fn f_time(t: NaiveTime) -> String {
    t.format("%H:%M:%S").to_string()
}
fn p_time(s: &str) -> Result<NaiveTime, CoreError> {
    NaiveTime::parse_from_str(s, "%H:%M:%S")
        .or_else(|_| NaiveTime::parse_from_str(s, "%H:%M"))
        .map_err(|e| CoreError::Parse(e.to_string()))
}
fn f_weekday(w: Weekday) -> &'static str {
    match w {
        Weekday::Mon => "MON",
        Weekday::Tue => "TUE",
        Weekday::Wed => "WED",
        Weekday::Thu => "THU",
        Weekday::Fri => "FRI",
        Weekday::Sat => "SAT",
        Weekday::Sun => "SUN",
    }
}
fn p_weekday(s: &str) -> Result<Weekday, CoreError> {
    match s {
        "MON" => Ok(Weekday::Mon),
        "TUE" => Ok(Weekday::Tue),
        "WED" => Ok(Weekday::Wed),
        "THU" => Ok(Weekday::Thu),
        "FRI" => Ok(Weekday::Fri),
        "SAT" => Ok(Weekday::Sat),
        "SUN" => Ok(Weekday::Sun),
        other => Err(CoreError::Parse(format!("invalid weekday '{other}'"))),
    }
}
fn p_uuid(s: &str) -> Result<Uuid, CoreError> {
    Uuid::parse_str(s).map_err(|e| CoreError::Parse(e.to_string()))
}
fn p_dt(s: &str) -> Result<DateTime<Utc>, CoreError> {
    DateTime::parse_from_rfc3339(s)
        .map(|dt| dt.with_timezone(&Utc))
        .map_err(|e| CoreError::Parse(e.to_string()))
}
