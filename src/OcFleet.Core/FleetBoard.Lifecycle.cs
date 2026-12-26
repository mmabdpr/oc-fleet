using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace OcFleet.Core;

public sealed partial class FleetBoard
{
    // A failed automatic promotion restores the attempt it consumed, so the
    // retry budget alone cannot stop a worktree failure that never clears.
    // Bound repeated promotion failures instead: after this many the task is
    // blocked with a visible reason instead of being retried forever.
    private const int MaxPromotionFailures = 3;

    public FleetTask? ClaimNext(
        string owner = "fleet-worker",
        string? session = null,
        int? leaseMinutes = null)
    {
        var lease = leaseMinutes ?? _config.LeaseMinutes;
        CapacitySnapshot capacity = DetectCapacity();
        for (var pass = 0; pass < 2; pass++)
        {
            (FleetTask[] candidates, FleetTask[] backlogCandidates) = LoadClaimCandidates(capacity);
            var retryWorktree = false;
            if (TryClaimReady(candidates, owner, session, lease, capacity, internalRetry: pass > 0, ref retryWorktree) is { } claimed)
            {
                return claimed;
            }

            if (retryWorktree)
            {
                continue;
            }

            // No ready task was claimable. Pull the highest-priority
            // actionable backlog task instead of idling until a human
            // promotes it. DoClaim re-checks every guard in the same
            // transaction that records the status change and the claim.
            if (TryClaimBacklog(backlogCandidates, owner, session, lease, capacity, internalRetry: pass > 0, ref retryWorktree) is { } backlogClaimed)
            {
                return backlogClaimed;
            }

            if (!retryWorktree)
            {
                return null;
            }
        }

        return null;
    }

    private (FleetTask[] Candidates, FleetTask[] BacklogCandidates) LoadClaimCandidates(CapacitySnapshot capacity)
    {
        using FleetDbContext database = _store.Create();
        IReadOnlySet<string> archived = ArchivedIds();
        FleetTask[] candidates = ListTasks(database, _clock, TaskStatus.Ready, archived: archived)
            .Where(static task => task.DepsDone
                                  && task.QuotaWait is null
                                  && !task.Tags.Contains(FleetValues.NeedsUserDecisionTag, StringComparer.Ordinal))
            .ToArray();
        FleetTask[] backlogCandidates = ActionableBacklogTasks(database, archived, capacity);
        return (candidates, backlogCandidates);
    }

    private FleetTask? TryClaimReady(
        FleetTask[] candidates,
        string owner,
        string? session,
        int lease,
        CapacitySnapshot capacity,
        bool internalRetry,
        ref bool retryWorktree)
    {
        foreach (FleetTask candidate in candidates)
        {
            if (ClaimRules.RetryLimitReached(candidate.Attempts, _config.MaxAttempts))
            {
                BlockTask(candidate.Id, ClaimRules.RetryLimitReason, owner);
                continue;
            }

            ClaimAttempt attempt = AttemptClaim(
                candidate.Id,
                owner,
                session,
                lease,
                capacity,
                internalRetry: internalRetry,
                promoteBacklog: false);
            if (attempt.Claimed is not null)
            {
                return attempt.Claimed;
            }

            retryWorktree |= attempt.RetryWorktree;
        }

        return null;
    }

    private FleetTask? TryClaimBacklog(
        FleetTask[] backlogCandidates,
        string owner,
        string? session,
        int lease,
        CapacitySnapshot capacity,
        bool internalRetry,
        ref bool retryWorktree)
    {
        foreach (FleetTask candidate in backlogCandidates)
        {
            ClaimAttempt attempt = AttemptClaim(
                candidate.Id,
                owner,
                session,
                lease,
                capacity,
                internalRetry: internalRetry,
                promoteBacklog: true);
            if (attempt.Claimed is not null)
            {
                return attempt.Claimed;
            }

            // A failed worktree reverts the promotion to backlog, so the
            // next pass can retry without consuming the retry budget.
            retryWorktree |= attempt.RetryWorktree;
        }

        return null;
    }

    private ClaimAttempt AttemptClaim(
        string taskId,
        string owner,
        string? session,
        int lease,
        CapacitySnapshot capacity,
        bool internalRetry,
        bool promoteBacklog)
    {
        try
        {
            return new ClaimAttempt(
                DoClaim(
                    taskId,
                    owner,
                    session,
                    lease,
                    capacity,
                    internalRetry,
                    promoteBacklog),
                RetryWorktree: false);
        }
        catch (FleetException exception)
        {
            // A worktree failure reverted the claim to its original status, so
            // rescan once instead of leaving the task unclaimed. Any other
            // claim refusal means another worker won the race or the
            // candidate became stale.
            return new ClaimAttempt(
                null,
                RetryWorktree: ClaimRules.RetryOnWorktreeFailure(exception.Code));
        }
    }

    private sealed record ClaimAttempt(FleetTask? Claimed, bool RetryWorktree);

    private FleetTask[] ActionableBacklogTasks(
        FleetDbContext database,
        IReadOnlySet<string> archived,
        CapacitySnapshot capacitySnapshot)
    {
        IReadOnlyList<ActiveWork> active = ActiveWorkItems(database);
        CapacityPlan capacity = FleetCapacity.Plan(
            _config,
            capacitySnapshot,
            active.Select(static work => work.Size));
        return ListTasks(database, _clock, TaskStatus.Backlog, archived: archived)
            .Where(task => BacklogPromotionReason(task, active, capacity) is null)
            .ToArray();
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

    internal string? BacklogPromotionReason(
        FleetTask task,
        IReadOnlyList<FleetBoard.ActiveWork> active,
        CapacityPlan capacity) =>
        BacklogPromotionReason(
            task.Id,
            task.Acceptance,
            task.Attempts,
            task.Size,
            task.Owner,
            task.DepsDone,
            task.Touches,
            active,
            capacity,
            _config.MaxAttempts,
            task.Tags);

    internal static string? BacklogPromotionReason(
        string taskId,
        string acceptance,
        int attempts,
        TaskSize size,
        string? owner,
        bool depsDone,
        IReadOnlyList<string> touches,
        IReadOnlyList<FleetBoard.ActiveWork> active,
        CapacityPlan capacity,
        int maxAttempts,
        IReadOnlyList<string>? tags = null) =>
        ClaimRules.BacklogReason(
            taskId,
            acceptance,
            attempts,
            size,
            owner,
            depsDone,
            touches,
            active,
            capacity,
            maxAttempts,
            tags);

    public string ResolveBaseRef()
    {
        if (HasRemote)
        {
            // Remote-backed tasks branch from the remote base, not local
            // integration commits that have not been pushed yet.
            var remoteBase = $"origin/{BaseBranch()}";
            if (_git.RefExists(Root, remoteBase))
            {
                return remoteBase;
            }
        }

        using FleetDbContext database = _store.Create();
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
            if (!string.IsNullOrWhiteSpace(candidate) && _git.RefExists(Root, candidate))
            {
                return candidate;
            }
        }

        return "HEAD";
    }

    public string WorktreePath(string taskId) =>
        WorktreeRules.FullPath(Root, _config.WorktreeDir, taskId);

