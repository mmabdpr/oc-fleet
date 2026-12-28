using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace OcFleet.Core;

/// <summary>
/// Result of a read-only lifecycle preflight before the Active-entry gate
/// decides whether a runtime proof must run. The pinned commit is the exact
/// head the gate diffs; Submit reuses it so the gate and the inner write see
/// the same commit.
/// </summary>
public sealed record ActiveEntryPreparation(
    FleetTask Task,
    string? EffectiveHead,
    IReadOnlyList<string> SubmittedEvidence);

public sealed partial class FleetBoard
{
    /// <summary>
    /// Reads submitted event evidence directly from the event store so later
    /// delivery or review events cannot evict the proof from the task detail
    /// projection window.
    /// </summary>
    internal IReadOnlyList<string> ActiveEntrySubmittedEvidence(string taskId)
    {
        using FleetDbContext database = _store.Create();
        var rows = database.Events
            .AsNoTracking()
            .Where(item => item.TaskId == taskId && item.Kind == "submitted")
            .OrderBy(item => item.Id)
            .Select(item => item.DataJson)
            .ToArray();
        var evidence = new List<string>(rows.Length);
        foreach (var dataJson in rows)
        {
            if (ActiveEntryPolicy.SubmittedEvidence(dataJson) is { } parsed)
            {
                evidence.Add(parsed);
            }
        }

        return evidence;
    }
}

/// <summary>
/// Read adapter for the Active-entry gate. Submit preflights the same read-only
/// lifecycle checks as the board write, rejects a detached or switched
/// worktree, and pins the actual worktree HEAD. Other lifecycle commands reuse
/// the recorded submitted head and read submitted evidence directly from the
/// event store.
/// </summary>
public sealed class FleetBoardActiveEntrySource(
    FleetBoard board,
    IGit git,
    IFleetFileSystem files) : IActiveEntrySource
{
    public ActiveEntryConfig Config() => board.Config.ActiveEntry;

    public ActiveEntryPreparation Prepare(string taskId, string command, string? head)
    {
        FleetTask task = board.GetTask(taskId, includeReviews: true);
        if (!command.Equals("submit", StringComparison.OrdinalIgnoreCase))
        {
            return new ActiveEntryPreparation(
                task,
                task.HeadSha,
                board.ActiveEntrySubmittedEvidence(taskId));
        }

        SubmitRules.RequireDoing(taskId, task.Status);
        if (string.IsNullOrWhiteSpace(task.Worktree))
        {
            return new ActiveEntryPreparation(
                task,
                SubmitRules.ResolveHead(null, head, null),
                []);
        }

        SubmitRules.RequireWorktree(task.Worktree, files.DirectoryExists(task.Worktree));
        GitResult status = git.Run(task.Worktree, "status", "--porcelain");
        SubmitRules.RequireClean(task.Worktree, status);
        var expectedBranch = string.IsNullOrWhiteSpace(task.Branch)
            ? FleetBoard.BranchName(taskId)
            : task.Branch;
        var currentBranch = git.CurrentBranch(task.Worktree);
        if (!string.Equals(currentBranch, expectedBranch, StringComparison.Ordinal))
        {
            throw new FleetException(
                $"task {taskId} worktree {task.Worktree} is on '{currentBranch ?? "(detached)"}' instead of "
                + $"'{expectedBranch}'; switch to the task branch before submitting",
                ActiveEntryPolicy.ErrorWorktreeMismatch);
        }

        var actualHead = git.Out(task.Worktree, ["rev-parse", "HEAD"]);
        var effectiveHead = SubmitRules.ResolveHead(task.Worktree, head, actualHead);
        return new ActiveEntryPreparation(task, effectiveHead, []);
    }
}

/// <summary>
/// Resolved shipped artifact path for a declared entry. Package entries are
/// resolved through configured package manifests and their exported targets,
/// including manifest files referenced by an export such as a GUI manifest.
/// </summary>
public sealed record ActiveEntryArtifact(string Entry, string Path);

/// <summary>Narrow filesystem port for resolving and checking shipped artifacts.</summary>
public interface IActiveEntryArtifactSource
{
    ActiveEntryArtifact Resolve(string worktree, string entry, ActiveEntryConfig config);

    bool Exists(string worktree, string artifactPath);
}

