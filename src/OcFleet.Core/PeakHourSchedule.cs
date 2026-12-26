using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OcFleet.Core;

/// <summary>
/// One configured peak-hour window as written in the fleet config. Times are
/// UTC wall-clock <c>HH:mm</c> values; the window is half-open
/// (<c>start</c> inclusive, <c>end</c> exclusive) and must not cross midnight.
/// <c>24:00</c> is accepted as an end value meaning the end of the UTC day.
/// </summary>
public sealed class PeakWindowConfig
{
    public string? Start { get; set; }
    public string? End { get; set; }
}

/// <summary>
/// The <c>peak_hour_auto_pause</c> fleet config option. It is opt-in: a
/// missing option or <c>false</c> keeps automatic ticks running at all times.
/// <c>true</c> enables the default UTC schedule (Monday-Friday,
/// 01:00-04:00 and 06:00-10:00); an object may also set <c>days</c> and
/// <c>windows</c>.
/// </summary>
public sealed class PeakHourPauseConfig
{
    public bool Enabled { get; set; }

    /// <summary>UTC weekday names (for example <c>mon</c>); null means Monday-Friday.</summary>
    public List<string>? Days { get; set; }

    /// <summary>UTC windows; null means the default 01:00-04:00 and 06:00-10:00.</summary>
    public List<PeakWindowConfig>? Windows { get; set; }

    /// <summary>
    /// Set when the option could not be read (wrong JSON shape). It is kept out
    /// of config loading so a bad peak-hour setting never blocks board open or
    /// tick admission; the schedule build reports it instead.
    /// </summary>
    [JsonIgnore]
    public string? ShapeError { get; set; }

    /// <summary>
    /// The original JSON text of a value that could not be read. Saving the
    /// config writes it back verbatim so a rejected setting is never rewritten
    /// as an enabled schedule. It is read-only and set only by <see cref="Malformed"/>
    /// from a value the parser produced, so callers cannot supply text that is
    /// emitted without validation.
    /// </summary>
    [JsonIgnore]
    public string? RawJson { get; private init; }

    /// <summary>Build the placeholder for a value the parser rejected, keeping its original text.</summary>
    public static PeakHourPauseConfig Malformed(string detail, JsonElement raw) =>
        new() { Enabled = true, ShapeError = detail, RawJson = raw.GetRawText() };
}

/// <summary>
/// Reads <c>peak_hour_auto_pause</c> as a boolean shorthand or a full object,
/// and writes the shorthand back when no custom schedule is set.
/// </summary>
public sealed class PeakHourPauseConfigConverter : JsonConverter<PeakHourPauseConfig>
{
    public override PeakHourPauseConfig Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.True:
                return new PeakHourPauseConfig { Enabled = true };
            case JsonTokenType.False:
                return new PeakHourPauseConfig();
            case JsonTokenType.StartObject:
                var element = JsonElement.ParseValue(ref reader);
                try
                {
                    return element.Deserialize<PeakHourPauseConfig>(options)!;
                }
                catch (JsonException exception)
                {
                    return PeakHourPauseConfig.Malformed($"has an invalid shape: {exception.Message}", element);
                }

            default:
                return PeakHourPauseConfig.Malformed("must be true, false, or an object", JsonElement.ParseValue(ref reader));
        }
    }

    public override void Write(
        Utf8JsonWriter writer,
        PeakHourPauseConfig value,
        JsonSerializerOptions options)
    {
        if (value.ShapeError is not null)
        {
            // A rejected setting is preserved, never rewritten as enabled. The text
            // came from the loader, which accepts syntax strict JSON rejects (for
            // example trailing commas), so it is emitted without revalidation. Without
            // the original text, null is written: it reads back as disabled
            // and is never mistaken for the enabled default schedule.
            if (value.RawJson is { } raw)
            {
                writer.WriteRawValue(raw, skipInputValidation: true);
            }
            else
            {
                writer.WriteNullValue();
            }

            return;
        }

        if (value.Days is null && value.Windows is null)
        {
            writer.WriteBooleanValue(value.Enabled);
            return;
        }

        JsonSerializer.Serialize(writer, value, options);
    }
}

