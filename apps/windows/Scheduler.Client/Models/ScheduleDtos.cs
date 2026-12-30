using System.Text.Json.Serialization;

namespace Scheduler.Client.Models;

// ----------------------------------------------------------------------
// Core Enums
// ----------------------------------------------------------------------
public enum WeekParity { All, Odd, Even }
public enum ShortMonthStrategy { Skip, ClampToMonthEnd }
public enum RecurrenceOwnerKind { Activity, PersonalEvent }
public enum BannerKind { Holiday, HolidayCancel, DaySubstitution }
public enum TimelineItemKind { Course, Exam, Activity, PersonalEvent }
public enum SisDiagnosticKind { TbdRoom, TbdTime, InvalidDates, OutOfSemesterDateRange, TimeOverlapInPreview }
public enum EntityKind { Semester, Course, CourseSlot, Exam, Activity, PersonalEvent, RecurrenceException, Holiday, CalendarDayOverride, CourseInstanceOverride, CanvasDeadline }
public enum OpKind { Upsert, Delete, CanvasMarkCompleted }
public enum ConflictResolution { Pending, KeepWindows, KeepAndroid, MergedFields }
public enum ProposalStatus { Pending, Approved, EditedAndApproved, Rejected }
public enum AiSourceKind { Email, AcademicCalendarPdf }
public enum AiFileRole { EmailCidImage, EmailExternalImage, EmailAttachmentImage, EmailPdfAttachment, CalendarNativePdf, CalendarPagePng }
public enum LogLevel { Debug, Info, Warn, Error }
public enum LlmPresetKind { Gemini, MiniMax, Kimi, DeepSeek, Custom }
public enum LlmProtocol { GeminiNativeRest, OpenAiCompatible }
public enum StructuredOutputMode { JsonSchema, JsonObject, PromptOnly }
public enum MailProviderKind { M365OAuth2, GenericImap }
public enum ImapTlsMode { ImplicitTls, StartTls }

// ----------------------------------------------------------------------
// Recurrence DTOs (internally tagged with "type")
// ----------------------------------------------------------------------
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(DailyFrequency), "DAILY")]
[JsonDerivedType(typeof(WeeklyFrequency), "WEEKLY")]
[JsonDerivedType(typeof(SemesterWeekParityFrequency), "SEMESTER_WEEK_PARITY")]
[JsonDerivedType(typeof(MonthlyByMonthdayFrequency), "MONTHLY_BY_MONTHDAY")]
[JsonDerivedType(typeof(MonthlyByWeekdayFrequency), "MONTHLY_BY_WEEKDAY")]
public abstract class RecurrenceFrequency
{
}

public sealed class DailyFrequency : RecurrenceFrequency
{
    public int Interval { get; set; } = 1;
}

public sealed class WeeklyFrequency : RecurrenceFrequency
{
    public int Interval { get; set; } = 1;
    public List<RustWeekday> Weekdays { get; set; } = [RustWeekday.Mon];
}

public sealed class SemesterWeekParityFrequency : RecurrenceFrequency
{
    public WeekParity Parity { get; set; } = WeekParity.Odd;
    public List<RustWeekday> Weekdays { get; set; } = [RustWeekday.Mon];
}

public sealed class MonthlyByMonthdayFrequency : RecurrenceFrequency
{
    public int Interval { get; set; } = 1;
    public int DayOfMonth { get; set; } = 1;
    public ShortMonthStrategy ShortMonthStrategy { get; set; } = ShortMonthStrategy.ClampToMonthEnd;
}

public sealed class MonthlyByWeekdayFrequency : RecurrenceFrequency
{
    public int Interval { get; set; } = 1;
    public int Ordinal { get; set; } = 1;
    public RustWeekday Weekday { get; set; } = RustWeekday.Mon;
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(NeverEnd), "NEVER")]
[JsonDerivedType(typeof(UntilEnd), "UNTIL")]
[JsonDerivedType(typeof(CountEnd), "COUNT")]
public abstract class RecurrenceEnd
{
}

public sealed class NeverEnd : RecurrenceEnd { }

public sealed class UntilEnd : RecurrenceEnd
{
    public DateOnly Date { get; set; }
}

public sealed class CountEnd : RecurrenceEnd
{
    public int Count { get; set; } = 10;
}

public sealed class RecurrenceRuleDto
{
    public RecurrenceFrequency Frequency { get; set; } = new WeeklyFrequency();
    public RecurrenceEnd End { get; set; } = new NeverEnd();
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(SkipExceptionAction), "SKIP")]
[JsonDerivedType(typeof(ModifyExceptionAction), "MODIFY")]
public abstract class ExceptionAction
{
}

public sealed class SkipExceptionAction : ExceptionAction { }

public sealed class ModifyExceptionAction : ExceptionAction
{
    public DateOnly? OverrideDate { get; set; }
    public TimeOnly? OverrideStartTime { get; set; }
    public TimeOnly? OverrideEndTime { get; set; }
    public string? OverrideTitle { get; set; }
    public string? OverrideLocation { get; set; }
    public string? OverrideNotes { get; set; }
}