/// <summary>
/// Filesystem-backed artifact resolver over <see cref="IFleetFileSystem"/>.
/// Without a covering configured manifest the declared path itself is the
/// artifact; with one, the entry must be reachable through its exports.
/// </summary>
public sealed class FleetFileSystemActiveEntryArtifactSource(IFleetFileSystem files) : IActiveEntryArtifactSource
{
    private static readonly Regex TomlEntry = new(
        @"^\s*entry\s*=\s*[""']([^""']+)[""']",
        RegexOptions.Multiline | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    public ActiveEntryArtifact Resolve(string worktree, string entry, ActiveEntryConfig config)
    {
        var normalizedEntry = ActiveEntryPolicy.NormalizePath(entry);
        var manifest = FindCoveringManifest(normalizedEntry, config.PackageManifests);
        if (manifest is null)
        {
            return new ActiveEntryArtifact(normalizedEntry, normalizedEntry);
        }

        var exported = new HashSet<string>(StringComparer.Ordinal);
        CollectExports(worktree, manifest, exported, []);
        if (!exported.Contains(normalizedEntry))
        {
            throw new FleetException(
                $"Active-entry '{normalizedEntry}' is not exported by configured package manifest '{manifest}'",
                ActiveEntryPolicy.ErrorUnexported);
        }

        return new ActiveEntryArtifact(normalizedEntry, normalizedEntry);
    }

    public bool Exists(string worktree, string artifactPath) =>
        files.FileExists(Combine(worktree, artifactPath));

    private static string? FindCoveringManifest(string entry, IReadOnlyList<string> manifests)
    {
        string? best = null;
        var bestDirectoryLength = -1;
        foreach (var candidate in manifests)
        {
            var manifest = ActiveEntryPolicy.NormalizePath(candidate);
            var slash = manifest.LastIndexOf('/');
            var directory = slash < 0 ? string.Empty : manifest[..slash];
            var covers = directory.Length == 0
                || entry.StartsWith(directory + "/", StringComparison.Ordinal);
            if (!covers || directory.Length <= bestDirectoryLength)
            {
                continue;
            }

            best = manifest;
            bestDirectoryLength = directory.Length;
        }

        return best;
    }

    private void CollectExports(
        string worktree,
        string manifest,
        HashSet<string> exported,
        HashSet<string> visited)
    {
        if (!visited.Add(manifest))
        {
            return;
        }

        var fullPath = Combine(worktree, manifest);
        if (!files.FileExists(fullPath))
        {
            throw new FleetException(
                $"Active-entry package manifest '{manifest}' does not exist",
                ActiveEntryPolicy.ErrorUnexported);
        }

        var text = files.ReadAllText(fullPath);
        var directory = DirectoryOf(manifest);
        foreach (var target in ManifestTargets(manifest, text))
        {
            if (!ActiveEntryPolicy.IsValidEntryPath(target, out var problem))
            {
                throw new FleetException(
                    $"Active-entry package manifest '{manifest}' exports invalid target '{target}': {problem}",
                    ActiveEntryPolicy.ErrorUnexported);
            }

            var resolved = directory.Length == 0
                ? ActiveEntryPolicy.NormalizePath(target)
                : directory + "/" + ActiveEntryPolicy.NormalizePath(target);
            exported.Add(resolved);
            if (IsManifestPath(resolved) && files.FileExists(Combine(worktree, resolved)))
            {
                CollectExports(worktree, resolved, exported, visited);
            }
        }
    }

    private static List<string> ManifestTargets(string manifest, string text)
    {
        if (!manifest.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            Match match = TomlEntry.Match(text);
            return match.Success ? [match.Groups[1].Value] : [];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException exception)
        {
            throw new FleetException(
                $"Active-entry package manifest '{manifest}' is not valid JSON: {exception.Message}",
                ActiveEntryPolicy.ErrorUnexported);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new FleetException(
                    $"Active-entry package manifest '{manifest}' must be a JSON object",
                    ActiveEntryPolicy.ErrorUnexported);
            }

            if (!root.TryGetProperty("exports", out JsonElement exports))
            {
                return [];
            }

            var targets = new List<string>();
            CollectJsonTargets(exports, targets);
            return targets;
        }
    }

    private static void CollectJsonTargets(JsonElement element, List<string> targets)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                targets.Add(element.GetString()!);
                break;
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    CollectJsonTargets(property.Value, targets);
                }

                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CollectJsonTargets(item, targets);
                }

                break;
        }
    }

    private static string DirectoryOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    private static bool IsManifestPath(string path) =>
        path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".toml", StringComparison.OrdinalIgnoreCase);

    private static string Combine(string directory, string relative) =>
        Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
}
