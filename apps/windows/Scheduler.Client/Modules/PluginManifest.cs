using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Scheduler.Client.Modules;

/// <summary>Names reserved for optional modules shipped with the Windows client.</summary>
public static class ModuleIds
{
    public const string Tablink = "scheduler.tablink";
    public const string Canvas = "scheduler.canvas";
    public const string Mail = "scheduler.mail";
    public const string Widget = "scheduler.widget";
    public const string Hkust = "scheduler.hkust";
    public const string Table = "scheduler.table";
}

public sealed record PluginField
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public string? LabelZh { get; init; }
    public string Type { get; init; } = "text";
    public string Default { get; init; } = "";
    public string[] Choices { get; init; } = [];

    public bool Accepts(string? value) => value is not null && value.Length <= MaxLength
        && !value.Any(c => char.IsControl(c) && (Type != "multiline" || c is not ('\r' or '\n' or '\t')))
        && Type switch
        {
            "toggle" => value is "true" or "false",
            "choice" => Choices.Contains(value, StringComparer.Ordinal),
            "number" => decimal.TryParse(value,
                System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out _),
            "text" or "multiline" => true,
            _ => false,
        };

    [JsonIgnore] public int MaxLength => Type == "multiline" ? 4096 : 256;
}

public sealed record PluginPage
{
    public required string Key { get; init; }
    public required string Title { get; init; }
    public string? TitleZh { get; init; }
    public string Icon { get; init; } = "document";
    public string Body { get; init; } = "";
    public string? BodyZh { get; init; }
    public PluginField[] Fields { get; init; } = [];
    public string? Action { get; init; }
    public string? ActionZh { get; init; }
}

public sealed record CourseImporter
{
    public required string Format { get; init; }
    public string? Portal { get; init; }
    public bool UseScript { get; init; }
    public Dictionary<string, string>? Columns { get; init; }
}

