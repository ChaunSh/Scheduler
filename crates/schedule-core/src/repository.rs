use std::path::Path;

use chrono::{DateTime, NaiveDate, NaiveTime, Utc, Weekday};
use rusqlite::{params, Connection, OptionalExtension};
use uuid::Uuid;

use crate::canvas_ics::{list_canvas_deadlines, sync_canvas_feed, CanvasSyncReport};
use crate::db::run_migrations;
use crate::evaluator::{evaluate_calendar_range, EvalOptions, EvaluatedDay, ScheduleSnapshot};
use crate::models::{
    Activity, CalendarDayOverride, CoreError, Course, CourseComponent, CourseInstanceOverride,
    CourseSlot, DayOverrideKind, Exam, ExceptionAction, Holiday, InstanceOverrideKind,
    PersonalEvent, RecurrenceException, RecurrenceOwnerKind, Semester, WeekParity,
};
use crate::recurrence::RecurrenceRule;
use crate::sis_parser::SisParsePreview;

pub struct ScheduleRepository {
    conn: Connection,
}

impl ScheduleRepository {
    pub fn open_in_memory() -> Result<Self, CoreError> {
        let conn = Connection::open_in_memory()?;
        run_migrations(&conn)?;
        Ok(Self { conn })
    }

    pub fn open_path(path: impl AsRef<Path>) -> Result<Self, CoreError> {
        let conn = Connection::open(path)?;
        run_migrations(&conn)?;
        Ok(Self { conn })
    }

    pub fn connection(&self) -> &Connection {
        &self.conn
    }

    // ------------------------------------------------------------------
    // Semesters
    // ------------------------------------------------------------------
    pub fn insert_semester(&self, sem: &Semester) -> Result<(), CoreError> {
        sem.validate()?;
        self.conn.execute(
            r#"
            INSERT INTO semesters (id, name, start_date, end_date, week_start_day, rev, updated_at, deleted_at)
            VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
            "#,
            params![
                sem.id.to_string(),
                sem.name,
                fmt_date(sem.start_date),
                fmt_date(sem.end_date),
                fmt_weekday(sem.week_start_day),
                sem.rev,
                sem.updated_at.to_rfc3339(),
                sem.deleted_at.map(|d| d.to_rfc3339()),
            ],
        )?;
        Ok(())
    }

    pub fn update_semester(&self, sem: &mut Semester, now: DateTime<Utc>) -> Result<(), CoreError> {
        sem.validate()?;
        let new_rev = sem.rev + 1;
        let affected = self.conn.execute(
            r#"
            UPDATE semesters
            SET name = ?1, start_date = ?2, end_date = ?3, week_start_day = ?4,
                rev = ?5, updated_at = ?6
            WHERE id = ?7 AND deleted_at IS NULL
            "#,
            params![
                sem.name,
                fmt_date(sem.start_date),
                fmt_date(sem.end_date),
                fmt_weekday(sem.week_start_day),
                new_rev,
                now.to_rfc3339(),
                sem.id.to_string(),
            ],
        )?;
        if affected == 0 {
            return Err(CoreError::NotFound(format!("semester {}", sem.id)));
        }
        sem.rev = new_rev;
        sem.updated_at = now;
        Ok(())
    }

    pub fn soft_delete_semester(&self, id: Uuid, now: DateTime<Utc>) -> Result<(), CoreError> {
        soft_delete_by_id(&self.conn, "semesters", id, now)
    }

