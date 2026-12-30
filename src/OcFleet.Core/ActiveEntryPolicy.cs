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

    /// <summary>
    /// Project-defined proof commands keyed by proof identifier. A task body
    /// may propose one of these identifiers or an exact command; only entries
    /// listed in <see cref="ApprovedProofs"/> can execute.
    /// </summary>
    public Dictionary<string, string> Proofs { get; set; } = [];

    /// <summary>Proof identifiers in <see cref="Proofs"/> locally approved to execute.</summary>
    public List<string> ApprovedProofs { get; set; } = [];

    /// <summary>Repository-relative package manifests used to resolve exported entries.</summary>
    public List<string> PackageManifests { get; set; } = [];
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
    public const string ErrorProofUnapproved = "active_entry_proof_unapproved";
    public const string ErrorArtifactMissing = "active_entry_artifact_missing";
    public const string ErrorDiffUnavailable = "active_entry_diff_unavailable";
    public const string ErrorWorktreeMissing = "active_entry_worktree_missing";
    public const string ErrorWorktreeMismatch = "active_entry_worktree_mismatch";

    /// <summary>
    /// Default runtime paths: source, package, service, and plugin surfaces.
    /// Paths under documentation and test directories are excluded, as are test
    /// runner configurations: files named vitest, jest, or playwright followed by
    /// <c>.config</c> or <c>.workspace</c> and a script or JSON extension.
    /// </summary>
    public static IReadOnlyList<string> DefaultRuntimePatterns { get; } =
    [
        @"^(?!(?:.*/)?(?:vitest|jest|playwright)\.(?:config|workspace)\.(?:[cm]?[jt]s|json)$)plugin/(?!test/|docs/).+\.[A-Za-z0-9]+$",
        @"^plugin/(package\.json|tsconfig\.json)$",
        @"^(?!(?:.*/)?(?:vitest|jest|playwright)\.(?:config|workspace)\.(?:[cm]?[jt]s|json)$)(src|apps)/(?!.*(?:^|/)(?:test|tests)/).+\.[A-Za-z0-9]+$",
        @"^(?!(?:.*/)?(?:vitest|jest|playwright)\.(?:config|workspace)\.(?:[cm]?[jt]s|json)$)(packages|functions|cmd|internal|pkg|lib)/",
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

    /// <summary>
    /// Resolves a task-body proof proposal against locally configured proofs.
    /// The proposal may name an approved proof identifier or the exact approved
    /// command. Anything else returns null and the gate fails closed.
    /// </summary>
    public static string? ApprovedProofCommand(ActiveEntryConfig config, string declaredProof)
    {
        if (string.IsNullOrWhiteSpace(declaredProof))
        {
            return null;
        }

        var candidate = declaredProof.Trim();
        foreach (var id in config.ApprovedProofs)
        {
            var command = config.Proofs[id].Trim();
            if (string.Equals(id, candidate, StringComparison.Ordinal)
                || string.Equals(command, candidate, StringComparison.Ordinal))
            {
                return command;
            }
        }

        return null;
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
    /// True when passing verification evidence or submitted evidence read
    /// directly from the event store records the exact proof command.
    /// </summary>
    public static bool HasRecordedProof(
        IReadOnlyList<string> submittedEvidence,
        IReadOnlyList<VerificationRecord>? verifications,
        string proof)
    {
        if (submittedEvidence.Any(evidence => ContainsProof(evidence, proof)))
        {
            return true;
        }

        return verifications is not null
            && verifications.Any(verification => IsPassingProof(verification, proof));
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

    /// <summary>Reads the evidence string from a submitted event's JSON payload.</summary>
    public static string? SubmittedEvidence(string? dataJson)
    {
        if (string.IsNullOrWhiteSpace(dataJson))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(dataJson);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("evidence", out JsonElement evidence))
            {
                return null;
            }

            return evidence.ValueKind == JsonValueKind.String ? evidence.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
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
        ValidateProofs(config);
        ValidateManifests(config);
    }

    private static void ValidateProofs(ActiveEntryConfig config)
    {
        var proofIds = new HashSet<string>(StringComparer.Ordinal);
        foreach ((var id, var command) in config.Proofs)
        {
            if (string.IsNullOrWhiteSpace(id) || !string.Equals(id, id.Trim(), StringComparison.Ordinal))
            {
                throw new FleetException(
                    "active_entry.proofs identifiers must be non-empty without surrounding whitespace",
                    "invalid_config");
            }

            if (string.IsNullOrWhiteSpace(command))
            {
                throw new FleetException(
                    $"active_entry.proofs['{id}'] must provide a non-empty command",
                    "invalid_config");
            }

            _ = proofIds.Add(id);
        }

        var approvedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in config.ApprovedProofs)
        {
            if (string.IsNullOrWhiteSpace(id) || !string.Equals(id, id.Trim(), StringComparison.Ordinal))
            {
                throw new FleetException(
                    "active_entry.approved_proofs identifiers must be non-empty without surrounding whitespace",
                    "invalid_config");
            }

            if (!approvedIds.Add(id))
            {
                throw new FleetException(
                    $"active_entry.approved_proofs contains duplicate proof '{id}'",
                    "invalid_config");
            }

            if (!proofIds.Contains(id))
            {
                throw new FleetException(
                    $"active_entry.approved_proofs references proof '{id}' that is not defined in active_entry.proofs",
                    "invalid_config");
            }
        }
    }

    private static void ValidateManifests(ActiveEntryConfig config)
    {
        var manifests = new HashSet<string>(StringComparer.Ordinal);
        foreach (var manifest in config.PackageManifests)
        {
            if (!IsValidEntryPath(manifest, out var manifestProblem))
            {
                throw new FleetException(
                    $"active_entry.package_manifests contains an invalid path '{manifest}': {manifestProblem}",
                    "invalid_config");
            }

            if (!manifests.Add(NormalizePath(manifest)))
            {
                throw new FleetException(
                    $"active_entry.package_manifests contains duplicate manifest '{manifest}'",
                    "invalid_config");
            }
        }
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
