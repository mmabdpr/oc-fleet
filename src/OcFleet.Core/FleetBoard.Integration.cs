using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace OcFleet.Core;

internal sealed record MergeConflictOutcome(string Id, IReadOnlyList<string> Files, string? Resolver);

internal sealed record MergeSkipped(string Id, string Reason);

internal union MergeOutcome(MergedTask, MergeConflictOutcome, MergeSkipped);

/// <summary>
/// Pure construction and parent-completion rules for integration merge
/// conflicts. No collaborators are called here, so every branch is a
/// state-based unit.
/// </summary>
internal static class ConflictResolverFactory
{
    public static string TaskBranch(FleetTask task) =>
        task.Branch ?? FleetBoard.BranchName(task.Id);

    public static string BlockedReason(IReadOnlyList<string> files) =>
        "merge conflict: " + (files.Count > 0 ? string.Join(", ", files) : "unknown files");

    public static AddTaskRequest CreateTask(
        FleetTask task,
        string integrationBranch,
        string integrationPath,
        IReadOnlyList<string> files,
        string actor)
    {
        var taskBranch = TaskBranch(task);
        var conflictedFiles = files.Count > 0 ? string.Join(", ", files) : "unknown";
        return new AddTaskRequest
        {
            Title = $"Resolve integration conflict for {task.Id}: {task.Title}",
            Body = $"""
                Integration of `{taskBranch}` into `{integrationBranch}` conflicted.

                Conflicted files: {conflictedFiles}

                Merge or rebase the task branch onto the integration branch, resolve the
                conflict, run the acceptance checks, and submit the resolution.
                """,
            Acceptance = $"`git -C {integrationPath} status --porcelain` is clean and the integration branch contains {task.Id}",
            Touches = files,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            Priority = task.Priority,
            ParentId = task.Id,
            Ready = true,
            Actor = actor,
        };
    }

    public static string? ParentBranch(FleetTask? parent) =>
        parent is null ? null : parent.Branch ?? FleetBoard.BranchName(parent.Id);

    public static bool IsBlockedForConflict(FleetTask? parent) =>
        parent is not null
        && parent.Status == TaskStatus.Blocked
        && (parent.BlockedReason ?? string.Empty).StartsWith("merge conflict", StringComparison.Ordinal);

    public static bool ShouldCompleteParent(FleetTask? parent, bool mergeBaseIsAncestor) =>
        IsBlockedForConflict(parent) && mergeBaseIsAncestor;
}

internal sealed class GcGitAdapter(IGit git, string root)
{
    public GitResult RemoveWorktreeAndBranch(GcStep step)
    {
        GitResult result = git.Run(root, [.. step.RemoveArguments]);
        if (result.ExitCode == 0)
        {
            DeleteBranch(step.Branch);
        }

        return result;
    }

    public void PruneWorktrees() => _ = git.Run(root, "worktree", "prune");

    private void DeleteBranch(string branch) => _ = git.Run(root, "branch", "-d", branch);
}

public sealed partial class FleetBoard
{
    private readonly IProcessRunner _processes;

    internal FleetBoard(
        string root,
        IBoardStore store,
        IClock clock,
        FleetConfig config,
        IGit git,
        IDeliveryProcess deliveryProcess,
        IProcessRunner processes,
        DeliveryQueryHandler deliveryQueries,
        DeliveryStateCommandHandler deliveryStateCommands,
        IFleetFileSystem fileSystem)
        : this(
            root,
            store,
            clock,
            config,
            new FileSystemAttachmentStore(root),
            deliveryProcess,
            processes,
            deliveryQueries,
            deliveryStateCommands,
            git,
            fileSystem)
    {
    }

    public IntegrationResult Integrate(
        IReadOnlyList<string>? taskIds = null,
        bool auto = false,
        string? runTest = null,
        bool? promote = null,
        bool createConflictTasks = true,
        string actor = "fleet")
    {
        IReadOnlyList<string> ids = ResolveIntegrationIds(taskIds, auto);
        if (ids.Count == 0)
        {
            return new IntegrationResult { Message = "nothing to integrate" };
        }

        (var integrationPath, var integrationBranch) = EnsureIntegrationWorktree();
        EnsureIntegrationClean(integrationPath);
        (List<MergedTask> merged, List<IntegrationConflict> conflicts) = CollectIntegrationResults(
            ids,
            integrationBranch,
            integrationPath,
            createConflictTasks,
            actor);

        IntegrationTestResult? testResult = RunIntegrationTest(integrationPath, runTest, merged.Count > 0, actor);
        var testOk = testResult is null || testResult.ExitCode == 0;
        PromotionResult? promotion = Promote(integrationBranch, merged.Count > 0, testOk, promote, actor);

        return new IntegrationResult
        {
            Merged = merged,
            Conflicts = conflicts,
            Test = testResult,
            Promoted = promotion,
            IntegrationBranch = integrationBranch,
            IntegrationWorktree = integrationPath,
        };
    }