// ----------------------------------------------------------------------
// L3 & L4 Override & Ghost Reason DTOs
// ----------------------------------------------------------------------
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(HolidayCancelDayOverride), "HOLIDAY_CANCEL")]
[JsonDerivedType(typeof(DaySubstitutionDayOverride), "DAY_SUBSTITUTION")]
public abstract class DayOverrideKind
{
}

public sealed class HolidayCancelDayOverride : DayOverrideKind { }

public sealed class DaySubstitutionDayOverride : DayOverrideKind
{
    public RustWeekday TargetWeekday { get; set; } = RustWeekday.Wed;
    public int? SourceSemesterWeekOverride { get; set; }
    public bool ReplaceOriginal { get; set; } = true;
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(CancelInstanceOverride), "CANCEL")]
[JsonDerivedType(typeof(RescheduleInstanceOverride), "RESCHEDULE")]
[JsonDerivedType(typeof(ModifyLocationInstanceOverride), "MODIFY_LOCATION")]
public abstract class InstanceOverrideKind
{
}

public sealed class CancelInstanceOverride : InstanceOverrideKind
{
    public string? Reason { get; set; }
}

public sealed class RescheduleInstanceOverride : InstanceOverrideKind
{
    public DateOnly NewDate { get; set; }
    public TimeOnly NewStartTime { get; set; }
    public TimeOnly NewEndTime { get; set; }
    public string? NewLocation { get; set; }
    public string? Reason { get; set; }
}

public sealed class ModifyLocationInstanceOverride : InstanceOverrideKind
{
    public string NewLocation { get; set; } = string.Empty;
    public string? Notes { get; set; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(HolidayCancelledGhost), "HOLIDAY_CANCELLED")]
[JsonDerivedType(typeof(SubstitutedOutGhost), "SUBSTITUTED_OUT")]
[JsonDerivedType(typeof(CancelledGhost), "CANCELLED")]
[JsonDerivedType(typeof(MovedOutGhost), "MOVED_OUT")]
public abstract class GhostReason
{
}

public sealed class HolidayCancelledGhost : GhostReason
{
    public string? Label { get; set; }
}

public sealed class SubstitutedOutGhost : GhostReason
{
    public RustWeekday TargetWeekday { get; set; }
}

public sealed class CancelledGhost : GhostReason
{
    public string? Reason { get; set; }
}

public sealed class MovedOutGhost : GhostReason
{
    public DateOnly NewDate { get; set; }
    public string? Reason { get; set; }
}

// ----------------------------------------------------------------------
// Core Domain Entities
// ----------------------------------------------------------------------
public sealed class SemesterDto
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Name { get; set; } = string.Empty;
    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }
    public RustWeekday WeekStartDay { get; set; } = RustWeekday.Mon;
    public long Rev { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }

    private DateOnly TeachingWeekStart => StartDate.AddDays(
        -(((int)RustWeekdayExtensions.FromDateOnly(StartDate) - (int)WeekStartDay + 7) % 7));

    public int TotalTeachingWeeks
    {
        get
        {
            if (EndDate < StartDate) return 0;
            var anchor = TeachingWeekStart;
            var days = EndDate.DayNumber - anchor.DayNumber;
            return (days / 7) + 1;
        }
    }

    public int? WeekIndexForDate(DateOnly date)
    {
        if (date < StartDate || date > EndDate) return null;
        var anchor = TeachingWeekStart;
        return ((date.DayNumber - anchor.DayNumber) / 7) + 1;
    }

    public override string ToString() => $"{Name} ({StartDate:yyyy-MM-dd} ~ {EndDate:yyyy-MM-dd})";
}

