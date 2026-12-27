using System.Text.Json;
using System.Text.RegularExpressions;

namespace OcFleet.Core;

public enum ActiveEntryDeclarationKind
{
    Missing,
    NotApplicable,
    Declared,
    Invalid,
}

/// <summary>
/// Parsed Active-entry declaration from a task body. A declaration is either a
/// structured block naming the shipped entry and exact proof command, or an
/// explicit not-applicable statement with a reason for non-runtime work.
/// </summary>
public sealed record ActiveEntryDeclaration(
    ActiveEntryDeclarationKind Kind,
    string? Entry = null,
    string? Proof = null,
    string? Detail = null)
{
    public static ActiveEntryDeclaration Missing { get; } = new(ActiveEntryDeclarationKind.Missing);
}

/// <summary>
/// Project-agnostic settings for the Active-entry gate. Runtime patterns decide
/// which changed paths count as runtime behavior; shipped patterns decide which
/// declared entrypoint strings resolve to artifacts the host or user loads.
/// </summary>
public sealed class ActiveEntryConfig
{
    public bool Enabled { get; set; } = true;

    public List<string> RuntimePatterns { get; set; } = [.. ActiveEntryPolicy.DefaultRuntimePatterns];

    public List<string> ShippedPatterns { get; set; } = [.. ActiveEntryPolicy.DefaultShippedPatterns];

    public int ProofTimeoutSeconds { get; set; } = 120;
}

/// <summary>
/// Pure declaration parser and policy for the Active-entry gate. It reads only
/// values passed to it and performs no storage or process I/O.
/// </summary>
public static class ActiveEntryPolicy
{
    public const string ErrorMissingDeclaration = "active_entry_declaration_missing";
    public const string ErrorNotApplicable = "active_entry_not_applicable";
    public const string ErrorInvalidDeclaration = "active_entry_invalid";
    public const string ErrorUnexported = "active_entry_unexported";
    public const string ErrorProofMismatch = "active_entry_proof_mismatch";
    public const string ErrorEvidenceMissing = "active_entry_evidence_missing";
    public const string ErrorProofFailed = "active_entry_proof_failed";
    public const string ErrorDiffUnavailable = "active_entry_diff_unavailable";
    public const string ErrorWorktreeMissing = "active_entry_worktree_missing";

    /// <summary>
    /// Default runtime paths: source, package, service, and plugin surfaces.
    /// Documentation, tests, config, and declaration-only files are excluded.
    /// </summary>
    public static IReadOnlyList<string> DefaultRuntimePatterns { get; } =
    [
        @"^plugin/(?!test/|docs/).+\.[A-Za-z0-9]+$",
        @"^plugin/(package\.json|tsconfig\.json)$",
        @"^(src|apps)/(?!.*(?:^|/)(?:test|tests)/).+\.[A-Za-z0-9]+$",
        @"^(packages|functions|cmd|internal|pkg|lib)/",
        @"^main\.go$",
        @"^(Cargo\.toml|build\.rs)$",
        @"^package\.json$",
    ];

    /// <summary>
    /// Default shipped artifact shapes: package-export runtime entries, built
    /// CLI/service output, and release binaries.
    /// </summary>
    public static IReadOnlyList<string> DefaultShippedPatterns { get; } =
    [
        @"^plugin/gui/",
        @"^dist/",
        @"^build/",
        @"^out/",
        @"^target/(debug|release)/",
        @"^bin/(debug|release)/",
        @"^(src|apps)/[^/]+/bin/(debug|release)/",
    ];

    /// <summary>Parses an Active-entry declaration from a task body.</summary>
    public static ActiveEntryDeclaration Parse(string? body) =>
        ActiveEntryDeclarationParser.Parse(body);

