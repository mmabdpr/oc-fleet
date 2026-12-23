using System.Text.RegularExpressions;

namespace OcFleet.Core;

/// <summary>
/// Tunable settings for the public delivery-body gate. Every project gets the
/// built-in behavior with no configuration; the lists let a project replace
/// the default patterns and <see cref="Enabled"/> turns the gate off.
/// </summary>
public sealed class DeliveryBodyConfig
{
    /// <summary>When false, every body is accepted.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Case-insensitive regular expressions; a body matching any of them is a
    /// placeholder. Empty or fully malformed lists use the built-in defaults.
    /// </summary>
    public List<string> PlaceholderPatterns { get; set; } = [];

    /// <summary>
    /// Case-insensitive regular expressions matched against one list entry or
    /// inline token; a match means the text is a file path, not prose. Empty
    /// or fully malformed lists use the built-in defaults.
    /// </summary>
    public List<string> PathPatterns { get; set; } = [];

    /// <summary>
    /// Minimum number of prose characters, excluding headings, path entries,
    /// and the verification and risk sections, that a body must carry.
    /// </summary>
    public int MinProseChars { get; set; } = 80;
}

/// <summary>Outcome of validating a public delivery body.</summary>
public readonly record struct DeliveryBodyVerdict(bool Ok, string Reason);

/// <summary>
/// Pure query that decides whether a pull/merge request or squash-commit body
/// explains the change. A body that is empty, a placeholder, or only a list of
/// file paths under generic headings adds nothing the diff does not show, so
/// it is rejected with an actionable reason.
/// </summary>
public static class DeliveryBodyPolicy
{
    private const string Guidance =
        "explain why the change was made, what it does in behavior terms, "
        + "and its limits or trade-offs";

    private static readonly string[] DefaultPlaceholders =
    [
        @"see (the )?(pull|merge) request",
        @"^\W*(tbd|todo|n/?a|none|wip)\W*$",
        @"no description (provided|given)",
        @"lorem ipsum",
    ];

    private static readonly string[] DefaultPaths =
    [
        @"^\S*[/\\]\S*$",
        @"^\S+\.[a-z0-9]{1,8}$",
    ];

    private static readonly Regex Heading = new(
        @"^#{1,6}\s*(?<title>.*?)\s*#*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Bullet = new(
        @"^(?:[-*+]|\d+[.)])\s+",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Boilerplate = new(
        @"^(verification|risk)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Validate <paramref name="body"/> against the configured policy. Lines
    /// that merely repeat one of <paramref name="titles"/> (ignoring case and
    /// whitespace) are not explanation: the subject already says that.
    /// </summary>
    public static DeliveryBodyVerdict Validate(
        string? body,
        DeliveryBodyConfig? options = null,
        IEnumerable<string?>? titles = null)
    {
        options ??= new DeliveryBodyConfig();
        if (!options.Enabled)
        {
            return new DeliveryBodyVerdict(true, string.Empty);
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return Reject("body is empty");
        }

        var placeholders = Compile(options.PlaceholderPatterns, DefaultPlaceholders, RegexOptions.Multiline);
        if (placeholders.Any(pattern => pattern.IsMatch(body)))
        {
            return Reject("body is a placeholder");
        }

        var paths = Compile(options.PathPatterns, DefaultPaths, RegexOptions.None);
        var echoes = (titles ?? [])
            .Select(Normalize)
            .Where(title => title.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        var (prose, pathEntries) = Measure(body, paths, echoes);
        if (prose >= options.MinProseChars)
        {
            return new DeliveryBodyVerdict(true, string.Empty);
        }

        return Reject(pathEntries > 0 && prose == 0
            ? "body is a file list"
            : "body has too little explanation");
    }

    private static DeliveryBodyVerdict Reject(string problem) =>
        new(false, $"{problem}; {Guidance}. Do not list changed files: the diff already shows them.");

    private static Regex[] Compile(
        IEnumerable<string> custom,
        string[] defaults,
        RegexOptions extra)
    {
        var options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | extra;
        var compiled = custom
            .Select(pattern => TryCompile(pattern, options))
            .OfType<Regex>()
            .ToArray();
        return compiled.Length > 0
            ? compiled
            : [.. defaults.Select(pattern => new Regex(pattern, options))];
    }

    private static Regex? TryCompile(string pattern, RegexOptions options)
    {
        try
        {
            return new Regex(pattern, options, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string Normalize(string? text) =>
        string.Join(
            ' ',
            (text ?? string.Empty)
                .Replace("`", string.Empty, StringComparison.Ordinal)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant();

    private static (int Prose, int PathEntries) Measure(
        string body,
        Regex[] paths,
        HashSet<string> echoes)
    {
        var prose = 0;
        var pathEntries = 0;
        var skipping = false;
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.Trim();
            var heading = Heading.Match(line);
            if (heading.Success)
            {
                skipping = Boilerplate.IsMatch(heading.Groups["title"].Value);
                continue;
            }

            line = Bullet.Replace(line, string.Empty).Replace("`", string.Empty, StringComparison.Ordinal);
            if (skipping || line.Length == 0 || echoes.Contains(Normalize(line)))
            {
                continue;
            }

            if (paths.Any(pattern => pattern.IsMatch(line)))
            {
                pathEntries++;
                continue;
            }

            prose += line
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(token => !paths.Any(pattern => pattern.IsMatch(token)))
                .Sum(token => token.Length + 1);
        }

        return (prose, pathEntries);
    }
}