/// <summary>The result of evaluating the peak-hour schedule at one instant.</summary>
/// <param name="Active">Whether the instant is inside a peak window.</param>
/// <param name="Window">The active window as <c>HH:mm-HH:mm</c> (UTC), or null.</param>
/// <param name="ResumesAt">The UTC instant the active window ends, or null.</param>
public sealed record PeakHourDecision(bool Active, string? Window, DateTimeOffset? ResumesAt)
{
    public static PeakHourDecision Inactive { get; } = new(false, null, null);

    public string Reason()
    {
        if (!Active)
        {
            return "outside peak hours";
        }

        if (ResumesAt is { } resumes)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"peak hours ({Window} UTC); auto-ticks resume at {resumes:HH:mm} UTC");
        }

        return $"peak hours ({Window} UTC); the schedule never resumes while it covers every day";
    }
}

/// <summary>
/// Pure peak-hour schedule. It evaluates a UTC instant against weekday and
/// time-of-day windows; it reads no clock, local time zone, or daylight-saving
/// rule, so the same instant always yields the same answer on every host.
/// </summary>
public sealed class PeakHourSchedule
{
    private const int MinutesPerDay = 24 * 60;

    private static readonly string[] DayNames = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

    private readonly bool _enabled;
    private readonly HashSet<DayOfWeek> _days;
    private readonly IReadOnlyList<(int Start, int End)> _windows;

    private PeakHourSchedule(
        bool enabled,
        HashSet<DayOfWeek> days,
        IReadOnlyList<(int Start, int End)> windows)
    {
        _enabled = enabled;
        _days = days;
        _windows = windows;
    }

    /// <summary>A schedule that never pauses.</summary>
    public static PeakHourSchedule Disabled { get; } = new(false, [], []);

    /// <summary>
    /// Validate a config value and build the schedule. A disabled option is not
    /// inspected beyond its syntax so a rollback never fails on a stale schedule.
    /// </summary>
    public static PeakHourSchedule FromConfig(PeakHourPauseConfig config, string path)
    {
        if (config.ShapeError is { } shape)
        {
            throw Invalid(path, shape);
        }

        if (!config.Enabled)
        {
            return Disabled;
        }

        HashSet<DayOfWeek> days = ParseDays(config.Days, path);
        List<(int Start, int End)> windows = ParseWindows(config.Windows, path);
        return new PeakHourSchedule(true, days, windows);
    }