    /// <summary>Normalizes separators and leading current-directory prefixes.</summary>
    public static string NormalizePath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized;
    }

    /// <summary>Validates a repository-relative entry path.</summary>
    public static bool IsValidEntryPath(string entry, out string problem)
    {
        var normalized = NormalizePath(entry);
        if (normalized.Length == 0)
        {
            problem = "Entry path is required.";
            return false;
        }

        if (normalized.StartsWith('/') || normalized.Contains(':'))
        {
            problem = "Entry path must be repository-relative.";
            return false;
        }

        foreach (var segment in normalized.Split('/'))
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
            {
                problem = "Entry path must be repository-relative and cannot contain empty, '.' or '..' segments.";
                return false;
            }
        }

        problem = string.Empty;
        return true;
    }

    /// <summary>
    /// Returns the distinct changed paths that match runtime patterns, sorted
    /// for stable diagnostics. Invalid configured patterns fail closed.
    /// </summary>
    public static IReadOnlyList<string> RuntimeChanges(
        IReadOnlyList<string> changedPaths,
        ActiveEntryConfig config)
    {
        List<Regex> patterns = CompilePatterns(config.RuntimePatterns, "active_entry.runtime_patterns");
        if (patterns.Count == 0)
        {
            return [];
        }

        return
        [
            .. changedPaths
                .Select(NormalizePath)
                .Where(path => MatchesAny(path, patterns))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(path => path, StringComparer.Ordinal),
        ];
    }

    /// <summary>True when the entry path resolves to a shipped artifact shape.</summary>
    public static bool IsShippedEntry(string entry, ActiveEntryConfig config)
    {
        if (!IsValidEntryPath(entry, out _))
        {
            return false;
        }

        List<Regex> patterns = CompilePatterns(config.ShippedPatterns, "active_entry.shipped_patterns");
        return MatchesAny(NormalizePath(entry), patterns);
    }

    /// <summary>The proof command must reference the declared shipped entry.</summary>
    public static bool ProofReferencesEntry(string proof, string entry)
    {
        if (string.IsNullOrWhiteSpace(proof) || string.IsNullOrWhiteSpace(entry))
        {
            return false;
        }

        var normalizedEntry = NormalizePath(entry);
        var normalizedProof = proof.Replace('\\', '/');
        return normalizedProof.Contains(normalizedEntry, StringComparison.Ordinal);
    }

    /// <summary>True when evidence contains the exact proof command.</summary>
    public static bool ContainsProof(string? evidence, string proof)
    {
        if (string.IsNullOrWhiteSpace(evidence) || string.IsNullOrWhiteSpace(proof))
        {
            return false;
        }

        return evidence.Contains(proof.Trim(), StringComparison.Ordinal);
    }

    /// <summary>
    /// True when a passing verification or a submitted event records the exact
    /// proof command. Finish and Deliver use this recorded evidence.
    /// </summary>
    public static bool HasRecordedProof(FleetTask task, string proof)
    {
        if (task.Events is not null && task.Events.Any(record => IsSubmittedProof(record, proof)))
        {
            return true;
        }

        return task.Verifications is not null
            && task.Verifications.Any(verification => IsPassingProof(verification, proof));
    }

    private static bool IsSubmittedProof(TaskEventRecord record, string proof)
    {
        if (record.Kind != "submitted")
        {
            return false;
        }

        return ContainsProof(SubmittedEvidence(record), proof);
    }

    private static string? SubmittedEvidence(TaskEventRecord record)
    {
        if (record.Data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!record.Data.TryGetProperty("evidence", out JsonElement evidence))
        {
            return null;
        }

        return evidence.ValueKind == JsonValueKind.String ? evidence.GetString() : null;
    }

    private static bool IsPassingProof(VerificationRecord verification, string proof) =>
        verification.Status == VerificationStatus.Pass
        && ContainsProof(verification.Evidence, proof);

    /// <summary>Validates active-entry settings, failing closed with invalid_config.</summary>
    public static void ValidateConfig(ActiveEntryConfig config)
    {
        if (config.ProofTimeoutSeconds < 1 || config.ProofTimeoutSeconds > 3600)
        {
            throw new FleetException(
                $"active_entry.proof_timeout_seconds must be between 1 and 3600 (got {config.ProofTimeoutSeconds})",
                "invalid_config");
        }

        _ = CompilePatterns(config.RuntimePatterns, "active_entry.runtime_patterns");
        _ = CompilePatterns(config.ShippedPatterns, "active_entry.shipped_patterns");
    }

    private static List<Regex> CompilePatterns(List<string> patterns, string field)
    {
        var compiled = new List<Regex>(patterns.Count);
        foreach (var pattern in patterns)
        {
            try
            {
                compiled.Add(new Regex(
                    pattern,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromSeconds(1)));
            }
            catch (ArgumentException exception)
            {
                throw new FleetException(
                    $"{field} contains an invalid regex pattern '{pattern}': {exception.Message}",
                    "invalid_config");
            }
        }

        return compiled;
    }

    private static bool MatchesAny(string path, List<Regex> patterns) =>
        patterns.Exists(pattern => pattern.IsMatch(path));
}