    pub fn get_semester(&self, id: Uuid) -> Result<Option<Semester>, CoreError> {
        let row = self
            .conn
            .query_row(
                r#"
                SELECT id, name, start_date, end_date, week_start_day, rev, updated_at, deleted_at
                FROM semesters WHERE id = ?1 AND deleted_at IS NULL
                "#,
                params![id.to_string()],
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
        match row {
            None => Ok(None),
            Some((id_s, name, sd, ed, wd, rev, ua, da)) => Ok(Some(Semester {
                id: parse_uuid(&id_s)?,
                name,
                start_date: parse_date(&sd)?,
                end_date: parse_date(&ed)?,
                week_start_day: parse_weekday(&wd)?,
                rev,
                updated_at: parse_dt(&ua)?,
                deleted_at: da.as_deref().map(parse_dt).transpose()?,
            })),
        }
    }

    pub fn list_semesters(&self) -> Result<Vec<Semester>, CoreError> {
        let mut stmt = self.conn.prepare(
            r#"
            SELECT id, name, start_date, end_date, week_start_day, rev, updated_at, deleted_at
            FROM semesters WHERE deleted_at IS NULL ORDER BY start_date ASC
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
                r.get::<_, Option<String>>(7)?,
            ))
        })?;
        let mut out = Vec::new();
        for item in rows {
            let (id_s, name, sd, ed, wd, rev, ua, da) = item?;
            out.push(Semester {
                id: parse_uuid(&id_s)?,
                name,
                start_date: parse_date(&sd)?,
                end_date: parse_date(&ed)?,
                week_start_day: parse_weekday(&wd)?,
                rev,
                updated_at: parse_dt(&ua)?,
                deleted_at: da.as_deref().map(parse_dt).transpose()?,
            });
        }
        Ok(out)
    }

    // ------------------------------------------------------------------
    // Courses & CourseSlots (L1 — strictly bound to a Semester)
    // ------------------------------------------------------------------
    pub fn insert_course(&self, course: &Course) -> Result<(), CoreError> {
        course.validate()?;
        if self.get_semester(course.semester_id)?.is_none() {
            return Err(CoreError::Validation(format!(
                "course '{}' references non-existent semester {}",
                course.code, course.semester_id
            )));
        }
        let reminders_json = serde_json::to_string(&course.reminders_minutes)?;
        self.conn.execute(
            r#"
            INSERT INTO courses (id, semester_id, code, title, instructor, color_hex, notes, reminders_json, rev, updated_at, deleted_at)
            VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)
            "#,
            params![
                course.id.to_string(),
                course.semester_id.to_string(),
                course.code,
                course.title,
                course.instructor,
                course.color_hex,
                course.notes,
                reminders_json,
                course.rev,
                course.updated_at.to_rfc3339(),
                course.deleted_at.map(|d| d.to_rfc3339()),
            ],
        )?;
        for slot in &course.slots {
            self.insert_course_slot(slot)?;
        }
        Ok(())
    }

    pub fn insert_course_slot(&self, slot: &CourseSlot) -> Result<(), CoreError> {
        slot.validate()?;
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
        // CRITICAL: `start_date` and `end_date` stay SQL NULL when `None` (dynamic inheritance).
        self.conn.execute(
            r#"
            INSERT INTO course_slots (
                id, course_id, class_nbr, section, component_json, weekdays_json,
                start_time, end_time, start_date, end_date,
                week_range_start, week_range_end, explicit_weeks_json,
                week_parity, location, color_hex, rev, updated_at, deleted_at, instructor
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19, ?20)
            "#,
            params![
                slot.id.to_string(),
                slot.course_id.to_string(),
                slot.class_nbr,
                slot.section,
                comp_json,
                weekdays_json,
                fmt_time(slot.start_time),
                fmt_time(slot.end_time),
                slot.start_date.map(fmt_date),
                slot.end_date.map(fmt_date),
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

    pub fn soft_delete_course(&self, id: Uuid, now: DateTime<Utc>) -> Result<(), CoreError> {
        soft_delete_by_id(&self.conn, "courses", id, now)
    }

    pub fn list_courses(&self, semester_id: Option<Uuid>) -> Result<Vec<Course>, CoreError> {
        let mut out = Vec::new();
        let sql = match semester_id {
            Some(_) => {
                "SELECT id, semester_id, code, title, instructor, color_hex, notes, reminders_json, rev, updated_at, deleted_at FROM courses WHERE deleted_at IS NULL AND semester_id = ?1 ORDER BY code ASC"
            }
            None => {
                "SELECT id, semester_id, code, title, instructor, color_hex, notes, reminders_json, rev, updated_at, deleted_at FROM courses WHERE deleted_at IS NULL ORDER BY code ASC"
            }
        };
        let mut stmt = self.conn.prepare(sql)?;
        let rows = if let Some(sid) = semester_id {
            stmt.query_map(params![sid.to_string()], read_course_row)?
                .collect::<rusqlite::Result<Vec<_>>>()?
        } else {
            stmt.query_map([], read_course_row)?
                .collect::<rusqlite::Result<Vec<_>>>()?
        };

        for (id_s, sem_s, code, title, instructor, color_hex, notes, rem_json, rev, ua, da) in rows {
            let cid = parse_uuid(&id_s)?;
            let slots = self.list_slots_for_course(cid)?;
            out.push(Course {
                id: cid,
                semester_id: parse_uuid(&sem_s)?,
                code,
                title,
                instructor,
                color_hex,
                notes,
                reminders_minutes: serde_json::from_str(&rem_json)?,
                slots,
                rev,
                updated_at: parse_dt(&ua)?,
                deleted_at: da.as_deref().map(parse_dt).transpose()?,
            });
        }
        Ok(out)
    }

    fn list_slots_for_course(&self, course_id: Uuid) -> Result<Vec<CourseSlot>, CoreError> {
        let mut stmt = self.conn.prepare(
            r#"
            SELECT id, course_id, class_nbr, section, component_json, weekdays_json,
                   start_time, end_time, start_date, end_date,
                   week_range_start, week_range_end, explicit_weeks_json,
                   week_parity, location, color_hex, rev, updated_at, deleted_at, instructor
            FROM course_slots
            WHERE course_id = ?1 AND deleted_at IS NULL
            ORDER BY section ASC, start_time ASC
            "#,
        )?;
        let rows = stmt.query_map(params![course_id.to_string()], |r| {
            Ok((
                r.get::<_, String>(0)?,
                r.get::<_, String>(1)?,
                r.get::<_, Option<String>>(2)?,
                r.get::<_, Option<String>>(3)?,
                r.get::<_, String>(4)?,
                r.get::<_, String>(5)?,
                r.get::<_, String>(6)?,
                r.get::<_, String>(7)?,
                r.get::<_, Option<String>>(8)?,
                r.get::<_, Option<String>>(9)?,
                r.get::<_, Option<i64>>(10)?,
                r.get::<_, Option<i64>>(11)?,
                r.get::<_, Option<String>>(12)?,
                r.get::<_, String>(13)?,
                r.get::<_, Option<String>>(14)?,
                r.get::<_, Option<String>>(15)?,
                r.get::<_, i64>(16)?,
                r.get::<_, String>(17)?,
                r.get::<_, Option<String>>(18)?,
                r.get::<_, Option<String>>(19)?,
            ))
        })?;
        let mut slots = Vec::new();
        for item in rows {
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
            ) = item?;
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
            slots.push(CourseSlot {
                id: parse_uuid(&id_s)?,
                course_id: parse_uuid(&cid_s)?,
                class_nbr,
                section,
                instructor,
                component: serde_json::from_str::<CourseComponent>(&comp_json)?,
                weekdays: parse_weekdays_json(&wds_json)?,
                start_time: parse_time(&st)?,
                end_time: parse_time(&et)?,
                start_date: sd.as_deref().map(parse_date).transpose()?,
                end_date: ed.as_deref().map(parse_date).transpose()?,
                week_range,
                explicit_weeks,
                week_parity,
                location,
                color_hex,
                rev,
                updated_at: parse_dt(&ua)?,
                deleted_at: da.as_deref().map(parse_dt).transpose()?,
            });
        }
        Ok(slots)
    }

    pub fn import_sis_preview(
        &self,
        semester_id: Uuid,
        preview: &SisParsePreview,
        replace_existing: bool,
        now: DateTime<Utc>,
    ) -> Result<Vec<Course>, CoreError> {
        if self.get_semester(semester_id)?.is_none() {
            return Err(CoreError::NotFound(format!("semester {semester_id}")));
        }
        if replace_existing {
            for existing in self.list_courses(Some(semester_id))? {
                self.soft_delete_course(existing.id, now)?;
            }
        }
        let mut created = Vec::new();
        for draft in &preview.courses {
            let mut course = Course::new(semester_id, &draft.code, &draft.title, now)?;
            for sd in &draft.slots {
                if sd.weekdays.is_empty() {
                    continue;
                }
                let (Some(st), Some(et)) = (sd.start_time, sd.end_time) else {
                    continue;
                };
                let mut slot = CourseSlot::new(
                    course.id,
                    sd.component.clone(),
                    sd.weekdays.clone(),
                    st,
                    et,
                    now,
                )?;
                slot.class_nbr = sd.class_nbr.clone();
                slot.instructor = sd.instructor.clone();
                slot.section = sd.section.clone();
                // Preserve None when omitted in SIS so CourseSlot dynamically inherits Semester bounds.
                slot.start_date = sd.start_date;
                slot.end_date = sd.end_date;
                slot.week_range = sd.week_range;
                slot.explicit_weeks = sd.explicit_weeks.clone();
                if let Some(parity) = sd.week_parity {
                    slot.week_parity = parity;
                }
                slot.location = sd.location.clone();
                slot.validate()?;
                course.slots.push(slot);
            }
            let distinct_instructors: Vec<&str> = course
                .slots
                .iter()
                .filter_map(|s| s.instructor.as_deref().map(str::trim).filter(|s| !s.is_empty()))
                .collect();
            if !distinct_instructors.is_empty()
                && course.slots.iter().all(|s| s.instructor.as_deref().map(str::trim).is_some_and(|i| !i.is_empty()))
                && distinct_instructors.iter().all(|i| *i == distinct_instructors[0])
            {
                course.instructor = Some(distinct_instructors[0].to_string());
            }
            self.insert_course(&course)?;
            created.push(course);
        }
        Ok(created)
    }

    // ------------------------------------------------------------------
    // Exams (L2 — course-attached or standalone)
    // ------------------------------------------------------------------
    pub fn insert_exam(&self, exam: &Exam) -> Result<(), CoreError> {
        exam.validate()?;
        let reminders_json = serde_json::to_string(&exam.reminders_minutes)?;
        self.conn.execute(
            r#"
            INSERT INTO exams (id, course_id, title, exam_kind, exam_date, start_time, end_time, location, seat, notes, reminders_json, rev, updated_at, deleted_at)
            VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14)
            "#,
            params![
                exam.id.to_string(),
                exam.course_id.map(|id| id.to_string()),
                exam.title,
                exam.exam_kind,
                fmt_date(exam.exam_date),
                fmt_time(exam.start_time),
                fmt_time(exam.end_time),
                exam.location,
                exam.seat,
                exam.notes,
                reminders_json,
                exam.rev,
                exam.updated_at.to_rfc3339(),
                exam.deleted_at.map(|d| d.to_rfc3339()),
            ],
        )?;
        Ok(())
    }

    pub fn list_exams(&self) -> Result<Vec<Exam>, CoreError> {
        let mut stmt = self.conn.prepare(
            r#"
            SELECT id, course_id, title, exam_kind, exam_date, start_time, end_time,
                   location, seat, notes, reminders_json, rev, updated_at, deleted_at
            FROM exams WHERE deleted_at IS NULL ORDER BY exam_date ASC, start_time ASC
            "#,
        )?;
        let rows = stmt.query_map([], |r| {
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
        })?;
        let mut out = Vec::new();
        for item in rows {
            let (id_s, cid_s, title, kind, ed, st, et, loc, seat, notes, rem, rev, ua, da) = item?;
            out.push(Exam {
                id: parse_uuid(&id_s)?,
                course_id: cid_s.as_deref().map(parse_uuid).transpose()?,
                title,
                exam_kind: kind,
                exam_date: parse_date(&ed)?,
                start_time: parse_time(&st)?,
                end_time: parse_time(&et)?,
                location: loc,
                seat,
                notes,
                reminders_minutes: serde_json::from_str(&rem)?,
                rev,
                updated_at: parse_dt(&ua)?,
                deleted_at: da.as_deref().map(parse_dt).transpose()?,
            });
        }
        Ok(out)
    }

    pub fn soft_delete_exam(&self, id: Uuid, now: DateTime<Utc>) -> Result<(), CoreError> {
        soft_delete_by_id(&self.conn, "exams", id, now)
    }

    // ------------------------------------------------------------------
    // Activities & PersonalEvents (L2 — optional semester binding)
    // ------------------------------------------------------------------
    pub fn insert_activity(&self, act: &Activity) -> Result<(), CoreError> {
        act.validate()?;
        insert_l2_scheduled_row(
            &self.conn,
            "activities",
            act.id,
            act.semester_id,
            &act.title,
            act.location.as_deref(),
            act.notes.as_deref(),
            act.color_hex.as_deref(),
            act.start_date,
            act.is_all_day,
            act.start_time,
            act.end_time,
            act.recurrence.as_ref(),
            act.skip_on_holiday,
            act.allow_cross_semester,
            &act.reminders_minutes,
            act.rev,
            act.updated_at,
            act.deleted_at,
        )
    }

    pub fn list_activities(&self) -> Result<Vec<Activity>, CoreError> {
        let raw = list_l2_scheduled_rows(&self.conn, "activities")?;
        Ok(raw
            .into_iter()
            .map(|r| Activity {
                id: r.id,
                semester_id: r.semester_id,
                title: r.title,
                location: r.location,
                notes: r.notes,
                color_hex: r.color_hex,
                start_date: r.start_date,
                is_all_day: r.is_all_day,
                start_time: r.start_time,
                end_time: r.end_time,
                recurrence: r.recurrence,
                skip_on_holiday: r.skip_on_holiday,
                allow_cross_semester: r.allow_cross_semester,
                reminders_minutes: r.reminders_minutes,
                rev: r.rev,
                updated_at: r.updated_at,
                deleted_at: r.deleted_at,
            })
            .collect())
    }

    pub fn soft_delete_activity(&self, id: Uuid, now: DateTime<Utc>) -> Result<(), CoreError> {
        soft_delete_by_id(&self.conn, "activities", id, now)
    }

    pub fn insert_personal_event(&self, ev: &PersonalEvent) -> Result<(), CoreError> {
        ev.validate()?;
        insert_l2_scheduled_row(
            &self.conn,
            "personal_events",
            ev.id,
            ev.semester_id,
            &ev.title,
            ev.location.as_deref(),
            ev.notes.as_deref(),
            ev.color_hex.as_deref(),
            ev.start_date,
            ev.is_all_day,
            ev.start_time,
            ev.end_time,
            ev.recurrence.as_ref(),
            ev.skip_on_holiday,
            ev.allow_cross_semester,
            &ev.reminders_minutes,
            ev.rev,
            ev.updated_at,
            ev.deleted_at,
        )
    }

    pub fn list_personal_events(&self) -> Result<Vec<PersonalEvent>, CoreError> {
        let raw = list_l2_scheduled_rows(&self.conn, "personal_events")?;
        Ok(raw
            .into_iter()
            .map(|r| PersonalEvent {
                id: r.id,
                semester_id: r.semester_id,
                title: r.title,
                location: r.location,
                notes: r.notes,
                color_hex: r.color_hex,
                start_date: r.start_date,
                is_all_day: r.is_all_day,
                start_time: r.start_time,
                end_time: r.end_time,
                recurrence: r.recurrence,
                skip_on_holiday: r.skip_on_holiday,
                allow_cross_semester: r.allow_cross_semester,
                reminders_minutes: r.reminders_minutes,
                rev: r.rev,
                updated_at: r.updated_at,
                deleted_at: r.deleted_at,
            })
            .collect())
    }

    pub fn soft_delete_personal_event(&self, id: Uuid, now: DateTime<Utc>) -> Result<(), CoreError> {
        soft_delete_by_id(&self.conn, "personal_events", id, now)
    }

    // ------------------------------------------------------------------
    // RecurrenceExceptions
    // ------------------------------------------------------------------
    pub fn upsert_recurrence_exception(&self, exc: &RecurrenceException) -> Result<(), CoreError> {
        exc.validate()?;
        let owner_kind_s = match exc.owner_kind {
            RecurrenceOwnerKind::Activity => "ACTIVITY",
            RecurrenceOwnerKind::PersonalEvent => "PERSONAL_EVENT",
        };
        let action_json = serde_json::to_string(&exc.action)?;
        self.conn.execute(
            r#"
            INSERT INTO recurrence_exceptions (id, owner_kind, owner_id, occurrence_date, action_json, rev, updated_at, deleted_at)
            VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
            ON CONFLICT(owner_kind, owner_id, occurrence_date) DO UPDATE SET
                action_json = excluded.action_json,
                rev = recurrence_exceptions.rev + 1,
                updated_at = excluded.updated_at,
                deleted_at = excluded.deleted_at
            "#,
            params![
                exc.id.to_string(),
                owner_kind_s,
                exc.owner_id.to_string(),
                fmt_date(exc.occurrence_date),
                action_json,
                exc.rev,
                exc.updated_at.to_rfc3339(),
                exc.deleted_at.map(|d| d.to_rfc3339()),
            ],
        )?;
        Ok(())
    }

    pub fn list_recurrence_exceptions(&self) -> Result<Vec<RecurrenceException>, CoreError> {
        let mut stmt = self.conn.prepare(
            r#"
            SELECT id, owner_kind, owner_id, occurrence_date, action_json, rev, updated_at, deleted_at
            FROM recurrence_exceptions WHERE deleted_at IS NULL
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
                r.get::<_, Option<String>>(7)?,
            ))
        })?;
        let mut out = Vec::new();
        for item in rows {
            let (id_s, ok_s, oid_s, occ, act_json, rev, ua, da) = item?;
            let owner_kind = match ok_s.as_str() {
                "ACTIVITY" => RecurrenceOwnerKind::Activity,
                "PERSONAL_EVENT" => RecurrenceOwnerKind::PersonalEvent,
                other => return Err(CoreError::Parse(format!("unknown owner_kind '{other}'"))),
            };
            out.push(RecurrenceException {
                id: parse_uuid(&id_s)?,
                owner_kind,
                owner_id: parse_uuid(&oid_s)?,
                occurrence_date: parse_date(&occ)?,
                action: serde_json::from_str::<ExceptionAction>(&act_json)?,
                rev,
                updated_at: parse_dt(&ua)?,
                deleted_at: da.as_deref().map(parse_dt).transpose()?,
            });
        }
        Ok(out)
    }

    // ------------------------------------------------------------------
    // Holidays (L2)
    // ------------------------------------------------------------------
    pub fn insert_holiday(&self, h: &Holiday) -> Result<(), CoreError> {
        h.validate()?;
        self.conn.execute(
            r#"
            INSERT INTO holidays (id, name, start_date, end_date, notes, rev, updated_at, deleted_at)
            VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
            "#,
            params![
                h.id.to_string(),
                h.name,
                fmt_date(h.start_date),
                fmt_date(h.end_date),
                h.notes,
                h.rev,
                h.updated_at.to_rfc3339(),
                h.deleted_at.map(|d| d.to_rfc3339()),
            ],
        )?;
        Ok(())
    }

    pub fn list_holidays(&self) -> Result<Vec<Holiday>, CoreError> {
        let mut stmt = self.conn.prepare(
            "SELECT id, name, start_date, end_date, notes, rev, updated_at, deleted_at FROM holidays WHERE deleted_at IS NULL ORDER BY start_date ASC",
        )?;
        let rows = stmt.query_map([], |r| {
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
        })?;
        let mut out = Vec::new();
        for item in rows {
            let (id_s, name, sd, ed, notes, rev, ua, da) = item?;
            out.push(Holiday {
                id: parse_uuid(&id_s)?,
                name,
                start_date: parse_date(&sd)?,
                end_date: parse_date(&ed)?,
                notes,
                rev,
                updated_at: parse_dt(&ua)?,
                deleted_at: da.as_deref().map(parse_dt).transpose()?,
            });
        }
        Ok(out)
    }

    // ------------------------------------------------------------------
    // L3 CalendarDayOverride
    // ------------------------------------------------------------------
    pub fn insert_day_override(&self, ov: &CalendarDayOverride) -> Result<(), CoreError> {
        let kind_json = serde_json::to_string(&ov.kind)?;
        self.conn.execute(
            r#"
            INSERT INTO calendar_day_overrides (id, target_date, semester_id, label, kind_json, rev, updated_at, deleted_at)
            VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
            "#,
            params![
                ov.id.to_string(),
                fmt_date(ov.target_date),
                ov.semester_id.map(|id| id.to_string()),
                ov.label,
                kind_json,
                ov.rev,
                ov.updated_at.to_rfc3339(),
                ov.deleted_at.map(|d| d.to_rfc3339()),
            ],
        )?;
        Ok(())
    }

    pub fn list_day_overrides(&self) -> Result<Vec<CalendarDayOverride>, CoreError> {
        let mut stmt = self.conn.prepare(
            "SELECT id, target_date, semester_id, label, kind_json, rev, updated_at, deleted_at FROM calendar_day_overrides WHERE deleted_at IS NULL ORDER BY target_date ASC",
        )?;
        let rows = stmt.query_map([], |r| {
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
        })?;
        let mut out = Vec::new();
        for item in rows {
            let (id_s, td, sid, label, kind_json, rev, ua, da) = item?;
            out.push(CalendarDayOverride {
                id: parse_uuid(&id_s)?,
                target_date: parse_date(&td)?,
                semester_id: sid.as_deref().map(parse_uuid).transpose()?,
                label,
                kind: serde_json::from_str::<DayOverrideKind>(&kind_json)?,
                rev,
                updated_at: parse_dt(&ua)?,
                deleted_at: da.as_deref().map(parse_dt).transpose()?,
            });
        }
        Ok(out)
    }

    // ------------------------------------------------------------------
    // L4 CourseInstanceOverride
    // ------------------------------------------------------------------
    pub fn insert_instance_override(&self, ov: &CourseInstanceOverride) -> Result<(), CoreError> {
        ov.validate()?;
        let kind_json = serde_json::to_string(&ov.kind)?;
        self.conn.execute(
            r#"
            INSERT INTO course_instance_overrides (id, slot_id, original_date, kind_json, rev, updated_at, deleted_at)
            VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)
            "#,
            params![
                ov.id.to_string(),
                ov.slot_id.to_string(),
                fmt_date(ov.original_date),
                kind_json,
                ov.rev,
                ov.updated_at.to_rfc3339(),
                ov.deleted_at.map(|d| d.to_rfc3339()),
            ],
        )?;
        Ok(())
    }

    pub fn list_instance_overrides(&self) -> Result<Vec<CourseInstanceOverride>, CoreError> {
        let mut stmt = self.conn.prepare(
            "SELECT id, slot_id, original_date, kind_json, rev, updated_at, deleted_at FROM course_instance_overrides WHERE deleted_at IS NULL ORDER BY original_date ASC",
        )?;
        let rows = stmt.query_map([], |r| {
            Ok((
                r.get::<_, String>(0)?,
                r.get::<_, String>(1)?,
                r.get::<_, String>(2)?,
                r.get::<_, String>(3)?,
                r.get::<_, i64>(4)?,
                r.get::<_, String>(5)?,
                r.get::<_, Option<String>>(6)?,
            ))
        })?;
        let mut out = Vec::new();
        for item in rows {
            let (id_s, slot_s, od, kind_json, rev, ua, da) = item?;
            out.push(CourseInstanceOverride {
                id: parse_uuid(&id_s)?,
                slot_id: parse_uuid(&slot_s)?,
                original_date: parse_date(&od)?,
                kind: serde_json::from_str::<InstanceOverrideKind>(&kind_json)?,
                rev,
                updated_at: parse_dt(&ua)?,
                deleted_at: da.as_deref().map(parse_dt).transpose()?,
            });
        }
        Ok(out)
    }

    // ------------------------------------------------------------------
    // Canvas DDL integration + Snapshot evaluation
    // ------------------------------------------------------------------
    pub fn sync_canvas_ics(
        &self,
        ics_text: &str,
        default_tz: chrono_tz::Tz,
        now: DateTime<Utc>,
    ) -> Result<CanvasSyncReport, CoreError> {
        sync_canvas_feed(&self.conn, ics_text, default_tz, now)
    }

    pub fn load_snapshot(&self) -> Result<ScheduleSnapshot, CoreError> {
        Ok(ScheduleSnapshot {
            semesters: self.list_semesters()?,
            courses: self.list_courses(None)?,
            exams: self.list_exams()?,
            activities: self.list_activities()?,
            personal_events: self.list_personal_events()?,
            recurrence_exceptions: self.list_recurrence_exceptions()?,
            holidays: self.list_holidays()?,
            day_overrides: self.list_day_overrides()?,
            instance_overrides: self.list_instance_overrides()?,
            canvas_deadlines: list_canvas_deadlines(&self.conn)?,
        })
    }

    pub fn evaluate_range(
        &self,
        range_start: NaiveDate,
        range_end: NaiveDate,
        options: &EvalOptions,
    ) -> Result<Vec<EvaluatedDay>, CoreError> {
        let snapshot = self.load_snapshot()?;
        evaluate_calendar_range(&snapshot, range_start, range_end, options)
    }
}