    public static string BranchName(string taskId) => $"fleet/{taskId}";

    public string EnsureWorktree(string taskId)
    {
        var path = WorktreeRules.ResolveManagedPath(
            Root,
            _config.WorktreeDir,
            WorktreePath(taskId));
        var gitDirectory = Path.Combine(path, ".git");
        WorktreePathPlan plan = WorktreeRules.PlanFor(
            _fileSystem.DirectoryExists(gitDirectory),
            _fileSystem.FileExists(gitDirectory),
            _fileSystem.DirectoryExists(path),
            _fileSystem.FileExists(path));
        if (plan == WorktreePathPlan.Reuse)
        {
            return path;
        }

        if (plan is WorktreePathPlan.DiscardDirectory or WorktreePathPlan.DiscardFile)
        {
            // An interrupted or failed `git worktree add` can leave a partial
            // checkout behind. The path is fleet-managed, so discard it
            // instead of making the task permanently unclaimable.
            RemoveWorktreePath(path);
        }

        _fileSystem.CreateDirectory(Path.GetDirectoryName(path)!);
        var branch = BranchName(taskId);
        var baseRef = ResolveBaseRef();
        var arguments = WorktreeRules.AddArguments(
            _git.BranchExists(Root, branch),
            branch,
            path,
            baseRef);
        GitResult result = _git.Run(Root, arguments);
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
        path = WorktreeRules.ResolveManagedPath(Root, _config.WorktreeDir, path);
        // A locked or damaged registration survives `worktree remove` and
        // keeps the branch checked out; unlock it first, then fall back to
        // deleting the directory and pruning the registration below.
        _ = _git.Run(Root, "worktree", "unlock", path);
        _ = _git.Run(Root, "worktree", "remove", "--force", path);
        try
        {
            WorktreeRemovalTarget target = WorktreeRules.RemovalTarget(
                _fileSystem.DirectoryExists(path),
                _fileSystem.FileExists(path));
            if (target == WorktreeRemovalTarget.Directory)
            {
                _fileSystem.DeleteDirectory(path, recursive: true);
            }
            else if (target == WorktreeRemovalTarget.File)
            {
                _fileSystem.DeleteFile(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FleetException(
                $"cannot discard stale worktree path {path}: {exception.Message}",
                "worktree_error");
        }

        _ = _git.Run(Root, "worktree", "prune");
    }

    public FleetTask AttachSession(string taskId, string session, string actor = "fleet")
    {
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            _ = GetTask(database, _clock, taskId);
            TaskEntity entity = database.Tasks.Single(task => task.Id == taskId);
            entity.OwnerSession = session;
            entity.UpdatedAt = FleetTime.Format(_clock.UtcNow);
            database.LogEvent(_clock, taskId, "session_attached", actor, new { session });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask Heartbeat(string taskId, int? minutes = null, string actor = "worker")
    {
        var lease = MinutesFromNow(minutes ?? _config.LeaseMinutes);
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = database.Tasks.SingleOrDefault(task => task.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            if (entity.Status != TaskStatus.Doing)
            {
                throw FleetException.NotInProgress(taskId);
            }

            entity.LeaseUntil = lease;
            entity.UpdatedAt = FleetTime.Format(_clock.UtcNow);
            database.LogEvent(_clock, taskId, "heartbeat", actor, new { lease_until = lease });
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
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = database.Tasks.SingleOrDefault(task => task.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            if (entity.Status is not (TaskStatus.Doing or TaskStatus.Blocked))
            {
                throw new FleetException(
                    $"cannot checkpoint {taskId} in status {entity.Status.ToDb()}",
                    "invalid_state");
            }

            var stamp = FleetTime.Format(_clock.UtcNow);
            var addition = $"\n[{stamp}] {note.Trim()}\n";
            if (!string.IsNullOrWhiteSpace(nextStep))
            {
                addition += $"NEXT: {nextStep.Trim()}\n";
            }

            entity.Checkpoint += addition;
            if (extendLease)
            {
                entity.LeaseUntil = MinutesFromNow(_config.LeaseMinutes);
            }

            entity.UpdatedAt = stamp;
            database.LogEvent(_clock, taskId, "checkpoint", actor, new { note, next = nextStep });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    /// <summary>
    /// Stores a worker's red, green, or skip claim as a task event with the
    /// worktree head it was recorded at. The command is never executed here.
    /// </summary>
    public FleetTask RecordTdd(string taskId, TddRecordRequest request)
    {
        if (TddRules.Validate(request) is { } problem)
        {
            throw new FleetException($"invalid test-first record: {problem}", "invalid_tdd_record");
        }

        // Read first for the unknown-task error; the status check runs inside the transaction below.
        FleetTask task = GetTask(taskId);

        // A missing head stays stored as null here; the submit gate owns whether a null head is acceptable.
        string? head = null;
        if (task.Worktree is not null && _fileSystem.DirectoryExists(task.Worktree))
        {
            head = _git.Out(task.Worktree, ["rev-parse", "HEAD"]);
        }

        var tests = request.Tests.Select(static name => name.Trim()).Where(static name => name.Length > 0).ToArray();
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = RequireTask(database, taskId);
            if (entity.Status != TaskStatus.Doing)
            {
                throw new FleetException(
                    $"cannot record test-first state for {taskId} in status {entity.Status.ToDb()}",
                    "invalid_state");
            }

            database.LogEvent(
                _clock,
                taskId,
                TddRules.EventKind(request.Kind),
                request.Actor,
                new
                {
                    command = request.Command.Trim(),
                    tests,
                    reason = request.Reason.Trim(),
                    head_sha = head,
                });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask Handoff(string taskId, string note, string nextStep, string actor = "worker")
    {
        _ = Checkpoint(taskId, note, nextStep, actor);
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = RequireTask(database, taskId);
            entity.Status = TaskStatus.Ready;
            entity.Owner = null;
            entity.OwnerSession = null;
            entity.LeaseUntil = null;
            entity.UpdatedAt = FleetTime.Format(_clock.UtcNow);
            database.LogEvent(_clock, taskId, "handoff", actor, new { next = nextStep });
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
        FleetTask task = GetTask(taskId);
        SubmitRules.RequireDoing(taskId, task.Status);

        string? actualHead = null;
        if (task.Worktree is not null)
        {
            SubmitRules.RequireWorktree(
                task.Worktree,
                _fileSystem.DirectoryExists(task.Worktree));
            GitResult status = _git.Run(task.Worktree, "status", "--porcelain");
            SubmitRules.RequireClean(task.Worktree, status);
            actualHead = _git.Out(task.Worktree, ["rev-parse", "HEAD"]);
        }

        var effectiveHead = SubmitRules.ResolveHead(task.Worktree, head, actualHead);
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = RequireTask(database, taskId);
            if (_config.TddEnabled)
            {
                var gitRoot = task.Worktree ?? Root;
                var evidenceRows = database.Events
                    .AsNoTracking()
                    .Where(item => item.TaskId == taskId && item.Kind.StartsWith("tdd_"))
                    .OrderBy(item => item.Id)
                    .Select(item => new { item.Kind, item.DataJson })
                    .ToArray();
                TddEvidence[] parsed = [.. evidenceRows.Select(row => TddSubmitGate.Parse(row.Kind, row.DataJson))];
                var criteria = TddSubmitGate.Criteria(entity.Acceptance);
                var code = TddSubmitGate.Evaluate(
                    parsed,
                    effectiveHead,
                    (red, tip) => _git.Run(gitRoot, "merge-base", "--is-ancestor", red, tip).ExitCode == 0,
                    criteria);
                if (code is not null)
                {
                    var detail = code == TddSubmitGate.MappingIncomplete ? TddSubmitGate.FirstUnmappedCriterion(parsed, criteria) : null;
                    throw new FleetException(TddSubmitGate.Message(taskId, code, detail), code);
                }
            }

            entity.Status = TaskStatus.Review;
            entity.HeadSha = effectiveHead;
            entity.LeaseUntil = null;
            entity.Owner = null;
            entity.OwnerSession = null;
            entity.UpdatedAt = FleetTime.Format(_clock.UtcNow);
            database.LogEvent(_clock,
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
        FleetTask task = GetTask(taskId);
        ReviewRules.RequireReview(taskId, task.Status);
        var effectiveHead = ReviewRules.ResolveHead(task.HeadSha, headSha);
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = RequireTask(database, taskId);
            ReviewRules.RequireReview(taskId, entity.Status);

            database.Reviews.Add(new ReviewEntity
            {
                TaskId = taskId,
                At = FleetTime.Format(_clock.UtcNow),
                ModelFamily = modelFamily,
                ModelId = modelId,
                Verdict = verdict,
                Summary = summary,
                Findings = findings,
                Session = session,
                HeadSha = effectiveHead,
            });
            database.LogEvent(_clock,
                taskId,
                "review",
                actor,
                new { verdict = verdict.ToDb(), model = modelFamily, summary });
            if (ReviewRules.RequiresRework(verdict))
            {
                var stamp = FleetTime.Format(_clock.UtcNow);
                var reason = ReviewRules.BlockReason(summary, findings);
                entity.Status = TaskStatus.Ready;
                entity.Owner = null;
                entity.OwnerSession = null;
                entity.LeaseUntil = null;
                entity.Checkpoint += ReviewRules.BlockCheckpoint(stamp, modelFamily, reason);
                entity.UpdatedAt = stamp;
                database.LogEvent(_clock, taskId, "review_blocked", actor, new { model = modelFamily });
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
        FleetTask task = GetTask(taskId);
        VerificationRules.RequireReview(taskId, task.Status);
        var effectiveHead = VerificationRules.ResolveHead(task.HeadSha, headSha);
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = RequireTask(database, taskId);
            VerificationRules.RequireReview(taskId, entity.Status);

            database.Verifications.Add(new VerificationEntity
            {
                TaskId = taskId,
                At = FleetTime.Format(_clock.UtcNow),
                Status = status,
                Evidence = evidence,
                Session = session,
                HeadSha = effectiveHead,
            });
            database.LogEvent(_clock, taskId, "verification", actor, new { status = status.ToDb() });
            if (VerificationRules.RequiresRework(status))
            {
                var stamp = FleetTime.Format(_clock.UtcNow);
                entity.Status = TaskStatus.Ready;
                entity.Owner = null;
                entity.OwnerSession = null;
                entity.LeaseUntil = null;
                entity.Checkpoint += VerificationRules.FailCheckpoint(stamp, evidence);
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
        FleetTask task = GetTask(taskId);
        (DeliveryRecord? delivery, NoDiffFinish? noDiff) = ValidateFinishPreconditions(
            taskId,
            task,
            degradedReason,
            force);
        ValidateFinishWorktree(task);
        var stamp = FleetTime.Format(_clock.UtcNow);
        WriteWithRetry(_clock, () => PersistFinish(
            taskId,
            summary,
            degradedReason,
            actor,
            task,
            delivery,
            noDiff,
            stamp));
        return GetTask(taskId, includeReviews: true);
    }

    private (DeliveryRecord? Delivery, NoDiffFinish? NoDiff) ValidateFinishPreconditions(
        string taskId,
        FleetTask task,
        string? degradedReason,
        bool force)
    {
        FinishRules.RequireReview(taskId, task.Status);
        DeliveryRecord? delivery = task.Delivery;
        var remoteDeliveryMissing = HasRemote && delivery?.Merged != true;
        string? noDiffDetail = null;
        NoDiffFinish? noDiff = remoteDeliveryMissing ? NoDiffBase(task, delivery, out noDiffDetail) : null;
        FinishRules.RequireMergedDeliveryOrNoDiff(
            taskId,
            remoteDeliveryMissing,
            noDiff is not null,
            noDiffDetail);
        FinishRules.RequireReviews(
            taskId,
            task.ReviewCount,
            task.Approvals,
            degradedReason);
        FinishRules.RequireVerification(taskId, task.VerifyRequired, task.Verified);
        FinishRules.RequireForce(force, task.Risk);
        return (delivery, noDiff);
    }

    private void ValidateFinishWorktree(FleetTask task)
    {
        if (!string.IsNullOrWhiteSpace(task.Worktree) && _fileSystem.DirectoryExists(task.Worktree))
        {
            GitResult status = _git.Run(task.Worktree, "status", "--porcelain");
            FinishRules.RequireCleanWorktree(status.StdOut);
            var actual = _git.Out(task.Worktree, ["rev-parse", "HEAD"]) ?? string.Empty;
            FinishRules.RequireHeadUnmoved(task.HeadSha, actual);
        }
    }

    private bool PersistFinish(
        string taskId,
        string summary,
        string? degradedReason,
        string actor,
        FleetTask task,
        DeliveryRecord? delivery,
        NoDiffFinish? noDiff,
        string stamp)
    {
        using FleetDbContext database = _store.Create();
        using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
        TaskEntity entity = RequireTask(database, taskId);
        entity.Status = TaskStatus.Done;
        entity.CompletedAt = stamp;
        entity.UpdatedAt = stamp;
        if (delivery?.Merged == true)
        {
            entity.IntegratedAt = delivery.MergedAt;
            entity.IntegrationSha = delivery.MergeSha;
        }
        else if (noDiff is not null)
        {
            entity.IntegratedAt = stamp;
            entity.IntegrationSha = noDiff.HeadSha;
        }

        entity.Owner = null;
        entity.OwnerSession = null;
        entity.LeaseUntil = null;
        if (noDiff is not null)
        {
            database.LogEvent(_clock,
                taskId,
                "finish_no_diff",
                actor,
                new { base_ref = noDiff.BaseRef, ahead = 0 });
        }

        database.LogEvent(_clock,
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
                no_diff_base = noDiff?.BaseRef,
            });
        database.SaveChanges();
        transaction.Commit();
        return true;
    }

    /// <summary>
    /// A report-only task changes no tracked files, so its branch is identical
    /// to the delivery base and no pull/merge request can exist. Prove that
    /// locally from git history: the task branch has zero commits ahead of the
    /// remote delivery base. Returns the resolved base ref and head as the
    /// integration evidence, or null when the branch has its own commits, the
    /// worktree is missing, or <c>origin/&lt;base&gt;</c> cannot be resolved; in
    /// that case the normal remote-delivery gate applies.
    /// </summary>
    private NoDiffFinish? NoDiffBase(
        FleetTask task,
        DeliveryRecord? delivery,
        out string? incompleteDetail)
    {
        incompleteDetail = "the task worktree is missing";
        if (string.IsNullOrWhiteSpace(task.Worktree) || !_fileSystem.DirectoryExists(task.Worktree))
        {
            return null;
        }

        var baseBranch = delivery?.BaseBranchOverride;
        if (string.IsNullOrWhiteSpace(baseBranch))
        {
            baseBranch = BaseBranch();
        }

        // A remote-backed board must prove equality against the pushed base.
        // Comparing with the local base would let a branch whose commits were
        // merged only locally finish as no-diff with no remote delivery.
        var baseRef = $"origin/{baseBranch}";
        if (!_git.RefExists(task.Worktree, baseRef))
        {
            incompleteDetail = $"{baseRef} cannot be resolved";
            return null;
        }

        // Count the task branch, not the worktree HEAD: a detached or
        // other-ref worktree must not let the task branch's commits hide.
        var branchRef = $"refs/heads/{task.Branch}";
        var ahead = _git.Out(task.Worktree, ["rev-list", "--count", $"{baseRef}..{branchRef}"]);
        if (ahead is null)
        {
            // git exits non-zero when the branch ref cannot be resolved, so the
            // count is absent. Name the unresolvable ref instead of
            // interpolating an empty count; the refusal stays fail-closed.
            incompleteDetail = $"cannot resolve {branchRef}";
            return null;
        }

        if (ahead != "0")
        {
            incompleteDetail = $"{branchRef} is {ahead} commit(s) ahead of {baseRef}";
            return null;
        }

        incompleteDetail = null;
        var headSha = _git.Out(task.Worktree, ["rev-parse", baseRef])!;
        return new NoDiffFinish(baseRef, headSha);
    }

    private sealed record NoDiffFinish(string BaseRef, string HeadSha);

    public FleetTask BlockTask(string taskId, string reason, string actor = "fleet")
    {
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = database.Tasks.SingleOrDefault(item => item.Id == taskId)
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
            if (!integrationBlock && FleetValues.AsksForUserDecision(reason))
            {
                entity.TagsJson = FleetMapping.SerializeTags(
                    FleetValues.WithNeedsUserDecisionTag(FleetMapping.ParseTags(entity.TagsJson)));
            }

            entity.Owner = null;
            entity.OwnerSession = null;
            entity.LeaseUntil = null;
            entity.UpdatedAt = FleetTime.Format(_clock.UtcNow);
            database.LogEvent(_clock, taskId, "blocked", actor, new { reason });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask CancelTask(string taskId, string reason, string actor = "fleet")
    {
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = database.Tasks.SingleOrDefault(item => item.Id == taskId)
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
            entity.UpdatedAt = FleetTime.Format(_clock.UtcNow);
            database.LogEvent(_clock, taskId, "cancelled", actor, new { reason });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask Unblock(string taskId, string actor = "fleet")
    {
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = database.Tasks.SingleOrDefault(item => item.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            if (entity.Status != TaskStatus.Blocked)
            {
                throw new FleetException($"{taskId} is not blocked", "invalid_state");
            }

            entity.Status = TaskStatus.Ready;
            entity.BlockedReason = null;
            entity.TagsJson = FleetMapping.SerializeTags(
                FleetValues.WithoutNeedsUserDecisionTag(FleetMapping.ParseTags(entity.TagsJson)));
            entity.Attempts = 0;
            entity.Owner = null;
            entity.OwnerSession = null;
            entity.LeaseUntil = null;
            entity.UpdatedAt = FleetTime.Format(_clock.UtcNow);
            database.LogEvent(_clock, taskId, "unblocked", actor);
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask Retry(string taskId, string actor = "fleet")
    {
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = database.Tasks.SingleOrDefault(item => item.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            if (entity.Status is TaskStatus.Done or TaskStatus.Cancelled)
            {
                throw new FleetException(
                    $"cannot retry {taskId} in status {entity.Status.ToDb()}",
                    "invalid_state");
            }

            var priority = PriorityScale.Clamp(entity.Priority);
            entity.Priority = priority;
            if (entity.Status != TaskStatus.Ready && PriorityScale.IsHighPriority(priority))
            {
                RescaleActivePriorities(database, taskId, priority);
            }

            entity.Attempts = 0;
            entity.Status = TaskStatus.Ready;
            entity.BlockedReason = null;
            entity.TagsJson = FleetMapping.SerializeTags(
                FleetValues.WithoutNeedsUserDecisionTag(FleetMapping.ParseTags(entity.TagsJson)));
            entity.Owner = null;
            entity.OwnerSession = null;
            entity.LeaseUntil = null;
            entity.UpdatedAt = FleetTime.Format(_clock.UtcNow);
            database.LogEvent(_clock, taskId, "retry", actor);
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public IReadOnlyList<RecoveredTask> Recover(string actor = "fleetd")
    {
        List<(string Id, int Attempts)> expired;
        using (FleetDbContext database = _store.Create())
        {
            expired = database.Tasks
                .AsNoTracking()
                .Where(task => task.Status == TaskStatus.Doing)
                .Select(task => new { task.Id, task.Attempts, task.LeaseUntil })
                .AsEnumerable()
                .Select(task => new { task.Id, task.Attempts, Lease = FleetTime.Parse(task.LeaseUntil) })
                .Where(task => task.Lease is null
                               || task.Lease.GetValueOrDefault() < _clock.UtcNow)
                .Select(task => (task.Id, task.Attempts))
                .ToList();
        }

        // Only tasks the write actually released are reported; a lease renewed
        // after the scan is left alone.
        return expired
            .Select(task =>
            {
                TaskStatus newStatus = task.Attempts >= _config.MaxAttempts ? TaskStatus.Blocked : TaskStatus.Ready;
                var reason = newStatus == TaskStatus.Blocked
                    ? $"lease expired after {task.Attempts} attempts"
                    : null;
                return (
                    Released: RequeueExpired(task.Id, task.Attempts, newStatus, reason, actor),
                    Task: new RecoveredTask { Id = task.Id, Status = newStatus, Reason = reason });
            })
            .Where(result => result.Released)
            .Select(result => result.Task)
            .ToList();
    }

    /// <summary>
    /// Requeue every in-progress task whose owner session is dead: the host no
    /// longer knows it, or it has been idle longer than the configured grace.
    /// Alive and unknown owners are never touched. The task keeps its worktree
    /// and checkpoint; only the owner and lease are released.
    /// </summary>
    public IReadOnlyList<RecoveredTask> RecoverDeadOwners(ISessionLiveness liveness, string actor = "fleetd")
    {
        DateTimeOffset now = _clock.UtcNow;
        var grace = TimeSpan.FromMinutes(_config.OwnerIdleGraceMinutes);
        List<(string Id, SessionLiveness Reading)> dead;
        using (FleetDbContext database = _store.Create())
        {
            dead = database.Tasks
                .AsNoTracking()
                .Where(task => task.Status == TaskStatus.Doing)
                .Select(task => task.Id)
                .AsEnumerable()
                .Select(id => (Id: id, Reading: liveness.Read(id)))
                .Where(entry => entry.Reading.IsDead(now, grace))
                .ToList();
        }

        var recovered = new List<RecoveredTask>();
        foreach ((var id, SessionLiveness? reading) in dead)
        {
            if (RequeueDeadOwner(id, reading, actor) is { } released)
            {
                recovered.Add(released);
            }
        }

        return recovered;
    }

    /// <summary>
    /// Release one task inside a single serializable write, but only when the
    /// row still carries the claim the reading was taken against and its lease
    /// is unexpired. A reassigned, renewed, or already released task is skipped.
    /// The requeue-or-block disposition comes from the validated row.
    /// </summary>
    private RecoveredTask? RequeueDeadOwner(string id, SessionLiveness reading, string actor) =>
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = RequireTask(database, id);
            DateTimeOffset now = _clock.UtcNow;
            if (entity.Status != TaskStatus.Doing
                || reading.Claim is not { } claim
                || !claim.Matches(entity)
                || FleetTime.Parse(entity.LeaseUntil) is not { } lease
                || lease <= now)
            {
                return null;
            }

            var attempts = entity.Attempts;
            TaskStatus newStatus = attempts >= _config.MaxAttempts ? TaskStatus.Blocked : TaskStatus.Ready;
            var reason = newStatus == TaskStatus.Blocked
                ? $"owner session ended after {attempts} attempts"
                : null;
            var stamp = FleetTime.Format(now);
            entity.Status = newStatus;
            entity.BlockedReason = reason;
            entity.Owner = null;
            entity.OwnerSession = null;
            entity.LeaseUntil = null;
            entity.Checkpoint += $"\n[{stamp}] DEAD OWNER after {attempts} attempt(s); owner session gone or idle; requeued.\n";
            entity.UpdatedAt = stamp;
            database.LogEvent(_clock,
                id,
                "dead_owner_requeued",
                actor,
                new { attempts, requeued = newStatus == TaskStatus.Ready });
            database.SaveChanges();
            transaction.Commit();
            return new RecoveredTask
            {
                Id = id,
                Status = newStatus,
                Reason = reason,
                Cause = "dead_owner_requeued",
            };
        });

    internal bool RequeueExpired(
        string id,
        int attempts,
        TaskStatus newStatus,
        string? reason,
        string actor) =>
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = RequireTask(database, id);
            // The scan ran outside this transaction: skip a task whose lease
            // was renewed or whose claim moved since.
            if (entity.Status != TaskStatus.Doing
                || entity.Attempts != attempts
                || (FleetTime.Parse(entity.LeaseUntil) is { } current && current >= _clock.UtcNow))
            {
                return false;
            }

            var stamp = FleetTime.Format(_clock.UtcNow);
            entity.Status = newStatus;
            entity.BlockedReason = reason;
            entity.Owner = null;
            entity.OwnerSession = null;
            entity.LeaseUntil = null;
            entity.Checkpoint += $"\n[{stamp}] LEASE EXPIRED after {attempts} attempt(s); requeued.\n";
            entity.UpdatedAt = stamp;
            database.LogEvent(_clock,
                id,
                "lease_expired",
                actor,
                new { attempts, requeued = newStatus == TaskStatus.Ready });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });

    private FleetTask DoClaim(
        string taskId,
        string owner,
        string? session,
        int leaseMinutes,
        CapacitySnapshot capacitySnapshot,
        bool internalRetry = false,
        bool promoteBacklog = false)
    {
        var lease = MinutesFromNow(leaseMinutes);
        var worktree = WorktreePath(taskId);
        var branch = BranchName(taskId);
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            FleetTask task = GetTask(database, _clock, taskId);
            IReadOnlyList<ActiveWork> active = ActiveWorkItems(database);
            CapacityPlan capacity = FleetCapacity.Plan(
                _config,
                capacitySnapshot,
                active.Select(static work => work.Size));
            var reason = promoteBacklog
                ? BacklogPromotionReason(task, active, capacity)
                : ClaimReason(task, active, capacity);
            if (reason is not null)
            {
                throw new FleetException($"cannot claim {taskId}: {reason}", "not_claimable");
            }

            TaskEntity entity = RequireTask(database, taskId);
            RequireStatus(
                entity,
                promoteBacklog ? TaskStatus.Backlog : TaskStatus.Ready,
                promoteBacklog
                    ? $"cannot claim {taskId}: task is no longer in backlog"
                    : $"cannot claim {taskId}: task is no longer ready",
                "not_claimable");

            if (promoteBacklog)
            {
                // Promotion changes board state only; task content is never
                // rewritten. The log makes the automatic status change
                // visible to the operator.
                var priority = PriorityScale.Clamp(entity.Priority);
                entity.Priority = priority;
                RescaleActivePriorities(database, taskId, priority);
                database.LogEvent(_clock,
                    taskId,
                    "promoted",
                    owner,
                    new { from = "backlog", priority });
            }

            entity.Status = TaskStatus.Doing;
            entity.Owner = owner;
            entity.OwnerSession = session;
            entity.LeaseUntil = lease;
            entity.Attempts++;
            entity.UpdatedAt = FleetTime.Format(_clock.UtcNow);
            entity.BlockedReason = null;
            entity.Worktree = worktree;
            entity.Branch = branch;
            database.LogEvent(_clock,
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
            WriteWithRetry(_clock, () =>
            {
                using FleetDbContext database = _store.Create();
                using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
                TaskEntity? entity = database.Tasks.SingleOrDefault(item => item.Id == taskId);
                if (entity is not null)
                {
                    WorktreeRecoveryDecision recovery = WorktreeRecoveryRules.Decide(
                        promoteBacklog,
                        internalRetry,
                        promoteBacklog ? PriorPromotionFailures(database, taskId) : 0,
                        entity.Attempts,
                        MaxPromotionFailures);
                    entity.Attempts = recovery.Attempts;
                    entity.Status = recovery.Status;
                    entity.BlockedReason = recovery.BlockedReason;
                    entity.Owner = null;
                    entity.OwnerSession = null;
                    entity.LeaseUntil = null;
                    entity.Worktree = null;
                    entity.Branch = null;
                    entity.UpdatedAt = FleetTime.Format(_clock.UtcNow);
                    database.LogEvent(_clock,
                        taskId,
                        recovery.EventKind,
                        owner,
                        new { reason = "worktree_failed", failures = recovery.Failures });
                    database.SaveChanges();
                }

                transaction.Commit();
                return true;
            });
            throw;
        }

        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = RequireTask(database, taskId);
            entity.Worktree = worktree;
            database.LogEvent(_clock,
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

    private static int PriorPromotionFailures(FleetDbContext database, string taskId)
    {
        // A backlog task only leaves backlog through a successful promotion
        // or this bound, so every promotion_reverted event in its history
        // belongs to the current failure run. Counting them keeps a
        // persistent worktree failure bounded without a schema change or
        // in-memory state.
        return database.Events
            .AsNoTracking()
            .Count(item => item.TaskId == taskId && item.Kind == "promotion_reverted");
    }

    internal static void RequireStatus(
        TaskEntity entity,
        TaskStatus expected,
        string message,
        string code = "invalid_state")
    {
        if (entity.Status != expected)
        {
            throw new FleetException(message, code);
        }
    }
}

/// <summary>One recorded test-first event, projected for the submit gate.</summary>
internal sealed record TddEvidence(string Kind, string Command, string[] Tests, string Reason, string? Head);

/// <summary>
/// Pure decision for the test-first submit gate. A submit passes when a recorded
/// red whose head is a distinct ancestor of the submitted head is followed by a
/// green with the same command or failing-test set, or when the latest record is
/// a skip with a reason. Anything malformed or unprovable does not qualify.
/// </summary>
internal static class TddSubmitGate
{
    public const string RedRequired = "tdd_red_required";
    public const string GreenRequired = "tdd_green_required";
    public const string SkipReasonRequired = "tdd_skip_reason_required";
    public const string MappingRequired = "tdd_mapping_required";
    public const string MappingIncomplete = "tdd_mapping_incomplete";
    public const string RevertRequired = "tdd_revert_required";

    /// <summary>Splits free-form acceptance text into one criterion per non-empty line, without list markers.</summary>
    public static string[] Criteria(string? acceptance) =>
    [
        .. (acceptance ?? string.Empty)
            .Split('\n')
            .Select(static line => line.Trim().TrimStart('-', '*', '\u2022').Trim())
            .Where(static line => line.Length > 0),
    ];

    /// <summary>The first criterion with no mapped tests, or null when every criterion is mapped.</summary>
    public static string? FirstUnmappedCriterion(IReadOnlyList<TddEvidence> events, IReadOnlyList<string> criteria) =>
        criteria.Where((criterion, index) => MappedTests(events, criterion, index).Count == 0).FirstOrDefault();

    public static TddEvidence Parse(string kind, string dataJson)
    {
        try
        {
            using var document = JsonDocument.Parse(dataJson);
            JsonElement root = document.RootElement;
            return new TddEvidence(
                kind,
                Text(root, "command") ?? string.Empty,
                Tests(root),
                Text(root, "reason") ?? string.Empty,
                Text(root, "head_sha"));
        }
        catch (JsonException)
        {
            return new TddEvidence(kind, string.Empty, [], string.Empty, null);
        }
    }

    /// <summary>Returns the stable error code that rejects the submit, or null to allow it.</summary>
    public static string? Evaluate(
        IReadOnlyList<TddEvidence> events,
        string submitHead,
        Func<string, string, bool> isAncestor,
        IReadOnlyList<string>? criteria = null)
    {
        var tip = submitHead.Trim();
        if (HasTrailingSkip(events))
        {
            return string.IsNullOrWhiteSpace(events[^1].Reason) ? SkipReasonRequired : null;
        }

        var sawEligibleRed = false;
        for (var index = 0; index < events.Count; index++)
        {
            TddEvidence red = events[index];
            if (!IsEligibleRed(red, tip, isAncestor))
            {
                continue;
            }

            sawEligibleRed = true;
            if (HasMatchingGreen(events, index, red))
            {
                return criteria is { Count: > 0 } ? Proof(events, tip, isAncestor, criteria) : null;
            }
        }

        return sawEligibleRed ? GreenRequired : RedRequired;
    }

    private static bool HasTrailingSkip(IReadOnlyList<TddEvidence> events) =>
        events.Count > 0 && events[^1].Kind == "tdd_skip";

    private static bool IsEligibleRed(
        TddEvidence red,
        string tip,
        Func<string, string, bool> isAncestor)
    {
        var head = red.Head?.Trim();
        return red.Kind == "tdd_red"
               && !string.IsNullOrEmpty(head)
               && !string.Equals(head, tip, StringComparison.Ordinal)
               && isAncestor(head, tip);
    }

    private static bool HasMatchingGreen(
        IReadOnlyList<TddEvidence> events,
        int index,
        TddEvidence red) =>
        events.Skip(index + 1).Any(green => green.Kind == "tdd_green" && Matches(red, green));

    public static string Message(string taskId, string code, string? detail = null) => code switch
    {
        RedRequired => $"{taskId} needs a recorded red whose commit precedes the submitted head",
        GreenRequired => $"{taskId} needs a recorded green matching the red command or failing tests",
        MappingRequired => $"{taskId} needs a tdd_map record (reason = criterion, tests = proving tests) for every acceptance criterion, or a tdd_skip with a reason",
        MappingIncomplete => $"{taskId} acceptance criterion \"{detail}\" has no mapped tests; record a tdd_map for it",
        RevertRequired => $"{taskId} needs a tdd_revert record listing mapped tests that fail with the production change reverted, recorded at a commit that precedes or equals the submitted head",
        _ => $"{taskId} has a test-first skip without a reason",
    };

    private static string? Proof(
        IReadOnlyList<TddEvidence> events,
        string tip,
        Func<string, string, bool> isAncestor,
        IReadOnlyList<string> criteria)
    {
        if (!events.Any(item => item.Kind == "tdd_map"))
        {
            return MappingRequired;
        }

        if (FirstUnmappedCriterion(events, criteria) is not null)
        {
            return MappingIncomplete;
        }

        HashSet<string> mapped = Normalize(events
            .Where(item => item.Kind == "tdd_map")
            .SelectMany(static item => item.Tests));
        return events.Any(item => item.Kind == "tdd_revert" && QualifiesAsRevert(item, mapped, tip, isAncestor))
            ? null
            : RevertRequired;
    }

    private static bool QualifiesAsRevert(
        TddEvidence revert,
        HashSet<string> mapped,
        string tip,
        Func<string, string, bool> isAncestor)
    {
        var head = revert.Head?.Trim();
        HashSet<string> tests = Normalize(revert.Tests);
        return !string.IsNullOrEmpty(head)
            && tests.Count > 0
            && tests.IsSubsetOf(mapped)
            && isAncestor(head, tip);
    }

    private static HashSet<string> MappedTests(IReadOnlyList<TddEvidence> events, string criterion, int index) =>
        Normalize(events
            .Where(item => item.Kind == "tdd_map"
                && (string.Equals(item.Reason.Trim(), criterion, StringComparison.OrdinalIgnoreCase)
                    || item.Reason.Trim() == (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .SelectMany(static item => item.Tests));

    private static bool Matches(TddEvidence red, TddEvidence green)
    {
        var command = red.Command.Trim();
        if (command.Length > 0 && string.Equals(command, green.Command.Trim(), StringComparison.Ordinal))
        {
            return true;
        }

        HashSet<string> redTests = Normalize(red.Tests);
        return redTests.Count > 0 && redTests.SetEquals(Normalize(green.Tests));
    }

    private static HashSet<string> Normalize(IEnumerable<string> tests) =>
        [.. tests.Select(static name => name.Trim()).Where(static name => name.Length > 0)];

    private static string? Text(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string[] Tests(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("tests", out JsonElement value)
        && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.String).Select(static item => item.GetString()!)]
            : [];
}

/// <summary>
/// Pure submit decisions: each method checks observed state and either returns
/// or raises the same <see cref="FleetException"/> the board has always raised,
/// keeping submit policy independent of git, filesystem, and store boundaries.
/// </summary>
internal static class SubmitRules
{
    public static void RequireDoing(string taskId, TaskStatus status)
    {
        if (status != TaskStatus.Doing)
        {
            throw FleetException.NotInProgress(taskId);
        }
    }

    public static void RequireWorktree(string worktree, bool directoryExists)
    {
        if (!directoryExists)
        {
            throw new FleetException($"worktree {worktree} is missing", "worktree_error");
        }
    }

    public static void RequireClean(string worktree, GitResult status)
    {
        if (status.ExitCode != 0)
        {
            throw new FleetException($"cannot inspect worktree {worktree}", "git_failed");
        }

        if (!string.IsNullOrWhiteSpace(status.StdOut))
        {
            throw new FleetException(
                $"worktree {worktree} has uncommitted changes; commit them before submitting",
                "dirty_worktree");
        }
    }

    public static string ResolveHead(string? worktree, string? suppliedHead, string? actualHead)
    {
        if (worktree is null)
        {
            return RequireHead(suppliedHead);
        }

        var actual = actualHead ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(suppliedHead)
            && actual.Length > 0
            && !string.Equals(suppliedHead.Trim(), actual.Trim(), StringComparison.Ordinal))
        {
            throw new FleetException(
                $"submitted head {suppliedHead} does not match worktree HEAD {actual}",
                "head_mismatch");
        }

        return RequireHead(actual);
    }

    private static string RequireHead(string? head)
    {
        if (string.IsNullOrWhiteSpace(head))
        {
            throw new FleetException("a submit requires a commit HEAD", "missing_head");
        }

        return head;
    }
}

/// <summary>
/// Pure finish decisions: each method checks observed state and either returns
/// or raises the same <see cref="FleetException"/> the board has always raised,
/// keeping finish policy independent of git, filesystem, and store boundaries.
/// </summary>
internal static class FinishRules
{
    public static void RequireReview(string taskId, TaskStatus status)
    {
        if (status != TaskStatus.Review)
        {
            throw new FleetException(
                $"cannot finish {taskId} in status {status.ToDb()}",
                "invalid_state");
        }
    }

    public static void RequireMergedDeliveryOrNoDiff(
        string taskId,
        bool remoteDeliveryMissing,
        bool noDiffProven,
        string? noDiffDetail)
    {
        if (!remoteDeliveryMissing || noDiffProven)
        {
            return;
        }

        throw new FleetException(
            $"{taskId} has no merged remote delivery; {noDiffDetail}. "
            + "Push the branch, open a PR/MR, wait for green CI and approval, "
            + "then merge it before finishing",
            "delivery_incomplete");
    }

    public static void RequireReviews(
        string taskId,
        int reviewCount,
        int approvals,
        string? degradedReason)
    {
        if (reviewCount > 0
            && approvals < reviewCount
            && (approvals < 1 || string.IsNullOrWhiteSpace(degradedReason)))
        {
            throw new FleetException(
                $"{taskId} has {approvals}/{reviewCount} approving reviewers; "
                + "wait for review or record a degraded-review reason",
                "review_incomplete");
        }
    }

    public static void RequireVerification(string taskId, bool verifyRequired, bool verified)
    {
        if (verifyRequired && !verified)
        {
            throw new FleetException($"{taskId} requires a PASS verification", "verify_incomplete");
        }
    }

    public static void RequireForce(bool force, TaskRisk risk)
    {
        if (force && risk != TaskRisk.Trivial)
        {
            throw new FleetException("--force is only allowed on trivial-risk tasks", "invalid_force");
        }
    }

    public static void RequireCleanWorktree(string? porcelainStatus)
    {
        if (!string.IsNullOrWhiteSpace(porcelainStatus))
        {
            throw new FleetException("worktree has uncommitted changes", "dirty_worktree");
        }
    }

    public static void RequireHeadUnmoved(string? reviewedHead, string? actualHead)
    {
        var actual = actualHead ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(reviewedHead)
            && actual.Length > 0
            && !string.Equals(actual, reviewedHead, StringComparison.Ordinal))
        {
            throw new FleetException("worktree moved after review", "candidate_moved");
        }
    }
}

/// <summary>
/// Pure review decisions: each method checks observed state and returns the
/// derived values the board persists, keeping review policy independent of the
/// git, filesystem, and store boundaries.
/// </summary>
internal static class ReviewRules
{
    public static void RequireReview(string taskId, TaskStatus status)
    {
        if (status != TaskStatus.Review)
        {
            throw new FleetException(
                $"cannot review {taskId} in status {status.ToDb()}",
                "invalid_state");
        }
    }

    public static string? ResolveHead(string? taskHead, string? suppliedHead) =>
        string.IsNullOrWhiteSpace(suppliedHead) ? taskHead : suppliedHead;

    public static bool RequiresRework(ReviewVerdict verdict) =>
        verdict == ReviewVerdict.Block;

    public static string BlockReason(string summary, string findings) =>
        !string.IsNullOrWhiteSpace(findings) ? findings : summary;

    public static string BlockCheckpoint(string stamp, string modelFamily, string reason) =>
        $"\n[{stamp}] REVIEW BLOCK ({modelFamily}): {reason}\n";
}

/// <summary>
/// Pure verification decisions: each method checks observed state and returns
/// the derived values the board persists, keeping verification policy
/// independent of the git, filesystem, and store boundaries.
/// </summary>
internal static class VerificationRules
{
    public static void RequireReview(string taskId, TaskStatus status)
    {
        if (status != TaskStatus.Review)
        {
            throw new FleetException(
                $"cannot verify {taskId} in status {status.ToDb()}",
                "invalid_state");
        }
    }

    public static string? ResolveHead(string? taskHead, string? suppliedHead) =>
        string.IsNullOrWhiteSpace(suppliedHead) ? taskHead : suppliedHead;

    public static bool RequiresRework(VerificationStatus status) =>
        status == VerificationStatus.Fail;

    public static string FailCheckpoint(string stamp, string evidence) =>
        $"\n[{stamp}] VERIFICATION FAIL: {evidence}\n";
}


/// <summary>
/// Pure claim-eligibility decisions: ready and backlog claims share the same
/// guards, and a claim attempt only rescans for a worktree failure.
/// </summary>
internal static class ClaimRules
{
    public const string RetryLimitReason = "retry limit reached";

    public static bool RetryLimitReached(int attempts, int maxAttempts) =>
        attempts >= maxAttempts;

    /// <summary>
    /// Task slots a claim could still fill: zero while capacity is hard-blocked,
    /// otherwise the task cap minus work already in flight (never negative).
    /// </summary>
    public static int FreeSlots(CapacityPlan capacity, int doing) =>
        capacity.HardBlock ? 0 : Math.Max(0, capacity.MaxTasks - doing);

    /// <summary>
    /// Claims the loop must attempt this tick: every claimable ready task that
    /// fits in the free slots.
    /// </summary>
    public static int RequiredClaims(int claimableCount, CapacityPlan capacity, int doing) =>
        Math.Min(claimableCount, FreeSlots(capacity, doing));

    public static bool RetryOnWorktreeFailure(string? errorCode) =>
        string.Equals(errorCode, "worktree_error", StringComparison.Ordinal);

    public static string? BacklogReason(
        string taskId,
        string acceptance,
        int attempts,
        TaskSize size,
        string? owner,
        bool depsDone,
        IReadOnlyList<string> touches,
        IReadOnlyList<FleetBoard.ActiveWork> active,
        CapacityPlan capacity,
        int maxAttempts,
        IReadOnlyList<string>? tags = null)
    {
        if (string.IsNullOrWhiteSpace(acceptance))
        {
            return "acceptance criteria are missing";
        }

        if (size == TaskSize.L)
        {
            return "task is too large to start";
        }

        if (!string.IsNullOrWhiteSpace(owner))
        {
            return "task is held by a user";
        }

        // Reuse the ready-task guards for dependency, retry, capacity, and
        // touch overlap checks so both claim paths stay consistent.
        return ReadyReason(
            taskId,
            TaskStatus.Ready,
            depsDone,
            attempts,
            size,
            touches,
            active,
            capacity,
            maxAttempts,
            tags);
    }

    public static string? ReadyReason(
        string taskId,
        TaskStatus status,
        bool depsDone,
        int attempts,
        TaskSize size,
        IReadOnlyList<string> touches,
        IReadOnlyList<FleetBoard.ActiveWork> active,
        CapacityPlan capacity,
        int maxAttempts,
        IReadOnlyList<string>? tags = null)
    {
        if (status != TaskStatus.Ready)
        {
            return $"status is {status.ToDb()}";
        }

        if (tags?.Contains(FleetValues.NeedsUserDecisionTag, StringComparer.Ordinal) == true)
        {
            return "task needs a user decision";
        }

        if (!depsDone)
        {
            return "dependencies must be done or cancelled";
        }

        if (RetryLimitReached(attempts, maxAttempts))
        {
            return RetryLimitReason;
        }

        return CapacityBlockReason(size, active, capacity)
               ?? TouchBlockReason(taskId, touches, active);
    }

    private static string? CapacityBlockReason(
        TaskSize size,
        IReadOnlyList<FleetBoard.ActiveWork> active,
        CapacityPlan capacity)
    {
        if (capacity.HardBlock)
        {
            return capacity.Reason;
        }

        if (string.Equals(capacity.Mode, "fixed", StringComparison.Ordinal))
        {
            if (active.Count >= capacity.MaxTasks)
            {
                return $"capacity limit reached ({active.Count}/{capacity.MaxTasks})";
            }
        }
        else if (active.Count > 0
                 && capacity.Load + FleetCapacity.Weight(size) > capacity.MaxLoad)
        {
            return $"capacity budget reached (load {capacity.Load}+{FleetCapacity.Weight(size)}/{capacity.MaxLoad})";
        }

        return null;
    }

    private static string? TouchBlockReason(
        string taskId,
        IReadOnlyList<string> touches,
        IReadOnlyList<FleetBoard.ActiveWork> active)
    {
        foreach (FleetBoard.ActiveWork work in active)
        {
            if (work.Id != taskId && FleetValues.TouchesOverlap(touches, work.Touches))
            {
                return $"touches overlap with active task {work.Id}";
            }
        }

        return null;
    }
}

internal enum WorktreePathPlan
{
    Reuse,
    DiscardDirectory,
    DiscardFile,
    Create,
}

internal enum WorktreeRemovalTarget
{
    None,
    Directory,
    File,
}

/// <summary>
/// Pure worktree-path decisions: managed-path containment, stale-path
/// classification, worktree-add arguments, and stale-path removal targets.
/// </summary>
internal static class WorktreeRules
{
    public static string FullPath(string root, string worktreeDir, string taskId) =>
        Path.GetFullPath(Path.Combine(root, worktreeDir, taskId));

    public static string ResolveManagedPath(string root, string worktreeDir, string path)
    {
        var worktreeRoot = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(Path.Combine(root, worktreeDir)));
        var resolved = Path.GetFullPath(path);
        if (!resolved.StartsWith(worktreeRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new FleetException(
                $"refusing to manage a path outside the worktree directory: {path}",
                "worktree_error");
        }

        return resolved;
    }

    public static WorktreePathPlan PlanFor(
        bool gitDirectoryExists,
        bool gitFileExists,
        bool pathDirectoryExists,
        bool pathFileExists)
    {
        if (gitDirectoryExists || gitFileExists)
        {
            return WorktreePathPlan.Reuse;
        }

        if (pathDirectoryExists)
        {
            return WorktreePathPlan.DiscardDirectory;
        }

        if (pathFileExists)
        {
            return WorktreePathPlan.DiscardFile;
        }

        return WorktreePathPlan.Create;
    }

    public static string[] AddArguments(
        bool branchExists,
        string branch,
        string path,
        string baseRef) =>
        branchExists
            ? ["worktree", "add", path, branch]
            : ["worktree", "add", "-b", branch, path, baseRef];

    public static WorktreeRemovalTarget RemovalTarget(
        bool directoryExists,
        bool fileExists)
    {
        if (directoryExists)
        {
            return WorktreeRemovalTarget.Directory;
        }

        if (fileExists)
        {
            return WorktreeRemovalTarget.File;
        }

        return WorktreeRemovalTarget.None;
    }
}

internal sealed record WorktreeRecoveryDecision(
    int Failures,
    int Attempts,
    TaskStatus Status,
    string? BlockedReason,
    string EventKind);

/// <summary>
/// Pure recovery decision after worktree provisioning fails: whether the
/// promotion failure budget blocks the task, whether the attempt is restored,
/// which status the task returns to, and which event records the outcome.
/// </summary>
internal static class WorktreeRecoveryRules
{
    public static WorktreeRecoveryDecision Decide(
        bool promoteBacklog,
        bool internalRetry,
        int priorPromotionFailures,
        int attempts,
        int maxPromotionFailures)
    {
        var failures = promoteBacklog ? priorPromotionFailures + 1 : 0;
        var blocked = failures >= maxPromotionFailures;
        var restoredAttempts = internalRetry || promoteBacklog
            ? Math.Max(0, attempts - 1)
            : attempts;
        TaskStatus status = TaskStatus.Ready;
        if (blocked)
        {
            status = TaskStatus.Blocked;
        }
        else if (promoteBacklog)
        {
            status = TaskStatus.Backlog;
        }

        var reason = blocked
            ? $"automatic promotion failed {failures} times: worktree creation failed"
            : null;
        string eventKind;
        if (blocked)
        {
            eventKind = "promotion_blocked";
        }
        else if (promoteBacklog)
        {
            eventKind = "promotion_reverted";
        }
        else
        {
            eventKind = "claim_reverted";
        }

        return new WorktreeRecoveryDecision(failures, restoredAttempts, status, reason, eventKind);
    }
}