public sealed class CourseSlotDto
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid CourseId { get; set; }
    public string? ClassNbr { get; set; }
    public string? Instructor { get; set; }
    public string? Section { get; set; }
    public CourseComponentValue Component { get; set; } = CourseComponentValue.Lecture;
    public List<RustWeekday> Weekdays { get; set; } = [RustWeekday.Mon];
    public TimeOnly StartTime { get; set; } = new(9, 0);
    public TimeOnly EndTime { get; set; } = new(10, 20);
    /// <summary>NULL means dynamically inherit semester.start_date during evaluation.</summary>
    public DateOnly? StartDate { get; set; }
    /// <summary>NULL means dynamically inherit semester.end_date during evaluation.</summary>
    public DateOnly? EndDate { get; set; }
    public WeekRangeTuple? WeekRange { get; set; }
    public List<int>? ExplicitWeeks { get; set; }
    public WeekParity WeekParity { get; set; } = WeekParity.All;
    public string? Location { get; set; }
    public string? ColorHex { get; set; }
    public long Rev { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class CourseDto
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid SemesterId { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Instructor { get; set; }
    public string? ColorHex { get; set; }
    public string? Notes { get; set; }
    public List<int> RemindersMinutes { get; set; } = [15];
    public List<CourseSlotDto> Slots { get; set; } = [];
    public long Rev { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }

    public override string ToString() => $"{Code} {Title}";
}

public sealed class ExamDto
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid? CourseId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? ExamKind { get; set; }
    public DateOnly ExamDate { get; set; }
    public TimeOnly StartTime { get; set; } = new(9, 0);
    public TimeOnly EndTime { get; set; } = new(11, 0);
    public string? Location { get; set; }
    public string? Seat { get; set; }
    public string? Notes { get; set; }
    public List<int> RemindersMinutes { get; set; } = [10080, 1440, 120];
    public long Rev { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class ActivityDto
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid? SemesterId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Location { get; set; }
    public string? Notes { get; set; }
    public string? ColorHex { get; set; }
    public DateOnly? StartDate { get; set; }
    public bool IsAllDay { get; set; }
    public TimeOnly? StartTime { get; set; } = new(14, 0);
    public TimeOnly? EndTime { get; set; } = new(16, 0);
    public RecurrenceRuleDto? Recurrence { get; set; }
    public bool SkipOnHoliday { get; set; }
    public bool AllowCrossSemester { get; set; }
    public List<int> RemindersMinutes { get; set; } = [30];
    public long Rev { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class PersonalEventDto
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid? SemesterId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Location { get; set; }
    public string? Notes { get; set; }
    public string? ColorHex { get; set; }
    public DateOnly? StartDate { get; set; }
    public bool IsAllDay { get; set; }
    public TimeOnly? StartTime { get; set; } = new(10, 0);
    public TimeOnly? EndTime { get; set; } = new(11, 0);
    public RecurrenceRuleDto? Recurrence { get; set; }
    public bool SkipOnHoliday { get; set; }
    public bool AllowCrossSemester { get; set; }
    public List<int> RemindersMinutes { get; set; } = [15];
    public long Rev { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class RecurrenceExceptionDto
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public RecurrenceOwnerKind OwnerKind { get; set; }
    public Guid OwnerId { get; set; }
    public DateOnly OccurrenceDate { get; set; }
    public ExceptionAction Action { get; set; } = new SkipExceptionAction();
    public long Rev { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class HolidayDto
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Name { get; set; } = string.Empty;
    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }
    public string? Notes { get; set; }
    public long Rev { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class CalendarDayOverrideDto
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public DateOnly TargetDate { get; set; }
    public Guid? SemesterId { get; set; }
    public string? Label { get; set; }
    public DayOverrideKind Kind { get; set; } = new HolidayCancelDayOverride();
    public long Rev { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class CourseInstanceOverrideDto
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid SlotId { get; set; }
    public DateOnly OriginalDate { get; set; }
    public InstanceOverrideKind Kind { get; set; } = new CancelInstanceOverride();
    public long Rev { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class CanvasDeadlineDto
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string IcsUid { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string RawSummary { get; set; } = string.Empty;
    public string? CourseTag { get; set; }
    public DateTimeOffset DueAtUtc { get; set; }
    public DateOnly DueLocalDate { get; set; }
    public DateOnly? DisplayDate { get; set; }
    public bool DueOverridden { get; set; }
    [JsonIgnore]
    public DateOnly EffectiveDisplayDate => DisplayDate ?? DueLocalDate;
    public bool IsAllDay { get; set; }
    public string? Description { get; set; }
    public string? SourceUrl { get; set; }
    public bool IsCompleted { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public bool ManualOverride { get; set; }
    public List<int> RemindersMinutes { get; set; } = [1440, 120];
    public long Rev { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class UpdateCanvasDeadlineRequestDto
{
    public required long ExpectedRev { get; init; }
    public required DateOnly? DisplayDate { get; init; }
    public CanvasDueChangeDto? Due { get; init; }
}

public sealed record CanvasDueChangeDto(DateTimeOffset DueAtUtc, DateOnly DueLocalDate, bool IsAllDay);

public sealed class CanvasSyncReportDto
{
    public int TotalInFeed { get; set; }
    public int InsertedCount { get; set; }
    public int UpdatedCount { get; set; }
    public int UnchangedCount { get; set; }
    public int PreservedCompletedCount { get; set; }
}

// ----------------------------------------------------------------------
// Evaluated Calendar DTOs
// ----------------------------------------------------------------------
public sealed class DayBannerDto
{
    public BannerKind Kind { get; set; }
    public string Label { get; set; } = string.Empty;
    public Guid SourceId { get; set; }
    public RustWeekday? TargetWeekday { get; set; }
    public int? WeekOverride { get; set; }
}

public sealed class EvaluatedAllDayItemDto
{
    public TimelineItemKind Kind { get; set; }
    public Guid EntityId { get; set; }
    public Guid? SemesterId { get; set; }
    public int? TeachingWeek { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Location { get; set; }
    public string? Notes { get; set; }
    public string? ColorHex { get; set; }
    public DateOnly Date { get; set; }
    public DateOnly OriginalDate { get; set; }
    public bool IsModified { get; set; }
}

public sealed class EvaluatedTimelineItemDto
{
    public TimelineItemKind Kind { get; set; }
    public Guid EntityId { get; set; }
    public Guid? SlotId { get; set; }
    public Guid? CourseId { get; set; }
    public string? CourseCode { get; set; }
    public Guid? SemesterId { get; set; }
    public int? TeachingWeek { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Subtitle { get; set; }
    public DateOnly Date { get; set; }
    public DateOnly OriginalDate { get; set; }
    public TimeOnly StartTime { get; set; }
    public TimeOnly EndTime { get; set; }
    public string? Location { get; set; }
    public string? Notes { get; set; }
    public string? ColorHex { get; set; }
    public bool IsGhost { get; set; }
    public bool IsContinuation { get; set; }
    public bool EndsAtMidnight { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string TimeRange => $"{StartTime:HH:mm}–{(EndsAtMidnight ? "24:00" : EndTime.ToString("HH:mm"))}";
    public GhostReason? GhostReason { get; set; }
    public bool IsMovedIn { get; set; }
    public DateOnly? MovedFromDate { get; set; }
    public RustWeekday? SubstitutedFromWeekday { get; set; }
    public bool IsModified { get; set; }
    public int LaneIndex { get; set; }
    public int TotalLanes { get; set; } = 1;
}

public sealed class EvaluatedDayDto
{
    public DateOnly Date { get; set; }
    public List<DayBannerDto> Banners { get; set; } = [];
    public List<EvaluatedAllDayItemDto> AllDayItems { get; set; } = [];
    public List<EvaluatedTimelineItemDto> TimelineItems { get; set; } = [];
    public List<CanvasDeadlineDto> Deadlines { get; set; } = [];
}

// ----------------------------------------------------------------------
// SIS Import DTOs
// ----------------------------------------------------------------------
public sealed class SisParseDiagnosticDto
{
    public SisDiagnosticKind Kind { get; set; }
    public string CourseCode { get; set; } = string.Empty;
    public string? Section { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class ParsedSlotDraftDto
{
    public string? ClassNbr { get; set; }
    public string? Section { get; set; }
    public CourseComponentValue Component { get; set; } = CourseComponentValue.Lecture;
    public List<RustWeekday> Weekdays { get; set; } = [];
    public TimeOnly? StartTime { get; set; }
    public TimeOnly? EndTime { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public WeekRangeTuple? WeekRange { get; set; }
    public List<int>? ExplicitWeeks { get; set; }
    public WeekParity? WeekParity { get; set; }
    public DateOnly EffectiveStartDate { get; set; }
    public DateOnly EffectiveEndDate { get; set; }
    public string? Location { get; set; }
    public bool IsLocationTbd { get; set; }
    public bool IsTimeTbd { get; set; }
    public bool HasOverlap { get; set; }
    public string? Instructor { get; set; }
}

public sealed class ParsedCourseDraftDto
{
    public string Code { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Status { get; set; }
    public string? Units { get; set; }
    public string? Grading { get; set; }
    public string? Grade { get; set; }
    public int MeetingCount { get; set; }
    public List<ParsedSlotDraftDto> Slots { get; set; } = [];
}

public sealed class SisParsePreviewDto
{
    public string ParserId { get; set; } = string.Empty;
    public string SemesterId { get; set; } = string.Empty;
    public DateBoundsTuple SemesterBounds { get; set; } = new(DateOnly.FromDateTime(DateTime.Today), DateOnly.FromDateTime(DateTime.Today));
    public List<ParsedCourseDraftDto> Courses { get; set; } = [];
    public List<SisParseDiagnosticDto> Diagnostics { get; set; } = [];
}

public sealed class SisImportRequestDto
{
    public Guid SemesterId { get; set; }
    public bool ReplaceExisting { get; set; }
    public long? ExpectedSemesterRev { get; set; }
    public Dictionary<Guid, long>? ExpectedCourseRevisions { get; set; }
    public string? ExpectedModuleDigest { get; set; }
    public SisParsePreviewDto? PreviewOverride { get; set; }
}

// ----------------------------------------------------------------------
// Sync & Conflict DTOs
// ----------------------------------------------------------------------
public sealed class DesktopSnapshotDto
{
    public required List<SemesterDto> Semesters { get; init; }
    public required List<CourseDto> Courses { get; init; }
    public required List<ExamDto> Exams { get; init; }
    public required List<ActivityDto> Activities { get; init; }
    public required List<HolidayDto> Holidays { get; init; }
    public required List<CalendarDayOverrideDto> DayOverrides { get; init; }
    public required List<CourseInstanceOverrideDto> InstanceOverrides { get; init; }
    public required List<RecurrenceExceptionDto> RecurrenceExceptions { get; init; }
    public required List<PersonalEventDto> PersonalEvents { get; init; }
    public required List<CanvasDeadlineDto> CanvasDeadlines { get; init; }
    public required int PendingProposalCount { get; init; }
    public required int PendingPdfCount { get; init; }
    public required int PendingConflictCount { get; init; }
}

public sealed class HealthResponseDto
{
    public string Status { get; set; } = string.Empty;
    public string Service { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string CoreVersion { get; set; } = string.Empty;
    public int LanPort { get; set; }
    public string CertFingerprintSha256 { get; set; } = string.Empty;
}

public sealed class SyncStatusResponseDto
{
    public string ServerDeviceId { get; set; } = string.Empty;
    public long CurrentCursor { get; set; }
    public int PendingConflicts { get; set; }
    public int PairedDevicesCount { get; set; }
    public List<string> LanEndpoints { get; set; } = [];
    public string CertFingerprintSha256 { get; set; } = string.Empty;
}

public sealed class PairingTicketInfoDto
{
    public required string Role { get; set; }
    [JsonPropertyName("pairing_code_6digit")]
    public string PairingCode6Digit { get; set; } = string.Empty;
    public List<string> HostEndpoints { get; set; } = [];
    public string CertFingerprintSha256 { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class PairedDeviceInfoDto
{
    public required string Role { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public DateTimeOffset PairedAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class SyncConflictRecordDto
{
    public Guid ConflictId { get; set; }
    public Guid SourceOpId { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public EntityKind EntityType { get; set; }
    public Guid EntityId { get; set; }
    public long WindowsRev { get; set; }
    public long AndroidBaseRev { get; set; }
    public string WindowsSnapshotJson { get; set; } = string.Empty;
    public OpKind AndroidOpKind { get; set; }
    public string AndroidPayloadJson { get; set; } = string.Empty;
    public List<string> DifferingFields { get; set; } = [];
    public ConflictResolution Resolution { get; set; }
    public string? ResolvedPayloadJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "strategy")]
[JsonDerivedType(typeof(KeepWindowsResolution), "KEEP_WINDOWS")]
[JsonDerivedType(typeof(KeepAndroidResolution), "KEEP_ANDROID")]
[JsonDerivedType(typeof(MergedFieldsResolution), "MERGED_FIELDS")]
public abstract class ConflictResolutionRequestDto { }

public sealed class KeepWindowsResolution : ConflictResolutionRequestDto { }
public sealed class KeepAndroidResolution : ConflictResolutionRequestDto { }
public sealed class MergedFieldsResolution : ConflictResolutionRequestDto
{
    public string MergedPayloadJson { get; set; } = string.Empty;
}

// ----------------------------------------------------------------------
// AI Mail, Presets, Proposals & Audit Log DTOs
// ----------------------------------------------------------------------
public sealed class LlmProviderConfigDto
{
    public LlmPresetKind Preset { get; set; } = LlmPresetKind.Gemini;
    public LlmProtocol Protocol { get; set; } = LlmProtocol.GeminiNativeRest;
    public RegionEndpointValue Region { get; set; } = RegionEndpointValue.International;
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta";
    public string ModelId { get; set; } = "gemini-helium";
    public bool SupportsNativePdf { get; set; } = true;
    public bool SupportsVision { get; set; } = true;
    public StructuredOutputMode StructuredOutputMode { get; set; } = StructuredOutputMode.JsonSchema;
    public int MaxPayloadBytes { get; set; } = 20 * 1024 * 1024;
    public bool ForbidExternalImageUrls { get; set; }
    public bool HasApiKey { get; set; }

    public static LlmProviderConfigDto FromPreset(LlmPresetKind preset, RegionEndpointValue region) => preset switch
    {
        LlmPresetKind.Gemini => new LlmProviderConfigDto
        {
            Preset = LlmPresetKind.Gemini,
            Protocol = LlmProtocol.GeminiNativeRest,
            Region = region,
            BaseUrl = region.Kind == "CUSTOM_URL" ? (region.CustomUrl ?? string.Empty) : "https://generativelanguage.googleapis.com/v1beta",
            ModelId = "gemini-helium",
            SupportsNativePdf = true,
            SupportsVision = true,
            StructuredOutputMode = StructuredOutputMode.JsonSchema,
            MaxPayloadBytes = 20 * 1024 * 1024,
            ForbidExternalImageUrls = false
        },
        LlmPresetKind.MiniMax => new LlmProviderConfigDto
        {
            Preset = LlmPresetKind.MiniMax,
            Protocol = LlmProtocol.OpenAiCompatible,
            Region = region,
            BaseUrl = region.Kind switch
            {
                "CHINA_MAINLAND" => "https://api.minimaxi.com/v1",
                "US_HOSTING" => "https://api-us.minimax.io/v1",
                "CUSTOM_URL" => region.CustomUrl ?? string.Empty,
                _ => "https://api.minimax.io/v1"
            },
            ModelId = "MiniMax-M4",
            SupportsNativePdf = false,
            SupportsVision = true,
            StructuredOutputMode = StructuredOutputMode.JsonSchema,
            MaxPayloadBytes = 20 * 1024 * 1024,
            ForbidExternalImageUrls = false
        },
        LlmPresetKind.Kimi => new LlmProviderConfigDto
        {
            Preset = LlmPresetKind.Kimi,
            Protocol = LlmProtocol.OpenAiCompatible,
            Region = region,
            BaseUrl = region.Kind switch
            {
                "INTERNATIONAL" => "https://api.moonshot.ai/v1",
                "CUSTOM_URL" => region.CustomUrl ?? string.Empty,
                _ => "https://api.moonshot.cn/v1"
            },
            ModelId = "kimi-k3",
            SupportsNativePdf = false,
            SupportsVision = true,
            StructuredOutputMode = StructuredOutputMode.JsonSchema,
            MaxPayloadBytes = 100 * 1024 * 1024,
            ForbidExternalImageUrls = true
        },
        LlmPresetKind.DeepSeek => new LlmProviderConfigDto
        {
            Preset = LlmPresetKind.DeepSeek,
            Protocol = LlmProtocol.OpenAiCompatible,
            Region = region,
            BaseUrl = region.Kind == "CUSTOM_URL" ? (region.CustomUrl ?? string.Empty) : "https://api.deepseek.com",
            ModelId = "deepseek-flash",
            SupportsNativePdf = true,
            SupportsVision = true,
            StructuredOutputMode = StructuredOutputMode.JsonObject,
            MaxPayloadBytes = 20 * 1024 * 1024,
            ForbidExternalImageUrls = false
        },
        _ => new LlmProviderConfigDto
        {
            Preset = LlmPresetKind.Custom,
            Protocol = LlmProtocol.OpenAiCompatible,
            Region = region,
            BaseUrl = region.Kind == "CUSTOM_URL" ? (region.CustomUrl ?? string.Empty) : "http://127.0.0.1:11434/v1",
            ModelId = string.Empty,
            SupportsNativePdf = false,
            SupportsVision = true,
            StructuredOutputMode = StructuredOutputMode.JsonObject,
            MaxPayloadBytes = 20 * 1024 * 1024,
            ForbidExternalImageUrls = false
        }
    };
}

public sealed class MailAccountInfoDto
{
    public Guid Id { get; set; }
    public MailProviderKind ProviderKind { get; set; }
    public string Email { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public ImapTlsMode TlsMode { get; set; }
    public bool SendClientId { get; set; }
    public string? OauthClientId { get; set; }
    public string? OauthTenant { get; set; }
    public uint LastUid { get; set; }
    public bool Enabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class CreateMailAccountRequestDto
{
    public MailPreFilterConfigDto? Filter { get; set; }
    public MailProviderKind ProviderKind { get; set; } = MailProviderKind.GenericImap;
    public string Email { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 993;
    public ImapTlsMode TlsMode { get; set; } = ImapTlsMode.ImplicitTls;
    public bool SendClientId { get; set; }
    public string? OauthClientId { get; set; }
    public string? OauthTenant { get; set; }
    public string? Secret { get; set; }
}

public sealed class M365OAuthAccountRequestDto
{
    public MailPreFilterConfigDto? Filter { get; set; }
    public string Email { get; set; } = string.Empty;
    public string? Host { get; set; } = "outlook.office365.com";
    public int? Port { get; set; } = 993;
    public string? ClientId { get; set; }
    public string? Tenant { get; set; } = "common";
    public string? RedirectUri { get; set; } = "http://localhost:0";
    public bool SendClientId { get; set; }
    public int? TimeoutSecs { get; set; } = 180;
}

public sealed class MailPreFilterConfigDto
{
    public List<string> SenderWhitelist { get; set; } = [];
    public List<string> SenderBlacklist { get; set; } = [];
    public List<string> SubjectWhitelist { get; set; } = [];
    public List<string> SubjectBlacklist { get; set; } = [];
}

public sealed class FilteredMailDto
{
    public Guid MessageId { get; set; }
    public string AccountId { get; set; } = "";
    public string? Email { get; set; }
    public string Sender { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Field { get; set; } = "";
    public string MatchedRule { get; set; } = "";
    public DateTimeOffset ProcessedAt { get; set; }
}

public sealed class InboxMessageDto
{
    public Guid MessageId { get; set; }
    public string Subject { get; set; } = "";
    public string Sender { get; set; } = "";
    public DateTimeOffset ProcessedAt { get; set; }
    public Guid? TraceId { get; set; }
    public string Summary { get; set; } = "";
    public bool HasSource { get; set; }
    public bool HasAudit { get; set; }
    public bool Sending { get; set; }
    public bool Attempted { get; set; }
}

public sealed class InboxMessageAttachmentDto
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public string MimeType { get; set; } = "";
    public long ByteSize { get; set; }
    public bool IsInline { get; set; }
    public bool IsImage { get; set; }
}

public sealed class InboxMessageContentDto
{
    public Guid MessageId { get; set; }
    public string Subject { get; set; } = "";
    public string Sender { get; set; } = "";
    public List<string> To { get; set; } = [];
    public List<string> Cc { get; set; } = [];
    public string? Date { get; set; }
    public string BodyText { get; set; } = "";
    public bool IsTruncated { get; set; }
    public List<InboxMessageAttachmentDto> Attachments { get; set; } = [];
}

public sealed class IngestEmailOutcomeDto
{
    public Guid MessageId { get; set; }
    public bool IsFiltered { get; set; }
    public string FilterDecision { get; set; } = string.Empty;
    public Guid? TraceId { get; set; }
    public List<AiProposalDto> Proposals { get; set; } = [];
    public int SkippedTrackingPixels { get; set; }
    public int AttachedFileCount { get; set; }
}

public sealed class SyncMailOutcomeDto
{
    public int ScannedMessages { get; set; }
    public int PassedFilter { get; set; }
    public int SkippedFilter { get; set; }
    public int CreatedProposals { get; set; }
    public uint NewLastUid { get; set; }
}

public sealed class ParseCalendarPdfResponseDto
{
    public Guid TraceId { get; set; }
    public List<AiProposalDto> Proposals { get; set; } = [];
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "action_type")]
[JsonDerivedType(typeof(CreateExamProposalAction), "CREATE_EXAM")]
[JsonDerivedType(typeof(CreateActivityProposalAction), "CREATE_ACTIVITY")]
[JsonDerivedType(typeof(CreatePersonalEventProposalAction), "CREATE_PERSONAL_EVENT")]
[JsonDerivedType(typeof(SingleClassOverrideProposalAction), "SINGLE_CLASS_OVERRIDE")]
[JsonDerivedType(typeof(AcademicCalendarRuleProposalAction), "ACADEMIC_CALENDAR_RULE")]
public abstract class ProposalActionPayload { }

public sealed class CreateExamProposalAction : ProposalActionPayload
{
    public string? CourseCodeHint { get; set; }
    public ExamDto Exam { get; set; } = new();
}

public sealed class CreateActivityProposalAction : ProposalActionPayload
{
    public ActivityDto Activity { get; set; } = new();
}

public sealed class CreatePersonalEventProposalAction : ProposalActionPayload
{
    public PersonalEventDto Event { get; set; } = new();
}

public sealed class SingleClassOverrideProposalAction : ProposalActionPayload
{
    public string? CourseCodeHint { get; set; }
    public string? SectionHint { get; set; }
    public Guid? SlotId { get; set; }
    public DateOnly OriginalDate { get; set; }
    public InstanceOverrideKind Kind { get; set; } = new CancelInstanceOverride();
}

public sealed class AcademicCalendarRuleProposalAction : ProposalActionPayload
{
    public HolidayDto? Holiday { get; set; }
    public CalendarDayOverrideDto? DayOverride { get; set; }
}

public sealed class ProposalConflictWarningDto
{
    public DateOnly Date { get; set; }
    public string ConflictingTitle { get; set; } = string.Empty;
    public string ConflictingKind { get; set; } = string.Empty;
    public TimeOnly StartTime { get; set; }
    public TimeOnly EndTime { get; set; }
}

public sealed class AiProposalDto
{
    public Guid Id { get; set; }
    public Guid? TraceId { get; set; }
    public AiSourceKind SourceType { get; set; }
    public string SourceRef { get; set; } = string.Empty;
    public string? SourceSender { get; set; }
    public string SourceSummary { get; set; } = string.Empty;
    public int? PdfPageNumber { get; set; }
    public string? EvidenceQuote { get; set; }
    public ProposalStatus Status { get; set; }
    public ProposalActionPayload Action { get; set; } = new CreatePersonalEventProposalAction();
    public List<ProposalConflictWarningDto> Conflicts { get; set; } = [];
    public Guid? CommittedEntityId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
}

public sealed class CleanupReportDto
{
    public int DeletedSystemLogs { get; set; }
    public int DeletedAiTraces { get; set; }
    public int SkippedPendingProposalTraces { get; set; }
    public int DeletedCacheFiles { get; set; }
    public int DeletedProcessedMessages { get; set; }
}

public sealed class SystemLogEntryDto
{
    public Guid Id { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public LogLevel Level { get; set; }
    public string Module { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? ContextJson { get; set; }
}

public sealed class AiLoggedFileDto
{
    public Guid FileId { get; set; }
    public Guid TraceId { get; set; }
    public int Ordinal { get; set; }
    public AiFileRole Role { get; set; }
    public string OriginalName { get; set; } = string.Empty;
    public string MimeType { get; set; } = string.Empty;
    public long ByteSize { get; set; }
    public string Sha256Hex { get; set; } = string.Empty;
    public string LocalCachePath { get; set; } = string.Empty;
}

public sealed class AiInvocationSummaryDto
{
    public Guid TraceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public AiSourceKind SourceKind { get; set; }
    public string SourceRef { get; set; } = string.Empty;
    public string Preset { get; set; } = string.Empty;
    public string Protocol { get; set; } = string.Empty;
    public string ModelId { get; set; } = string.Empty;
    public int? HttpStatus { get; set; }
    public long LatencyMs { get; set; }
    public int? TotalTokens { get; set; }
    public string ValidationStatus { get; set; } = string.Empty;
    public int FileCount { get; set; }
    public int ProposalCount { get; set; }
}

public sealed class AiInvocationRecordDto
{
    public Guid TraceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public AiSourceKind SourceKind { get; set; }
    public string SourceRef { get; set; } = string.Empty;
    public string Preset { get; set; } = string.Empty;
    public string Protocol { get; set; } = string.Empty;
    public string EndpointUrlRedacted { get; set; } = string.Empty;
    public string ModelId { get; set; } = string.Empty;
    public string SystemPrompt { get; set; } = string.Empty;
    public string UserPrompt { get; set; } = string.Empty;
    public string SchemaJson { get; set; } = string.Empty;
    public int? HttpStatus { get; set; }
    public long LatencyMs { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public int? TotalTokens { get; set; }
    public string RawResponseBody { get; set; } = string.Empty;
    public string? ExtractedContent { get; set; }
    public string? ReasoningContent { get; set; }
    public string ValidationStatus { get; set; } = string.Empty;
    public string? ValidationError { get; set; }
    public List<AiLoggedFileDto> Files { get; set; } = [];
    public List<Guid> ProposalIds { get; set; } = [];
}

// ----------------------------------------------------------------------
// Daemon Startup & WebSocket Events
// ----------------------------------------------------------------------
public sealed class DaemonReadyPayloadDto
{
    public int ModuleApi { get; set; }
    public string Event { get; set; } = string.Empty;
    public string LoopbackAddr { get; set; } = string.Empty;
    public string LanAddr { get; set; } = string.Empty;
    public string ServerDeviceId { get; set; } = string.Empty;
    public string BearerToken { get; set; } = string.Empty;
    public string CertFingerprintSha256 { get; set; } = string.Empty;
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(DataChangedWsEvent), "DATA_CHANGED")]
[JsonDerivedType(typeof(CanvasFeedSyncedWsEvent), "CANVAS_FEED_SYNCED")]
[JsonDerivedType(typeof(SyncCompletedWsEvent), "SYNC_COMPLETED")]
[JsonDerivedType(typeof(ConflictDetectedWsEvent), "CONFLICT_DETECTED")]
[JsonDerivedType(typeof(ConflictResolvedWsEvent), "CONFLICT_RESOLVED")]
[JsonDerivedType(typeof(DevicePairedWsEvent), "DEVICE_PAIRED")]
[JsonDerivedType(typeof(ProposalCreatedWsEvent), "PROPOSAL_CREATED")]
[JsonDerivedType(typeof(ProposalReviewedWsEvent), "PROPOSAL_REVIEWED")]
public abstract class DaemonWsEvent
{
    public DateTimeOffset Timestamp { get; set; }
}

public sealed class DataChangedWsEvent : DaemonWsEvent
{
    public string EntityType { get; set; } = string.Empty;
    public Guid EntityId { get; set; }
    public long Rev { get; set; }
    public bool Deleted { get; set; }
}

public sealed class CanvasFeedSyncedWsEvent : DaemonWsEvent
{
    public int InsertedCount { get; set; }
    public int UpdatedCount { get; set; }
    public int UnchangedCount { get; set; }
    public int PreservedCompletedCount { get; set; }
}

public sealed class SyncCompletedWsEvent : DaemonWsEvent
{
    public string DeviceId { get; set; } = string.Empty;
    public int AppliedOps { get; set; }
    public int AutoMergedOps { get; set; }
    public int QueuedConflicts { get; set; }
    public long NewCursor { get; set; }
}

public sealed class ConflictDetectedWsEvent : DaemonWsEvent
{
    public Guid ConflictId { get; set; }
    public string EntityType { get; set; } = string.Empty;
    public Guid EntityId { get; set; }
    public string DeviceId { get; set; } = string.Empty;
}

public sealed class ConflictResolvedWsEvent : DaemonWsEvent
{
    public Guid ConflictId { get; set; }
    public string EntityType { get; set; } = string.Empty;
    public Guid EntityId { get; set; }
    public string Resolution { get; set; } = string.Empty;
}

public sealed class DevicePairedWsEvent : DaemonWsEvent
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
}

public sealed class ProposalCreatedWsEvent : DaemonWsEvent
{
    public Guid ProposalId { get; set; }
    public string SourceType { get; set; } = string.Empty;
    public Guid? TraceId { get; set; }
    public int ConflictCount { get; set; }
}

public sealed class ProposalReviewedWsEvent : DaemonWsEvent
{
    public Guid ProposalId { get; set; }
    public string Status { get; set; } = string.Empty;
    public Guid? CommittedEntityId { get; set; }
}
