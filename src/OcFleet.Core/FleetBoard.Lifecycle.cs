using System.Data;
using Microsoft.EntityFrameworkCore;

namespace OcFleet.Core;

public sealed partial class FleetBoard
{
    public FleetTask? ClaimNext(
        string owner = "fleet-worker",
        string? session = null,
        int? leaseMinutes = null)
    {
        var lease = leaseMinutes ?? _config.LeaseMinutes;
        var capacity = DetectCapacity();
        for (var pass = 0; pass < 2; pass++)
        {
            FleetTask[] candidates;
            using (var database = _contexts.Create())
            {
                candidates = ListTasks(database, TaskStatus.Ready, archived: ArchivedIds())
                    .Where(static task => task.DepsDone)
                    .ToArray();
            }

            var retryWorktree = false;
            foreach (var candidate in candidates)
            {
                if (candidate.Attempts >= _config.MaxAttempts)
                {
                    BlockTask(candidate.Id, "retry limit reached", owner);
                    continue;
                }

                try
                {
                    return DoClaim(candidate.Id, owner, session, lease, capacity, internalRetry: pass > 0);
                }
                catch (FleetException exception) when (exception.Code == "worktree_error")
                {
                    // The claim was reverted to ready. Rescan once so a
                    // transient worktree failure does not leave the task
                    // unclaimed when the other candidates are taken.
                    retryWorktree = true;
                }
                catch (FleetException)
                {
                    // Another worker won the race or this candidate became stale.
                }
            }

            if (!retryWorktree)
            {
                return null;
            }
        }

        return null;
    }

    public FleetTask ClaimTask(
        string taskId,
        string owner = "fleet-worker",
        string? session = null,
        int? leaseMinutes = null) =>
        DoClaim(
            taskId,
            owner,
            session,
            leaseMinutes ?? _config.LeaseMinutes,
            DetectCapacity());

