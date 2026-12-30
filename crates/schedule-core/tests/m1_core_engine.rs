use chrono::{NaiveDate, NaiveTime, TimeZone, Utc, Weekday};
use schedule_core::{
    assign_overlap_lanes, detect_time_conflicts, expand_recurring_instances, Activity, BannerKind,
    CalendarDayOverride, CoreError, Course, CourseComponent, CourseInstanceOverride, CourseSlot,
    DayOverrideKind, EvalOptions, Exam, ExceptionAction, GhostReason, HkustSisParser, Holiday,
    InstanceOverrideKind, LaneCandidate, PersonalEvent, RecurrenceEnd, RecurrenceException,
    RecurrenceFrequency, RecurrenceOwnerKind, RecurrenceRule, RecurringSeriesInput,
    ScheduleRepository, Semester, ShortMonthStrategy, SisScheduleParser, TimelineItemKind,
    WeekParity,
};
use uuid::Uuid;

fn d(y: i32, m: u32, day: u32) -> NaiveDate {
    NaiveDate::from_ymd_opt(y, m, day).unwrap()
}

fn t(h: u32, m: u32) -> NaiveTime {
    NaiveTime::from_hms_opt(h, m, 0).unwrap()
}

fn now_utc() -> chrono::DateTime<Utc> {
    Utc.with_ymd_and_hms(2026, 9, 1, 8, 0, 0).unwrap()
}

#[test]
fn semester_validation_week_anchor_and_crud_revisions() {
    assert!(Semester::new("", d(2026, 9, 1), d(2026, 12, 5)).is_err());
    assert!(Semester::new("Bad", d(2026, 12, 5), d(2026, 9, 1)).is_err());

    // 2026-09-02 is Wednesday -> week 1 anchor must be Monday 2026-08-31.
    let mut sem = Semester::new("Fall 2026", d(2026, 9, 2), d(2026, 9, 15)).unwrap();
    assert_eq!(sem.first_week_anchor(), d(2026, 8, 31));
    assert_eq!(sem.week_index_for_date(d(2026, 9, 1)), None);
    assert_eq!(sem.week_index_for_date(d(2026, 9, 2)), Some(1));
    assert_eq!(sem.week_index_for_date(d(2026, 9, 6)), Some(1));
    assert_eq!(sem.week_index_for_date(d(2026, 9, 7)), Some(2));
    assert_eq!(sem.week_index_for_date(d(2026, 9, 15)), Some(3));
    assert_eq!(sem.total_teaching_weeks(), 3);

    let repo = ScheduleRepository::open_in_memory().unwrap();
    repo.insert_semester(&sem).unwrap();

    sem.end_date = d(2026, 9, 22);
    repo.update_semester(&mut sem, now_utc()).unwrap();
    assert_eq!(sem.rev, 2);

    let loaded = repo.get_semester(sem.id).unwrap().unwrap();
    assert_eq!(loaded.rev, 2);
    assert_eq!(loaded.end_date, d(2026, 9, 22));

    repo.soft_delete_semester(sem.id, now_utc()).unwrap();
    assert!(repo.get_semester(sem.id).unwrap().is_none());
}

