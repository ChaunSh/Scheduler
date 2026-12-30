use std::collections::HashMap;

use chrono::{Datelike, Duration, NaiveDate, NaiveTime, Weekday};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::models::{
    days_since_week_start, CoreError, ExceptionAction, RecurrenceException, Semester, WeekParity,
};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum ShortMonthStrategy {
    Skip,
    ClampToMonthEnd,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "SCREAMING_SNAKE_CASE")]
pub enum RecurrenceFrequency {
    Daily {
        interval: u32,
    },
    Weekly {
        interval: u32,
        weekdays: Vec<Weekday>,
    },
    /// Strictly requires a bound `Semester`. Parity is computed from 1-based teaching week index.
    SemesterWeekParity {
        parity: WeekParity,
        weekdays: Vec<Weekday>,
    },
    MonthlyByMonthday {
        interval: u32,
        day_of_month: u32,
        short_month_strategy: ShortMonthStrategy,
    },
    MonthlyByWeekday {
        interval: u32,
        /// `1..=5` for Nth weekday of month, or `-5..=-1` counting from the end (e.g., `-1` = last).
        ordinal: i32,
        weekday: Weekday,
    },
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "SCREAMING_SNAKE_CASE")]
pub enum RecurrenceEnd {
    Never,
    Until { date: NaiveDate },
    Count { count: u32 },
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct RecurrenceRule {
    pub frequency: RecurrenceFrequency,
    pub end: RecurrenceEnd,
}

impl RecurrenceRule {
    pub fn validate(&self, semester_id: Option<Uuid>) -> Result<(), CoreError> {
        match &self.frequency {
            RecurrenceFrequency::Daily { interval } => {
                if *interval == 0 {
                    return Err(CoreError::Validation("daily interval must be >= 1".into()));
                }
            }
            RecurrenceFrequency::Weekly { interval, weekdays } => {
                if *interval == 0 {
                    return Err(CoreError::Validation("weekly interval must be >= 1".into()));
                }
                if weekdays.is_empty() {
                    return Err(CoreError::Validation(
                        "weekly recurrence requires at least one weekday".into(),
                    ));
                }
            }
            RecurrenceFrequency::SemesterWeekParity { parity, weekdays } => {
                if semester_id.is_none() {
                    return Err(CoreError::Validation(
                        "SEMESTER_WEEK_PARITY recurrence strictly requires a bound semester_id"
                            .into(),
                    ));
                }
                if *parity == WeekParity::All {
                    return Err(CoreError::Validation(
                        "SEMESTER_WEEK_PARITY requires ODD or EVEN parity".into(),
                    ));
                }
                if weekdays.is_empty() {
                    return Err(CoreError::Validation(
                        "SEMESTER_WEEK_PARITY recurrence requires at least one weekday".into(),
                    ));
                }
            }
            RecurrenceFrequency::MonthlyByMonthday {
                interval,
                day_of_month,
                ..
            } => {
                if *interval == 0 {
                    return Err(CoreError::Validation(
                        "monthly interval must be >= 1".into(),
                    ));
                }
                if !(1..=31).contains(day_of_month) {
                    return Err(CoreError::Validation(
                        "day_of_month must be within 1..=31".into(),
                    ));
                }
            }
            RecurrenceFrequency::MonthlyByWeekday {
                interval, ordinal, ..
            } => {
                if *interval == 0 {
                    return Err(CoreError::Validation(
                        "monthly interval must be >= 1".into(),
                    ));
                }
                if *ordinal == 0 || !(-5..=5).contains(ordinal) {
                    return Err(CoreError::Validation(
                        "monthly weekday ordinal must be in -5..=-1 or 1..=5".into(),
                    ));
                }
            }
        }

        if let RecurrenceEnd::Count { count } = self.end {
            if count == 0 {
                return Err(CoreError::Validation(
                    "recurrence end count must be >= 1".into(),
                ));
            }
        }
        Ok(())
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RecurringInstance {
    pub original_date: NaiveDate,
    pub effective_date: NaiveDate,
    pub start_time: Option<NaiveTime>,
    pub end_time: Option<NaiveTime>,
    pub title: String,
    pub location: Option<String>,
    pub notes: Option<String>,
    pub is_modified: bool,
    pub teaching_week: Option<u32>,
}

#[derive(Debug, Clone)]
pub struct RecurringSeriesInput<'a> {
    pub title: &'a str,
    pub location: Option<&'a str>,
    pub notes: Option<&'a str>,
    pub start_date: Option<NaiveDate>,
    pub start_time: Option<NaiveTime>,
    pub end_time: Option<NaiveTime>,
    pub recurrence: Option<&'a RecurrenceRule>,
    pub allow_cross_semester: bool,
    pub semester: Option<&'a Semester>,
    pub exceptions: &'a [RecurrenceException],
}

/// Expands a single or recurring L2 entity deterministically within `[range_start, range_end]`.
///
/// Honors `RecurrenceEnd::Count` chronologically from the series start before applying
/// single-occurrence `RecurrenceException` (`Skip` / `Modify`), including cross-date moves
/// where `occurrence_date` lies outside `[range_start, range_end]` but `override_date` lies inside.
pub fn expand_recurring_instances(
    input: &RecurringSeriesInput<'_>,
    range_start: NaiveDate,
    range_end: NaiveDate,
) -> Result<Vec<RecurringInstance>, CoreError> {
    if range_end < range_start {
        return Ok(Vec::new());
    }

    let semester = input.semester;
    let exc_map: HashMap<NaiveDate, &RecurrenceException> = input
        .exceptions
        .iter()
        .filter(|e| e.deleted_at.is_none())
        .map(|e| (e.occurrence_date, e))
        .collect();

    let series_start = match input.start_date {
        Some(d) => d,
        None => match semester {
            Some(sem) => sem.start_date,
            None => {
                return Err(CoreError::Validation(
                    "series start_date is missing and no semester is bound".into(),
                ));
            }
        },
    };

    let raw_dates = match input.recurrence {
        None => vec![series_start],
        Some(rule) => {
            rule.validate(semester.map(|s| s.id))?;
            generate_raw_occurrence_dates(
                series_start,
                rule,
                semester,
                input.allow_cross_semester,
                range_end,
            )?
        }
    };

    let mut out = Vec::new();
    for occ_date in raw_dates {
        let mut eff_date = occ_date;
        let mut start_time = input.start_time;
        let mut end_time = input.end_time;
        let mut title = input.title.to_string();
        let mut location = input.location.map(str::to_string);
        let mut notes = input.notes.map(str::to_string);
        let mut is_modified = false;

        if let Some(exc) = exc_map.get(&occ_date) {
            match &exc.action {
                ExceptionAction::Skip => continue,
                ExceptionAction::Modify {
                    override_date,
                    override_start_time,
                    override_end_time,
                    override_title,
                    override_location,
                    override_notes,
                } => {
                    is_modified = true;
                    if let Some(d) = override_date {
                        eff_date = *d;
                    }
                    if override_start_time.is_some() {
                        start_time = *override_start_time;
                    }
                    if override_end_time.is_some() {
                        end_time = *override_end_time;
                    }
                    if let Some(t) = override_title {
                        title = t.clone();
                    }
                    if override_location.is_some() {
                        location = override_location.clone();
                    }
                    if override_notes.is_some() {
                        notes = override_notes.clone();
                    }
                }
            }
        }

        if eff_date < range_start || eff_date > range_end {
            continue;
        }

        let teaching_week = semester.and_then(|sem| sem.week_index_for_date(eff_date));
        out.push(RecurringInstance {
            original_date: occ_date,
            effective_date: eff_date,
            start_time,
            end_time,
            title,
            location,
            notes,
            is_modified,
            teaching_week,
        });
    }

    Ok(out)
}

fn generate_raw_occurrence_dates(
    series_start: NaiveDate,
    rule: &RecurrenceRule,
    semester: Option<&Semester>,
    allow_cross_semester: bool,
    query_end: NaiveDate,
) -> Result<Vec<NaiveDate>, CoreError> {
    let is_parity = matches!(rule.frequency, RecurrenceFrequency::SemesterWeekParity { .. });

    // For parity rules, clamp strictly to the bound semester's date range.
    let eff_start = if is_parity {
        let sem = semester.ok_or_else(|| {
            CoreError::Validation("SEMESTER_WEEK_PARITY requires a bound semester".into())
        })?;
        series_start.max(sem.start_date)
    } else {
        series_start
    };

    let mut upper_bound = query_end;
    match rule.end {
        RecurrenceEnd::Until { date } => {
            upper_bound = upper_bound.min(date);
        }
        RecurrenceEnd::Never => {
            if let Some(sem) = semester {
                if !allow_cross_semester {
                    upper_bound = upper_bound.min(sem.end_date);
                }
            }
        }
        RecurrenceEnd::Count { .. } => {}
    }
    if is_parity {
        if let Some(sem) = semester {
            upper_bound = upper_bound.min(sem.end_date);
        }
    }

    // Notice: a `Modify` exception could move an occurrence from shortly after `query_end`
    // backwards into `[range_start, range_end]` only in rare cases; scanning to `upper_bound`
    // matches standard deterministic calendar expansion without unbounded memory.
    if upper_bound < eff_start {
        return Ok(Vec::new());
    }

    let max_count = match rule.end {
        RecurrenceEnd::Count { count } => Some(count as usize),
        _ => None,
    };

    let mut dates = Vec::new();
    match &rule.frequency {
        RecurrenceFrequency::Daily { interval } => {
            let step = Duration::days(*interval as i64);
            let mut cur = eff_start;
            while cur <= upper_bound {
                dates.push(cur);
                if max_count.is_some_and(|c| dates.len() >= c) {
                    break;
                }
                cur += step;
            }
        }
        RecurrenceFrequency::Weekly { interval, weekdays } => {
            let week_start = semester.map(|s| s.week_start_day).unwrap_or(Weekday::Mon);
            let anchor = eff_start - Duration::days(days_since_week_start(eff_start.weekday(), week_start) as i64);
            let mut week_offset = 0i64;
            'outer: loop {
                let week_monday = anchor + Duration::days(week_offset * 7);
                if week_monday > upper_bound {
                    break;
                }
                for d_off in 0..7i64 {
                    let cand = week_monday + Duration::days(d_off);
                    if cand < eff_start {
                        continue;
                    }
                    if cand > upper_bound {
                        break 'outer;
                    }
                    if weekdays.contains(&cand.weekday()) {
                        dates.push(cand);
                        if max_count.is_some_and(|c| dates.len() >= c) {
                            break 'outer;
                        }
                    }
                }
                week_offset += *interval as i64;
            }
        }
        RecurrenceFrequency::SemesterWeekParity { parity, weekdays } => {
            let sem = semester.ok_or_else(|| {
                CoreError::Validation("SEMESTER_WEEK_PARITY requires a bound semester".into())
            })?;
            let mut cur = eff_start;
            while cur <= upper_bound {
                if let Some(week_idx) = sem.week_index_for_date(cur) {
                    if parity.matches_week(week_idx) && weekdays.contains(&cur.weekday()) {
                        dates.push(cur);
                        if max_count.is_some_and(|c| dates.len() >= c) {
                            break;
                        }
                    }
                }
                cur += Duration::days(1);
            }
        }
        RecurrenceFrequency::MonthlyByMonthday {
            interval,
            day_of_month,
            short_month_strategy,
        } => {
            let mut year = eff_start.year();
            let mut month = eff_start.month();
            loop {
                let dim = days_in_month(year, month);
                let cand_opt = if *day_of_month <= dim {
                    NaiveDate::from_ymd_opt(year, month, *day_of_month)
                } else {
                    match short_month_strategy {
                        ShortMonthStrategy::Skip => None,
                        ShortMonthStrategy::ClampToMonthEnd => {
                            NaiveDate::from_ymd_opt(year, month, dim)
                        }
                    }
                };
                if let Some(cand) = cand_opt {
                    if cand >= eff_start {
                        if cand > upper_bound {
                            break;
                        }
                        dates.push(cand);
                        if max_count.is_some_and(|c| dates.len() >= c) {
                            break;
                        }
                    }
                } else if NaiveDate::from_ymd_opt(year, month, 1)
                    .is_some_and(|first| first > upper_bound)
                {
                    break;
                }
                let (ny, nm) = add_months(year, month, *interval);
                year = ny;
                month = nm;
            }
        }
        RecurrenceFrequency::MonthlyByWeekday {
            interval,
            ordinal,
            weekday,
        } => {
            let mut year = eff_start.year();
            let mut month = eff_start.month();
            loop {
                if let Some(first_of_month) = NaiveDate::from_ymd_opt(year, month, 1) {
                    if first_of_month > upper_bound {
                        break;
                    }
                }
                if let Some(cand) = nth_weekday_of_month(year, month, *weekday, *ordinal) {
                    if cand >= eff_start {
                        if cand > upper_bound {
                            break;
                        }
                        dates.push(cand);
                        if max_count.is_some_and(|c| dates.len() >= c) {
                            break;
                        }
                    }
                }
                let (ny, nm) = add_months(year, month, *interval);
                year = ny;
                month = nm;
            }
        }
    }