    public string ResolveBaseRef()
    {
        if (HasRemote)
        {
            // Remote-backed tasks branch from the remote base, not local
            // integration commits that have not been pushed yet.
            var remoteBase = $"origin/{BaseBranch()}";
            if (GitRunner.RefExists(Root, remoteBase))
            {
                return remoteBase;
            }
        }

        using var database = _contexts.Create();
        var candidates = new[]
        {
            database.GetMeta("base_ref"),
            "fleet/integration",
            _config.BaseRef,
            database.GetMeta("base_branch"),
            _config.BaseBranch,
        };

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && GitRunner.RefExists(Root, candidate))
            {
                return candidate;
            }
        }

        return "HEAD";
    }

    public string WorktreePath(string taskId) =>
        Path.GetFullPath(Path.Combine(Root, _config.WorktreeDir, taskId));

    public static string BranchName(string taskId) => $"fleet/{taskId}";

    public string EnsureWorktree(string taskId)
    {
        var path = ManagedWorktreePath(WorktreePath(taskId));
        var gitDirectory = Path.Combine(path, ".git");
        if (Directory.Exists(gitDirectory) || File.Exists(gitDirectory))
        {
            return path;
        }

        if (Directory.Exists(path) || File.Exists(path))
        {
            // An interrupted or failed `git worktree add` can leave a partial
            // checkout behind. The path is fleet-managed, so discard it
            // instead of making the task permanently unclaimable.
            RemoveWorktreePath(path);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var branch = BranchName(taskId);
        var baseRef = ResolveBaseRef();
        var result = GitRunner.BranchExists(Root, branch)
            ? GitRunner.Run(Root, "worktree", "add", path, branch)
            : GitRunner.Run(Root, "worktree", "add", "-b", branch, path, baseRef);
        if (result.ExitCode != 0)
        {
            RemoveWorktreePath(path);
            throw new FleetException(
                $"cannot create worktree for {taskId}: {result.Detail}",
                "worktree_error");
        }

        return path;
    }

    private void RemoveWorktreePath(string path)
    {
        path = ManagedWorktreePath(path);
        // A locked or damaged registration survives `worktree remove` and
        // keeps the branch checked out; unlock it first, then fall back to
        // deleting the directory and pruning the registration below.
        _ = GitRunner.Run(Root, "worktree", "unlock", path);
        _ = GitRunner.Run(Root, "worktree", "remove", "--force", path);
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FleetException(
                $"cannot discard stale worktree path {path}: {exception.Message}",
                "worktree_error");
        }

        _ = GitRunner.Run(Root, "worktree", "prune");
    }

    private string ManagedWorktreePath(string path)
    {
        var root = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(Path.Combine(Root, _config.WorktreeDir)));
        var resolved = Path.GetFullPath(path);
        if (!resolved.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new FleetException(
                $"refusing to manage a path outside the worktree directory: {path}",
                "worktree_error");
        }

        return resolved;
    }

    public FleetTask AttachSession(string taskId, string session, string actor = "fleet")
    {
        WriteWithRetry(() =>
        {
            using var database = _contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            _ = GetTask(database, taskId);
            var entity = database.Tasks.Single(task => task.Id == taskId);
            entity.OwnerSession = session;
            entity.UpdatedAt = FleetTime.UtcNow();
            database.LogEvent(taskId, "session_attached", actor, new { session });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask Heartbeat(string taskId, int? minutes = null, string actor = "worker")
    {
        var lease = FleetTime.MinutesFromNow(minutes ?? _config.LeaseMinutes);
        WriteWithRetry(() =>
        {
            using var database = _contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var entity = database.Tasks.SingleOrDefault(task => task.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            if (entity.Status != TaskStatus.Doing)
            {
                throw new FleetException($"{taskId} is not in progress", "not_in_progress");
            }

            entity.LeaseUntil = lease;
            entity.UpdatedAt = FleetTime.UtcNow();
            database.LogEvent(taskId, "heartbeat", actor, new { lease_until = lease });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask Checkpoint(
        string taskId,
        string note,
        string nextStep = "",
        string actor = "worker",
        bool extendLease = true)
    {
        WriteWithRetry(() =>
        {
            using var database = _contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var entity = database.Tasks.SingleOrDefault(task => task.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            if (entity.Status is not (TaskStatus.Doing or TaskStatus.Blocked))
            {
                throw new FleetException(
                    $"cannot checkpoint {taskId} in status {entity.Status.ToDb()}",
                    "invalid_state");
            }

            var stamp = FleetTime.UtcNow();
            var addition = $"\n[{stamp}] {note.Trim()}\n";
            if (!string.IsNullOrWhiteSpace(nextStep))
            {
                addition += $"NEXT: {nextStep.Trim()}\n";
            }

            entity.Checkpoint += addition;
            if (extendLease)
            {
                entity.LeaseUntil = FleetTime.MinutesFromNow(_config.LeaseMinutes);
            }

            entity.UpdatedAt = stamp;
            database.LogEvent(taskId, "checkpoint", actor, new { note, next = nextStep });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask Handoff(string taskId, string note, string nextStep, string actor = "worker")
    {
        _ = Checkpoint(taskId, note, nextStep, actor);
        WriteWithRetry(() =>
        {
            using var database = _contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var entity = database.Tasks.SingleOrDefault(task => task.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            entity.Status = TaskStatus.Ready;
            entity.Owner = null;
            entity.OwnerSession = null;
            entity.LeaseUntil = null;
            entity.UpdatedAt = FleetTime.UtcNow();
            database.LogEvent(taskId, "handoff", actor, new { next = nextStep });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask Submit(
        string taskId,
        string summary = "",
        string? head = null,
        string evidence = "",
        IReadOnlyList<string>? tests = null,
        string actor = "worker")
    {
        var task = GetTask(taskId);
        if (task.Status != TaskStatus.Doing)
        {
            throw new FleetException($"{taskId} is not in progress", "not_in_progress");
        }

        if (task.Worktree is not null)
        {
            if (!Directory.Exists(task.Worktree))
            {
                throw new FleetException($"worktree {task.Worktree} is missing", "worktree_error");
            }

            var status = GitRunner.Run(task.Worktree, "status", "--porcelain");
            if (status.ExitCode != 0)
            {
                throw new FleetException($"cannot inspect worktree {task.Worktree}", "git_failed");
            }

            if (!string.IsNullOrWhiteSpace(status.StdOut))
            {
                throw new FleetException(
                    $"worktree {task.Worktree} has uncommitted changes; commit them before submitting",
                    "dirty_worktree");
            }

            var actualHead = GitRunner.Out(task.Worktree, ["rev-parse", "HEAD"]) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(head)
                && actualHead.Length > 0
                && !string.Equals(head.Trim(), actualHead.Trim(), StringComparison.Ordinal))
            {
                throw new FleetException(
                    $"submitted head {head} does not match worktree HEAD {actualHead}",
                    "head_mismatch");
            }

            head = actualHead;
        }

        if (string.IsNullOrWhiteSpace(head))
        {
            throw new FleetException("a submit requires a commit HEAD", "missing_head");
        }

        var effectiveHead = head;
        WriteWithRetry(() =>
        {
            using var database = _contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var entity = database.Tasks.SingleOrDefault(item => item.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            entity.Status = TaskStatus.Review;
            entity.HeadSha = effectiveHead;
            entity.LeaseUntil = null;
            entity.Owner = null;
            entity.OwnerSession = null;
            entity.UpdatedAt = FleetTime.UtcNow();
            database.LogEvent(
                taskId,
                "submitted",
                actor,
                new { summary, head_sha = effectiveHead, evidence, tests = tests ?? [] });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask RecordReview(
        string taskId,
        string modelFamily,
        ReviewVerdict verdict,
        string? modelId = null,
        string summary = "",
        string findings = "",
        string? session = null,
        string? headSha = null,
        string actor = "fleet")
    {
        var task = GetTask(taskId);
        if (task.Status != TaskStatus.Review)
        {
            throw new FleetException(
                $"cannot review {taskId} in status {task.Status.ToDb()}",
                "invalid_state");
        }

        var effectiveHead = string.IsNullOrWhiteSpace(headSha) ? task.HeadSha : headSha;
        WriteWithRetry(() =>
        {
            using var database = _contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var entity = database.Tasks.SingleOrDefault(item => item.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            if (entity.Status != TaskStatus.Review)
            {
                throw new FleetException($"cannot review {taskId} in status {entity.Status.ToDb()}", "invalid_state");
            }

            database.Reviews.Add(new ReviewEntity
            {
                TaskId = taskId,
                At = FleetTime.UtcNow(),
                ModelFamily = modelFamily,
                ModelId = modelId,
                Verdict = verdict,
                Summary = summary,
                Findings = findings,
                Session = session,
                HeadSha = effectiveHead,
            });
            database.LogEvent(
                taskId,
                "review",
                actor,
                new { verdict = verdict.ToDb(), model = modelFamily, summary });
            if (verdict == ReviewVerdict.Block)
            {
                var stamp = FleetTime.UtcNow();
                var reason = !string.IsNullOrWhiteSpace(findings) ? findings : summary;
                entity.Status = TaskStatus.Ready;
                entity.Owner = null;
                entity.OwnerSession = null;
                entity.LeaseUntil = null;
                entity.Checkpoint += $"\n[{stamp}] REVIEW BLOCK ({modelFamily}): {reason}\n";
                entity.UpdatedAt = stamp;
                database.LogEvent(taskId, "review_blocked", actor, new { model = modelFamily });
            }

            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId, includeReviews: true);
    }

    public FleetTask RecordVerification(
        string taskId,
        VerificationStatus status,
        string evidence = "",
        string? session = null,
        string? headSha = null,
        string actor = "verifier")
    {
        var task = GetTask(taskId);
        if (task.Status != TaskStatus.Review)
        {
            throw new FleetException(
                $"cannot verify {taskId} in status {task.Status.ToDb()}",
                "invalid_state");
        }

        var effectiveHead = string.IsNullOrWhiteSpace(headSha) ? task.HeadSha : headSha;
        WriteWithRetry(() =>
        {
            using var database = _contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var entity = database.Tasks.SingleOrDefault(item => item.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            if (entity.Status != TaskStatus.Review)
            {
                throw new FleetException(
                    $"cannot verify {taskId} in status {entity.Status.ToDb()}",
                    "invalid_state");
            }

            database.Verifications.Add(new VerificationEntity
            {
                TaskId = taskId,
                At = FleetTime.UtcNow(),
                Status = status,
                Evidence = evidence,
                Session = session,
                HeadSha = effectiveHead,
            });
            database.LogEvent(taskId, "verification", actor, new { status = status.ToDb() });
            if (status == VerificationStatus.Fail)
            {
                var stamp = FleetTime.UtcNow();
                entity.Status = TaskStatus.Ready;
                entity.Owner = null;
                entity.OwnerSession = null;
                entity.LeaseUntil = null;
                entity.Checkpoint += $"\n[{stamp}] VERIFICATION FAIL: {evidence}\n";
                entity.UpdatedAt = stamp;
            }

            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId, includeReviews: true);
    }

    public FleetTask Finish(
        string taskId,
        string summary = "",
        string? degradedReason = null,
        bool force = false,
        string actor = "fleet")
    {
        var task = GetTask(taskId);
        if (task.Status != TaskStatus.Review)
        {
            throw new FleetException(
                $"cannot finish {taskId} in status {task.Status.ToDb()}",
                "invalid_state");
        }

        var delivery = task.Delivery;
        if (HasRemote && delivery?.Merged != true)
        {
            throw new FleetException(
                $"{taskId} has no merged remote delivery; push the branch, open a PR/MR, "
                + "wait for green CI and approval, then merge it before finishing",
                "delivery_incomplete");
        }

        if (task.ReviewCount > 0 && task.Approvals < task.ReviewCount)
        {
            if (task.Approvals < 1 || string.IsNullOrWhiteSpace(degradedReason))
            {
                throw new FleetException(
                    $"{taskId} has {task.Approvals}/{task.ReviewCount} approving reviewers; "
                    + "wait for review or record a degraded-review reason",
                    "review_incomplete");
            }
        }

        if (task.VerifyRequired && !task.Verified)
        {
            throw new FleetException($"{taskId} requires a PASS verification", "verify_incomplete");
        }

        if (force && task.Risk != TaskRisk.Trivial)
        {
            throw new FleetException("--force is only allowed on trivial-risk tasks", "invalid_force");
        }

        if (!string.IsNullOrWhiteSpace(task.Worktree) && Directory.Exists(task.Worktree))
        {
            var status = GitRunner.Run(task.Worktree, "status", "--porcelain");
            if (!string.IsNullOrWhiteSpace(status.StdOut))
            {
                throw new FleetException("worktree has uncommitted changes", "dirty_worktree");
            }

            var actual = GitRunner.Out(task.Worktree, ["rev-parse", "HEAD"]) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(task.HeadSha)
                && actual.Length > 0
                && !string.Equals(actual, task.HeadSha, StringComparison.Ordinal))
            {
                throw new FleetException("worktree moved after review", "candidate_moved");
            }
        }

        var stamp = FleetTime.UtcNow();
        WriteWithRetry(() =>
        {
            using var database = _contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var entity = database.Tasks.SingleOrDefault(item => item.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            entity.Status = TaskStatus.Done;
            entity.CompletedAt = stamp;
            entity.UpdatedAt = stamp;
            if (delivery?.Merged == true)
            {
                entity.IntegratedAt = delivery.MergedAt;
                entity.IntegrationSha = delivery.MergeSha;
            }
            entity.Owner = null;
            entity.OwnerSession = null;
            entity.LeaseUntil = null;
            database.LogEvent(
                taskId,
                "finished",
                actor,
                new
                {
                    summary,
                    degraded_reason = degradedReason,
                    approvals = task.Approvals,
                    required = task.ReviewCount,
                    delivery_url = delivery?.Url,
                    merge_sha = delivery?.MergeSha,
                });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId, includeReviews: true);
    }

    public FleetTask BlockTask(string taskId, string reason, string actor = "fleet")
    {
        WriteWithRetry(() =>
        {
            using var database = _contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var entity = database.Tasks.SingleOrDefault(item => item.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            var integrationBlock = entity.Status == TaskStatus.Done
                                   && (reason.StartsWith("merge conflict", StringComparison.Ordinal)
                                       || reason.StartsWith("integration branch", StringComparison.Ordinal));
            if (entity.Status is TaskStatus.Done or TaskStatus.Cancelled && !integrationBlock)
            {
                throw new FleetException(
                    $"cannot block {taskId} in status {entity.Status.ToDb()}",
                    "invalid_state");
            }

            entity.Status = TaskStatus.Blocked;
            entity.BlockedReason = reason;
            entity.Owner = null;
            entity.OwnerSession = null;
            entity.LeaseUntil = null;
            entity.UpdatedAt = FleetTime.UtcNow();
            database.LogEvent(taskId, "blocked", actor, new { reason });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask CancelTask(string taskId, string reason, string actor = "fleet")
    {
        WriteWithRetry(() =>
        {
            using var database = _contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var entity = database.Tasks.SingleOrDefault(item => item.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            if (entity.Status is TaskStatus.Done or TaskStatus.Cancelled)
            {
                throw new FleetException(
                    $"cannot cancel {taskId} in status {entity.Status.ToDb()}",
                    "invalid_state");
            }

            if (entity.Status is TaskStatus.Doing or TaskStatus.Review)
            {
                throw new FleetException(
                    $"cannot cancel {taskId} while {entity.Status.ToDb()}; block or finish it first",
                    "invalid_state");
            }

            entity.Status = TaskStatus.Cancelled;
            entity.BlockedReason = reason;
            entity.Owner = null;
            entity.OwnerSession = null;
            entity.LeaseUntil = null;
            entity.UpdatedAt = FleetTime.UtcNow();
            database.LogEvent(taskId, "cancelled", actor, new { reason });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask Unblock(string taskId, string actor = "fleet")
    {
        WriteWithRetry(() =>
        {
            using var database = _contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var entity = database.Tasks.SingleOrDefault(item => item.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            if (entity.Status != TaskStatus.Blocked)
            {
                throw new FleetException($"{taskId} is not blocked", "invalid_state");
            }

            entity.Status = TaskStatus.Ready;
            entity.BlockedReason = null;
            entity.Attempts = 0;
            entity.Owner = null;
            entity.OwnerSession = null;
            entity.LeaseUntil = null;
            entity.UpdatedAt = FleetTime.UtcNow();
            database.LogEvent(taskId, "unblocked", actor);
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask Retry(string taskId, string actor = "fleet")
    {
        WriteWithRetry(() =>
        {
            using var database = _contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var entity = database.Tasks.SingleOrDefault(item => item.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            if (entity.Status is TaskStatus.Done or TaskStatus.Cancelled)
            {
                throw new FleetException(
                    $"cannot retry {taskId} in status {entity.Status.ToDb()}",
                    "invalid_state");
            }

            entity.Attempts = 0;
            entity.Status = TaskStatus.Ready;
            entity.BlockedReason = null;
            entity.Owner = null;
            entity.OwnerSession = null;
            entity.LeaseUntil = null;
            entity.UpdatedAt = FleetTime.UtcNow();
            database.LogEvent(taskId, "retry", actor);
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public IReadOnlyList<RecoveredTask> Recover(string actor = "fleetd")
    {
        List<(string Id, int Attempts)> expired;
        using (var database = _contexts.Create())
        {
            expired = database.Tasks
                .AsNoTracking()
                .Where(task => task.Status == TaskStatus.Doing)
                .Select(task => new { task.Id, task.Attempts, task.LeaseUntil })
                .AsEnumerable()
                .Where(task => FleetTime.Parse(task.LeaseUntil) is null
                               || FleetTime.Parse(task.LeaseUntil) < DateTimeOffset.UtcNow)
                .Select(task => (task.Id, task.Attempts))
                .ToList();
        }

        var recovered = new List<RecoveredTask>();
        foreach (var (id, attempts) in expired)
        {
            var newStatus = attempts >= _config.MaxAttempts ? TaskStatus.Blocked : TaskStatus.Ready;
            var reason = newStatus == TaskStatus.Blocked
                ? $"lease expired after {attempts} attempts"
                : null;
            WriteWithRetry(() =>
            {
                using var database = _contexts.Create();
                using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
                var entity = database.Tasks.SingleOrDefault(task => task.Id == id)
                             ?? throw new FleetException($"unknown task {id}", "unknown_task");
                if (entity.Status != TaskStatus.Doing)
                {
                    return false;
                }

                var stamp = FleetTime.UtcNow();
                entity.Status = newStatus;
                entity.BlockedReason = reason;
                entity.Owner = null;
                entity.OwnerSession = null;
                entity.LeaseUntil = null;
                entity.Checkpoint += $"\n[{stamp}] LEASE EXPIRED after {attempts} attempt(s); requeued.\n";
                entity.UpdatedAt = stamp;
                database.LogEvent(
                    id,
                    "lease_expired",
                    actor,
                    new { attempts, requeued = newStatus == TaskStatus.Ready });
                database.SaveChanges();
                transaction.Commit();
                return true;
            });
            recovered.Add(new RecoveredTask { Id = id, Status = newStatus, Reason = reason });
        }

        return recovered;
    }

    private FleetTask DoClaim(
        string taskId,
        string owner,
        string? session,
        int leaseMinutes,
        CapacitySnapshot capacitySnapshot,
        bool internalRetry = false)
    {
        var lease = FleetTime.MinutesFromNow(leaseMinutes);
        var worktree = WorktreePath(taskId);
        var branch = BranchName(taskId);
        WriteWithRetry(() =>
        {
            using var database = _contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var task = GetTask(database, taskId);
            var active = ActiveWorkItems(database);
            var capacity = FleetCapacity.Plan(
                _config,
                capacitySnapshot,
                active.Select(static work => work.Size));
            var reason = ClaimReason(task, active, capacity);
            if (reason is not null)
            {
                throw new FleetException($"cannot claim {taskId}: {reason}", "not_claimable");
            }

            var entity = database.Tasks.Single(candidate => candidate.Id == taskId);
            if (entity.Status != TaskStatus.Ready)
            {
                throw new FleetException(
                    $"cannot claim {taskId}: task is no longer ready",
                    "not_claimable");
            }

            entity.Status = TaskStatus.Doing;
            entity.Owner = owner;
            entity.OwnerSession = session;
            entity.LeaseUntil = lease;
            entity.Attempts++;
            entity.UpdatedAt = FleetTime.UtcNow();
            entity.BlockedReason = null;
            entity.Worktree = worktree;
            entity.Branch = branch;
            database.LogEvent(
                taskId,
                "claimed",
                owner,
                new
                {
                    session,
                    lease_until = lease,
                    capacity = new
                    {
                        mode = capacity.Mode,
                        load = capacity.Load,
                        max_load = capacity.MaxLoad,
                    },
                });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });

        try
        {
            worktree = EnsureWorktree(taskId);
        }
        catch (Exception)
        {
            WriteWithRetry(() =>
            {
                using var database = _contexts.Create();
                using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
                var entity = database.Tasks.SingleOrDefault(item => item.Id == taskId);
                if (entity is not null)
                {
                    if (internalRetry)
                    {
                        // The rescan retried this claim internally, so that
                        // pass must not consume the task's retry budget.
                        entity.Attempts = Math.Max(0, entity.Attempts - 1);
                    }

                    entity.Status = TaskStatus.Ready;
                    entity.Owner = null;
                    entity.OwnerSession = null;
                    entity.LeaseUntil = null;
                    entity.Worktree = null;
                    entity.Branch = null;
                    entity.UpdatedAt = FleetTime.UtcNow();
                    database.LogEvent(taskId, "claim_reverted", owner, new { reason = "worktree_failed" });
                    database.SaveChanges();
                }

                transaction.Commit();
                return true;
            });
            throw;
        }

        WriteWithRetry(() =>
        {
            using var database = _contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var entity = database.Tasks.SingleOrDefault(item => item.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            entity.Worktree = worktree;
            database.LogEvent(
                taskId,
                "worktree_ready",
                owner,
                new { worktree, branch = BranchName(taskId) });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }
}