#[test]
fn course_slot_null_dates_dynamically_follow_updated_semester_bounds() {
    let repo = ScheduleRepository::open_in_memory().unwrap();
    let mut sem = Semester::new("Fall 2026", d(2026, 9, 7), d(2026, 9, 27)).unwrap();
    repo.insert_semester(&sem).unwrap();

    let mut course = Course::new(sem.id, "COMP 2011", "Programming", now_utc()).unwrap();
    // Leave start_date / end_date as None -> MUST store SQL NULL and follow semester dynamically.
    let slot = CourseSlot::new(
        course.id,
        CourseComponent::Lecture,
        vec![Weekday::Mon],
        t(10, 30),
        t(11, 50),
        now_utc(),
    )
    .unwrap();
    course.slots.push(slot);

    // Also add a half-semester slot with explicit date + week_range + explicit_weeks + parity intersection.
    let mut half_slot = CourseSlot::new(
        course.id,
        CourseComponent::Lab,
        vec![Weekday::Wed],
        t(14, 0),
        t(16, 0),
        now_utc(),
    )
    .unwrap();
    half_slot.start_date = Some(d(2026, 9, 7));
    half_slot.end_date = Some(d(2026, 10, 31));
    half_slot.week_range = Some((1, 4));
    half_slot.explicit_weeks = Some(vec![1, 2, 3]);
    half_slot.week_parity = WeekParity::Odd; // Intersect -> week 1 and week 3 ONLY
    course.slots.push(half_slot);

    repo.insert_course(&course).unwrap();

    // Verify SQL columns are literally NULL for the dynamic slot.
    let raw_dates: (Option<String>, Option<String>) = repo
        .connection()
        .query_row(
            "SELECT start_date, end_date FROM course_slots WHERE id = ?1",
            [course.slots[0].id.to_string()],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )
        .unwrap();
    assert_eq!(raw_dates, (None, None));

    // Before extending semester: Mon 2026-10-05 is outside semester end (2026-09-27).
    let before = repo
        .evaluate_range(d(2026, 9, 7), d(2026, 10, 12), &EvalOptions::default())
        .unwrap();
    assert!(before
        .iter()
        .find(|x| x.date == d(2026, 10, 5))
        .unwrap()
        .timeline_items
        .is_empty());

    // Extend semester end date -> Mon 2026-10-05 MUST automatically appear without touching course_slots!
    sem.end_date = d(2026, 10, 12);
    repo.update_semester(&mut sem, now_utc()).unwrap();

    let after = repo
        .evaluate_range(d(2026, 9, 7), d(2026, 10, 12), &EvalOptions::default())
        .unwrap();
    let oct5 = after.iter().find(|x| x.date == d(2026, 10, 5)).unwrap();
    assert_eq!(oct5.timeline_items.len(), 1);
    assert_eq!(oct5.timeline_items[0].course_code.as_deref(), Some("COMP 2011"));

    // Verify intersection on Wed lab: Wk 1 (Sep 9) YES, Wk 2 (Sep 16) NO, Wk 3 (Sep 23) YES, Wk 5 (Oct 7) NO.
    let wed_dates: Vec<NaiveDate> = after
        .iter()
        .filter(|day| {
            day.timeline_items
                .iter()
                .any(|it| it.subtitle.as_deref() == Some("Lab"))
        })
        .map(|day| day.date)
        .collect();
    assert_eq!(wed_dates, vec![d(2026, 9, 9), d(2026, 9, 23)]);
}

#[test]
fn semester_week_parity_requires_semester_and_clamps_to_term_bounds() {
    let repo = ScheduleRepository::open_in_memory().unwrap();
    let sem = Semester::new("Fall 2026", d(2026, 9, 7), d(2026, 10, 4)).unwrap(); // 4 weeks
    repo.insert_semester(&sem).unwrap();

    let parity_rule = RecurrenceRule {
        frequency: RecurrenceFrequency::SemesterWeekParity {
            parity: WeekParity::Odd,
            weekdays: vec![Weekday::Tue],
        },
        end: RecurrenceEnd::Never,
    };

    // Unbound Activity MUST be rejected.
    let bad_activity = Activity {
        id: Uuid::now_v7(),
        semester_id: None,
        title: "Illegal Parity Club".into(),
        location: None,
        notes: None,
        color_hex: None,
        start_date: Some(d(2026, 9, 8)),
        is_all_day: false,
        start_time: Some(t(19, 0)),
        end_time: Some(t(21, 0)),
        recurrence: Some(parity_rule.clone()),
        skip_on_holiday: false,
        allow_cross_semester: false,
        reminders_minutes: vec![],
        rev: 1,
        updated_at: now_utc(),
        deleted_at: None,
    };
    assert!(matches!(
        repo.insert_activity(&bad_activity),
        Err(CoreError::Validation(_))
    ));

    // Unbound PersonalEvent MUST also be rejected.
    let bad_personal = PersonalEvent {
        id: Uuid::now_v7(),
        semester_id: None,
        title: "Illegal Parity Meeting".into(),
        location: None,
        notes: None,
        color_hex: None,
        start_date: Some(d(2026, 9, 8)),
        is_all_day: false,
        start_time: Some(t(15, 0)),
        end_time: Some(t(16, 0)),
        recurrence: Some(parity_rule.clone()),
        skip_on_holiday: false,
        allow_cross_semester: false,
        reminders_minutes: vec![],
        rev: 1,
        updated_at: now_utc(),
        deleted_at: None,
    };
    assert!(matches!(
        repo.insert_personal_event(&bad_personal),
        Err(CoreError::Validation(_))
    ));

    // Bound Activity with omitted start_date inherits semester start/end and triggers only Odd weeks (Wk 1, Wk 3).
    let ok_activity = Activity {
        semester_id: Some(sem.id),
        start_date: None,
        title: "Robotics Lab".into(),
        ..bad_activity
    };
    repo.insert_activity(&ok_activity).unwrap();

    let days = repo
        .evaluate_range(d(2026, 9, 1), d(2026, 10, 20), &EvalOptions::default())
        .unwrap();
    let hit_dates: Vec<(NaiveDate, Option<u32>)> = days
        .iter()
        .filter_map(|day| {
            day.timeline_items
                .iter()
                .find(|it| it.entity_id == ok_activity.id)
                .map(|it| (day.date, it.teaching_week))
        })
        .collect();
    assert_eq!(
        hit_dates,
        vec![(d(2026, 9, 8), Some(1)), (d(2026, 9, 22), Some(3))]
    );
}