struct L2RawRow {
    id: Uuid,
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
    rev: i64,
    updated_at: DateTime<Utc>,
    deleted_at: Option<DateTime<Utc>>,
}

#[allow(clippy::too_many_arguments)]
fn insert_l2_scheduled_row(
    conn: &Connection,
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
    updated_at: DateTime<Utc>,
    deleted_at: Option<DateTime<Utc>>,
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
        "#
    );
    conn.execute(
        &sql,
        params![
            id.to_string(),
            semester_id.map(|s| s.to_string()),
            title,
            location,
            notes,
            color_hex,
            start_date.map(fmt_date),
            if is_all_day { 1i64 } else { 0i64 },
            start_time.map(fmt_time),
            end_time.map(fmt_time),
            rec_json,
            if skip_on_holiday { 1i64 } else { 0i64 },
            if allow_cross_semester { 1i64 } else { 0i64 },
            rem_json,
            rev,
            updated_at.to_rfc3339(),
            deleted_at.map(|d| d.to_rfc3339()),
        ],
    )?;
    Ok(())
}

fn list_l2_scheduled_rows(conn: &Connection, table: &str) -> Result<Vec<L2RawRow>, CoreError> {
    let sql = format!(
        r#"
        SELECT id, semester_id, title, location, notes, color_hex, start_date,
               is_all_day, start_time, end_time, recurrence_json,
               skip_on_holiday, allow_cross_semester, reminders_json, rev, updated_at, deleted_at
        FROM {table} WHERE deleted_at IS NULL ORDER BY title ASC
        "#
    );
    let mut stmt = conn.prepare(&sql)?;
    let rows = stmt.query_map([], |r| {
        Ok((
            r.get::<_, String>(0)?,
            r.get::<_, Option<String>>(1)?,
            r.get::<_, String>(2)?,
            r.get::<_, Option<String>>(3)?,
            r.get::<_, Option<String>>(4)?,
            r.get::<_, Option<String>>(5)?,
            r.get::<_, Option<String>>(6)?,
            r.get::<_, i64>(7)? != 0,
            r.get::<_, Option<String>>(8)?,
            r.get::<_, Option<String>>(9)?,
            r.get::<_, Option<String>>(10)?,
            r.get::<_, i64>(11)? != 0,
            r.get::<_, i64>(12)? != 0,
            r.get::<_, String>(13)?,
            r.get::<_, i64>(14)?,
            r.get::<_, String>(15)?,
            r.get::<_, Option<String>>(16)?,
        ))
    })?;
    let mut out = Vec::new();
    for item in rows {
        let (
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
        ) = item?;
        out.push(L2RawRow {
            id: parse_uuid(&id_s)?,
            semester_id: sid.as_deref().map(parse_uuid).transpose()?,
            title,
            location,
            notes,
            color_hex,
            start_date: sd.as_deref().map(parse_date).transpose()?,
            is_all_day,
            start_time: st.as_deref().map(parse_time).transpose()?,
            end_time: et.as_deref().map(parse_time).transpose()?,
            recurrence: rec_json
                .as_deref()
                .map(serde_json::from_str::<RecurrenceRule>)
                .transpose()?,
            skip_on_holiday: skip_h,
            allow_cross_semester: cross_sem,
            reminders_minutes: serde_json::from_str(&rem_json)?,
            rev,
            updated_at: parse_dt(&ua)?,
            deleted_at: da.as_deref().map(parse_dt).transpose()?,
        });
    }
    Ok(out)
}

