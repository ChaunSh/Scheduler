use chrono::{DateTime, Datelike, Duration, NaiveDate, NaiveTime, Utc, Weekday};
use serde::{Deserialize, Serialize};
use thiserror::Error;
use uuid::Uuid;

use crate::recurrence::{RecurrenceFrequency, RecurrenceRule};

#[derive(Debug, Error)]
pub enum CoreError {
    #[error("validation error: {0}")]
    Validation(String),
    #[error("database error: {0}")]
    Database(#[from] rusqlite::Error),
    #[error("parse error: {0}")]
    Parse(String),
    #[error("not found: {0}")]
    NotFound(String),
    #[error("serialization error: {0}")]
    Serialization(#[from] serde_json::Error),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum WeekParity {
    All,
    Odd,
    Even,
}

impl WeekParity {
    pub fn matches_week(self, week_index: u32) -> bool {
        match self {
            Self::All => true,
            Self::Odd => week_index % 2 == 1,
            Self::Even => week_index % 2 == 0,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum CourseComponent {
    Lecture,
    Tutorial,
    Lab,
    Seminar,
    Other(String),
}

impl CourseComponent {
    pub fn from_sis_label(label: &str) -> Self {
        let normalized = label.trim().to_ascii_lowercase();
        match normalized.as_str() {
            "lecture" | "lec" | "l" => Self::Lecture,
            "tutorial" | "tut" | "t" => Self::Tutorial,
            "laboratory" | "lab" | "la" => Self::Lab,
            "seminar" | "sem" | "s" => Self::Seminar,
            other => Self::Other(other.to_string()),
        }
    }

    pub fn display_label(&self) -> &str {
        match self {
            Self::Lecture => "Lecture",
            Self::Tutorial => "Tutorial",
            Self::Lab => "Lab",
            Self::Seminar => "Seminar",
            Self::Other(s) => s.as_str(),
        }
    }

    pub fn infer_from_section(section: Option<&str>) -> Self {
        let s = section.unwrap_or("").trim().to_ascii_uppercase();
        if s.starts_with("LA") || s.starts_with("LB") {
            Self::Lab
        } else if s.starts_with('T') {
            Self::Tutorial
        } else if s.starts_with('S') {
            Self::Seminar
        } else {
            Self::Lecture
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Semester {
    pub id: Uuid,
    pub name: String,
    pub start_date: NaiveDate,
    pub end_date: NaiveDate,
    pub week_start_day: Weekday,
    pub rev: i64,
    pub updated_at: DateTime<Utc>,
    pub deleted_at: Option<DateTime<Utc>>,
}

impl Semester {
    pub fn new(
        name: impl Into<String>,
        start_date: NaiveDate,
        end_date: NaiveDate,
    ) -> Result<Self, CoreError> {
        let sem = Self {
            id: Uuid::now_v7(),
            name: name.into(),
            start_date,
            end_date,
            week_start_day: Weekday::Mon,
            rev: 1,
            updated_at: Utc::now(),
            deleted_at: None,
        };
        sem.validate()?;
        Ok(sem)
    }

    pub fn validate(&self) -> Result<(), CoreError> {
        if self.name.trim().is_empty() {
            return Err(CoreError::Validation("semester name cannot be empty".into()));
        }
        if self.end_date < self.start_date {
            return Err(CoreError::Validation(format!(
                "semester end_date ({}) cannot be before start_date ({})",
                self.end_date, self.start_date
            )));
        }
        Ok(())
    }

    /// The first day of week 1, aligned back to `week_start_day`.
    pub fn first_week_anchor(&self) -> NaiveDate {
        let start_offset = days_since_week_start(self.start_date.weekday(), self.week_start_day);
        self.start_date - Duration::days(start_offset as i64)
    }

    /// Unbounded signed teaching week index relative to `first_week_anchor` (week 1 starts at anchor).
    pub fn week_index_unbounded(&self, date: NaiveDate) -> i32 {
        let days = (date - self.first_week_anchor()).num_days();
        days.div_euclid(7) as i32 + 1
    }

    /// Calculates the 1-based teaching week index containing `date` when within `[start_date, end_date]`.
    pub fn week_index_for_date(&self, date: NaiveDate) -> Option<u32> {
        if date < self.start_date || date > self.end_date {
            return None;
        }
        Some(self.week_index_unbounded(date) as u32)
    }

    pub fn total_teaching_weeks(&self) -> u32 {
        self.week_index_for_date(self.end_date).unwrap_or(0)
    }

    pub fn date_for_week_and_weekday(&self, week_index: u32, weekday: Weekday) -> NaiveDate {
        let offset_days = ((week_index.saturating_sub(1)) as i64) * 7
            + days_since_week_start(weekday, self.week_start_day) as i64;
        self.first_week_anchor() + Duration::days(offset_days)
    }
}

pub(crate) fn days_since_week_start(day: Weekday, week_start: Weekday) -> u32 {
    (day.num_days_from_monday() + 7 - week_start.num_days_from_monday()) % 7
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Course {
    pub id: Uuid,
    /// Courses are strictly bound to a Semester.
    pub semester_id: Uuid,
    pub code: String,
    pub title: String,
    pub instructor: Option<String>,
    pub color_hex: Option<String>,
    pub notes: Option<String>,
    #[serde(default)]
    pub reminders_minutes: Vec<i32>,
    pub slots: Vec<CourseSlot>,
    pub rev: i64,
    pub updated_at: DateTime<Utc>,
    pub deleted_at: Option<DateTime<Utc>>,
}

impl Course {
    pub fn new(
        semester_id: Uuid,
        code: impl Into<String>,
        title: impl Into<String>,
        now: DateTime<Utc>,
    ) -> Result<Self, CoreError> {
        let course = Self {
            id: Uuid::now_v7(),
            semester_id,
            code: code.into(),
            title: title.into(),
            instructor: None,
            color_hex: None,
            notes: None,
            reminders_minutes: vec![15],
            slots: Vec::new(),
            rev: 1,
            updated_at: now,
            deleted_at: None,
        };
        course.validate()?;
        Ok(course)
    }

    pub fn validate(&self) -> Result<(), CoreError> {
        if self.code.trim().is_empty() {
            return Err(CoreError::Validation("course code cannot be empty".into()));
        }
        if self.title.trim().is_empty() {
            return Err(CoreError::Validation("course title cannot be empty".into()));
        }
        for slot in &self.slots {
            slot.validate()?;
        }
        Ok(())
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CourseSlot {
    pub id: Uuid,
    pub course_id: Uuid,
    pub class_nbr: Option<String>,
    #[serde(default)]
    pub instructor: Option<String>,
    pub section: Option<String>,
    pub component: CourseComponent,
    pub weekdays: Vec<Weekday>,
    pub start_time: NaiveTime,
    pub end_time: NaiveTime,
    /// Optional explicit start date. When `None`, dynamically inherits `semester.start_date`.
    pub start_date: Option<NaiveDate>,
    /// Optional explicit end date. When `None`, dynamically inherits `semester.end_date`.
    pub end_date: Option<NaiveDate>,
    pub week_range: Option<(u32, u32)>,
    pub explicit_weeks: Option<Vec<u32>>,
    pub week_parity: WeekParity,
    pub location: Option<String>,
    pub color_hex: Option<String>,
    pub rev: i64,
    pub updated_at: DateTime<Utc>,
    pub deleted_at: Option<DateTime<Utc>>,
}

impl CourseSlot {
    pub fn new(
        course_id: Uuid,
        component: CourseComponent,
        weekdays: Vec<Weekday>,
        start_time: NaiveTime,
        end_time: NaiveTime,
        now: DateTime<Utc>,
    ) -> Result<Self, CoreError> {
        let mut deduped = Vec::new();
        for wd in weekdays {
            if !deduped.contains(&wd) {
                deduped.push(wd);
            }
        }
        let slot = Self {
            id: Uuid::now_v7(),
            course_id,
            class_nbr: None,
            instructor: None,
            section: None,
            component,
            weekdays: deduped,
            start_time,
            end_time,
            start_date: None,
            end_date: None,
            week_range: None,
            explicit_weeks: None,
            week_parity: WeekParity::All,
            location: None,
            color_hex: None,
            rev: 1,
            updated_at: now,
            deleted_at: None,
        };
        slot.validate()?;
        Ok(slot)
    }

    pub fn validate(&self) -> Result<(), CoreError> {
        if self.weekdays.is_empty() {
            return Err(CoreError::Validation(
                "course slot must specify at least one weekday".into(),
            ));
        }
        if self.end_time == self.start_time {
            return Err(CoreError::Validation(format!(
                "course slot end_time ({}) must differ from start_time ({})",
                self.end_time, self.start_time
            )));
        }
        if let (Some(s), Some(e)) = (self.start_date, self.end_date) {
            if e < s {
                return Err(CoreError::Validation(format!(
                    "course slot end_date ({e}) cannot be before start_date ({s})"
                )));
            }
        }
        if let Some((w1, w2)) = self.week_range {
            if w1 == 0 || w2 < w1 {
                return Err(CoreError::Validation(format!(
                    "invalid course slot week_range ({w1}, {w2})"
                )));
            }
        }
        if let Some(weeks) = &self.explicit_weeks {
            if weeks.iter().any(|&w| w == 0) {
                return Err(CoreError::Validation(
                    "explicit_weeks must be 1-based positive integers".into(),
                ));
            }
        }
        Ok(())
    }

    /// Dynamically resolves date bounds against the bound semester without mutating stored fields.
    pub fn effective_date_bounds(&self, semester: &Semester) -> (NaiveDate, NaiveDate) {
        (
            self.start_date.unwrap_or(semester.start_date),
            self.end_date.unwrap_or(semester.end_date),
        )
    }

    pub fn exceeds_semester_bounds(&self, semester: &Semester) -> bool {
        let (eff_start, eff_end) = self.effective_date_bounds(semester);
        eff_start < semester.start_date || eff_end > semester.end_date
    }

    /// Evaluates whether this slot occurs on `date` assuming the day follows `target_weekday`
    /// and optionally overrides the teaching week number (for L3 `DAY_SUBSTITUTION`).
    pub fn matches_teaching_date(
        &self,
        semester: &Semester,
        date: NaiveDate,
        target_weekday: Weekday,
        week_override: Option<u32>,
    ) -> bool {
        if !self.weekdays.contains(&target_weekday) {
            return false;
        }
        let (eff_start, eff_end) = self.effective_date_bounds(semester);
        if date < eff_start || date > eff_end {
            return false;
        }

        let effective_week = match week_override {
            Some(w) => Some(w),
            None => {
                let w = semester.week_index_unbounded(date);
                if w >= 1 {
                    Some(w as u32)
                } else {
                    None
                }
            }
        };

        if let Some((w_start, w_end)) = self.week_range {
            match effective_week {
                Some(w) if w >= w_start && w <= w_end => {}
                _ => return false,
            }
        }

        if let Some(weeks) = &self.explicit_weeks {
            match effective_week {
                Some(w) if weeks.contains(&w) => {}
                _ => return false,
            }
        }

        if self.week_parity != WeekParity::All {
            match effective_week {
                Some(w) if self.week_parity.matches_week(w) => {}
                _ => return false,
            }
        }

        true
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Exam {
    pub id: Uuid,
    /// `Some(course_id)` for course-attached exams; `None` for standalone exams (e.g., TOEFL/IELTS).
    pub course_id: Option<Uuid>,
    pub title: String,
    pub exam_kind: Option<String>,
    pub exam_date: NaiveDate,
    pub start_time: NaiveTime,
    pub end_time: NaiveTime,
    pub location: Option<String>,
    pub seat: Option<String>,
    pub notes: Option<String>,
    #[serde(default)]
    pub reminders_minutes: Vec<i32>,
    pub rev: i64,
    pub updated_at: DateTime<Utc>,
    pub deleted_at: Option<DateTime<Utc>>,
}

impl Exam {
    pub fn new(
        course_id: Option<Uuid>,
        title: impl Into<String>,
        exam_date: NaiveDate,
        start_time: NaiveTime,
        end_time: NaiveTime,
        now: DateTime<Utc>,
    ) -> Result<Self, CoreError> {
        let exam = Self {
            id: Uuid::now_v7(),
            course_id,
            title: title.into(),
            exam_kind: None,
            exam_date,
            start_time,
            end_time,
            location: None,
            seat: None,
            notes: None,
            reminders_minutes: vec![10080, 1440, 120],
            rev: 1,
            updated_at: now,
            deleted_at: None,
        };
        exam.validate()?;
        Ok(exam)
    }

    pub fn validate(&self) -> Result<(), CoreError> {
        if self.title.trim().is_empty() {
            return Err(CoreError::Validation("exam title cannot be empty".into()));
        }
        if self.end_time == self.start_time {
            return Err(CoreError::Validation(format!(
                "exam end_time ({}) must differ from start_time ({})",
                self.end_time, self.start_time
            )));
        }
        Ok(())
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Activity {
    pub id: Uuid,
    pub semester_id: Option<Uuid>,
    pub title: String,
    pub location: Option<String>,
    pub notes: Option<String>,
    pub color_hex: Option<String>,
    /// Optional start date ONLY when `semester_id.is_some()` and `recurrence.is_some()`,
    /// dynamically inheriting `semester.start_date`.
    pub start_date: Option<NaiveDate>,
    pub is_all_day: bool,
    pub start_time: Option<NaiveTime>,
    pub end_time: Option<NaiveTime>,
    pub recurrence: Option<RecurrenceRule>,
    pub skip_on_holiday: bool,
    pub allow_cross_semester: bool,
    #[serde(default)]
    pub reminders_minutes: Vec<i32>,
    pub rev: i64,
    pub updated_at: DateTime<Utc>,
    pub deleted_at: Option<DateTime<Utc>>,
}

impl Activity {
    pub fn validate(&self) -> Result<(), CoreError> {
        validate_l2_scheduled_item(
            "activity",
            &self.title,
            self.semester_id,
            self.start_date,
            self.is_all_day,
            self.start_time,
            self.end_time,
            self.recurrence.as_ref(),
        )
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PersonalEvent {
    pub id: Uuid,
    pub semester_id: Option<Uuid>,
    pub title: String,
    pub location: Option<String>,
    pub notes: Option<String>,
    pub color_hex: Option<String>,
    /// Optional start date ONLY when `semester_id.is_some()` and `recurrence.is_some()`,
    /// dynamically inheriting `semester.start_date`.
    pub start_date: Option<NaiveDate>,
    pub is_all_day: bool,
    pub start_time: Option<NaiveTime>,
    pub end_time: Option<NaiveTime>,
    pub recurrence: Option<RecurrenceRule>,
    pub skip_on_holiday: bool,
    pub allow_cross_semester: bool,
    #[serde(default)]
    pub reminders_minutes: Vec<i32>,
    pub rev: i64,
    pub updated_at: DateTime<Utc>,
    pub deleted_at: Option<DateTime<Utc>>,
}

impl PersonalEvent {
    pub fn validate(&self) -> Result<(), CoreError> {
        validate_l2_scheduled_item(
            "personal_event",
            &self.title,
            self.semester_id,
            self.start_date,
            self.is_all_day,
            self.start_time,
            self.end_time,
            self.recurrence.as_ref(),
        )
    }
}

#[allow(clippy::too_many_arguments)]
fn validate_l2_scheduled_item(
    kind_label: &str,
    title: &str,
    semester_id: Option<Uuid>,
    start_date: Option<NaiveDate>,
    is_all_day: bool,
    start_time: Option<NaiveTime>,
    end_time: Option<NaiveTime>,
    recurrence: Option<&RecurrenceRule>,
) -> Result<(), CoreError> {
    if title.trim().is_empty() {
        return Err(CoreError::Validation(format!(
            "{kind_label} title cannot be empty"
        )));
    }
    if !is_all_day {
        match (start_time, end_time) {
            (Some(s), Some(e)) if e != s => {}
            (Some(s), Some(e)) => {
                return Err(CoreError::Validation(format!(
                    "{kind_label} end_time ({e}) must differ from start_time ({s})"
                )));
            }
            _ => {
                return Err(CoreError::Validation(format!(
                    "non-all-day {kind_label} requires start_time and end_time"
                )));
            }
        }
    }
    if let Some(rule) = recurrence {
        rule.validate(semester_id)?;
        if start_date.is_none() && semester_id.is_none() {
            return Err(CoreError::Validation(format!(
                "{kind_label} without a bound semester requires start_date"
            )));
        }
        if matches!(rule.frequency, RecurrenceFrequency::SemesterWeekParity { .. })
            && semester_id.is_none()
        {
            return Err(CoreError::Validation(
                "SEMESTER_WEEK_PARITY recurrence requires a bound semester".into(),
            ));
        }
    } else if start_date.is_none() {
        return Err(CoreError::Validation(format!(
            "non-recurring {kind_label} requires start_date"
        )));
    }
    Ok(())
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum RecurrenceOwnerKind {
    Activity,
    PersonalEvent,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "SCREAMING_SNAKE_CASE")]
pub enum ExceptionAction {
    Skip,
    Modify {
        override_date: Option<NaiveDate>,
        override_start_time: Option<NaiveTime>,
        override_end_time: Option<NaiveTime>,
        override_title: Option<String>,
        override_location: Option<String>,
        override_notes: Option<String>,
    },
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct RecurrenceException {
    pub id: Uuid,
    pub owner_kind: RecurrenceOwnerKind,
    pub owner_id: Uuid,
    pub occurrence_date: NaiveDate,
    pub action: ExceptionAction,
    pub rev: i64,
    pub updated_at: DateTime<Utc>,
    pub deleted_at: Option<DateTime<Utc>>,
}

impl RecurrenceException {
    pub fn validate(&self) -> Result<(), CoreError> {
        if let ExceptionAction::Modify {
            override_start_time: Some(s),
            override_end_time: Some(e),
            ..
        } = &self.action
        {
            if e == s {
                return Err(CoreError::Validation(format!(
                    "exception override_end_time ({e}) must differ from override_start_time ({s})"
                )));
            }
        }
        Ok(())
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Holiday {
    pub id: Uuid,
    pub name: String,
    pub start_date: NaiveDate,
    pub end_date: NaiveDate,
    pub notes: Option<String>,
    pub rev: i64,
    pub updated_at: DateTime<Utc>,
    pub deleted_at: Option<DateTime<Utc>>,
}

impl Holiday {
    pub fn new(
        name: impl Into<String>,
        start_date: NaiveDate,
        end_date: NaiveDate,
        now: DateTime<Utc>,
    ) -> Result<Self, CoreError> {
        let holiday = Self {
            id: Uuid::now_v7(),
            name: name.into(),
            start_date,
            end_date,
            notes: None,
            rev: 1,
            updated_at: now,
            deleted_at: None,
        };
        holiday.validate()?;
        Ok(holiday)
    }

    pub fn validate(&self) -> Result<(), CoreError> {
        if self.name.trim().is_empty() {
            return Err(CoreError::Validation("holiday name cannot be empty".into()));
        }
        if self.end_date < self.start_date {
            return Err(CoreError::Validation(format!(
                "holiday end_date ({}) cannot be before start_date ({})",
                self.end_date, self.start_date
            )));
        }
        Ok(())
    }

    pub fn covers(&self, date: NaiveDate) -> bool {
        date >= self.start_date && date <= self.end_date
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "SCREAMING_SNAKE_CASE")]
pub enum DayOverrideKind {
    HolidayCancel,
    DaySubstitution {
        target_weekday: Weekday,
        source_semester_week_override: Option<u32>,
        replace_original: bool,
    },
}

/// L3 calendar override — applies ONLY to L1 courses (and L2 items with `skip_on_holiday = true`
/// on `HolidayCancel`). Never shifts exams or L2 events during `DaySubstitution`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CalendarDayOverride {
    pub id: Uuid,
    pub target_date: NaiveDate,
    pub semester_id: Option<Uuid>,
    pub label: Option<String>,
    pub kind: DayOverrideKind,
    pub rev: i64,
    pub updated_at: DateTime<Utc>,
    pub deleted_at: Option<DateTime<Utc>>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "SCREAMING_SNAKE_CASE")]
pub enum InstanceOverrideKind {
    Cancel {
        reason: Option<String>,
    },
    Reschedule {
        new_date: NaiveDate,
        new_start_time: NaiveTime,
        new_end_time: NaiveTime,
        new_location: Option<String>,
        reason: Option<String>,
    },
    ModifyLocation {
        new_location: String,
        notes: Option<String>,
    },
}

/// L4 single course-instance override.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CourseInstanceOverride {
    pub id: Uuid,
    pub slot_id: Uuid,
    pub original_date: NaiveDate,
    pub kind: InstanceOverrideKind,
    pub rev: i64,
    pub updated_at: DateTime<Utc>,
    pub deleted_at: Option<DateTime<Utc>>,
}

impl CourseInstanceOverride {
    pub fn validate(&self) -> Result<(), CoreError> {
        if let InstanceOverrideKind::Reschedule {
            new_start_time,
            new_end_time,
            ..
        } = &self.kind
        {
            if new_end_time == new_start_time {
                return Err(CoreError::Validation(format!(
                    "reschedule new_end_time ({new_end_time}) must differ from new_start_time ({new_start_time})"
                )));
            }
        }
        Ok(())
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CanvasDeadline {
    pub id: Uuid,
    pub ics_uid: String,
    pub title: String,
    pub raw_summary: String,
    pub course_tag: Option<String>,
    pub due_at_utc: DateTime<Utc>,
    pub due_local_date: NaiveDate,
    #[serde(default)]
    pub display_date: Option<NaiveDate>,
    #[serde(default)]
    pub due_overridden: bool,
    pub is_all_day: bool,
    pub description: Option<String>,
    pub source_url: Option<String>,
    pub is_completed: bool,
    pub completed_at: Option<DateTime<Utc>>,
    pub manual_override: bool,
    #[serde(default)]
    pub reminders_minutes: Vec<i32>,
    pub rev: i64,
    pub updated_at: DateTime<Utc>,
    pub deleted_at: Option<DateTime<Utc>>,
}

impl CanvasDeadline {
    pub fn effective_display_date(&self) -> NaiveDate {
        self.display_date.unwrap_or(self.due_local_date)
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct RemoteCompletionStatus {
    pub ics_uid: String,
    pub is_submitted: bool,
    pub submitted_at_utc: Option<DateTime<Utc>>,
}

/// Reserved extension point for future Canvas REST API submission-status synchronization.
pub trait CompletionSyncProvider: Send + Sync {
    fn provider_name(&self) -> &'static str;
    fn fetch_remote_completions(
        &self,
        uids: &[String],
    ) -> Result<Vec<RemoteCompletionStatus>, CoreError>;
}
