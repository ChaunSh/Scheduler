using Scheduler.Client.Models;
using Scheduler.Client.Services;

namespace Scheduler.App.ViewModels;

/// <summary>Freeze the IDs at confirmation. New arrivals wait for the next batch.</summary>
public sealed class MailBatch
{
    private readonly Guid[] _ids;
    public int Count => _ids.Length;
    public int Succeeded { get; private set; }
    public int Failed { get; private set; }
    public int Skipped { get; private set; }
    public int Remaining => Count - Succeeded - Failed - Skipped;
    public string? LastError { get; private set; }
    public bool StopRequested { get; private set; }

    public static bool Eligible(InboxMessageDto mail) =>
        mail.HasSource && !mail.Sending && !mail.Attempted && mail.TraceId is null;

    public MailBatch(IEnumerable<InboxMessageDto> inbox)
        => _ids = inbox.Where(Eligible).Select(m => m.MessageId).Distinct().ToArray();

    public void Stop() => StopRequested = true;

    public async Task RunAsync(Func<Guid, Task> send, Action<int, Guid> starting, Action<Guid, bool> completed)
    {
        foreach (var id in _ids)
        {
            if (StopRequested) break;
            starting(Count - Remaining + 1, id);
            try
            {
                await send(id);
            }
            catch (DaemonApiException ex) when (ex.StatusCode == 409)
            {
                // An already claimed, expired or excluded message must never turn into a retry.
                Skipped++;
                continue;
            }
            catch (Exception ex)
            {
                Failed++;
                LastError = ex.Message;
                if (ex is not DaemonApiException api || api.StatusCode is 401 or 403 or 412 or 429 or 503)
                {
                    Stop();
                    break;
                }
                completed(id, false);
                continue;
            }
            Succeeded++;
            completed(id, true);
        }
    }
}