#[test]
fn recurrence_handles_leap_year_short_months_weekday_ordinals_and_count() {
    // 2028 is a leap year (Feb has 29 days); 2027 is non-leap (Feb has 28 days).
    let rule_clamp = RecurrenceRule {
        frequency: RecurrenceFrequency::MonthlyByMonthday {
            interval: 1,
            day_of_month: 31,
            short_month_strategy: ShortMonthStrategy::ClampToMonthEnd,
        },
        end: RecurrenceEnd::Count { count: 4 },
    };
    let clamped = expand_recurring_instances(
        &RecurringSeriesInput {
            title: "Rent",
            location: None,
            notes: None,
            start_date: Some(d(2028, 1, 31)),
            start_time: Some(t(9, 0)),
            end_time: Some(t(9, 30)),
            recurrence: Some(&rule_clamp),
            allow_cross_semester: true,
            semester: None,
            exceptions: &[],
        },
        d(2028, 1, 1),
        d(2028, 12, 31),
    )
    .unwrap();
    assert_eq!(
        clamped.iter().map(|i| i.effective_date).collect::<Vec<_>>(),
        vec![d(2028, 1, 31), d(2028, 2, 29), d(2028, 3, 31), d(2028, 4, 30)]
    );

    // Skip strategy in non-leap year 2027: Feb 29 is skipped completely.
    let rule_skip = RecurrenceRule {
        frequency: RecurrenceFrequency::MonthlyByMonthday {
            interval: 1,
            day_of_month: 29,
            short_month_strategy: ShortMonthStrategy::Skip,
        },
        end: RecurrenceEnd::Until {
            date: d(2027, 4, 15),
        },
    };
    let skipped = expand_recurring_instances(
        &RecurringSeriesInput {
            title: "Check-in",
            location: None,
            notes: None,
            start_date: Some(d(2027, 1, 29)),
            start_time: Some(t(10, 0)),
            end_time: Some(t(10, 30)),
            recurrence: Some(&rule_skip),
            allow_cross_semester: true,
            semester: None,
            exceptions: &[],
        },
        d(2027, 1, 1),
        d(2027, 5, 1),
    )
    .unwrap();
    assert_eq!(
        skipped.iter().map(|i| i.effective_date).collect::<Vec<_>>(),
        vec![d(2027, 1, 29), d(2027, 3, 29)]
    );

    // MonthlyByWeekday: Last Friday (-1) of Jan, Feb, Mar 2026.
    let rule_last_fri = RecurrenceRule {
        frequency: RecurrenceFrequency::MonthlyByWeekday {
            interval: 1,
            ordinal: -1,
            weekday: Weekday::Fri,
        },
        end: RecurrenceEnd::Until {
            date: d(2026, 3, 31),
        },
    };
    let last_fris = expand_recurring_instances(
        &RecurringSeriesInput {
            title: "Retro",
            location: None,
            notes: None,
            start_date: Some(d(2026, 1, 1)),
            start_time: Some(t(16, 0)),
            end_time: Some(t(17, 0)),
            recurrence: Some(&rule_last_fri),
            allow_cross_semester: true,
            semester: None,
            exceptions: &[],
        },
        d(2026, 1, 1),
        d(2026, 3, 31),
    )
    .unwrap();
    assert_eq!(
        last_fris
            .iter()
            .map(|i| i.effective_date)
            .collect::<Vec<_>>(),
        vec![d(2026, 1, 30), d(2026, 2, 27), d(2026, 3, 27)]
    );

    // MonthlyByWeekday: 5th Monday skips Feb 2026 (only 4 Mondays), hits Mar 30 2026.
    let rule_fifth_mon = RecurrenceRule {
        frequency: RecurrenceFrequency::MonthlyByWeekday {
            interval: 1,
            ordinal: 5,
            weekday: Weekday::Mon,
        },
        end: RecurrenceEnd::Until {
            date: d(2026, 4, 30),
        },
    };
    let fifth_mons = expand_recurring_instances(
        &RecurringSeriesInput {
            title: "Rare Sync",
            location: None,
            notes: None,
            start_date: Some(d(2026, 2, 1)),
            start_time: Some(t(12, 0)),
            end_time: Some(t(13, 0)),
            recurrence: Some(&rule_fifth_mon),
            allow_cross_semester: true,
            semester: None,
            exceptions: &[],
        },
        d(2026, 2, 1),
        d(2026, 4, 30),
    )
    .unwrap();
    assert_eq!(
        fifth_mons
            .iter()
            .map(|i| i.effective_date)
            .collect::<Vec<_>>(),
        vec![d(2026, 3, 30)]
    );
}

