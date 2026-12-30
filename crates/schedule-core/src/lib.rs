pub mod canvas_ics;
pub mod db;
pub mod evaluator;
pub mod models;
pub mod overlap;
pub mod recurrence;
pub mod repository;
pub mod sis_parser;
pub mod sync_support;

pub use canvas_ics::{
    init_canvas_schema, list_canvas_deadlines, parse_canvas_ics, set_canvas_deadline_completed,
    sync_canvas_feed, CanvasSyncReport, ParsedCanvasEvent,
};
pub use db::{run_migrations, CURRENT_SCHEMA_VERSION};
pub use evaluator::{
    detect_time_conflicts, evaluate_calendar_range, BannerKind, DayBanner, EvalOptions,
    EvaluatedAllDayItem, EvaluatedDay, EvaluatedTimelineItem, GhostReason, ScheduleSnapshot,
    TimelineItemKind,
};
pub use models::{
    Activity, CalendarDayOverride, CanvasDeadline, CompletionSyncProvider, CoreError, Course,
    CourseComponent, CourseInstanceOverride, CourseSlot, DayOverrideKind, Exam, ExceptionAction,
    Holiday, InstanceOverrideKind, PersonalEvent, RecurrenceException, RecurrenceOwnerKind,
    RemoteCompletionStatus, Semester, WeekParity,
};
pub use overlap::{assign_overlap_lanes, LaneAssignment, LaneCandidate};
pub use recurrence::{
    days_in_month, expand_recurring_instances, is_leap_year, RecurrenceEnd, RecurrenceFrequency,
    RecurrenceRule, RecurringInstance, RecurringSeriesInput, ShortMonthStrategy,
};
pub use repository::ScheduleRepository;
pub use sis_parser::{
    HkustSisParser, ParsedCourseDraft, ParsedSlotDraft, SisDiagnosticKind, SisParseDiagnostic,
    SisParsePreview, SisScheduleParser,
};

pub const CORE_VERSION: &str = env!("CARGO_PKG_VERSION");