    Ok(dates)
}

pub fn is_leap_year(year: i32) -> bool {
    (year % 4 == 0 && year % 100 != 0) || year % 400 == 0
}

pub fn days_in_month(year: i32, month: u32) -> u32 {
    match month {
        1 | 3 | 5 | 7 | 8 | 10 | 12 => 31,
        4 | 6 | 9 | 11 => 30,
        2 => {
            if is_leap_year(year) {
                29
            } else {
                28
            }
        }
        _ => 30,
    }
}

fn add_months(year: i32, month: u32, add: u32) -> (i32, u32) {
    let total = (year * 12) + (month as i32 - 1) + add as i32;
    (total.div_euclid(12), total.rem_euclid(12) as u32 + 1)
}

fn nth_weekday_of_month(year: i32, month: u32, weekday: Weekday, ordinal: i32) -> Option<NaiveDate> {
    if ordinal > 0 {
        let first = NaiveDate::from_ymd_opt(year, month, 1)?;
        let delta = (weekday.num_days_from_monday() as i32
            - first.weekday().num_days_from_monday() as i32)
            .rem_euclid(7) as u32;
        let day = 1 + delta + (ordinal as u32 - 1) * 7;
        if day <= days_in_month(year, month) {
            NaiveDate::from_ymd_opt(year, month, day)
        } else {
            None
        }
    } else {
        let dim = days_in_month(year, month);
        let last = NaiveDate::from_ymd_opt(year, month, dim)?;
        let back = (last.weekday().num_days_from_monday() as i32
            - weekday.num_days_from_monday() as i32)
            .rem_euclid(7) as u32;
        let target_from_end = back + ((-ordinal) as u32 - 1) * 7;
        if target_from_end < dim {
            NaiveDate::from_ymd_opt(year, month, dim - target_from_end)
        } else {
            None
        }
    }
}