#[test]
fn recurrence_exceptions_support_skip_and_cross_date_modify() {
    let owner_id = Uuid::now_v7();
    let rule = RecurrenceRule {
        frequency: RecurrenceFrequency::Weekly {
            interval: 1,
            weekdays: vec![Weekday::Wed],
        },
        end: RecurrenceEnd::Count { count: 4 },
    };
    let exceptions = vec![
        RecurrenceException {
            id: Uuid::now_v7(),
            owner_kind: RecurrenceOwnerKind::PersonalEvent,
            owner_id,
            occurrence_date: d(2026, 9, 9),
            action: ExceptionAction::Skip,
            rev: 1,
            updated_at: now_utc(),
            deleted_at: None,
        },
        RecurrenceException {
            id: Uuid::now_v7(),
            owner_kind: RecurrenceOwnerKind::PersonalEvent,
            owner_id,
            occurrence_date: d(2026, 9, 16),
            action: ExceptionAction::Modify {
                override_date: Some(d(2026, 9, 18)),
                override_start_time: Some(t(18, 0)),
                override_end_time: Some(t(19, 30)),
                override_title: Some("Special Dinner".into()),
                override_location: Some("Harbour".into()),
                override_notes: None,
            },
            rev: 1,
            updated_at: now_utc(),
            deleted_at: None,
        },
    ];

    // Querying ONLY Friday 2026-09-18 MUST find the modified occurrence moved from Wednesday 2026-09-16.
    let single_day = expand_recurring_instances(
        &RecurringSeriesInput {
            title: "Weekly Dinner",
            location: Some("Canteen"),
            notes: None,
            start_date: Some(d(2026, 9, 2)),
            start_time: Some(t(19, 0)),
            end_time: Some(t(20, 0)),
            recurrence: Some(&rule),
            allow_cross_semester: true,
            semester: None,
            exceptions: &exceptions,
        },
        d(2026, 9, 18),
        d(2026, 9, 18),
    )
    .unwrap();
    assert_eq!(single_day.len(), 1);
    assert!(single_day[0].is_modified);
    assert_eq!(single_day[0].original_date, d(2026, 9, 16));
    assert_eq!(single_day[0].title, "Special Dinner");
    assert_eq!(single_day[0].location.as_deref(), Some("Harbour"));

    // Confirm Sep 9 was skipped while Count = 4 still produced Sep 23.
    let full = expand_recurring_instances(
        &RecurringSeriesInput {
            title: "Weekly Dinner",
            location: Some("Canteen"),
            notes: None,
            start_date: Some(d(2026, 9, 2)),
            start_time: Some(t(19, 0)),
            end_time: Some(t(20, 0)),
            recurrence: Some(&rule),
            allow_cross_semester: true,
            semester: None,
            exceptions: &exceptions,
        },
        d(2026, 9, 1),
        d(2026, 9, 30),
    )
    .unwrap();
    assert_eq!(
        full.iter().map(|i| i.effective_date).collect::<Vec<_>>(),
        vec![d(2026, 9, 2), d(2026, 9, 18), d(2026, 9, 23)]
    );
}