/// <summary>
/// Parses the task-body declaration syntax. Recognizes either
/// <c>Active-entry: not applicable — reason</c> or an <c>Active-entry:</c>
/// block with <c>Entry:</c> and <c>Proof:</c> lines.
/// </summary>
public static class ActiveEntryDeclarationParser
{
    private static readonly string[] NotApplicablePrefixes = ["not applicable", "not-applicable", "n/a"];

    public static ActiveEntryDeclaration Parse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return ActiveEntryDeclaration.Missing;
        }

        var lines = body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var marker = FindMarker(lines, out var markerRest);
        if (marker < 0)
        {
            return ActiveEntryDeclaration.Missing;
        }

        ActiveEntryDeclaration? notApplicable = ParseNotApplicable(markerRest);
        if (notApplicable is not null)
        {
            return notApplicable;
        }

        if (markerRest.Length > 0)
        {
            return new ActiveEntryDeclaration(
                ActiveEntryDeclarationKind.Invalid,
                Detail: $"Active-entry marker line must be followed by Entry: and Proof: lines (got '{markerRest}').");
        }

        return ParseDeclarationBlock(lines, marker);
    }

    private static int FindMarker(string[] lines, out string markerRest)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("Active-entry:", StringComparison.OrdinalIgnoreCase))
            {
                markerRest = trimmed["Active-entry:".Length..].Trim();
                return i;
            }
        }

        markerRest = string.Empty;
        return -1;
    }

    private static ActiveEntryDeclaration? ParseNotApplicable(string markerRest)
    {
        foreach (var prefix in NotApplicablePrefixes)
        {
            if (!markerRest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var remainder = markerRest[prefix.Length..].Trim();
            var reason = remainder.TrimStart('—', '–', '-', ':', ' ').Trim();
            if (reason.Length == 0)
            {
                return new ActiveEntryDeclaration(
                    ActiveEntryDeclarationKind.Invalid,
                    Detail: "Active-entry not-applicable requires a reason after the marker.");
            }

            return new ActiveEntryDeclaration(ActiveEntryDeclarationKind.NotApplicable, Detail: reason);
        }

        return null;
    }

    private static ActiveEntryDeclaration ParseDeclarationBlock(string[] lines, int marker)
    {
        string? entry = null;
        string? proof = null;
        for (var i = marker + 1; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (IsNextBlockMarker(trimmed))
            {
                break;
            }

            if (trimmed.StartsWith("Entry:", StringComparison.OrdinalIgnoreCase))
            {
                entry = trimmed["Entry:".Length..].Trim();
            }
            else if (trimmed.StartsWith("Proof:", StringComparison.OrdinalIgnoreCase))
            {
                proof = trimmed["Proof:".Length..].Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(entry) || string.IsNullOrWhiteSpace(proof))
        {
            return MissingFields(entry, proof);
        }

        return new ActiveEntryDeclaration(
            ActiveEntryDeclarationKind.Declared,
            Entry: entry.Trim(),
            Proof: proof.Trim());
    }

    private static ActiveEntryDeclaration MissingFields(string? entry, string? proof)
    {
        var missing = new List<string>(2);
        if (string.IsNullOrWhiteSpace(entry))
        {
            missing.Add("Entry:");
        }

        if (string.IsNullOrWhiteSpace(proof))
        {
            missing.Add("Proof:");
        }

        return new ActiveEntryDeclaration(
            ActiveEntryDeclarationKind.Invalid,
            Detail: $"Active-entry declaration must include {string.Join(" and ", missing)} lines.");
    }

    private static readonly string[] NextBlockMarkers = ["CQRS:", "Boundary:", "Active-entry:", "Touches:", "Acceptance:", "#"];

    private static bool IsNextBlockMarker(string trimmed) =>
        Array.Exists(NextBlockMarkers, prefix => trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}
