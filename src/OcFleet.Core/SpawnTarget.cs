namespace OcFleet.Core;

/// <summary>
/// The validated placement for one task-bound agent. The directory is the real
/// registered linked-checkout path on the task branch, never the main checkout.
/// </summary>
public sealed record SpawnTargetResult(string Task, string Role, string Directory, string Branch);

/// <summary>Narrow read-only port the engine uses to resolve a spawn target.</summary>
public interface ISpawnTargetResolver
{
    SpawnTargetResult Resolve(string root, FleetTask task, string role);
}

/// <summary>
/// Read-only spawn-target query over the task row and the repository worktree
/// list. It depends only on the git and filesystem ports and never mutates the
/// board or checkout.
/// </summary>
public sealed class SpawnTarget(IGit git, IFleetFileSystem files) : ISpawnTargetResolver
{
    private static readonly HashSet<string> AllowedRoles =
        new(["worker", "reviewer", "verifier", "architect", "scout"], StringComparer.Ordinal);

    public SpawnTargetResult Resolve(string root, FleetTask task, string role)
    {
        ArgumentNullException.ThrowIfNull(task);
        ValidateRole(role);
        ValidateStatus(task, role);
        (var worktree, var branch) = TargetFields(task);
        var resolved = ResolveCheckout(worktree);
        WorktreeEntry linked = FindLinkedWorktree(root, resolved, worktree);
        if (!string.Equals(linked.Branch, $"refs/heads/{branch}", StringComparison.Ordinal))
        {
            throw new FleetException(
                $"worktree {worktree} is on {linked.Branch ?? "detached HEAD"}, expected {branch}",
                "branch_mismatch");
        }

        return new SpawnTargetResult(task.Id, role, resolved, branch);
    }

    private static void ValidateRole(string role)
    {
        if (!AllowedRoles.Contains(role))
        {
            throw new FleetException($"unknown spawn role {role}", "invalid_role");
        }
    }

    private static void ValidateStatus(FleetTask task, string role)
    {
        bool eligible = role == "worker"
            ? task.Status == TaskStatus.Doing
            : task.Status is TaskStatus.Doing or TaskStatus.Review;
        if (!eligible)
        {
            throw new FleetException(
                $"{task.Id} status {task.Status.ToDb()} is not eligible for role {role}",
                "target_status_rejected");
        }
    }

    private static (string Worktree, string Branch) TargetFields(FleetTask task)
    {
        var worktree = task.Worktree?.Trim();
        var branch = task.Branch?.Trim();
        if (string.IsNullOrEmpty(worktree) || string.IsNullOrEmpty(branch))
        {
            throw new FleetException($"{task.Id} has no worktree or branch", "missing_worktree");
        }

        return (worktree, branch);
    }

    private string ResolveCheckout(string worktree)
    {
        if (!files.DirectoryExists(worktree))
        {
            throw new FleetException($"worktree {worktree} does not exist", "worktree_missing");
        }

        GitResult top = git.Run(worktree, "rev-parse", "--show-toplevel");
        if (!top.Ok)
        {
            throw new FleetException($"worktree {worktree} is not a registered checkout", "worktree_not_registered");
        }

        var resolved = top.StdOut.Trim();
        if (resolved.Length == 0)
        {
            throw new FleetException($"worktree {worktree} is not a registered checkout", "worktree_not_registered");
        }

        return Normalize(resolved);
    }

    private WorktreeEntry FindLinkedWorktree(string root, string resolved, string worktree)
    {
        GitResult listed = git.Run(root, "worktree", "list", "--porcelain");
        if (!listed.Ok)
        {
            throw new FleetException("cannot list git worktrees", "worktree_list_failed");
        }

        List<WorktreeEntry> entries = ParseWorktrees(listed.StdOut);
        var rootPath = Normalize(root);
        var main = entries.Count > 0 ? Normalize(entries[0].Path) : rootPath;
        if (string.Equals(resolved, main, StringComparison.Ordinal)
            || string.Equals(resolved, rootPath, StringComparison.Ordinal))
        {
            throw new FleetException($"worktree {worktree} resolves to the main checkout", "worktree_main");
        }

        foreach (WorktreeEntry entry in entries)
        {
            if (!entry.IsMain && string.Equals(Normalize(entry.Path), resolved, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        throw new FleetException($"worktree {worktree} is not a registered linked checkout", "worktree_not_linked");
    }

    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));

    private static List<WorktreeEntry> ParseWorktrees(string porcelain)
    {
        var entries = new List<WorktreeEntry>();
        string? path = null;
        string? branch = null;
        foreach (var raw in porcelain.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                AddEntry(entries, ref path, ref branch);
                continue;
            }

            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                path = line["worktree ".Length..].Trim();
            }
            else if (line.StartsWith("branch ", StringComparison.Ordinal))
            {
                branch = line["branch ".Length..].Trim();
            }
        }

        AddEntry(entries, ref path, ref branch);
        return entries;
    }

    private static void AddEntry(List<WorktreeEntry> entries, ref string? path, ref string? branch)
    {
        if (path is not null)
        {
            entries.Add(new WorktreeEntry(path, branch, entries.Count == 0));
        }

        path = null;
        branch = null;
    }

    private sealed record WorktreeEntry(string Path, string? Branch, bool IsMain);
}
