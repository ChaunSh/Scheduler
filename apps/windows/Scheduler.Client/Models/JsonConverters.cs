using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Scheduler.Client.Models;

public sealed class DateOnlyJsonConverter : JsonConverter<DateOnly>
{
    public override DateOnly Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var s = reader.GetString() ?? throw new JsonException("Expected date string.");
        return DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public override void Write(Utf8JsonWriter writer, DateOnly value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }
}

public sealed class NullableDateOnlyJsonConverter : JsonConverter<DateOnly?>
{
    public override DateOnly? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        var s = reader.GetString();
        if (string.IsNullOrWhiteSpace(s)) return null;
        return DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public override void Write(Utf8JsonWriter writer, DateOnly? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteStringValue(value.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }
}

public sealed class TimeOnlyJsonConverter : JsonConverter<TimeOnly>
{
    private static readonly string[] Formats = ["HH:mm:ss", "HH:mm:ss.FFFFFFF", "HH:mm"];

    public override TimeOnly Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var s = reader.GetString() ?? throw new JsonException("Expected time string.");
        if (TimeOnly.TryParseExact(s, Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            return t;
        return TimeOnly.Parse(s, CultureInfo.InvariantCulture);
    }

    public override void Write(Utf8JsonWriter writer, TimeOnly value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
    }
}

public sealed class NullableTimeOnlyJsonConverter : JsonConverter<TimeOnly?>
{
    private static readonly string[] Formats = ["HH:mm:ss", "HH:mm:ss.FFFFFFF", "HH:mm"];

    public override TimeOnly? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        var s = reader.GetString();
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (TimeOnly.TryParseExact(s, Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            return t;
        return TimeOnly.Parse(s, CultureInfo.InvariantCulture);
    }

    public override void Write(Utf8JsonWriter writer, TimeOnly? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteStringValue(value.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
    }
}

/// <summary>
/// Matches Rust `chrono::Weekday` serde representation ("Mon".."Sun").
/// </summary>
public enum RustWeekday
{
    Mon,
    Tue,
    Wed,
    Thu,
    Fri,
    Sat,
    Sun
}

public static class RustWeekdayExtensions
{
    public static RustWeekday FromDateOnly(DateOnly date) => date.DayOfWeek switch
    {
        DayOfWeek.Monday => RustWeekday.Mon,
        DayOfWeek.Tuesday => RustWeekday.Tue,
        DayOfWeek.Wednesday => RustWeekday.Wed,
        DayOfWeek.Thursday => RustWeekday.Thu,
        DayOfWeek.Friday => RustWeekday.Fri,
        DayOfWeek.Saturday => RustWeekday.Sat,
        DayOfWeek.Sunday => RustWeekday.Sun,
        _ => RustWeekday.Mon
    };

    public static DayOfWeek ToDayOfWeek(this RustWeekday w) => w switch
    {
        RustWeekday.Mon => DayOfWeek.Monday,
        RustWeekday.Tue => DayOfWeek.Tuesday,
        RustWeekday.Wed => DayOfWeek.Wednesday,
        RustWeekday.Thu => DayOfWeek.Thursday,
        RustWeekday.Fri => DayOfWeek.Friday,
        RustWeekday.Sat => DayOfWeek.Saturday,
        RustWeekday.Sun => DayOfWeek.Sunday,
        _ => DayOfWeek.Monday
    };

    public static string ToApiToken(this RustWeekday w) => w.ToString();

    public static RustWeekday ParseApiToken(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "mon" or "monday" or "mo" => RustWeekday.Mon,
        "tue" or "tuesday" or "tu" => RustWeekday.Tue,
        "wed" or "wednesday" or "we" => RustWeekday.Wed,
        "thu" or "thursday" or "th" => RustWeekday.Thu,
        "fri" or "friday" or "fr" => RustWeekday.Fri,
        "sat" or "saturday" or "sa" => RustWeekday.Sat,
        "sun" or "sunday" or "su" => RustWeekday.Sun,
        _ => RustWeekday.Mon
    };

    public static int DaysSinceMonday(this RustWeekday w) => (int)w;

    public static DateOnly StartOfWeekMonday(DateOnly date)
    {
        var diff = FromDateOnly(date).DaysSinceMonday();
        return date.AddDays(-diff);
    }
}

public sealed class RustWeekdayJsonConverter : JsonConverter<RustWeekday>
{
    public override RustWeekday Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => RustWeekdayExtensions.ParseApiToken(reader.GetString());

    public override void Write(Utf8JsonWriter writer, RustWeekday value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToApiToken());
}

public sealed class NullableRustWeekdayJsonConverter : JsonConverter<RustWeekday?>
{
    public override RustWeekday? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        return RustWeekdayExtensions.ParseApiToken(reader.GetString());
    }

    public override void Write(Utf8JsonWriter writer, RustWeekday? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteStringValue(value.Value.ToApiToken());
    }
}

/// <summary>
/// Matches Rust `CourseComponent`: "LECTURE" | "TUTORIAL" | "LAB" | "SEMINAR" | {"OTHER": "..."}.
/// </summary>
public sealed record CourseComponentValue(string Kind, string? OtherLabel = null)
{
    public static readonly CourseComponentValue Lecture = new("LECTURE");
    public static readonly CourseComponentValue Tutorial = new("TUTORIAL");
    public static readonly CourseComponentValue Lab = new("LAB");
    public static readonly CourseComponentValue Seminar = new("SEMINAR");