#[test]
fn l3_holiday_and_day_substitution_never_drift_exams_or_l2_entities() {
    let repo = ScheduleRepository::open_in_memory().unwrap();
    let sem = Semester::new("Fall 2026", d(2026, 9, 7), d(2026, 10, 31)).unwrap();
    repo.insert_semester(&sem).unwrap();

    let mut course = Course::new(sem.id, "MATH 1013", "Calculus", now_utc()).unwrap();
    let wed_slot = CourseSlot::new(
        course.id,
        CourseComponent::Lecture,
        vec![Weekday::Wed],
        t(10, 0),
        t(11, 20),
        now_utc(),
    )
    .unwrap();
    let sat_slot = CourseSlot::new(
        course.id,
        CourseComponent::Tutorial,
        vec![Weekday::Sat],
        t(10, 0),
        t(11, 0),
        now_utc(),
    )
    .unwrap();
    course.slots.push(wed_slot);
    course.slots.push(sat_slot);
    repo.insert_course(&course).unwrap();

    // L2: Course-attached exam on holiday (2026-10-01) and standalone exam on Wednesday (2026-09-30).
    let holiday_exam =
        Exam::new(Some(course.id), "Special Exam", d(2026, 10, 1), t(14, 0), t(16, 0), now_utc())
            .unwrap();
    let wed_standalone_exam =
        Exam::new(None, "IELTS", d(2026, 9, 30), t(9, 0), t(12, 0), now_utc()).unwrap();
    repo.insert_exam(&holiday_exam).unwrap();
    repo.insert_exam(&wed_standalone_exam).unwrap();

    // L2: Two activities on Thursday holiday (2026-10-01): one skips holiday, one stays.
    let skip_act = Activity {
        id: Uuid::now_v7(),
        semester_id: Some(sem.id),
        title: "Choir Rehearsal".into(),
        location: None,
        notes: None,
        color_hex: None,
        start_date: Some(d(2026, 10, 1)),
        is_all_day: false,
        start_time: Some(t(18, 0)),
        end_time: Some(t(19, 30)),
        recurrence: None,
        skip_on_holiday: true,
        allow_cross_semester: false,
        reminders_minutes: vec![],
        rev: 1,
        updated_at: now_utc(),
        deleted_at: None,
    };
    let keep_act = Activity {
        id: Uuid::now_v7(),
        semester_id: Some(sem.id),
        title: "Hackathon Prep".into(),
        skip_on_holiday: false,
        ..skip_act.clone()
    };
    repo.insert_activity(&skip_act).unwrap();
    repo.insert_activity(&keep_act).unwrap();

    // L2: Semester-bound weekly Wednesday PersonalEvent MUST stay on Wed, NOT follow Sat->Wed substitution.
    let wed_personal = PersonalEvent {
        id: Uuid::now_v7(),
        semester_id: Some(sem.id),
        title: "Advisor Office Hour".into(),
        location: None,
        notes: None,
        color_hex: None,
        start_date: Some(d(2026, 9, 9)),
        is_all_day: false,
        start_time: Some(t(15, 0)),
        end_time: Some(t(16, 0)),
        recurrence: Some(RecurrenceRule {
            frequency: RecurrenceFrequency::Weekly {
                interval: 1,
                weekdays: vec![Weekday::Wed],
            },
            end: RecurrenceEnd::Never,
        }),
        skip_on_holiday: false,
        allow_cross_semester: false,
        reminders_minutes: vec![],
        rev: 1,
        updated_at: now_utc(),
        deleted_at: None,
    };
    repo.insert_personal_event(&wed_personal).unwrap();

    // L2 Holiday + L3 HolidayCancel on 2026-10-01 (Thu) and DaySubstitution on 2026-10-03 (Sat follows Wed).
    let holiday = Holiday::new("National Day", d(2026, 10, 1), d(2026, 10, 1), now_utc()).unwrap();
    repo.insert_holiday(&holiday).unwrap();
    repo.insert_day_override(&CalendarDayOverride {
        id: Uuid::now_v7(),
        target_date: d(2026, 10, 1),
        semester_id: Some(sem.id),
        label: Some("National Day".into()),
        kind: DayOverrideKind::HolidayCancel,
        rev: 1,
        updated_at: now_utc(),
        deleted_at: None,
    })
    .unwrap();
    repo.insert_day_override(&CalendarDayOverride {
        id: Uuid::now_v7(),
        target_date: d(2026, 10, 3),
        semester_id: Some(sem.id),
        label: Some("Follows Wed".into()),
        kind: DayOverrideKind::DaySubstitution {
            target_weekday: Weekday::Wed,
            source_semester_week_override: Some(4),
            replace_original: true,
        },
        rev: 1,
        updated_at: now_utc(),
        deleted_at: None,
    })
    .unwrap();

    let days = repo
        .evaluate_range(d(2026, 10, 1), d(2026, 10, 3), &EvalOptions::default())
        .unwrap();

    // Oct 1 (Holiday): Exam + keep_act stay; skip_act is skipped.
    let oct1 = &days[0];
    assert!(oct1.banners.iter().any(|b| b.kind == BannerKind::HolidayCancel));
    assert!(oct1.timeline_items.iter().any(|i| i.kind == TimelineItemKind::Exam));
    assert!(oct1.timeline_items.iter().any(|i| i.title == "Hackathon Prep"));
    assert!(!oct1.timeline_items.iter().any(|i| i.title == "Choir Rehearsal"));

    // Oct 3 (Sat follows Wed): Wed lecture appears active, original Sat tutorial becomes ghost,
    // and Wednesday IELTS exam / Advisor Office Hour MUST NOT drift onto Saturday!
    let oct3 = &days[2];
    assert!(oct3.banners.iter().any(|b| b.kind == BannerKind::DaySubstitution));
    let active_courses: Vec<_> = oct3
        .timeline_items
        .iter()
        .filter(|i| i.kind == TimelineItemKind::Course && !i.is_ghost)
        .collect();
    assert_eq!(active_courses.len(), 1);
    assert_eq!(active_courses[0].substituted_from_weekday, Some(Weekday::Wed));
    assert_eq!(active_courses[0].teaching_week, Some(4));

    let ghost_courses: Vec<_> = oct3
        .timeline_items
        .iter()
        .filter(|i| i.kind == TimelineItemKind::Course && i.is_ghost)
        .collect();
    assert_eq!(ghost_courses.len(), 1);
    assert!(matches!(
        ghost_courses[0].ghost_reason,
        Some(GhostReason::SubstitutedOut {
            target_weekday: Weekday::Wed
        })
    ));
    assert!(!oct3.timeline_items.iter().any(|i| i.kind == TimelineItemKind::Exam));
    assert!(!oct3.timeline_items.iter().any(|i| i.title == "Advisor Office Hour"));
}