#[allow(clippy::type_complexity)]
fn read_course_row(
    r: &rusqlite::Row<'_>,
) -> rusqlite::Result<(
    String,
    String,
    String,
    String,
    Option<String>,
    Option<String>,
    Option<String>,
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
        r.get(7)?,
        r.get(8)?,
        r.get(9)?,
        r.get(10)?,
    ))
}

fn soft_delete_by_id(
    conn: &Connection,
    table: &str,
    id: Uuid,
    now: DateTime<Utc>,
) -> Result<(), CoreError> {
    let sql = format!(
        "UPDATE {table} SET deleted_at = ?1, rev = rev + 1, updated_at = ?1 WHERE id = ?2 AND deleted_at IS NULL"
    );
    let affected = conn.execute(&sql, params![now.to_rfc3339(), id.to_string()])?;
    if affected == 0 {
        return Err(CoreError::NotFound(format!("{table} {id}")));
    }
    Ok(())
}

fn fmt_date(d: NaiveDate) -> String {
    d.format("%Y-%m-%d").to_string()
}

fn parse_date(s: &str) -> Result<NaiveDate, CoreError> {
    NaiveDate::parse_from_str(s, "%Y-%m-%d").map_err(|e| CoreError::Parse(e.to_string()))
}

fn fmt_time(t: NaiveTime) -> String {
    t.format("%H:%M:%S").to_string()
}

