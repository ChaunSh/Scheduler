using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Scheduler.Client.Models;

namespace Scheduler.Client.Services;

public sealed class DaemonApiException : Exception
{
    public int StatusCode { get; }
    public DaemonApiException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}

public sealed class DaemonApiClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _wsUrl;
    private readonly string _bearerToken;
    private CancellationTokenSource? _wsCts;
    private Task? _wsLoopTask;

    public event Action<DaemonWsEvent>? WsEventReceived;
    public event Action<bool>? WsConnectionStateChanged;

    public DaemonApiClient(string baseUrl, string bearerToken)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _wsUrl = _baseUrl.Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase)
                         .Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase)
                 + "/ws/events";
        _bearerToken = bearerToken;
        _http = new HttpClient
        {
            BaseAddress = new Uri(_baseUrl + "/"),
            Timeout = Timeout.InfiniteTimeSpan
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
    }

    public void StartWebSocketListener()
    {
        if (_wsLoopTask is not null) return;
        _wsCts = new CancellationTokenSource();
        var token = _wsCts.Token;
        _wsLoopTask = Task.Run(() => RunWsLoopAsync(token));
    }

    private async Task RunWsLoopAsync(CancellationToken ct)
    {
        var backoffMs = 400;
        var reportedDisconnected = false;
        while (!ct.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            var opened = false;
            try
            {
                ws.Options.SetRequestHeader("Authorization", $"Bearer {_bearerToken}");
                await ws.ConnectAsync(new Uri(_wsUrl), ct);
                opened = true;
                reportedDisconnected = false;
                backoffMs = 400;
                WsConnectionStateChanged?.Invoke(true);

                var buffer = new byte[16 * 1024];
                using var ms = new MemoryStream();
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(buffer, ct);
                        if (result.MessageType == WebSocketMessageType.Close)
                            break;
                        ms.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close) break;
                    if (ms.Length == 0) continue;

                    var evt = JsonSerializer.Deserialize<DaemonWsEvent>(ms.GetBuffer().AsSpan(0, (int)ms.Length), DaemonJson.Options);
                    if (evt is not null)
                        WsEventReceived?.Invoke(evt);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Transient disconnect -> reconnect with backoff.
            }
            finally
            {
                if (opened || !reportedDisconnected)
                {
                    reportedDisconnected = true;
                    WsConnectionStateChanged?.Invoke(false);
                }
            }

            try
            {
                await Task.Delay(backoffMs, ct);
                backoffMs = Math.Min(backoffMs * 2, 5000);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? TimeSpan.FromMinutes(3));
        using var req = new HttpRequestMessage(method, path);
        if (body is not null)
            req.Content = JsonContent.Create(body, body.GetType(), options: DaemonJson.Options);
        var resp = await _http.SendAsync(req, deadline.Token).ConfigureAwait(false);
        if (resp.IsSuccessStatusCode) return resp;
        using (resp)
        {
            var err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new DaemonApiException((int)resp.StatusCode, string.IsNullOrWhiteSpace(err) ? resp.ReasonPhrase ?? "Request failed" : err);
        }
    }

    private async Task<T> SendJsonAsync<T>(HttpMethod method, string path, object? body = null, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        using var resp = await SendAsync(method, path, body, ct, timeout).ConfigureAwait(false);
        return await resp.Content.ReadFromJsonAsync<T>(DaemonJson.Options, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Null JSON response from {path}");
    }

    private async Task SendNoContentAsync(HttpMethod method, string path, object? body = null, CancellationToken ct = default)
    {
        using var resp = await SendAsync(method, path, body, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------
    // Health & Range Evaluation
    // ------------------------------------------------------------------
    public Task<HealthResponseDto> GetHealthAsync(CancellationToken ct = default)
        => SendJsonAsync<HealthResponseDto>(HttpMethod.Get, "api/v1/health", ct: ct);

    public Task<DesktopSnapshotDto> GetDesktopSnapshotAsync(CancellationToken ct = default)
        => SendJsonAsync<DesktopSnapshotDto>(HttpMethod.Get, "api/v1/desktop/snapshot", ct: ct);

    public Task<List<EvaluatedDayDto>> EvaluateRangeAsync(
        DateOnly start,
        DateOnly end,
        bool includeGhosts = true,
        bool ghostsInLanes = false,
        string? canvasTzid = null,
        CancellationToken ct = default)
        => SendJsonAsync<List<EvaluatedDayDto>>(
            HttpMethod.Get,
            FormattableString.Invariant($"api/v1/calendar/range?start={start:yyyy-MM-dd}&end={end:yyyy-MM-dd}&include_ghosts={includeGhosts.ToString().ToLowerInvariant()}&ghosts_in_lanes={ghostsInLanes.ToString().ToLowerInvariant()}") +
                (string.IsNullOrWhiteSpace(canvasTzid) ? "" : "&canvas_tzid=" + Uri.EscapeDataString(canvasTzid)),
            ct: ct);

    // ------------------------------------------------------------------
    // Semesters, Courses & Slots
    // ------------------------------------------------------------------
    public Task<List<SemesterDto>> ListSemestersAsync(CancellationToken ct = default)
        => SendJsonAsync<List<SemesterDto>>(HttpMethod.Get, "api/v1/semesters", ct: ct);

    public Task<SemesterDto> CreateSemesterAsync(SemesterDto item, CancellationToken ct = default)
        => SendJsonAsync<SemesterDto>(HttpMethod.Post, "api/v1/semesters", item, ct);

    public Task<SemesterDto> UpdateSemesterAsync(SemesterDto item, CancellationToken ct = default)
        => SendJsonAsync<SemesterDto>(HttpMethod.Put, $"api/v1/semesters/{item.Id}", item, ct);

    public Task DeleteSemesterAsync(Guid id, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Delete, $"api/v1/semesters/{id}", ct: ct);

    public Task<List<CourseDto>> ListCoursesAsync(Guid? semesterId = null, CancellationToken ct = default)
        => SendJsonAsync<List<CourseDto>>(
            HttpMethod.Get,
            semesterId.HasValue ? $"api/v1/courses?semester_id={semesterId.Value}" : "api/v1/courses",
            ct: ct);

    public Task<CourseDto> CreateCourseAsync(CourseDto item, CancellationToken ct = default)
        => SendJsonAsync<CourseDto>(HttpMethod.Post, "api/v1/courses", item, ct);

    public Task<CourseDto> UpdateCourseAsync(CourseDto item, CancellationToken ct = default)
        => SendJsonAsync<CourseDto>(HttpMethod.Put, $"api/v1/courses/{item.Id}", item, ct);

    public Task DeleteCourseAsync(Guid id, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Delete, $"api/v1/courses/{id}", ct: ct);

    public Task<CourseSlotDto> UpdateCourseSlotAsync(CourseSlotDto slot, CancellationToken ct = default)
        => SendJsonAsync<CourseSlotDto>(HttpMethod.Put, $"api/v1/course-slots/{slot.Id}", slot, ct);

    public Task DeleteCourseSlotAsync(Guid slotId, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Delete, $"api/v1/course-slots/{slotId}", ct: ct);

    // ------------------------------------------------------------------
    // Exams, Activities, Personal Events, Exceptions, Holidays, Overrides
    // ------------------------------------------------------------------
    public Task<List<ExamDto>> ListExamsAsync(CancellationToken ct = default)
        => SendJsonAsync<List<ExamDto>>(HttpMethod.Get, "api/v1/exams", ct: ct);

    public Task<ExamDto> CreateExamAsync(ExamDto item, CancellationToken ct = default)
        => SendJsonAsync<ExamDto>(HttpMethod.Post, "api/v1/exams", item, ct);

    public Task<ExamDto> UpdateExamAsync(ExamDto item, CancellationToken ct = default)
        => SendJsonAsync<ExamDto>(HttpMethod.Put, $"api/v1/exams/{item.Id}", item, ct);

    public Task DeleteExamAsync(Guid id, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Delete, $"api/v1/exams/{id}", ct: ct);

    public Task<List<ActivityDto>> ListActivitiesAsync(CancellationToken ct = default)
        => SendJsonAsync<List<ActivityDto>>(HttpMethod.Get, "api/v1/activities", ct: ct);

    public Task<ActivityDto> CreateActivityAsync(ActivityDto item, CancellationToken ct = default)
        => SendJsonAsync<ActivityDto>(HttpMethod.Post, "api/v1/activities", item, ct);

    public Task<ActivityDto> UpdateActivityAsync(ActivityDto item, CancellationToken ct = default)
        => SendJsonAsync<ActivityDto>(HttpMethod.Put, $"api/v1/activities/{item.Id}", item, ct);

    public Task DeleteActivityAsync(Guid id, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Delete, $"api/v1/activities/{id}", ct: ct);

    public Task<List<PersonalEventDto>> ListPersonalEventsAsync(CancellationToken ct = default)
        => SendJsonAsync<List<PersonalEventDto>>(HttpMethod.Get, "api/v1/personal-events", ct: ct);

    public Task<PersonalEventDto> CreatePersonalEventAsync(PersonalEventDto item, CancellationToken ct = default)
        => SendJsonAsync<PersonalEventDto>(HttpMethod.Post, "api/v1/personal-events", item, ct);

    public Task<PersonalEventDto> UpdatePersonalEventAsync(PersonalEventDto item, CancellationToken ct = default)
        => SendJsonAsync<PersonalEventDto>(HttpMethod.Put, $"api/v1/personal-events/{item.Id}", item, ct);

    public Task DeletePersonalEventAsync(Guid id, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Delete, $"api/v1/personal-events/{id}", ct: ct);

    public Task<List<RecurrenceExceptionDto>> ListRecurrenceExceptionsAsync(CancellationToken ct = default)
        => SendJsonAsync<List<RecurrenceExceptionDto>>(HttpMethod.Get, "api/v1/recurrence-exceptions", ct: ct);

    public Task<RecurrenceExceptionDto> UpsertRecurrenceExceptionAsync(RecurrenceExceptionDto item, CancellationToken ct = default)
        => SendJsonAsync<RecurrenceExceptionDto>(HttpMethod.Post, "api/v1/recurrence-exceptions", item, ct);

    public Task DeleteRecurrenceExceptionAsync(Guid id, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Delete, $"api/v1/recurrence-exceptions/{id}", ct: ct);

    public Task<List<HolidayDto>> ListHolidaysAsync(CancellationToken ct = default)
        => SendJsonAsync<List<HolidayDto>>(HttpMethod.Get, "api/v1/holidays", ct: ct);

    public Task<HolidayDto> CreateHolidayAsync(HolidayDto item, CancellationToken ct = default)
        => SendJsonAsync<HolidayDto>(HttpMethod.Post, "api/v1/holidays", item, ct);

    public Task<HolidayDto> UpdateHolidayAsync(HolidayDto item, CancellationToken ct = default)
        => SendJsonAsync<HolidayDto>(HttpMethod.Put, $"api/v1/holidays/{item.Id}", item, ct);

    public Task DeleteHolidayAsync(Guid id, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Delete, $"api/v1/holidays/{id}", ct: ct);

    public Task<List<CalendarDayOverrideDto>> ListDayOverridesAsync(CancellationToken ct = default)
        => SendJsonAsync<List<CalendarDayOverrideDto>>(HttpMethod.Get, "api/v1/overrides/day", ct: ct);

    public Task<CalendarDayOverrideDto> CreateDayOverrideAsync(CalendarDayOverrideDto item, CancellationToken ct = default)
        => SendJsonAsync<CalendarDayOverrideDto>(HttpMethod.Post, "api/v1/overrides/day", item, ct);

    public Task<CalendarDayOverrideDto> UpdateDayOverrideAsync(CalendarDayOverrideDto item, CancellationToken ct = default)
        => SendJsonAsync<CalendarDayOverrideDto>(HttpMethod.Put, $"api/v1/overrides/day/{item.Id}", item, ct);

    public Task DeleteDayOverrideAsync(Guid id, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Delete, $"api/v1/overrides/day/{id}", ct: ct);

    public Task<List<CourseInstanceOverrideDto>> ListInstanceOverridesAsync(CancellationToken ct = default)
        => SendJsonAsync<List<CourseInstanceOverrideDto>>(HttpMethod.Get, "api/v1/overrides/instance", ct: ct);

    public Task<CourseInstanceOverrideDto> CreateInstanceOverrideAsync(CourseInstanceOverrideDto item, CancellationToken ct = default)
        => SendJsonAsync<CourseInstanceOverrideDto>(HttpMethod.Post, "api/v1/overrides/instance", item, ct);

    public Task<CourseInstanceOverrideDto> UpdateInstanceOverrideAsync(CourseInstanceOverrideDto item, CancellationToken ct = default)
        => SendJsonAsync<CourseInstanceOverrideDto>(HttpMethod.Put, $"api/v1/overrides/instance/{item.Id}", item, ct);

    public Task DeleteInstanceOverrideAsync(Guid id, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Delete, $"api/v1/overrides/instance/{id}", ct: ct);

    // ------------------------------------------------------------------
    // Canvas DDL
    // ------------------------------------------------------------------
    public Task<List<CanvasDeadlineDto>> ListCanvasDeadlinesAsync(CancellationToken ct = default)
        => SendJsonAsync<List<CanvasDeadlineDto>>(HttpMethod.Get, "api/v1/canvas/deadlines", ct: ct);

    public Task<CanvasSyncReportDto> SyncCanvasIcsAsync(string icsText, string tzid = "Asia/Hong_Kong", CancellationToken ct = default)
        => SendJsonAsync<CanvasSyncReportDto>(HttpMethod.Post, "api/v1/canvas/sync-ics", new { ics_text = icsText, tzid }, ct);

    public Task<CanvasSyncReportDto> SyncCanvasUrlAsync(string feedUrl, string tzid = "Asia/Hong_Kong", CancellationToken ct = default)
        => SendJsonAsync<CanvasSyncReportDto>(HttpMethod.Post, "api/v1/canvas/sync-url", new { feed_url = feedUrl, tzid }, ct);

    public Task SetCanvasCompletedAsync(Guid id, bool isCompleted, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Post, $"api/v1/canvas/deadlines/{id}/complete", new { is_completed = isCompleted }, ct);

    public Task<CanvasDeadlineDto> UpdateCanvasDeadlineAsync(Guid id, UpdateCanvasDeadlineRequestDto req, CancellationToken ct = default)
        => SendJsonAsync<CanvasDeadlineDto>(HttpMethod.Put, $"api/v1/canvas/deadlines/{id}", req, ct);

    public Task DeleteCanvasDeadlineAsync(Guid id, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Delete, $"api/v1/canvas/deadlines/{id}", ct: ct);

    // ------------------------------------------------------------------
    // SIS Import
    // ------------------------------------------------------------------
    public Task<SisParsePreviewDto> PreviewSisAsync(Guid semesterId, string html, CancellationToken ct = default)
        => SendJsonAsync<SisParsePreviewDto>(HttpMethod.Post, "api/v1/sis/preview", new { html, semester_id = semesterId }, ct);

    public Task<List<CourseDto>> ImportSisAsync(SisImportRequestDto req, CancellationToken ct = default)
        => SendJsonAsync<List<CourseDto>>(HttpMethod.Post, "api/v1/sis/import", req, ct);

    // ------------------------------------------------------------------
    // Sync & Conflicts
    // ------------------------------------------------------------------
    public Task<SyncStatusResponseDto> GetSyncStatusAsync(CancellationToken ct = default)
        => SendJsonAsync<SyncStatusResponseDto>(HttpMethod.Get, "api/v1/sync/status", ct: ct);

    public Task<PairingTicketInfoDto> CreatePairingTicketAsync(bool displayOnly, int ttlSecs = 300, CancellationToken ct = default)
        => SendJsonAsync<PairingTicketInfoDto>(HttpMethod.Post, "api/v1/sync/pairing-ticket", new { ttl_secs = ttlSecs, role = displayOnly ? "display" : "sync" }, ct);

    public Task<List<PairedDeviceInfoDto>> ListPairedDevicesAsync(CancellationToken ct = default)
        => SendJsonAsync<List<PairedDeviceInfoDto>>(HttpMethod.Get, "api/v1/sync/devices", ct: ct);

    public Task RevokeDeviceAsync(string deviceId, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Delete, $"api/v1/sync/devices/{Uri.EscapeDataString(deviceId)}", ct: ct);

    public Task<List<SyncConflictRecordDto>> ListConflictsAsync(bool pendingOnly = true, CancellationToken ct = default)
        => SendJsonAsync<List<SyncConflictRecordDto>>(HttpMethod.Get, $"api/v1/sync/conflicts?pending_only={pendingOnly.ToString().ToLowerInvariant()}", ct: ct);

    public Task<SyncConflictRecordDto> ResolveConflictAsync(Guid conflictId, ConflictResolutionRequestDto req, CancellationToken ct = default)
        => SendJsonAsync<SyncConflictRecordDto>(HttpMethod.Post, $"api/v1/sync/conflicts/{conflictId}/resolve",
            // Serialize as the base type to include the Rust "strategy" tag.
            JsonSerializer.SerializeToElement<ConflictResolutionRequestDto>(req, DaemonJson.Options), ct);

    // ------------------------------------------------------------------
    // AI Mail, Presets, Proposals, Cleanup & Audit Logs
    // ------------------------------------------------------------------
    public Task<LlmProviderConfigDto> GetProviderConfigAsync(CancellationToken ct = default)
        => SendJsonAsync<LlmProviderConfigDto>(HttpMethod.Get, "api/v1/ai/provider-config", ct: ct);

    public Task SetProviderConfigAsync(LlmProviderConfigDto config, string? apiKey = null, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Put, "api/v1/ai/provider-config", new { config, api_key = apiKey }, ct);

    public Task<List<MailAccountInfoDto>> ListMailAccountsAsync(CancellationToken ct = default)
        => SendJsonAsync<List<MailAccountInfoDto>>(HttpMethod.Get, "api/v1/mail/accounts", ct: ct);

    public Task<MailAccountInfoDto> CreateMailAccountAsync(CreateMailAccountRequestDto req, CancellationToken ct = default)
        => SendJsonAsync<MailAccountInfoDto>(HttpMethod.Post, "api/v1/mail/accounts", req, ct);

    public Task<MailAccountInfoDto> ConnectM365OAuthAsync(M365OAuthAccountRequestDto req, CancellationToken ct = default)
        => SendJsonAsync<MailAccountInfoDto>(HttpMethod.Post, "api/v1/mail/accounts/m365-oauth", req, ct);

    public Task DeleteMailAccountAsync(Guid id, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Delete, $"api/v1/mail/accounts/{id}", ct: ct);

    public Task<SyncMailOutcomeDto> SyncMailAccountAsync(Guid id, int days, CancellationToken ct = default)
        => SendJsonAsync<SyncMailOutcomeDto>(HttpMethod.Post, $"api/v1/mail/accounts/{id}/sync?days={days}", ct: ct, timeout: TimeSpan.FromHours(2));

    public Task<MailPreFilterConfigDto> GetMailFilterAsync(CancellationToken ct = default)
        => SendJsonAsync<MailPreFilterConfigDto>(HttpMethod.Get, "api/v1/mail/filter", ct: ct);

    public Task SetMailFilterAsync(MailPreFilterConfigDto cfg, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Put, "api/v1/mail/filter", cfg, ct);

    public Task<MailPreFilterConfigDto> GetAccountFilterAsync(Guid id, CancellationToken ct = default)
        => SendJsonAsync<MailPreFilterConfigDto>(HttpMethod.Get, $"api/v1/mail/accounts/{id}/filter", ct: ct);

    public Task SetAccountFilterAsync(Guid id, MailPreFilterConfigDto cfg, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Put, $"api/v1/mail/accounts/{id}/filter", cfg, ct);

    public Task<List<InboxMessageDto>> ListInboxMessagesAsync(CancellationToken ct = default)
        => SendJsonAsync<List<InboxMessageDto>>(HttpMethod.Get, "api/v1/mail/messages", ct: ct);

    public Task<InboxMessageContentDto> GetInboxMessageContentAsync(Guid id, CancellationToken ct = default)
        => SendJsonAsync<InboxMessageContentDto>(HttpMethod.Get, $"api/v1/mail/messages/{id}/content", ct: ct);

    public async Task<(byte[] Bytes, string ContentType)> GetInboxMessageAttachmentBytesAsync(Guid id, int index, CancellationToken ct = default)
    {
        using var resp = await SendAsync(HttpMethod.Get, $"api/v1/mail/messages/{id}/attachments/{index}", null, ct).ConfigureAwait(false);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var ctHeader = resp.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        return (bytes, ctHeader);
    }

    public Task<IngestEmailOutcomeDto> SendMailToAiAsync(Guid id, CancellationToken ct = default)
        => SendJsonAsync<IngestEmailOutcomeDto>(HttpMethod.Post, $"api/v1/mail/messages/{id}/send", new { }, ct);

    public Task<IngestEmailOutcomeDto> RetryMailAsync(Guid id, CancellationToken ct = default)
        => SendJsonAsync<IngestEmailOutcomeDto>(HttpMethod.Post, $"api/v1/mail/messages/{id}/send?retry=true", new { }, ct);

    public Task RestoreMailAsync(Guid id, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Post, $"api/v1/mail/messages/{id}/restore", ct: ct);

    public Task ExcludeMailAsync(Guid id, CancellationToken ct = default)
        => SendNoContentAsync(HttpMethod.Post, $"api/v1/mail/messages/{id}/exclude", ct: ct);

    public Task<IngestEmailOutcomeDto> ImportEmlAsync(byte[] eml, string accountKey, CancellationToken ct = default)
        => SendJsonAsync<IngestEmailOutcomeDto>(HttpMethod.Post, "api/v1/ai/ingest-raw-email", new { eml_base64 = eml, account_key = accountKey }, ct);

    public Task<List<FilteredMailDto>> ListFilteredMailAsync(int offset = 0, int limit = 50, CancellationToken ct = default)
        => SendJsonAsync<List<FilteredMailDto>>(HttpMethod.Get, $"api/v1/mail/filtered?offset={offset}&limit={limit}", ct: ct);

    public Task<IngestEmailOutcomeDto> IngestRawEmailAsync(string rawEml, string accountKey = "manual-ingest", string? messageKey = null, CancellationToken ct = default)
        => SendJsonAsync<IngestEmailOutcomeDto>(HttpMethod.Post, "api/v1/ai/ingest-raw-email", new { raw_eml = rawEml, account_key = accountKey, message_key = messageKey }, ct);

    public Task<ParseCalendarPdfResponseDto> ParseCalendarPdfAsync(string pdfName, byte[] pdfBytes, CancellationToken ct = default)
        => SendJsonAsync<ParseCalendarPdfResponseDto>(HttpMethod.Post, "api/v1/ai/parse-calendar-pdf", new { pdf_name = pdfName, pdf_base64 = pdfBytes }, ct);

    public Task<List<AiProposalDto>> ListAiProposalsAsync(string? status = null, CancellationToken ct = default)
        => SendJsonAsync<List<AiProposalDto>>(HttpMethod.Get, string.IsNullOrWhiteSpace(status) ? "api/v1/ai/proposals" : $"api/v1/ai/proposals?status={Uri.EscapeDataString(status)}", ct: ct);

    public Task<AiProposalDto> ApproveProposalAsync(Guid id, CancellationToken ct = default)
        => SendJsonAsync<AiProposalDto>(HttpMethod.Post, $"api/v1/ai/proposals/{id}/approve", new { }, ct);

    public Task<AiProposalDto> EditApproveProposalAsync(Guid id, ProposalActionPayload action, CancellationToken ct = default)
        => SendJsonAsync<AiProposalDto>(HttpMethod.Post, $"api/v1/ai/proposals/{id}/edit-approve", new { action }, ct);

    public Task<AiProposalDto> RejectProposalAsync(Guid id, CancellationToken ct = default)
        => SendJsonAsync<AiProposalDto>(HttpMethod.Post, $"api/v1/ai/proposals/{id}/reject", new { }, ct);

    public Task<CleanupReportDto> RunCleanupAsync(int retentionDays = 14, CancellationToken ct = default)
        => SendJsonAsync<CleanupReportDto>(HttpMethod.Post, "api/v1/maintenance/cleanup", new { retention_days = retentionDays }, ct);

    public Task<List<SystemLogEntryDto>> GetSystemLogsAsync(string? level = null, string? module = null, string? search = null, int limit = 150, CancellationToken ct = default)
    {
        var qs = new List<string> { $"limit={limit}" };
        if (!string.IsNullOrWhiteSpace(level)) qs.Add($"level={Uri.EscapeDataString(level)}");
        if (!string.IsNullOrWhiteSpace(module)) qs.Add($"module={Uri.EscapeDataString(module)}");
        if (!string.IsNullOrWhiteSpace(search)) qs.Add($"search={Uri.EscapeDataString(search)}");
        return SendJsonAsync<List<SystemLogEntryDto>>(HttpMethod.Get, "api/v1/logs/system?" + string.Join('&', qs), ct: ct);
    }

    public Task<List<AiInvocationSummaryDto>> GetAiLogsAsync(string? sourceKind = null, string? search = null, int limit = 100, CancellationToken ct = default)
    {
        var qs = new List<string> { $"limit={limit}" };
        if (!string.IsNullOrWhiteSpace(sourceKind)) qs.Add($"source_kind={Uri.EscapeDataString(sourceKind)}");
        if (!string.IsNullOrWhiteSpace(search)) qs.Add($"search={Uri.EscapeDataString(search)}");
        return SendJsonAsync<List<AiInvocationSummaryDto>>(HttpMethod.Get, "api/v1/logs/ai?" + string.Join('&', qs), ct: ct);
    }

    public Task<AiInvocationRecordDto> GetAiLogDetailAsync(Guid traceId, CancellationToken ct = default)
        => SendJsonAsync<AiInvocationRecordDto>(HttpMethod.Get, $"api/v1/logs/ai/{traceId}", ct: ct);

    public async Task<(byte[] Bytes, string ContentType)> GetAiLogFileBytesAsync(Guid traceId, Guid fileId, CancellationToken ct = default)
    {
        using var resp = await SendAsync(HttpMethod.Get, $"api/v1/logs/ai/{traceId}/files/{fileId}", null, ct).ConfigureAwait(false);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var ctHeader = resp.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        return (bytes, ctHeader);
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _wsCts?.Cancel(); } catch (ObjectDisposedException) { }
        _wsCts?.Dispose();
        _wsCts = null;
        _http.Dispose();
    }
}