#[test]
fn l4_cancel_reschedule_modify_location_and_hide_ghost_toggle() {
    let repo = ScheduleRepository::open_in_memory().unwrap();
    let sem = Semester::new("Fall 2026", d(2026, 9, 7), d(2026, 10, 31)).unwrap();
    repo.insert_semester(&sem).unwrap();

    let mut course = Course::new(sem.id, "ELEC 1100", "Robot Design", now_utc()).unwrap();
    let slot = CourseSlot::new(
        course.id,
        CourseComponent::Lecture,
        vec![Weekday::Mon],
        t(14, 0),
        t(15, 20),
        now_utc(),
    )
    .unwrap();
    let slot_id = slot.id;
    course.slots.push(slot);
    repo.insert_course(&course).unwrap();

    // Sep 14: Cancelled.
    repo.insert_instance_override(&CourseInstanceOverride {
        id: Uuid::now_v7(),
        slot_id,
        original_date: d(2026, 9, 14),
        kind: InstanceOverrideKind::Cancel {
            reason: Some("Conference".into()),
        },
        rev: 1,
        updated_at: now_utc(),
        deleted_at: None,
    })
    .unwrap();

    // Sep 21: Moved to Sep 23 16:00-17:20 in Rm 9999.
    repo.insert_instance_override(&CourseInstanceOverride {
        id: Uuid::now_v7(),
        slot_id,
        original_date: d(2026, 9, 21),
        kind: InstanceOverrideKind::Reschedule {
            new_date: d(2026, 9, 23),
            new_start_time: t(16, 0),
            new_end_time: t(17, 20),
            new_location: Some("Rm 9999".into()),
            reason: Some("Make-up".into()),
        },
        rev: 1,
        updated_at: now_utc(),
        deleted_at: None,
    })
    .unwrap();

    // Sep 28: Room modified only.
    repo.insert_instance_override(&CourseInstanceOverride {
        id: Uuid::now_v7(),
        slot_id,
        original_date: d(2026, 9, 28),
        kind: InstanceOverrideKind::ModifyLocation {
            new_location: "LTC".into(),
            notes: Some("Bring laptop".into()),
        },
        rev: 1,
        updated_at: now_utc(),
        deleted_at: None,
    })
    .unwrap();

    let with_ghosts = repo
        .evaluate_range(d(2026, 9, 14), d(2026, 9, 28), &EvalOptions::default())
        .unwrap();
    let sep14 = with_ghosts.iter().find(|x| x.date == d(2026, 9, 14)).unwrap();
    assert_eq!(sep14.timeline_items.len(), 1);
    assert!(sep14.timeline_items[0].is_ghost);

    let sep21 = with_ghosts.iter().find(|x| x.date == d(2026, 9, 21)).unwrap();
    assert!(matches!(
        sep21.timeline_items[0].ghost_reason,
        Some(GhostReason::MovedOut { .. })
    ));

    let sep23 = with_ghosts.iter().find(|x| x.date == d(2026, 9, 23)).unwrap();
    assert!(sep23.timeline_items[0].is_moved_in);
    assert_eq!(sep23.timeline_items[0].moved_from_date, Some(d(2026, 9, 21)));
    assert_eq!(sep23.timeline_items[0].location.as_deref(), Some("Rm 9999"));

    let sep28 = with_ghosts.iter().find(|x| x.date == d(2026, 9, 28)).unwrap();
    assert!(!sep28.timeline_items[0].is_ghost);
    assert_eq!(sep28.timeline_items[0].location.as_deref(), Some("LTC"));
    assert!(sep28.timeline_items[0].is_modified);

    // Conflict helper ignores ghost items.
    assert!(detect_time_conflicts(sep14, t(14, 30), t(15, 0)).is_empty());
    assert_eq!(detect_time_conflicts(sep23, t(16, 30), t(17, 0)).len(), 1);

    // Global hide ghosts toggle drops Sep 14 & Sep 21 ghosts cleanly.
    let no_ghosts = repo
        .evaluate_range(
            d(2026, 9, 14),
            d(2026, 9, 28),
            &EvalOptions {
                include_ghost_items: false,
                include_ghosts_in_lanes: false,
            },
        )
        .unwrap();
    assert!(no_ghosts
        .iter()
        .find(|x| x.date == d(2026, 9, 14))
        .unwrap()
        .timeline_items
        .is_empty());
    assert!(no_ghosts
        .iter()
        .find(|x| x.date == d(2026, 9, 21))
        .unwrap()
        .timeline_items
        .is_empty());
}

