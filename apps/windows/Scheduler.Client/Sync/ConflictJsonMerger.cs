using System.Text.Json;
using System.Text.Json.Nodes;
using Scheduler.Client.Models;

namespace Scheduler.Client.Sync;

public sealed record ConflictFieldComparison(
    string FieldName,
    string WindowsValueJson,
    string AndroidValueJson);

public static class ConflictJsonMerger
{
    public static List<ConflictFieldComparison> GetFieldComparisons(SyncConflictRecordDto conflict)
    {
        var winObj = ParseObjectSafe(conflict.WindowsSnapshotJson);
        var andObj = ParseObjectSafe(conflict.AndroidPayloadJson);
        var fields = conflict.DifferingFields.Count > 0
            ? conflict.DifferingFields
            : winObj.Select(kv => kv.Key).Union(andObj.Select(kv => kv.Key))
                    .Where(k => k is not ("rev" or "updated_at"))
                    .OrderBy(k => k, StringComparer.Ordinal)
                    .ToList();

        var list = new List<ConflictFieldComparison>();
        foreach (var field in fields)
        {
            if (field == "*") continue;
            var wVal = winObj.TryGetPropertyValue(field, out var wn) && wn is not null ? wn.ToJsonString() : "null";
            var aVal = andObj.TryGetPropertyValue(field, out var an) && an is not null ? an.ToJsonString() : "null";
            list.Add(new ConflictFieldComparison(field, wVal, aVal));
        }
        return list;
    }

    /// <summary>
    /// Builds canonical `merged_payload_json` starting from the Windows snapshot and applying
    /// selected Android (or custom) values for each field.
    /// </summary>
    public static string BuildMergedPayload(
        SyncConflictRecordDto conflict,
        IReadOnlyDictionary<string, bool> chooseAndroidByField,
        IReadOnlyDictionary<string, string>? customJsonByField = null)
    {
        var merged = ParseObjectSafe(conflict.WindowsSnapshotJson);
        var andObj = ParseObjectSafe(conflict.AndroidPayloadJson);

        foreach (var (field, useAndroid) in chooseAndroidByField)
        {
            if (customJsonByField is not null && customJsonByField.TryGetValue(field, out var customRaw))
            {
                merged[field] = ParseNodeSafe(customRaw);
            }
            else if (useAndroid)
            {
                if (andObj.TryGetPropertyValue(field, out var an))
                    merged[field] = an?.DeepClone();
                else
                    merged.Remove(field);
            }
        }

        return merged.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    private static JsonObject ParseObjectSafe(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private static JsonNode? ParseNodeSafe(string raw)
    {
        try { return JsonNode.Parse(raw); }
        catch { return JsonValue.Create(raw); }
    }
}
