using System.Globalization;

namespace Scheduler.Client.Layout;

/// <summary>All words must be present, but they may appear in different fields of the same row.</summary>
public sealed class LocalSearchQuery(string? text)
{
    private readonly string[] _words = text?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];

    public bool IsEmpty => _words.Length == 0;

    public string? DateToken(DateOnly? date)
        => IsEmpty ? null : date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public bool Matches(params ReadOnlySpan<string?> fields)
    {
        foreach (var word in _words)
        {
            var matched = false;
            foreach (var field in fields)
            {
                if (field?.Contains(word, StringComparison.OrdinalIgnoreCase) != true) continue;
                matched = true;
                break;
            }
            if (!matched) return false;
        }
        return true;
    }
}