fn parse_time(s: &str) -> Result<NaiveTime, CoreError> {
    NaiveTime::parse_from_str(s, "%H:%M:%S")
        .or_else(|_| NaiveTime::parse_from_str(s, "%H:%M"))
        .map_err(|e| CoreError::Parse(e.to_string()))
}

fn fmt_weekday(w: Weekday) -> &'static str {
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

fn parse_weekday(s: &str) -> Result<Weekday, CoreError> {
    match s.trim().to_ascii_uppercase().as_str() {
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

pub(crate) fn parse_weekdays_json(raw: &str) -> Result<Vec<Weekday>, CoreError> {
    let tokens: Vec<String> = serde_json::from_str(raw)?;
    let mut out = Vec::new();
    for tok in tokens {
        let wd = parse_weekday(&tok)?;
        if !out.contains(&wd) {
            out.push(wd);
        }
    }
    if out.is_empty() {
        return Err(CoreError::Validation(
            "course slot must specify at least one weekday".into(),
        ));
    }
    Ok(out)
}

fn parse_uuid(s: &str) -> Result<Uuid, CoreError> {
    Uuid::parse_str(s).map_err(|e| CoreError::Parse(e.to_string()))
}

fn parse_dt(s: &str) -> Result<DateTime<Utc>, CoreError> {
    DateTime::parse_from_rfc3339(s)
        .map(|dt| dt.with_timezone(&Utc))
        .map_err(|e| CoreError::Parse(e.to_string()))
}