#[test]
fn overlap_lanes_reuse_freed_slots_and_isolate_connected_components() {
    let ids: Vec<Uuid> = (0..5).map(|_| Uuid::now_v7()).collect();
    let candidates = vec![
        // Component 1: 09:00-10:30, 10:00-11:30, 10:45-12:00 -> lanes (0,2), (1,2), (0,2)
        LaneCandidate {
            index: 0,
            start_time: t(9, 0),
            end_time: t(10, 30),
            kind_rank: 1,
            entity_id: ids[0],
        },
        LaneCandidate {
            index: 1,
            start_time: t(10, 0),
            end_time: t(11, 30),
            kind_rank: 1,
            entity_id: ids[1],
        },
        LaneCandidate {
            index: 2,
            start_time: t(10, 45),
            end_time: t(12, 0),
            kind_rank: 1,
            entity_id: ids[2],
        },
        // Component 2: back-to-back 12:00-13:00 (must stay full-width (0,1))
        LaneCandidate {
            index: 3,
            start_time: t(12, 0),
            end_time: t(13, 0),
            kind_rank: 1,
            entity_id: ids[3],
        },
    ];
    let assigned = assign_overlap_lanes(&candidates);
    let get = |idx: usize| assigned.iter().find(|(i, _)| *i == idx).unwrap().1;

    assert_eq!((get(0).lane_index, get(0).total_lanes), (0, 2));
    assert_eq!((get(1).lane_index, get(1).total_lanes), (1, 2));
    assert_eq!((get(2).lane_index, get(2).total_lanes), (0, 2));
    assert_eq!((get(3).lane_index, get(3).total_lanes), (0, 1));
}