    private IReadOnlyList<string> ResolveIntegrationIds(IReadOnlyList<string>? taskIds, bool auto)
    {
        if (taskIds is { Count: > 0 })
        {
            return taskIds;
        }

        if (!auto)
        {
            return [];
        }

        using FleetDbContext database = _store.Create();
        return database.Tasks
            .AsNoTracking()
            .Where(task => task.Status == TaskStatus.Done && task.IntegratedAt == null)
            .OrderBy(task => task.CompletedAt)
            .ThenBy(task => task.Id)
            .Select(task => task.Id)
            .ToList();
    }

    private void EnsureIntegrationClean(string integrationPath)
    {
        GitResult dirty = _git.Run(integrationPath, "status", "--porcelain");
        if (!string.IsNullOrWhiteSpace(dirty.StdOut))
        {
            throw new FleetException(
                $"integration worktree {integrationPath} is dirty",
                "integration_error");
        }
    }

    private (List<MergedTask> Merged, List<IntegrationConflict> Conflicts) CollectIntegrationResults(
        IReadOnlyList<string> ids,
        string integrationBranch,
        string integrationPath,
        bool createConflictTasks,
        string actor)
    {
        var merged = new List<MergedTask>();
        var conflicts = new List<IntegrationConflict>();
        foreach (var taskId in ids)
        {
            FleetTask task = GetTask(taskId);
            if (task.Status != TaskStatus.Done || !string.IsNullOrWhiteSpace(task.IntegratedAt))
            {
                continue;
            }

            MergeOutcome outcome = MergeOne(task, integrationBranch, integrationPath, createConflictTasks, actor);
            switch (outcome)
            {
                case MergedTask success:
                    merged.Add(success);
                    break;
                case MergeConflictOutcome conflict:
                    conflicts.Add(new IntegrationConflict
                    {
                        Id = conflict.Id,
                        Files = conflict.Files,
                        Resolver = conflict.Resolver,
                    });
                    break;
                case MergeSkipped skipped:
                    conflicts.Add(new IntegrationConflict { Id = skipped.Id, Reason = skipped.Reason });
                    break;
            }
        }

        return (merged, conflicts);
    }

    public GcResult GarbageCollect(bool force = false, bool dryRun = false, string actor = "fleet")
    {
        var removed = new List<string>();
        var skipped = new List<GcSkipped>();
        List<TaskEntity> rows;
        using (FleetDbContext database = _store.Create())
        {
            rows = database.Tasks
                .AsNoTracking()
                .Where(task => task.Status == TaskStatus.Done
                               && task.IntegratedAt != null
                               && task.Worktree != null)
                .OrderBy(task => task.Id)
                .ToList();
        }

        var git = new GcGitAdapter(_git, Root);
        foreach (TaskEntity task in rows)
        {
            var path = task.Worktree!;
            var exists = _fileSystem.DirectoryExists(path);
            var status = exists ? _git.Run(path, "status", "--porcelain").StdOut : null;
            GcStep step = GcPlanner.Decide(task.Id, path, task.Branch, exists, status, force, dryRun);
            if (step.Kind == GcStepKind.Remove)
            {
                step = GcPlanner.AfterRemoval(step, git.RemoveWorktreeAndBranch(step));
                if (step.Kind == GcStepKind.Skip)
                {
                    skipped.Add(new GcSkipped { Id = step.Id, Reason = step.SkipReason! });
                    continue;
                }

                ClearWorktree(step.Id, actor, true);
            }

            if (step.Kind == GcStepKind.Clear)
            {
                ClearWorktree(step.Id);
            }

            if (step.Kind == GcStepKind.Skip)
            {
                skipped.Add(new GcSkipped { Id = step.Id, Reason = step.SkipReason! });
            }
            else if (step.Removed)
            {
                removed.Add(step.Id);
            }
        }

        git.PruneWorktrees();
        return new GcResult { Removed = removed, Skipped = skipped, DryRun = dryRun };
    }

