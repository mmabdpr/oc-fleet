using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace OcFleet.Core;

public enum TaskStatus
{
    Backlog,
    Ready,
    Doing,
    Review,
    Done,
    Blocked,
    Cancelled,
}

public enum TaskSize
{
    Xs,
    S,
    M,
    L,
}

public enum TaskRisk
{
    Trivial,
    Standard,
    Risky,
}

public enum ReviewVerdict
{
    Approve,
    ApproveWithNotes,
    Block,
    Insufficient,
}

public enum VerificationStatus
{
    Pass,
    Fail,
}

public static partial class FleetValues
{
    public const int CommitSubjectWidth = 100;

    private static readonly string[] IssuePrefixes = ["gh-", "gl-", "github-", "gitlab-"];

    [GeneratedRegex(@"^\s*(?:task|board|fleet|t)-\d+\s*[:：\-–—]\s*", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex TaskPrefix();

    [GeneratedRegex(@"\b(?:task|board|fleet|t)-\d+\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex TaskId();

    [GeneratedRegex(@"^(?:feat|fix|docs|style|refactor|perf|test|build|ci|chore|revert)(?:\([^)]+\))?!?:\s+\S", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Conventional();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRun();

    [GeneratedRegex(@"\s+(?:for|to|with|of|in|on|at|by)\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex TrailingPreposition();

    public static string ToDb(this TaskStatus value) => value switch
    {
        TaskStatus.Backlog => "backlog",
        TaskStatus.Ready => "ready",
        TaskStatus.Doing => "doing",
        TaskStatus.Review => "review",
        TaskStatus.Done => "done",
        TaskStatus.Blocked => "blocked",
        TaskStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static string ToDb(this TaskSize value) => value switch
    {
        TaskSize.Xs => "XS",
        TaskSize.S => "S",
        TaskSize.M => "M",
        TaskSize.L => "L",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static string ToDb(this TaskRisk value) => value switch
    {
        TaskRisk.Trivial => "trivial",
        TaskRisk.Standard => "standard",
        TaskRisk.Risky => "risky",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static string ToDb(this ReviewVerdict value) => value switch
    {
        ReviewVerdict.Approve => "APPROVE",
        ReviewVerdict.ApproveWithNotes => "APPROVE_WITH_NOTES",
        ReviewVerdict.Block => "BLOCK",
        ReviewVerdict.Insufficient => "INSUFFICIENT",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static string ToDb(this VerificationStatus value) => value switch
    {
        VerificationStatus.Pass => "PASS",
        VerificationStatus.Fail => "FAIL",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static TaskStatus ParseStatus(string value) => value switch
    {
        "backlog" => TaskStatus.Backlog,
        "ready" => TaskStatus.Ready,
        "doing" => TaskStatus.Doing,
        "review" => TaskStatus.Review,
        "done" => TaskStatus.Done,
        "blocked" => TaskStatus.Blocked,
        "cancelled" => TaskStatus.Cancelled,
        _ => throw new FleetException($"unknown task status {value}", "invalid_task"),
    };

    public static TaskSize ParseSize(string value) => value.ToUpperInvariant() switch
    {
        "XS" => TaskSize.Xs,
        "S" => TaskSize.S,
        "M" => TaskSize.M,
        "L" => TaskSize.L,
        _ => throw new FleetException("size must be one of XS, S, M, L", "invalid_task"),
    };

    public static TaskRisk ParseRisk(string value) => value.ToLowerInvariant() switch
    {
        "trivial" => TaskRisk.Trivial,
        "standard" => TaskRisk.Standard,
        "risky" => TaskRisk.Risky,
        _ => throw new FleetException("risk must be trivial, standard, or risky", "invalid_task"),
    };

    public static ReviewVerdict ParseVerdict(string value)
    {
        var normalized = value.Trim().ToUpperInvariant().Replace(' ', '_');
        return normalized switch
        {
            "APPROVE" => ReviewVerdict.Approve,
            "APPROVE_WITH_NOTES" => ReviewVerdict.ApproveWithNotes,
            "BLOCK" => ReviewVerdict.Block,
            "INSUFFICIENT" => ReviewVerdict.Insufficient,
            _ => throw new FleetException(
                "verdict must be APPROVE, APPROVE_WITH_NOTES, BLOCK, or INSUFFICIENT",
                "invalid_verdict"),
        };
    }

    public static VerificationStatus ParseVerification(string value) =>
        value.Trim().ToUpperInvariant() switch
        {
            "PASS" => VerificationStatus.Pass,
            "FAIL" => VerificationStatus.Fail,
            _ => throw new FleetException("verification status must be PASS or FAIL", "invalid_verdict"),
        };

    public static bool IsApproving(this ReviewVerdict value) =>
        value is ReviewVerdict.Approve or ReviewVerdict.ApproveWithNotes;

    /// <summary>Tag applied to a blocked task that is waiting on a user decision.</summary>
    public const string NeedsUserDecisionTag = "needs-user-decision";

    private static readonly string[] UserDecisionPhrases =
    [
        "user decision",
        "decision from the user",
    ];

    /// <summary>
    /// True when a block reason asks for a decision from the user. Matching is
    /// a narrow, case-insensitive phrase list so internal reasons such as
    /// merge conflicts or retry limits never match.
    /// </summary>
    public static bool AsksForUserDecision(string? reason) =>
        !string.IsNullOrWhiteSpace(reason)
        && Array.Exists(UserDecisionPhrases, phrase => reason.Contains(phrase, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Adds <see cref="NeedsUserDecisionTag"/> once, keeping existing tags. At
    /// <see cref="MaxTagsPerTask"/> tags the list is returned unchanged rather
    /// than failing the block.
    /// </summary>
    public static IReadOnlyList<string> WithNeedsUserDecisionTag(IReadOnlyList<string> tags) =>
        tags.Contains(NeedsUserDecisionTag, StringComparer.Ordinal) || tags.Count >= MaxTagsPerTask
            ? tags
            : [.. tags, NeedsUserDecisionTag];

    /// <summary>Removes only <see cref="NeedsUserDecisionTag"/>, keeping other tags.</summary>
    public static IReadOnlyList<string> WithoutNeedsUserDecisionTag(IReadOnlyList<string> tags) =>
        [.. tags.Where(static tag => !string.Equals(tag, NeedsUserDecisionTag, StringComparison.Ordinal))];

    /// <summary>Longest accepted tag, in characters, after trimming.</summary>
    public const int MaxTagLength = 64;

    /// <summary>Most tags one task may carry.</summary>
    public const int MaxTagsPerTask = 32;

    /// <summary>
    /// Normalizes one tag: trim, invariant lowercase. A tag must be 1 to
    /// <see cref="MaxTagLength"/> characters with no whitespace, control
    /// characters, or commas, so the same text always matches the same tag.
    /// </summary>
    public static string NormalizeTag(string? value)
    {
        var tag = value?.Trim().ToLowerInvariant() ?? string.Empty;
        if (tag.Length == 0)
        {
            throw new FleetException("tag must not be blank", "invalid_params");
        }

        if (tag.Length > MaxTagLength
            || tag.Any(static character => char.IsWhiteSpace(character) || char.IsControl(character) || character == ','))
        {
            throw new FleetException(
                $"tag \"{tag}\" must be at most {MaxTagLength} characters with no whitespace, control characters, or commas",
                "invalid_params");
        }

        return tag;
    }

    /// <summary>
    /// Normalizes a tag list: each tag is normalized, duplicates are dropped by
    /// ordinal comparison, and first-seen order is kept. Any blank or malformed
    /// tag rejects the whole list so nothing is partially applied.
    /// </summary>
    public static IReadOnlyList<string> NormalizeTags(IEnumerable<string?> values)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var value in values)
        {
            var tag = NormalizeTag(value);
            if (seen.Add(tag))
            {
                result.Add(tag);
            }
        }

        if (result.Count > MaxTagsPerTask)
        {
            throw new FleetException($"a task may have at most {MaxTagsPerTask} tags", "invalid_params");
        }

        return result;
    }

    public static IReadOnlyList<string> NormalizeTouches(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var parts = value.Split(
            [',', ' ', '\t', '\n', '\r'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return NormalizeTouches(parts);
    }

    public static IReadOnlyList<string> NormalizeTouches(IEnumerable<string>? values)
    {
        if (values is null)
        {
            return [];
        }

        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            foreach (var part in value.Split(
                         [',', ' ', '\t', '\n', '\r'],
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var clean = StripTouchPrefix(part);
                if (clean.Length > 0)
                {
                    result.Add(clean);
                }
            }
        }

        return [.. result];
    }

    /// <summary>
    /// Conservative ownership overlap check. False negatives are safer than two
    /// workers editing the same file, so this deliberately serializes often.
    /// </summary>
    public static bool TouchesOverlap(IEnumerable<string> left, IEnumerable<string> right)
    {
        IReadOnlyCollection<string> rightValues = right as IReadOnlyCollection<string> ?? right.ToArray();
        foreach (var leftValue in left)
        {
            var a = CleanTouch(leftValue);
            if (a.Length == 0)
            {
                continue;
            }

            foreach (var rightValue in rightValues)
            {
                var b = CleanTouch(rightValue);
                if (b.Length == 0)
                {
                    continue;
                }

                if (OverlapsCleaned(a, b))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool OverlapsCleaned(string a, string b)
    {
        var aBase = BaseTouch(a);
        var bBase = BaseTouch(b);
        if (aBase.Length == 0 || bBase.Length == 0)
        {
            return false;
        }

        return DirectlyOverlaps(a, b, aBase, bBase) || WildcardOverlaps(a, b, aBase, bBase);
    }

    private static bool DirectlyOverlaps(string a, string b, string aBase, string bBase) =>
        string.Equals(aBase, bBase, StringComparison.Ordinal)
        || IsUnder(aBase, bBase)
        || IsUnder(bBase, aBase)
        || GlobMatch(a, b)
        || GlobMatch(b, a);

    private static bool WildcardOverlaps(string a, string b, string aBase, string bBase) =>
        (HasWildcard(aBase) || HasWildcard(bBase))
        && (GlobMatch(a, b.TrimEnd('/') + "/**") || GlobMatch(b, a.TrimEnd('/') + "/**"));

    /// <summary>
    /// Remove a leading board task prefix such as <c>T-0012:</c> from a title
    /// before any other sanitization runs, so the prefix is stripped rather
    /// than redacted into the public text.
    /// </summary>
    internal static string StripTaskPrefix(string? title) =>
        TaskPrefix().Replace((title ?? string.Empty).Trim(), string.Empty);

    /// <summary>
    /// Product commit subjects are Conventional Commits. Task identifiers and
    /// leading task prefixes are stripped; descriptive product words such as
    /// board, fleet, worktree, and kanban are preserved.
    /// </summary>
    public static string CommitSubject(string title)
    {
        var text = StripTaskPrefix(title);
        text = TaskId().Replace(text, string.Empty);
        text = WhitespaceRun().Replace(text, " ").Trim(' ', '-', ':');
        text = TrailingPreposition()
            .Replace(text, string.Empty)
            .Trim(' ', '-', ':');
        if (text.Length == 0)
        {
            text = "update repository";
        }

        if (!Conventional().IsMatch(text))
        {
            text = "chore: " + text;
        }

        return Shorten(text, CommitSubjectWidth);
    }

    /// <summary>
    /// A Conventional Commit subject that carries the linked GitHub/GitLab
    /// issue reference at the end. The reference is the remote issue number,
    /// never a fleet task identifier.
    /// </summary>
    public static string CommitMessage(string title, string? reference)
    {
        var subject = CommitSubject(title);
        var normalized = NormalizeCommitReference(reference);
        if (normalized is null || EndsWithCommitReference(subject, normalized))
        {
            return subject;
        }

        var suffix = $" ({normalized})";
        var available = Math.Max(1, CommitSubjectWidth - suffix.Length);
        var shortened = Shorten(subject, available).TrimEnd(' ', '-', ':');
        return shortened + suffix;
    }

    public static string Shorten(string text, int width)
    {
        var trimmed = text.Trim();
        if (trimmed.Length <= width && IsSimpleSingleSpaced(trimmed))
        {
            return trimmed;
        }

        var collapsed = string.Join(' ', trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= width ? collapsed : $"{collapsed.AsSpan(0, Math.Max(0, width - 1))}…";
    }

    private static string? NormalizeCommitReference(string? reference)
    {
        var text = reference?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 32 || text.Any(char.IsWhiteSpace))
        {
            return null;
        }

        if (text.All(char.IsAsciiDigit))
        {
            return "#" + text;
        }

        if (IsHashOrBangReference(text))
        {
            return text;
        }

        return HasPrefixedIssueNumber(text) ? text : null;
    }

    private static bool IsHashOrBangReference(string text) =>
        (text[0] is '#' or '!') && text[1..].Length > 0 && text[1..].All(char.IsAsciiDigit);

    private static bool HasPrefixedIssueNumber(string text) =>
        Array.Exists(IssuePrefixes, prefix =>
            text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && text[prefix.Length..].Length > 0
            && text[prefix.Length..].All(char.IsAsciiDigit));

    private static bool EndsWithCommitReference(string subject, string reference) =>
        subject.EndsWith(reference, StringComparison.OrdinalIgnoreCase)
        || subject.EndsWith($"({reference})", StringComparison.OrdinalIgnoreCase)
        || subject.EndsWith($"Refs {reference}", StringComparison.OrdinalIgnoreCase);

    private static bool IsSimpleSingleSpaced(string value)
    {
        var previous = false;
        foreach (var character in value)
        {
            if (!char.IsWhiteSpace(character))
            {
                previous = false;
                continue;
            }

            if (character != ' ' || previous)
            {
                return false;
            }

            previous = true;
        }

        return true;
    }

    private static string CleanTouch(string value)
    {
        var clean = StripTouchPrefix(value);
        while (clean.EndsWith('/', StringComparison.Ordinal))
        {
            clean = clean[..^1];
        }

        return clean;
    }

    /// <summary>
    /// Removes leading slashes and explicit current-directory (<c>./</c>)
    /// prefixes, and maps a bare <c>.</c> to empty. Dots that belong to a
    /// name, such as <c>.github</c>, are preserved.
    /// </summary>
    private static string StripTouchPrefix(string value)
    {
        var clean = value.Trim();
        while (clean.Length > 0)
        {
            if (clean[0] == '/')
            {
                clean = clean[1..];
            }
            else if (clean.StartsWith("./", StringComparison.Ordinal))
            {
                clean = clean[2..];
            }
            else
            {
                break;
            }
        }

        return clean == "." ? string.Empty : clean;
    }

    private static string BaseTouch(string value) => value.EndsWith("/**", StringComparison.Ordinal)
        ? value[..^3]
        : value.TrimEnd('*').TrimEnd('/');

    private static bool IsUnder(string value, string parent) =>
        value.Length > parent.Length
        && value[parent.Length] == '/'
        && value.AsSpan(0, parent.Length).SequenceEqual(parent.AsSpan());

    private static bool HasWildcard(string value) =>
        value.AsSpan().Contains('*') || value.AsSpan().Contains('?');

    private static bool GlobMatch(string value, string pattern) =>
        GlobMatch(value.AsSpan(), pattern.AsSpan());

    private static bool GlobMatch(ReadOnlySpan<char> value, ReadOnlySpan<char> pattern)
    {
        var valueIndex = 0;
        var patternIndex = 0;
        var starIndex = -1;
        var retryIndex = 0;
        while (valueIndex < value.Length)
        {
            if (patternIndex < pattern.Length
                && (pattern[patternIndex] == '?' || pattern[patternIndex] == value[valueIndex]))
            {
                valueIndex++;
                patternIndex++;
                continue;
            }

            if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                starIndex = patternIndex++;
                retryIndex = valueIndex;
                continue;
            }

            if (starIndex < 0)
            {
                return false;
            }

            patternIndex = starIndex + 1;
            valueIndex = ++retryIndex;
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
        {
            patternIndex++;
        }

        return patternIndex == pattern.Length;
    }
}

/// <summary>
/// The single clock port. Core reads wall time and sleeps through this
/// abstraction; the real adapter is wired once at each composition root.
/// </summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }

    void Sleep(TimeSpan duration);
}

public static class FleetTime
{
    public static string Format(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static DateTimeOffset? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out DateTimeOffset parsed)
            ? parsed
            : null;
    }
}

public static class FleetJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();
    public static JsonSerializerOptions ConfigOptions { get; } = CreateConfigOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            WriteIndented = true,
            Converters =
            {
                new TaskStatusJsonConverter(),
                new TaskSizeJsonConverter(),
                new TaskRiskJsonConverter(),
                new ReviewVerdictJsonConverter(),
                new VerificationStatusJsonConverter(),
            },
        };
        return options;
    }

    private static JsonSerializerOptions CreateConfigOptions()
    {
        var options = new JsonSerializerOptions(Options)
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        return options;
    }
}

public sealed class TaskStatusJsonConverter : JsonConverter<TaskStatus>
{
    public override TaskStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        FleetValues.ParseStatus(reader.GetString() ?? string.Empty);

    public override void Write(Utf8JsonWriter writer, TaskStatus value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToDb());
}

public sealed class TaskSizeJsonConverter : JsonConverter<TaskSize>
{
    public override TaskSize Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        FleetValues.ParseSize(reader.GetString() ?? string.Empty);

    public override void Write(Utf8JsonWriter writer, TaskSize value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToDb());
}

public sealed class TaskRiskJsonConverter : JsonConverter<TaskRisk>
{
    public override TaskRisk Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        FleetValues.ParseRisk(reader.GetString() ?? string.Empty);

    public override void Write(Utf8JsonWriter writer, TaskRisk value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToDb());
}

public sealed class ReviewVerdictJsonConverter : JsonConverter<ReviewVerdict>
{
    public override ReviewVerdict Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        FleetValues.ParseVerdict(reader.GetString() ?? string.Empty);

    public override void Write(Utf8JsonWriter writer, ReviewVerdict value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToDb());
}

public sealed class VerificationStatusJsonConverter : JsonConverter<VerificationStatus>
{
    public override VerificationStatus Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options) =>
        FleetValues.ParseVerification(reader.GetString() ?? string.Empty);

    public override void Write(
        Utf8JsonWriter writer,
        VerificationStatus value,
        JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToDb());
}