#[test]
fn repository_imports_sis_and_syncs_canvas_preserving_completion() {
    let sis_html = include_str!("../../../fixtures/sis/hkust_segments.html");
    let v1 = include_str!("../../../fixtures/canvas/canvas_feed_v1.ics");
    let v2 = include_str!("../../../fixtures/canvas/canvas_feed_v2_updated.ics");

    let repo = ScheduleRepository::open_in_memory().unwrap();
    let sem = Semester::new("Fall 2026", d(2026, 9, 1), d(2026, 12, 5)).unwrap();
    repo.insert_semester(&sem).unwrap();

    let mut preview = HkustSisParser.parse(sis_html, &sem).unwrap();
    // The reviewer deliberately clears dates to follow future changes to the term.
    for slot in &mut preview.courses.iter_mut().find(|c| c.code == "LANG 1403").unwrap().slots {
        slot.start_date = None;
        slot.end_date = None;
    }
    let imported = repo.import_sis_preview(sem.id, &preview, false, now_utc()).unwrap();
    assert_eq!(imported.len(), 3);

    // Confirm LANG 1403 persisted NULL date bounds.
    let lang = imported.iter().find(|c| c.code == "LANG 1403").unwrap();
    assert_eq!(lang.slots[0].start_date, None);
    assert_eq!(lang.slots[0].end_date, None);

    // Canvas v1 sync -> mark first deadline completed -> v2 sync -> completion preserved.
    let r1 = repo
        .sync_canvas_ics(v1, chrono_tz::Asia::Hong_Kong, now_utc())
        .unwrap();
    assert_eq!(r1.inserted_count, 3);
    let snap = repo.load_snapshot().unwrap();
    let pa1 = snap
        .canvas_deadlines
        .iter()
        .find(|x| x.ics_uid == "event-assignment-1001")
        .unwrap();
    schedule_core::set_canvas_deadline_completed(repo.connection(), pa1.id, true, now_utc())
        .unwrap();
    let r2 = repo
        .sync_canvas_ics(v2, chrono_tz::Asia::Hong_Kong, now_utc())
        .unwrap();
    assert_eq!(r2.preserved_completed_count, 1);
    assert_eq!(r2.inserted_count, 1);
}


#[test]
fn multi_weekday_course_slot_evaluates_all_days_and_migrates_v3_rows() {
    let repo = ScheduleRepository::open_in_memory().unwrap();
    let sem = Semester::new("Fall 2026", d(2026, 9, 1), d(2026, 12, 5)).unwrap();
    repo.insert_semester(&sem).unwrap();

    let mut course = Course::new(sem.id, "UCUG 1001", "Foundations", now_utc()).unwrap();
    let mut slot = CourseSlot::new(
        course.id,
        CourseComponent::infer_from_section(Some("L01")),
        vec![Weekday::Mon, Weekday::Wed],
        t(10, 30),
        t(11, 50),
        now_utc(),
    )
    .unwrap();
    slot.section = Some("L01".into());
    slot.instructor = Some("Prof. Chan".into());
    course.slots.push(slot);
    repo.insert_course(&course).unwrap();

    // Evaluate Mon Sep 7 .. Wed Sep 9: both Mon and Wed should expand from the single slot.
    let days = repo
        .evaluate_range(d(2026, 9, 7), d(2026, 9, 9), &EvalOptions::default())
        .unwrap();
    assert_eq!(days[0].timeline_items.len(), 1);
    assert_eq!(days[1].timeline_items.len(), 0);
    assert_eq!(days[2].timeline_items.len(), 1);

    // Simulate v3 database state (weekday column, no weekdays_json) and re-run migrations.
    repo.connection()
        .execute_batch(
            "ALTER TABLE course_slots ADD COLUMN weekday TEXT;
             UPDATE course_slots SET weekday = 'MON';
             ALTER TABLE course_slots DROP COLUMN weekdays_json;
             DELETE FROM schema_migrations WHERE version = 4;",
        )
        .unwrap();
    schedule_core::run_migrations(repo.connection()).unwrap();
    let loaded = repo.list_courses(Some(sem.id)).unwrap();
    assert_eq!(loaded[0].slots[0].weekdays, vec![Weekday::Mon]);
    let mut stmt = repo
        .connection()
        .prepare("PRAGMA table_info(course_slots)")
        .unwrap();
    let cols: Vec<String> = stmt
        .query_map([], |r| r.get::<_, String>(1))
        .unwrap()
        .map(Result::unwrap)
        .collect();
    assert!(cols.contains(&"weekdays_json".to_string()));
    assert!(!cols.contains(&"weekday".to_string()));
}