    private void ClearWorktree(string taskId, string actor = "fleet", bool log = false) =>
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity? entity = database.Tasks.SingleOrDefault(task => task.Id == taskId);
            GcClearDecision decision = GcPlanner.Clear(entity is not null, log);
            if (decision.PersistWorktree)
            {
                entity!.Worktree = null;
                entity.UpdatedAt = FleetTime.Format(_clock.UtcNow);
                if (decision.LogEvent)
                {
                    database.LogEvent(_clock, taskId, "gc", actor);
                }

                database.SaveChanges();
            }

            transaction.Commit();
            return true;
        });

    private MergeOutcome MergeOne(
        FleetTask task,
        string integrationBranch,
        string integrationPath,
        bool createConflictTasks,
        string actor)
    {
        var taskBranch = ConflictResolverFactory.TaskBranch(task);
        if (!_git.RefExists(Root, taskBranch))
        {
            var reason = $"integration branch {taskBranch} is missing";
            BlockTask(task.Id, reason, actor);
            return new MergeSkipped(task.Id, reason);
        }

        GitResult merge = _git.Run(
            integrationPath,
            "merge",
            "--no-ff",
            "-m",
            FleetValues.CommitMessage(task.Title, task.SyncReference),
            taskBranch);
        if (merge.ExitCode != 0)
        {
            var files = ConflictFiles(integrationPath);
            _ = _git.Run(integrationPath, "merge", "--abort");
            BlockTask(task.Id, ConflictResolverFactory.BlockedReason(files), actor);
            string? resolverId = null;
            if (createConflictTasks)
            {
                FleetTask resolver = AddTask(ConflictResolverFactory.CreateTask(
                    task,
                    integrationBranch,
                    integrationPath,
                    files,
                    actor));
                resolverId = resolver.Id;
            }

            WriteWithRetry(_clock, () =>
            {
                using FleetDbContext database = _store.Create();
                using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
                database.LogEvent(_clock, task.Id, "integration_conflict", actor, new { files });
                database.SaveChanges();
                transaction.Commit();
                return true;
            });
            return new MergeConflictOutcome(task.Id, files, resolverId);
        }

        var sha = _git.Out(integrationPath, ["rev-parse", "HEAD"]) ?? string.Empty;
        FleetTask? parent = task.ParentId is null ? null : GetTask(task.ParentId);
        var parentBranch = ConflictResolverFactory.ParentBranch(parent);
        var parentBlocked = ConflictResolverFactory.IsBlockedForConflict(parent);
        var parentIsAncestor = parentBlocked
                               && _git.Run(
                                   integrationPath,
                                   "merge-base",
                                   "--is-ancestor",
                                   parentBranch!,
                                   "HEAD").ExitCode == 0;

        var stamp = FleetTime.Format(_clock.UtcNow);
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = database.Tasks.Single(item => item.Id == task.Id);
            entity.IntegratedAt = stamp;
            entity.IntegrationSha = sha;
            entity.UpdatedAt = stamp;
            database.LogEvent(_clock, task.Id, "integrated", actor, new { integration_sha = sha });
            if (ConflictResolverFactory.ShouldCompleteParent(parent, parentIsAncestor))
            {
                TaskEntity parentEntity = database.Tasks.Single(item => item.Id == parent!.Id);
                parentEntity.Status = TaskStatus.Done;
                parentEntity.IntegratedAt = stamp;
                parentEntity.IntegrationSha = sha;
                parentEntity.BlockedReason = null;
                parentEntity.UpdatedAt = stamp;
                database.LogEvent(_clock,
                    parentEntity.Id,
                    "integrated_via_resolver",
                    actor,
                    new { resolver = task.Id, integration_sha = sha });
            }

            database.SaveChanges();
            transaction.Commit();
            return true;
        });

        return new MergedTask { Id = task.Id, Sha = sha };
    }

    private (string Path, string Branch) EnsureIntegrationWorktree()
    {
        var path = Path.GetFullPath(Path.Combine(Root, _config.IntegrationDir));
        const string branch = "fleet/integration";
        var gitDirectory = Path.Combine(path, ".git");
        if (_fileSystem.DirectoryExists(gitDirectory) || _fileSystem.FileExists(gitDirectory))
        {
            EnsureIntegrationBranch(branch);
            return (path, branch);
        }

        if (_fileSystem.DirectoryExists(path) || _fileSystem.FileExists(path))
        {
            throw new FleetException(
                $"integration path {path} exists but is not a worktree",
                "integration_error");
        }

        _fileSystem.CreateDirectory(Path.GetDirectoryName(path)!);
        GitResult result = AddIntegrationWorktree(path, branch);
        if (result.ExitCode != 0)
        {
            throw new FleetException(
                $"cannot create integration worktree: {result.Detail}",
                "integration_error");
        }

        return (path, branch);
    }

    private void EnsureIntegrationBranch(string branch)
    {
        if (!_git.BranchExists(Root, branch))
        {
            throw new FleetException(
                $"integration worktree exists but branch {branch} is missing",
                "integration_error");
        }
    }

    private GitResult AddIntegrationWorktree(string path, string branch)
    {
        if (_git.BranchExists(Root, branch))
        {
            return _git.Run(Root, "worktree", "add", path, branch);
        }

        using FleetDbContext database = _store.Create();
        var baseBranch = database.GetMeta("base_branch") ?? _config.BaseBranch ?? "main";
        if (!_git.RefExists(Root, baseBranch))
        {
            baseBranch = "HEAD";
        }

        return _git.Run(Root, "worktree", "add", "-b", branch, path, baseBranch);
    }

    private string[] ConflictFiles(string path) =>
        _git.Run(path, "diff", "--name-only", "--diff-filter=U")
            .StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private IntegrationTestResult? RunIntegrationTest(
        string integrationPath,
        string? runTest,
        bool hasMerges,
        string actor)
    {
        var command = runTest ?? _config.IntegrationTest;
        if (string.IsNullOrWhiteSpace(command) || !hasMerges)
        {
            return null;
        }

        ProcessResult result = _processes.RunShell(command, integrationPath, 120_000);
        var output = result.StdOut + result.StdErr;
        if (output.Length > _config.MaxOutputChars)
        {
            output = output[^_config.MaxOutputChars..];
        }

        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            database.LogEvent(_clock,
                null,
                "integration_test",
                actor,
                new { command, exit_code = result.ExitCode, output });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return new IntegrationTestResult
        {
            Command = command,
            ExitCode = result.ExitCode,
            Output = output,
        };
    }

    private PromotionResult? Promote(
        string integrationBranch,
        bool hasMerges,
        bool testOk,
        bool? promote,
        string actor)
    {
        var shouldPromote = promote ?? _config.AutoPromoteLocal;
        if (!shouldPromote || !hasMerges || !testOk)
        {
            return null;
        }

        var baseBranch = ReadIntegrationBaseBranch();
        var current = _git.CurrentBranch(Root) ?? string.Empty;
        var ancestor = _git.Run(Root, "merge-base", "--is-ancestor", "HEAD", integrationBranch).ExitCode == 0;
        var reason = PromotionBlockReason(current, baseBranch, ancestor, integrationBranch);
        if (reason is not null)
        {
            return new PromotionResult { Ok = false, Reason = reason };
        }

        // Dirty paths do not block a fast-forward by themselves: Git permits the
        // update when local changes do not overlap the incoming paths, and aborts
        // safely before touching anything when they do overlap.
        GitResult merge = _git.Run(Root, "merge", "--ff-only", integrationBranch);
        var sha = _git.Out(Root, ["rev-parse", "HEAD"]);
        var result = new PromotionResult
        {
            Ok = merge.ExitCode == 0,
            Reason = merge.ExitCode == 0 ? null : merge.Detail,
            Sha = sha,
        };
        LogPromotion(actor, result);
        return result;
    }

    private string ReadIntegrationBaseBranch()
    {
        using FleetDbContext database = _store.Create();
        return database.GetMeta("base_branch") ?? _config.BaseBranch ?? "main";
    }

    private static string? PromotionBlockReason(
        string current,
        string baseBranch,
        bool ancestor,
        string integrationBranch)
    {
        if (current != baseBranch)
        {
            return $"main checkout is on {current}, not {baseBranch}";
        }

        if (!ancestor)
        {
            return $"{baseBranch} is not an ancestor of {integrationBranch}";
        }

        return null;
    }

    private void LogPromotion(string actor, PromotionResult result)
    {
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            database.LogEvent(_clock,
                null,
                "promoted",
                actor,
                new { ok = result.Ok, reason = result.Reason, sha = result.Sha });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
    }
}