    public static CourseComponentValue Other(string label) => new("OTHER", label);

    public string DisplayLabel => Kind switch
    {
        "LECTURE" => "Lecture",
        "TUTORIAL" => "Tutorial",
        "LAB" => "Lab",
        "SEMINAR" => "Seminar",
        _ => string.IsNullOrWhiteSpace(OtherLabel) ? "Other" : OtherLabel!
    };

    public static CourseComponentValue FromDisplay(string label) => label.Trim().ToUpperInvariant() switch
    {
        "LECTURE" or "LEC" => Lecture,
        "TUTORIAL" or "TUT" => Tutorial,
        "LAB" or "LABORATORY" => Lab,
        "SEMINAR" or "SEM" => Seminar,
        _ => Other(label.Trim())
    };

    public static CourseComponentValue InferFromSection(string? section)
    {
        var s = section?.Trim().ToUpperInvariant() ?? string.Empty;
        if (s.StartsWith("LA", StringComparison.Ordinal) || s.StartsWith("LB", StringComparison.Ordinal))
            return Lab;
        if (s.StartsWith('T')) return Tutorial;
        if (s.StartsWith('S')) return Seminar;
        return Lecture;
    }
}

public sealed class CourseComponentJsonConverter : JsonConverter<CourseComponentValue>
{
    public override CourseComponentValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var s = reader.GetString() ?? "LECTURE";
            return s.ToUpperInvariant() switch
            {
                "LECTURE" => CourseComponentValue.Lecture,
                "TUTORIAL" => CourseComponentValue.Tutorial,
                "LAB" => CourseComponentValue.Lab,
                "SEMINAR" => CourseComponentValue.Seminar,
                _ => CourseComponentValue.Other(s)
            };
        }
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            string? otherVal = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var prop = reader.GetString();
                reader.Read();
                if (string.Equals(prop, "OTHER", StringComparison.OrdinalIgnoreCase))
                    otherVal = reader.GetString();
                else
                    reader.Skip();
            }
            return CourseComponentValue.Other(otherVal ?? "other");
        }
        throw new JsonException("Unexpected token for CourseComponent.");
    }

    public override void Write(Utf8JsonWriter writer, CourseComponentValue value, JsonSerializerOptions options)
    {
        if (value.Kind == "OTHER")
        {
            writer.WriteStartObject();
            writer.WriteString("OTHER", value.OtherLabel ?? "other");
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteStringValue(value.Kind);
        }
    }
}