    public PeakHourDecision Evaluate(DateTimeOffset instant)
    {
        if (!_enabled)
        {
            return PeakHourDecision.Inactive;
        }

        DateTimeOffset utc = instant.ToUniversalTime();
        if (!_days.Contains(utc.DayOfWeek))
        {
            return PeakHourDecision.Inactive;
        }

        var minute = (utc.Hour * 60) + utc.Minute;
        if (!TryFindWindow(minute, out (int Start, int End) window))
        {
            return PeakHourDecision.Inactive;
        }

        var dayStart = new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero);
        return new PeakHourDecision(
            true,
            $"{Format(window.Start)}-{Format(window.End)}",
            ResumeInstant(dayStart, window.End));
    }

    private bool TryFindWindow(int minute, out (int Start, int End) found)
    {
        foreach ((int Start, int End) window in _windows)
        {
            if (minute >= window.Start && minute < window.End)
            {
                found = window;
                return true;
            }
        }

        found = default;
        return false;
    }

    /// <summary>
    /// The first instant at or after the window end that is not paused. A window
    /// that ends at 24:00 continues when the next UTC day is also a peak day
    /// whose first window starts at 00:00; null when every day is continuously
    /// paused, so no resume is ever promised that would still be paused.
    /// </summary>
    private DateTimeOffset? ResumeInstant(DateTimeOffset dayStart, int end)
    {
        for (var day = 0; day < 7 && end == MinutesPerDay; day++)
        {
            dayStart = dayStart.AddDays(1);
            end = _days.Contains(dayStart.DayOfWeek) && TryFindWindow(0, out (int Start, int End) next) ? next.End : 0;
        }

        return end == MinutesPerDay ? null : dayStart.AddMinutes(end);
    }

    private static HashSet<DayOfWeek> ParseDays(List<string>? days, string path)
    {
        if (days is null)
        {
            return
            [
                DayOfWeek.Monday,
                DayOfWeek.Tuesday,
                DayOfWeek.Wednesday,
                DayOfWeek.Thursday,
                DayOfWeek.Friday,
            ];
        }

        if (days.Count == 0)
        {
            throw Invalid(path, "days must list at least one weekday");
        }

        var result = new HashSet<DayOfWeek>();
        foreach (var name in days)
        {
            var index = Array.IndexOf(DayNames, (name ?? string.Empty).Trim().ToLowerInvariant());
            if (index < 0)
            {
                throw Invalid(path, $"day '{name}' must be one of {string.Join(", ", DayNames)}");
            }

            if (!result.Add((DayOfWeek)index))
            {
                throw Invalid(path, $"day '{name}' is listed more than once");
            }
        }

        return result;
    }

    private static List<(int Start, int End)> ParseWindows(List<PeakWindowConfig>? windows, string path)
    {
        if (windows is null)
        {
            return [(60, 240), (360, 600)];
        }

        if (windows.Count == 0)
        {
            throw Invalid(path, "windows must list at least one window");
        }

        var result = new List<(int Start, int End)>();
        foreach (PeakWindowConfig window in windows)
        {
            (var rawStart, var rawEnd) = window is null ? (null, null) : (window.Start, window.End);
            var start = ParseMinute(rawStart, "start", path);
            var end = ParseMinute(rawEnd, "end", path);
            if (start >= MinutesPerDay)
            {
                throw Invalid(path, "window start must be before 24:00");
            }

            if (end <= start)
            {
                throw Invalid(
                    path,
                    $"window {Format(start)}-{Format(end)} must end after it starts; windows cannot cross midnight");
            }

            result.Add((start, end));
        }

        return Merge(result);
    }

    /// <summary>
    /// Sort the windows and join overlapping or touching ones so a window end is
    /// always an instant the schedule is actually not paused.
    /// </summary>
    private static List<(int Start, int End)> Merge(List<(int Start, int End)> windows)
    {
        windows.Sort();
        var merged = new List<(int Start, int End)> { windows[0] };
        foreach ((var start, var end) in windows.Skip(1))
        {
            (int Start, int End) last = merged[^1];
            if (start <= last.End)
            {
                merged[^1] = (last.Start, Math.Max(last.End, end));
            }
            else
            {
                merged.Add((start, end));
            }
        }

        return merged;
    }

    private static int ParseMinute(string? value, string field, string path)
    {
        if (value is { Length: 5 } && value[2] == ':'
            && int.TryParse(value.AsSpan(0, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hour)
            && int.TryParse(value.AsSpan(3, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minute)
            && minute < 60
            && (hour < 24 || (hour == 24 && minute == 0)))
        {
            return (hour * 60) + minute;
        }

        throw Invalid(path, $"window {field} '{value}' must be a UTC HH:mm time between 00:00 and 24:00");
    }

    private static string Format(int minute) =>
        string.Create(CultureInfo.InvariantCulture, $"{minute / 60:00}:{minute % 60:00}");

    private static FleetException Invalid(string path, string detail) =>
        new($"invalid fleet config {path}: peak_hour_auto_pause {detail}", "invalid_config");
}
