using Scheduler.Client.Models;

namespace Scheduler.Client.Services;

/// <summary>
/// Read-only, ghost-free ranges for the widget and reminder timers. The UI dispatcher
/// owns the cache. A new desktop snapshot replaces the cache, including pending reads.
/// </summary>
public sealed class BackgroundCalendarCache(
    Func<DateOnly, DateOnly, Task<List<EvaluatedDayDto>>> evaluate,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<(DateOnly, DateOnly), (long At, Task<List<EvaluatedDayDto>> Load)> _ranges = [];

    public async Task<IReadOnlyList<EvaluatedDayDto>> ReadAsync(DateOnly start, DateOnly end)
    {
        var key = (start, end);
        var now = _clock.GetTimestamp();
        if (!_ranges.TryGetValue(key, out var entry) ||
            _clock.GetElapsedTime(entry.At, now) >= TimeSpan.FromMinutes(5))
        {
            // Bound memory even with many different long-lead offsets.
            if (_ranges.Count >= 32) _ranges.Clear();
            entry = (now, evaluate(start, end));
            _ranges[key] = entry;
        }
        try { return await entry.Load; }
        catch
        {
            if (_ranges.TryGetValue(key, out var current) && current.Load == entry.Load)
                _ranges.Remove(key);
            throw;
        }
    }
}