/// <summary>
/// Matches Rust `RegionEndpoint`: "INTERNATIONAL" | "CHINA_MAINLAND" | "US_HOSTING" | {"CUSTOM_URL": "..."}.
/// </summary>
public sealed record RegionEndpointValue(string Kind, string? CustomUrl = null)
{
    public static readonly RegionEndpointValue International = new("INTERNATIONAL");
    public static readonly RegionEndpointValue ChinaMainland = new("CHINA_MAINLAND");
    public static readonly RegionEndpointValue UsHosting = new("US_HOSTING");
    public static RegionEndpointValue FromCustomUrl(string url) => new("CUSTOM_URL", url);
}

public sealed class RegionEndpointJsonConverter : JsonConverter<RegionEndpointValue>
{
    public override RegionEndpointValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var s = reader.GetString() ?? "INTERNATIONAL";
            return s.ToUpperInvariant() switch
            {
                "CHINA_MAINLAND" => RegionEndpointValue.ChinaMainland,
                "US_HOSTING" => RegionEndpointValue.UsHosting,
                _ => RegionEndpointValue.International
            };
        }
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            string? url = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var prop = reader.GetString();
                reader.Read();
                if (string.Equals(prop, "CUSTOM_URL", StringComparison.OrdinalIgnoreCase))
                    url = reader.GetString();
                else
                    reader.Skip();
            }
            return RegionEndpointValue.FromCustomUrl(url ?? string.Empty);
        }
        throw new JsonException("Unexpected token for RegionEndpoint.");
    }

    public override void Write(Utf8JsonWriter writer, RegionEndpointValue value, JsonSerializerOptions options)
    {
        if (value.Kind == "CUSTOM_URL")
        {
            writer.WriteStartObject();
            writer.WriteString("CUSTOM_URL", value.CustomUrl ?? string.Empty);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteStringValue(value.Kind);
        }
    }
}

public sealed record WeekRangeTuple(int StartWeek, int EndWeek);

public sealed class NullableWeekRangeTupleConverter : JsonConverter<WeekRangeTuple?>
{
    public override WeekRangeTuple? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("Expected [start, end] array.");
        reader.Read();
        var s = reader.GetInt32();
        reader.Read();
        var e = reader.GetInt32();
        reader.Read(); // EndArray
        return new WeekRangeTuple(s, e);
    }

    public override void Write(Utf8JsonWriter writer, WeekRangeTuple? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartArray();
        writer.WriteNumberValue(value.StartWeek);
        writer.WriteNumberValue(value.EndWeek);
        writer.WriteEndArray();
    }
}

public sealed record DateBoundsTuple(DateOnly StartDate, DateOnly EndDate);

public sealed class DateBoundsTupleConverter : JsonConverter<DateBoundsTuple>
{
    public override DateBoundsTuple Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("Expected [start_date, end_date] array.");
        reader.Read();
        var s = DateOnly.ParseExact(reader.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        reader.Read();
        var e = DateOnly.ParseExact(reader.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        reader.Read(); // EndArray
        return new DateBoundsTuple(s, e);
    }

    public override void Write(Utf8JsonWriter writer, DateBoundsTuple value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        writer.WriteStringValue(value.StartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        writer.WriteStringValue(value.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        writer.WriteEndArray();
    }
}

public static class DaemonJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var opts = new JsonSerializerOptions
        {
            // serde_json::Value may sort "count", "interval" or "override_*" ahead of "type".
            AllowOutOfOrderMetadataProperties = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never
        };
        opts.Converters.Add(new DateOnlyJsonConverter());
        opts.Converters.Add(new NullableDateOnlyJsonConverter());
        opts.Converters.Add(new TimeOnlyJsonConverter());
        opts.Converters.Add(new NullableTimeOnlyJsonConverter());
        opts.Converters.Add(new RustWeekdayJsonConverter());
        opts.Converters.Add(new NullableRustWeekdayJsonConverter());
        opts.Converters.Add(new CourseComponentJsonConverter());
        opts.Converters.Add(new RegionEndpointJsonConverter());
        opts.Converters.Add(new NullableWeekRangeTupleConverter());
        opts.Converters.Add(new DateBoundsTupleConverter());
        opts.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper));
        return opts;
    }
}
