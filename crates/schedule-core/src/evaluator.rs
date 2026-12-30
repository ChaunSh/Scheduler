use std::collections::HashMap;

use chrono::{Datelike, Duration, NaiveDate, NaiveTime, Weekday};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::models::{
    Activity, CalendarDayOverride, CanvasDeadline, CoreError, Course, CourseInstanceOverride,
    DayOverrideKind, Exam, Holiday, InstanceOverrideKind, PersonalEvent, RecurrenceException,
    RecurrenceOwnerKind, Semester,
};
use crate::overlap::{assign_overlap_lanes, LaneCandidate};
use crate::recurrence::{expand_recurring_instances, RecurringSeriesInput};

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct ScheduleSnapshot {
    pub semesters: Vec<Semester>,
    pub courses: Vec<Course>,
    pub exams: Vec<Exam>,
    pub activities: Vec<Activity>,
    pub personal_events: Vec<PersonalEvent>,
    pub recurrence_exceptions: Vec<RecurrenceException>,
    pub holidays: Vec<Holiday>,
    pub day_overrides: Vec<CalendarDayOverride>,
    pub instance_overrides: Vec<CourseInstanceOverride>,
    pub canvas_deadlines: Vec<CanvasDeadline>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct EvalOptions {
    pub include_ghost_items: bool,
    pub include_ghosts_in_lanes: bool,
}

impl Default for EvalOptions {
    fn default() -> Self {
        Self {
            include_ghost_items: true,
            include_ghosts_in_lanes: false,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum BannerKind {
    Holiday,
    HolidayCancel,
    DaySubstitution,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct DayBanner {
    pub kind: BannerKind,
    pub label: String,
    pub source_id: Uuid,
    pub target_weekday: Option<Weekday>,
    pub week_override: Option<u32>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum TimelineItemKind {
    Course,
    Exam,
    Activity,
    PersonalEvent,
}

impl TimelineItemKind {
    fn sort_rank(self) -> u8 {
        match self {
            Self::Exam => 0,
            Self::Course => 1,
            Self::Activity => 2,
            Self::PersonalEvent => 3,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "SCREAMING_SNAKE_CASE")]
pub enum GhostReason {
    HolidayCancelled { label: Option<String> },
    SubstitutedOut { target_weekday: Weekday },
    Cancelled { reason: Option<String> },
    MovedOut { new_date: NaiveDate, reason: Option<String> },
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct EvaluatedTimelineItem {
    pub kind: TimelineItemKind,
    pub entity_id: Uuid,
    pub slot_id: Option<Uuid>,
    pub course_id: Option<Uuid>,
    pub course_code: Option<String>,
    pub semester_id: Option<Uuid>,
    pub teaching_week: Option<u32>,
    pub title: String,
    pub subtitle: Option<String>,
    pub date: NaiveDate,
    pub original_date: NaiveDate,
    pub start_time: NaiveTime,
    pub end_time: NaiveTime,
    pub location: Option<String>,
    pub notes: Option<String>,
    pub color_hex: Option<String>,
    pub is_ghost: bool,
    pub ghost_reason: Option<GhostReason>,
    pub is_moved_in: bool,
    pub moved_from_date: Option<NaiveDate>,
    pub substituted_from_weekday: Option<Weekday>,
    pub is_modified: bool,
    /// Midnight split markers. The stored entity and original occurrence never change.
    #[serde(default)]
    pub is_continuation: bool,
    #[serde(default)]
    pub ends_at_midnight: bool,
    pub lane_index: usize,
    pub total_lanes: usize,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct EvaluatedAllDayItem {
    pub kind: TimelineItemKind,
    pub entity_id: Uuid,
    pub semester_id: Option<Uuid>,
    pub teaching_week: Option<u32>,
    pub title: String,
    pub location: Option<String>,
    pub notes: Option<String>,
    pub color_hex: Option<String>,
    pub date: NaiveDate,
    pub original_date: NaiveDate,
    pub is_modified: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct EvaluatedDay {
    pub date: NaiveDate,
    pub banners: Vec<DayBanner>,
    pub all_day_items: Vec<EvaluatedAllDayItem>,
    pub timeline_items: Vec<EvaluatedTimelineItem>,
    pub deadlines: Vec<CanvasDeadline>,
}

/// Evaluates the four-layer calendar rules deterministically over `[range_start, range_end]`.
///
/// Order per date `D`:
/// 1. L3 `CalendarDayOverride` (`HolidayCancel` / `DaySubstitution`) -> L1 courses only.
/// 2. L4 `CourseInstanceOverride` (`Cancel` / `Reschedule` / `ModifyLocation`) -> L1 instances.
/// 3. L2 independent entities (`Holiday`, `Exam`, `Activity`, `PersonalEvent`, `CanvasDeadline`).
///    L2 NEVER drifts due to L3 `DaySubstitution`.
/// 4. Overlap Lanes over timed items.
pub fn evaluate_calendar_range(
    snapshot: &ScheduleSnapshot,
    range_start: NaiveDate,
    range_end: NaiveDate,
    options: &EvalOptions,
) -> Result<Vec<EvaluatedDay>, CoreError> {
    if range_end < range_start {
        return Ok(Vec::new());
    }

    // Evaluate the preceding day with its own holiday, move and recurrence rules.
    // This makes a one-day query identical to the corresponding day of a week.
    let requested_start = range_start;
    let range_start = range_start.pred_opt().unwrap_or(range_start);
    let semester_map: HashMap<Uuid, &Semester> = snapshot
        .semesters
        .iter()
        .filter(|s| s.deleted_at.is_none())
        .map(|s| (s.id, s))
        .collect();

    let course_map: HashMap<Uuid, &Course> = snapshot
        .courses
        .iter()
        .filter(|c| c.deleted_at.is_none())
        .map(|c| (c.id, c))
        .collect();

    let mut slot_lookup: HashMap<Uuid, (&Course, &crate::models::CourseSlot)> = HashMap::new();
    for course in course_map.values() {
        for slot in &course.slots {
            if slot.deleted_at.is_none() {
                slot_lookup.insert(slot.id, (*course, slot));
            }
        }
    }

    // Index L3 overrides by target_date.
    let mut l3_by_date: HashMap<NaiveDate, Vec<&CalendarDayOverride>> = HashMap::new();
    for ov in &snapshot.day_overrides {
        if ov.deleted_at.is_none() && ov.target_date >= range_start && ov.target_date <= range_end {
            l3_by_date.entry(ov.target_date).or_default().push(ov);
        }
    }

    // Index L4 overrides by (slot_id, original_date) and by reschedule target date.
    let mut l4_by_origin: HashMap<(Uuid, NaiveDate), Vec<&CourseInstanceOverride>> = HashMap::new();
    let mut l4_moved_into: HashMap<NaiveDate, Vec<&CourseInstanceOverride>> = HashMap::new();
    for ov in &snapshot.instance_overrides {
        if ov.deleted_at.is_some() {
            continue;
        }
        if ov.original_date >= range_start && ov.original_date <= range_end {
            l4_by_origin
                .entry((ov.slot_id, ov.original_date))
                .or_default()
                .push(ov);
        }
        if let InstanceOverrideKind::Reschedule { new_date, .. } = ov.kind {
            if new_date >= range_start && new_date <= range_end {
                l4_moved_into.entry(new_date).or_default().push(ov);
            }
        }
    }

    // Index recurrence exceptions by (owner_kind, owner_id).
    let mut exc_by_owner: HashMap<(RecurrenceOwnerKind, Uuid), Vec<RecurrenceException>> =
        HashMap::new();
    for exc in &snapshot.recurrence_exceptions {
        if exc.deleted_at.is_none() {
            exc_by_owner
                .entry((exc.owner_kind, exc.owner_id))
                .or_default()
                .push(exc.clone());
        }
    }

    // Pre-expand L2 recurring entities once across [range_start, range_end].
    let mut activities_by_date: HashMap<NaiveDate, Vec<(bool, EvaluatedTimelineItem, Option<EvaluatedAllDayItem>)>> =
        HashMap::new();
    for act in snapshot.activities.iter().filter(|a| a.deleted_at.is_none()) {
        let sem = act.semester_id.and_then(|id| semester_map.get(&id).copied());
        if act.semester_id.is_some() && sem.is_none() {
            continue;
        }
        let excs = exc_by_owner
            .get(&(RecurrenceOwnerKind::Activity, act.id))
            .map(Vec::as_slice)
            .unwrap_or(&[]);
        let instances = expand_recurring_instances(
            &RecurringSeriesInput {
                title: &act.title,
                location: act.location.as_deref(),
                notes: act.notes.as_deref(),
                start_date: act.start_date,
                start_time: act.start_time,
                end_time: act.end_time,
                recurrence: act.recurrence.as_ref(),
                allow_cross_semester: act.allow_cross_semester,
                semester: sem,
                exceptions: excs,
            },
            range_start,
            range_end,
        )?;
        for inst in instances {
            if act.is_all_day {
                let all_day = EvaluatedAllDayItem {
                    kind: TimelineItemKind::Activity,
                    entity_id: act.id,
                    semester_id: act.semester_id,
                    teaching_week: inst.teaching_week,
                    title: inst.title,
                    location: inst.location,
                    notes: inst.notes,
                    color_hex: act.color_hex.clone(),
                    date: inst.effective_date,
                    original_date: inst.original_date,
                    is_modified: inst.is_modified,
                };
                activities_by_date
                    .entry(inst.effective_date)
                    .or_default()
                    .push((act.skip_on_holiday, placeholder_timeline(), Some(all_day)));
            } else if let (Some(st), Some(et)) = (inst.start_time, inst.end_time) {
                let item = EvaluatedTimelineItem {
                    kind: TimelineItemKind::Activity,
                    entity_id: act.id,
                    slot_id: None,
                    course_id: None,
                    course_code: None,
                    semester_id: act.semester_id,
                    teaching_week: inst.teaching_week,
                    title: inst.title,
                    subtitle: None,
                    date: inst.effective_date,
                    original_date: inst.original_date,
                    start_time: st,
                    end_time: et,
                    location: inst.location,
                    notes: inst.notes,
                    color_hex: act.color_hex.clone(),
                    is_ghost: false,
                    ghost_reason: None,
                    is_moved_in: false,
                    moved_from_date: None,
                    substituted_from_weekday: None,
                    is_modified: inst.is_modified,
                    is_continuation: false,
                    ends_at_midnight: false,
                    lane_index: 0,
                    total_lanes: 1,
                };
                activities_by_date
                    .entry(inst.effective_date)
                    .or_default()
                    .push((act.skip_on_holiday, item, None));
            }
        }
    }

    let mut personal_by_date: HashMap<NaiveDate, Vec<(bool, EvaluatedTimelineItem, Option<EvaluatedAllDayItem>)>> =
        HashMap::new();
    for ev in snapshot
        .personal_events
        .iter()
        .filter(|p| p.deleted_at.is_none())
    {
        let sem = ev.semester_id.and_then(|id| semester_map.get(&id).copied());
        if ev.semester_id.is_some() && sem.is_none() {
            continue;
        }
        let excs = exc_by_owner
            .get(&(RecurrenceOwnerKind::PersonalEvent, ev.id))
            .map(Vec::as_slice)
            .unwrap_or(&[]);
        let instances = expand_recurring_instances(
            &RecurringSeriesInput {
                title: &ev.title,
                location: ev.location.as_deref(),
                notes: ev.notes.as_deref(),
                start_date: ev.start_date,
                start_time: ev.start_time,
                end_time: ev.end_time,
                recurrence: ev.recurrence.as_ref(),
                allow_cross_semester: ev.allow_cross_semester,
                semester: sem,
                exceptions: excs,
            },
            range_start,
            range_end,
        )?;
        for inst in instances {
            if ev.is_all_day {
                let all_day = EvaluatedAllDayItem {
                    kind: TimelineItemKind::PersonalEvent,
                    entity_id: ev.id,
                    semester_id: ev.semester_id,
                    teaching_week: inst.teaching_week,
                    title: inst.title,
                    location: inst.location,
                    notes: inst.notes,
                    color_hex: ev.color_hex.clone(),
                    date: inst.effective_date,
                    original_date: inst.original_date,
                    is_modified: inst.is_modified,
                };
                personal_by_date
                    .entry(inst.effective_date)
                    .or_default()
                    .push((ev.skip_on_holiday, placeholder_timeline(), Some(all_day)));
            } else if let (Some(st), Some(et)) = (inst.start_time, inst.end_time) {
                let item = EvaluatedTimelineItem {
                    kind: TimelineItemKind::PersonalEvent,
                    entity_id: ev.id,
                    slot_id: None,
                    course_id: None,
                    course_code: None,
                    semester_id: ev.semester_id,
                    teaching_week: inst.teaching_week,
                    title: inst.title,
                    subtitle: None,
                    date: inst.effective_date,
                    original_date: inst.original_date,
                    start_time: st,
                    end_time: et,
                    location: inst.location,
                    notes: inst.notes,
                    color_hex: ev.color_hex.clone(),
                    is_ghost: false,
                    ghost_reason: None,
                    is_moved_in: false,
                    moved_from_date: None,
                    substituted_from_weekday: None,
                    is_modified: inst.is_modified,
                    is_continuation: false,
                    ends_at_midnight: false,
                    lane_index: 0,
                    total_lanes: 1,
                };
                personal_by_date
                    .entry(inst.effective_date)
                    .or_default()
                    .push((ev.skip_on_holiday, item, None));
            }
        }
    }

    let mut days = Vec::new();
    let mut continuations: Vec<EvaluatedTimelineItem> = Vec::new();
    let mut date = range_start;
    while date <= range_end {
        let mut banners = Vec::new();
        let mut all_day_items = Vec::new();
        let mut timeline_items: Vec<EvaluatedTimelineItem> = Vec::new();

        // Holiday markers (L2)
        let covering_holidays: Vec<&Holiday> = snapshot
            .holidays
            .iter()
            .filter(|h| h.deleted_at.is_none() && h.covers(date))
            .collect();
        for h in &covering_holidays {
            banners.push(DayBanner {
                kind: BannerKind::Holiday,
                label: h.name.clone(),
                source_id: h.id,
                target_weekday: None,
                week_override: None,
            });
        }

        // Step 1: L3 overrides determine which L1 courses expand on `date`.
        let day_ovs = l3_by_date.get(&date).map(Vec::as_slice).unwrap_or(&[]);
        let mut is_holiday_cancelled = false;
        let mut holiday_label: Option<String> = None;
        let mut sub_override: Option<(Weekday, Option<u32>, bool)> = None;

        for ov in day_ovs {
            match ov.kind {
                DayOverrideKind::HolidayCancel => {
                    is_holiday_cancelled = true;
                    holiday_label = ov.label.clone();
                    banners.push(DayBanner {
                        kind: BannerKind::HolidayCancel,
                        label: ov
                            .label
                            .clone()
                            .unwrap_or_else(|| "Holiday".to_string()),
                        source_id: ov.id,
                        target_weekday: None,
                        week_override: None,
                    });
                }
                DayOverrideKind::DaySubstitution {
                    target_weekday,
                    source_semester_week_override,
                    replace_original,
                } => {
                    sub_override = Some((
                        target_weekday,
                        source_semester_week_override,
                        replace_original,
                    ));
                    banners.push(DayBanner {
                        kind: BannerKind::DaySubstitution,
                        label: ov
                            .label
                            .clone()
                            .unwrap_or_else(|| format!("Follows {target_weekday:?}")),
                        source_id: ov.id,
                        target_weekday: Some(target_weekday),
                        week_override: source_semester_week_override,
                    });
                }
            }
        }

        if is_holiday_cancelled {
            // Original L1 courses on `date` become ghost placeholders.
            expand_l1_for_date(
                &course_map,
                &semester_map,
                date,
                date.weekday(),
                None,
                None,
                Some(GhostReason::HolidayCancelled {
                    label: holiday_label.clone(),
                }),
                &mut timeline_items,
            );
        } else if let Some((target_weekday, week_override, replace_original)) = sub_override {
            if replace_original && date.weekday() != target_weekday {
                expand_l1_for_date(
                    &course_map,
                    &semester_map,
                    date,
                    date.weekday(),
                    None,
                    None,
                    Some(GhostReason::SubstitutedOut { target_weekday }),
                    &mut timeline_items,
                );
            } else if !replace_original && date.weekday() != target_weekday {
                expand_l1_for_date(
                    &course_map,
                    &semester_map,
                    date,
                    date.weekday(),
                    None,
                    None,
                    None,
                    &mut timeline_items,
                );
            }

            expand_l1_for_date(
                &course_map,
                &semester_map,
                date,
                target_weekday,
                week_override,
                Some(target_weekday),
                None,
                &mut timeline_items,
            );
        } else {
            expand_l1_for_date(
                &course_map,
                &semester_map,
                date,
                date.weekday(),
                None,
                None,
                None,
                &mut timeline_items,
            );
        }

        // Step 2: Apply L4 single-instance overrides to active L1 courses on `date`.
        for item in &mut timeline_items {
            if item.is_ghost {
                continue;
            }
            if let Some(slot_id) = item.slot_id {
                if let Some(ovs) = l4_by_origin.get(&(slot_id, date)) {
                    for ov in ovs {
                        match &ov.kind {
                            InstanceOverrideKind::Cancel { reason } => {
                                item.is_ghost = true;
                                item.ghost_reason = Some(GhostReason::Cancelled {
                                    reason: reason.clone(),
                                });
                            }
                            InstanceOverrideKind::Reschedule {
                                new_date, reason, ..
                            } => {
                                item.is_ghost = true;
                                item.ghost_reason = Some(GhostReason::MovedOut {
                                    new_date: *new_date,
                                    reason: reason.clone(),
                                });
                            }
                            InstanceOverrideKind::ModifyLocation {
                                new_location,
                                notes,
                            } => {
                                item.location = Some(new_location.clone());
                                if notes.is_some() {
                                    item.notes = notes.clone();
                                }
                                item.is_modified = true;
                            }
                        }
                    }
                }
            }
        }

        // Merge L4 courses moved INTO `date` from another day.
        if let Some(moved_ovs) = l4_moved_into.get(&date) {
            for ov in moved_ovs {
                if let InstanceOverrideKind::Reschedule {
                    new_date,
                    new_start_time,
                    new_end_time,
                    new_location,
                    reason,
                } = &ov.kind
                {
                    if *new_date != date {
                        continue;
                    }
                    if let Some((course, slot)) = slot_lookup.get(&ov.slot_id) {
                        let sem = semester_map.get(&course.semester_id).copied();
                        timeline_items.push(EvaluatedTimelineItem {
                            kind: TimelineItemKind::Course,
                            entity_id: course.id,
                            slot_id: Some(slot.id),
                            course_id: Some(course.id),
                            course_code: Some(course.code.clone()),
                            semester_id: Some(course.semester_id),
                            teaching_week: sem.and_then(|s| s.week_index_for_date(date)),
                            title: format!("{} {}", course.code, course.title),
                            subtitle: slot
                                .section
                                .clone()
                                .or_else(|| Some(slot.component.display_label().to_string())),
                            date,
                            original_date: ov.original_date,
                            start_time: *new_start_time,
                            end_time: *new_end_time,
                            location: new_location.clone().or_else(|| slot.location.clone()),
                            notes: reason.clone().or_else(|| course.notes.clone()),
                            color_hex: slot.color_hex.clone().or_else(|| course.color_hex.clone()),
                            is_ghost: false,
                            ghost_reason: None,
                            is_moved_in: true,
                            moved_from_date: Some(ov.original_date),
                            substituted_from_weekday: None,
                            is_modified: true,
                            is_continuation: false,
                            ends_at_midnight: false,
                            lane_index: 0,
                            total_lanes: 1,
                        });
                    }
                }
            }
        }

        if !options.include_ghost_items {
            timeline_items.retain(|it| !it.is_ghost);
        }

        // Step 3: Merge L2 independent entities (never shifted by L3 DaySubstitution!).
        let is_any_holiday = is_holiday_cancelled || !covering_holidays.is_empty();

        for exam in snapshot.exams.iter().filter(|e| e.deleted_at.is_none()) {
            if exam.exam_date != date {
                continue;
            }
            let linked_course = exam.course_id.and_then(|cid| course_map.get(&cid).copied());
            let sem_id = linked_course.map(|c| c.semester_id);
            let teaching_week = sem_id
                .and_then(|sid| semester_map.get(&sid).copied())
                .and_then(|s| s.week_index_for_date(date));
            timeline_items.push(EvaluatedTimelineItem {
                kind: TimelineItemKind::Exam,
                entity_id: exam.id,
                slot_id: None,
                course_id: exam.course_id,
                course_code: linked_course.map(|c| c.code.clone()),
                semester_id: sem_id,
                teaching_week,
                title: exam.title.clone(),
                subtitle: exam.exam_kind.clone(),
                date,
                original_date: date,
                start_time: exam.start_time,
                end_time: exam.end_time,
                location: exam.location.clone(),
                notes: exam.notes.clone(),
                color_hex: linked_course.and_then(|c| c.color_hex.clone()),
                is_ghost: false,
                ghost_reason: None,
                is_moved_in: false,
                moved_from_date: None,
                substituted_from_weekday: None,
                is_modified: false,
                is_continuation: false,
                ends_at_midnight: false,
                lane_index: 0,
                total_lanes: 1,
            });
        }

        if let Some(list) = activities_by_date.remove(&date) {
            for (skip_on_holiday, t_item, a_item) in list {
                if skip_on_holiday && is_any_holiday {
                    continue;
                }
                if let Some(ad) = a_item {
                    all_day_items.push(ad);
                } else {
                    timeline_items.push(t_item);
                }
            }
        }

        if let Some(list) = personal_by_date.remove(&date) {
            for (skip_on_holiday, t_item, a_item) in list {
                if skip_on_holiday && is_any_holiday {
                    continue;
                }
                if let Some(ad) = a_item {
                    all_day_items.push(ad);
                } else {
                    timeline_items.push(t_item);
                }
            }
        }

        let deadlines: Vec<CanvasDeadline> = snapshot
            .canvas_deadlines
            .iter()
            .filter(|d| d.deleted_at.is_none() && d.effective_display_date() == date)
            .cloned()
            .collect();

        // Split before lane assignment. A midnight endpoint has no second segment.
        timeline_items.append(&mut continuations);
        for item in &mut timeline_items {
            if item.end_time >= item.start_time {
                continue;
            }
            if item.end_time != NaiveTime::MIN && date < range_end {
                let mut next = item.clone();
                next.date = date + Duration::days(1);
                next.start_time = NaiveTime::MIN;
                next.is_continuation = true;
                continuations.push(next);
            }
            item.end_time = NaiveTime::from_hms_opt(23, 59, 59).unwrap();
            item.ends_at_midnight = true;
        }
        if date < requested_start {
            date = requested_start;
            continue;
        }

        // Step 4: Deterministic Overlap Lanes.
        let candidates: Vec<LaneCandidate> = timeline_items
            .iter()
            .enumerate()
            .filter(|(_, item)| !item.is_ghost || options.include_ghosts_in_lanes)
            .map(|(idx, item)| LaneCandidate {
                index: idx,
                start_time: item.start_time,
                end_time: item.end_time,
                kind_rank: item.kind.sort_rank(),
                entity_id: item.slot_id.unwrap_or(item.entity_id),
            })
            .collect();

        for (idx, lane) in assign_overlap_lanes(&candidates) {
            timeline_items[idx].lane_index = lane.lane_index;
            timeline_items[idx].total_lanes = lane.total_lanes;
        }

        timeline_items.sort_by(|a, b| {
            a.start_time
                .cmp(&b.start_time)
                .then_with(|| a.lane_index.cmp(&b.lane_index))
                .then_with(|| a.kind.sort_rank().cmp(&b.kind.sort_rank()))
                .then_with(|| a.title.cmp(&b.title))
        });

        days.push(EvaluatedDay {
            date,
            banners,
            all_day_items,
            timeline_items,
            deadlines,
        });

        if date == range_end {
            break;
        }
        date += Duration::days(1);
    }

    Ok(days)
}

/// Returns active (non-ghost) timeline items on `day` overlapping `[candidate_start, candidate_end]`.
pub fn detect_time_conflicts(
    day: &EvaluatedDay,
    candidate_start: NaiveTime,
    candidate_end: NaiveTime,
) -> Vec<EvaluatedTimelineItem> {
    day.timeline_items
        .iter()
        .filter(|item| {
            !item.is_ghost && item.start_time < candidate_end && candidate_start < item.end_time
        })
        .cloned()
        .collect()
}

#[allow(clippy::too_many_arguments)]
fn expand_l1_for_date(
    course_map: &HashMap<Uuid, &Course>,
    semester_map: &HashMap<Uuid, &Semester>,
    date: NaiveDate,
    target_weekday: Weekday,
    week_override: Option<u32>,
    substituted_from_weekday: Option<Weekday>,
    ghost_reason: Option<GhostReason>,
    out: &mut Vec<EvaluatedTimelineItem>,
) {
    let mut courses: Vec<&&Course> = course_map.values().collect();
    courses.sort_by(|a, b| a.code.cmp(&b.code));

    for course in courses {
        let Some(sem) = semester_map.get(&course.semester_id).copied() else {
            continue;
        };
        for slot in &course.slots {
            if slot.deleted_at.is_some() {
                continue;
            }
            if !slot.matches_teaching_date(sem, date, target_weekday, week_override) {
                continue;
            }
            let teaching_week = week_override.or_else(|| {
                let w = sem.week_index_unbounded(date);
                (w >= 1).then_some(w as u32)
            });
            out.push(EvaluatedTimelineItem {
                kind: TimelineItemKind::Course,
                entity_id: course.id,
                slot_id: Some(slot.id),
                course_id: Some(course.id),
                course_code: Some(course.code.clone()),
                semester_id: Some(course.semester_id),
                teaching_week,
                title: format!("{} {}", course.code, course.title),
                subtitle: slot
                    .section
                    .clone()
                    .or_else(|| Some(slot.component.display_label().to_string())),
                date,
                original_date: date,
                start_time: slot.start_time,
                end_time: slot.end_time,
                location: slot.location.clone(),
                notes: course.notes.clone(),
                color_hex: slot.color_hex.clone().or_else(|| course.color_hex.clone()),
                is_ghost: ghost_reason.is_some(),
                ghost_reason: ghost_reason.clone(),
                is_moved_in: false,
                moved_from_date: None,
                substituted_from_weekday,
                is_modified: false,
                is_continuation: false,
                ends_at_midnight: false,
                lane_index: 0,
                total_lanes: 1,
            });
        }
    }
}

fn placeholder_timeline() -> EvaluatedTimelineItem {
    EvaluatedTimelineItem {
        kind: TimelineItemKind::Activity,
        entity_id: Uuid::nil(),
        slot_id: None,
        course_id: None,
        course_code: None,
        semester_id: None,
        teaching_week: None,
        title: String::new(),
        subtitle: None,
        date: NaiveDate::from_ymd_opt(1970, 1, 1).unwrap(),
        original_date: NaiveDate::from_ymd_opt(1970, 1, 1).unwrap(),
        start_time: NaiveTime::from_hms_opt(0, 0, 0).unwrap(),
        end_time: NaiveTime::from_hms_opt(0, 0, 1).unwrap(),
        location: None,
        notes: None,
        color_hex: None,
        is_ghost: false,
        ghost_reason: None,
        is_moved_in: false,
        moved_from_date: None,
        substituted_from_weekday: None,
        is_modified: false,
        is_continuation: false,
        ends_at_midnight: false,
        lane_index: 0,
        total_lanes: 1,
    }
}

#[cfg(test)]
mod midnight_tests {
    use super::*;

    #[test]
    fn midnight_split_is_query_independent_and_assigns_lanes() {
        let day = NaiveDate::from_ymd_opt(2026, 12, 31).unwrap();
        let next = day.succ_opt().unwrap();
        let t = |h, m| NaiveTime::from_hms_opt(h, m, 0).unwrap();
        let now = chrono::Utc::now();
        let mut data = ScheduleSnapshot::default();
        data.exams.push(Exam::new(None, "Night", day, t(23, 0), t(1, 0), now).unwrap());
        data.exams.push(Exam::new(None, "Early", next, t(0, 30), t(2, 0), now).unwrap());
        data.exams.push(Exam::new(None, "To midnight", day, t(22, 0), t(0, 0), now).unwrap());
        assert!(Exam::new(None, "Empty", day, t(9, 0), t(9, 0), now).is_err());
        let both = evaluate_calendar_range(&data, day, next, &EvalOptions::default()).unwrap();
        assert_eq!(both.len(), 2);
        assert!(both[0].timeline_items.iter().all(|i| i.ends_at_midnight));
        let one = evaluate_calendar_range(&data, next, next, &EvalOptions::default()).unwrap();
        assert_eq!(one, both[1..]);
        let items = &one[0].timeline_items;
        assert_eq!(items.len(), 2);
        assert!(items[0].is_continuation);
        assert_eq!(items[0].original_date, day);
        assert_eq!(items[0].start_time, t(0, 0));
        assert_eq!(items[0].total_lanes, 2);
        assert_ne!(items[0].lane_index, items[1].lane_index);
    }

    #[test]
    fn canvas_deadline_uses_display_date_for_calendar_placement() {
        let display = NaiveDate::from_ymd_opt(2026, 10, 12).unwrap();
        let due = NaiveDate::from_ymd_opt(2026, 10, 15).unwrap();
        let now = chrono::Utc::now();
        let mut data = ScheduleSnapshot::default();
        data.canvas_deadlines.push(CanvasDeadline {
            id: Uuid::now_v7(),
            ics_uid: "ddl-display-test".into(),
            title: "HW1".into(),
            raw_summary: "HW1".into(),
            course_tag: Some("COMP".into()),
            due_at_utc: now,
            due_local_date: due,
            display_date: Some(display),
            due_overridden: true,
            is_all_day: false,
            description: None,
            source_url: None,
            is_completed: false,
            completed_at: None,
            manual_override: true,
            reminders_minutes: vec![],
            rev: 1,
            updated_at: now,
            deleted_at: None,
        });
        let days = evaluate_calendar_range(&data, display, due, &EvalOptions::default()).unwrap();
        let d_display = days.iter().find(|d| d.date == display).unwrap();
        let d_due = days.iter().find(|d| d.date == due).unwrap();
        assert_eq!(d_display.deadlines.len(), 1);
        assert_eq!(d_display.deadlines[0].due_local_date, due);
        assert_eq!(d_due.deadlines.len(), 0);
    }
}
