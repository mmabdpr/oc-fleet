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
                return JsonSerializer.Deserialize<PeakHourPauseConfig>(ref reader, options)!;
            default:
                throw new JsonException("peak_hour_auto_pause must be true, false, or an object");
        }
    }

    public override void Write(
        Utf8JsonWriter writer,
        PeakHourPauseConfig value,
        JsonSerializerOptions options)
    {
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

    public string Reason() => Active
        ? string.Create(
            CultureInfo.InvariantCulture,
            $"peak hours ({Window} UTC); auto-ticks resume at {ResumesAt:HH:mm} UTC")
        : "outside peak hours";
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
        if (!config.Enabled)
        {
            return Disabled;
        }

        var days = ParseDays(config.Days, path);
        var windows = ParseWindows(config.Windows, path);
        return new PeakHourSchedule(true, days, windows);
    }

    public PeakHourDecision Evaluate(DateTimeOffset instant)
    {
        if (!_enabled)
        {
            return PeakHourDecision.Inactive;
        }

        var utc = instant.ToUniversalTime();
        if (!_days.Contains(utc.DayOfWeek))
        {
            return PeakHourDecision.Inactive;
        }

        var minute = (utc.Hour * 60) + utc.Minute;
        foreach (var (start, end) in _windows)
        {
            if (minute >= start && minute < end)
            {
                var resumes = new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero)
                    .AddMinutes(end);
                return new PeakHourDecision(true, $"{Format(start)}-{Format(end)}", resumes);
            }
        }

        return PeakHourDecision.Inactive;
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
        foreach (var window in windows)
        {
            var (rawStart, rawEnd) = window is null ? (null, null) : (window.Start, window.End);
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

        return result;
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