public sealed record PluginManifest
{
    public required int ApiVersion { get; init; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? NameZh { get; init; }
    public required string Author { get; init; }
    public required string Version { get; init; }
    public required string Description { get; init; }
    public string? DescriptionZh { get; init; }
    public required string[] Permissions { get; init; }
    public string[] NetworkHosts { get; init; } = [];
    public string? LoginUrl { get; init; }
    public string[] AllowedHosts { get; init; } = [];
    public CourseImporter? Importer { get; init; }
    public PluginPage[] Pages { get; init; } = [];
    public PluginField[] Settings { get; init; } = [];

    public string DisplayName(bool zh) => zh && NameZh is not null ? NameZh : Name;
    public string Summary(bool zh) => zh && DescriptionZh is not null ? DescriptionZh : Description;

    public bool AllowsLoginNavigation(string url) => LoginUrl != null && PluginSchema.Https(url, AllowedHosts, out _);
}

public sealed class PluginException(string code, Exception? inner = null) : Exception(code, inner)
{
    public string Code { get; } = code;
    public int? Row { get; init; }
}

internal static partial class PluginSchema
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 16,
    };

    [GeneratedRegex(@"\A[a-z][a-z0-9-]{0,30}(\.[a-z][a-z0-9-]{0,30}){1,5}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PackagePattern();

    [GeneratedRegex(@"\A[a-z][a-zA-Z0-9_]{0,39}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    [GeneratedRegex(@"\A(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\z")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}\z", RegexOptions.NonBacktracking)]
    private static partial Regex NetworkName();

    private static bool ValidHost(string? name) => name is { Length: <= 253 } && NetworkName().IsMatch(name)
        && name[(name.LastIndexOf('.') + 1)..] is not ("local" or "localhost" or "internal" or "arpa" or "onion");

    internal static bool Https(string url, IEnumerable<string> hosts,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        return url is { Length: > 0 and <= 8192 } && !url.Any(char.IsControl)
            && Uri.TryCreate(url, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps
            && uri.Port == 443 && uri.HostNameType == UriHostNameType.Dns && uri.UserInfo.Length == 0
            && hosts.Contains(uri.IdnHost, StringComparer.Ordinal);
    }

    private static bool ValidHosts(string[] names) => names.Length is > 0 and <= 8
        && names.All(ValidHost) && names.Distinct(StringComparer.Ordinal).Count() == names.Length;

    public static bool ValidId(string? id) => id is { Length: <= 80 } && PackagePattern().IsMatch(id)
        && !Path.GetInvalidFileNameChars().Any(id.Contains);
    private static bool Key(string? value) => value is not null && KeyPattern().IsMatch(value)
        && value is not ("prototype" or "constructor");
    internal static bool Text(string? s, int max = 100, bool lines = false) =>
        !string.IsNullOrWhiteSpace(s) && s.Length <= max && s.Trim() == s
        && !s.Any(c => (char.IsControl(c) && !(lines && c is '\n' or '\r')) ||
            c is '\u061c' or '\u200e' or '\u200f' or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069');
    private static bool Local(string? s, int max = 100, bool lines = false) => s is null || Text(s, max, lines);

    private static void Fields(PluginField[] fields)
    {
        if (fields.Length > 20) throw new PluginException("Fields");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in fields)
        {
            if (f is null || !Key(f.Key) || !keys.Add(f.Key) || !Text(f.Label) || !Local(f.LabelZh)
                || f.Choices.Length > 32 || f.Choices.Any(c => !Text(c))
                || f.Choices.Distinct().Count() != f.Choices.Length
                || (f.Type == "choice") != (f.Choices.Length > 0) || !f.Accepts(f.Default))
                throw new PluginException("Fields");
        }
    }

    internal static void Validate(PluginManifest m, bool bundled, bool script)
    {
        if (m.ApiVersion != 1) throw new PluginException("Version");
        if (!ValidId(m.Id) || !Text(m.Name, 64) || !Local(m.NameZh, 64)
            || !Text(m.Author, 80) || !VersionPattern().IsMatch(m.Version)
            || !Text(m.Description, 600, true) || !Local(m.DescriptionZh, 600, true))
            throw new PluginException("Manifest");
        if (bundled != m.Id.StartsWith("scheduler.", StringComparison.Ordinal))
            throw new PluginException("Reserved");
        var permissions = new HashSet<string>(StringComparer.Ordinal);
        if (bundled)
        {
            switch (m.Id)
            {
                case ModuleIds.Tablink: permissions.Add("display"); break;
                case ModuleIds.Canvas: permissions.Add("canvas"); break;
                case ModuleIds.Mail: permissions.Add("mail"); break;
                case ModuleIds.Widget: permissions.Add("widget"); break;
                case ModuleIds.Hkust or ModuleIds.Table: break;
                default: throw new PluginException("Reserved");
            }
        }
        if (m.NetworkHosts.Length > 0)
        {
            if (bundled || !script || !ValidHosts(m.NetworkHosts))
                throw new PluginException("Permissions");
            permissions.Add("network");
        }
        if (m.LoginUrl != null || m.AllowedHosts.Length != 0)
        {
            if (m.NetworkHosts.Length == 0 || !ValidHosts(m.AllowedHosts) || !Text(m.LoginUrl, 512)
                || !m.AllowsLoginNavigation(m.LoginUrl!) || m.NetworkHosts.Except(m.AllowedHosts).Any())
                throw new PluginException("Permissions");
            permissions.Add("webLogin");
        }
        if (m.Importer is { } import)
        {
            permissions.Add("import");
            if (import.Portal is { } url)
            {
                if (!Text(url, 250) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.Host.Length == 0)
                    throw new PluginException("Manifest");
                permissions.Add("portal");
            }
            if (import.Format == "hkust" && m.Id == ModuleIds.Hkust) permissions.Add("portal");
            else if (import.Format is not ("table" or "text" or "html" or "network") ||
                (import.Format == "network" && m.NetworkHosts.Length == 0) ||
                (import.Format != "table" && !import.UseScript))
                throw new PluginException("Format");
            if (import.Columns is { } columns)
            {
                if (import.Format != "table" || import.UseScript ||
                    !CourseColumns.Required.All(columns.ContainsKey) ||
                    columns.Any(kv => !CourseColumns.All.Contains(kv.Key) || !Text(kv.Value, 80)) ||
                    columns.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Count)
                    throw new PluginException("Columns");
            }
        }

        Fields(m.Settings);
        if (m.Settings.Length != 0) permissions.Add("settings");
        if (m.Pages.Length > 6) throw new PluginException("Fields");
        var pageKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in m.Pages)
        {
            permissions.Add("pages");
            if (p is null || !Key(p.Key) || !pageKeys.Add(p.Key) || !Text(p.Title, 40) || !Local(p.TitleZh, 40)
                || p.Icon is not ("document" or "calendar" or "book" or "clock" or "list" or "star" or "calculator")
                || (p.Body.Length != 0 && !Text(p.Body, 3000, true)) || !Local(p.BodyZh, 3000, true)
                || !Local(p.Action, 40) || !Local(p.ActionZh, 40)
                || (p.Action is null && (p.Fields.Length > 0 || p.Body.Length == 0 || p.ActionZh is not null)))
                throw new PluginException("Fields");
            Fields(p.Fields);
        }
        if (!bundled && m.Importer is null && m.Pages.Length == 0) throw new PluginException("Manifest");
        bool needsScript = m.Importer?.UseScript == true || m.Pages.Any(p => p.Action is not null);
        if (script != needsScript) throw new PluginException("Script");
        if (script) permissions.Add("javascript");
        if (m.Permissions.Length != permissions.Count || !permissions.SetEquals(m.Permissions))
            throw new PluginException("Permissions");
    }
}

internal static class CourseColumns
{
    public static readonly string[] Required = ["code", "title", "days", "start", "end"];
    public static readonly string[] All = [.. Required, "room", "teacher", "section", "type", "classNo", "weeks", "parity", "from", "to"];
}
