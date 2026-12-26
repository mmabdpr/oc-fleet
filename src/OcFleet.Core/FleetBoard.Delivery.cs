using System.Data;
using System.Globalization;
using System.Security;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace OcFleet.Core;

public sealed partial class FleetBoard : IDeliveryCommandPort
{
    private readonly IDeliveryProcess _deliveryProcess;

    private Func<string, string?> _readConfig;

    private DeliveryQueryHandler DeliveryQueries => _deliveryQueries;

    private DeliveryStateCommandHandler DeliveryStateCommands => _deliveryStateCommands;

    internal FleetBoard(
        string root,
        IBoardStore store,
        IClock clock,
        FleetConfig config,
        IDeliveryProcess deliveryProcess,
        IProcessRunner processes,
        DeliveryQueryHandler deliveryQueries,
        DeliveryStateCommandHandler deliveryStateCommands,
        IGit git,
        IFleetFileSystem fileSystem,
        Func<string, string?>? readConfig = null)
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
        if (readConfig is not null)
        {
            _readConfig = readConfig;
        }
    }

    /// <summary>
    /// Push the reviewed task branch and create (or reuse) its pull/merge request.
    /// This is the remote half of the delivery gate: a task cannot finish until
    /// that request is green, approved, and merged.
    /// </summary>
    public DeliveryRecord Deliver(
        string taskId,
        string actor = "fleet",
        string? body = null,
        string? baseBranchOverride = null)
    {
        FleetTask task = GetTask(taskId, includeReviews: true);
        EnsureDeliverable(task);

        // The explanation is validated before any git or provider write so a
        // file-list-only body can never reach a request or squash commit.
        DeliveryRecord? storedDelivery = DeliveryQueries.Status(task.Id).Delivery;
        var prose = RequireExplanation(
            body ?? storedDelivery?.Prose,
            DeliveryTitles(task, storedDelivery?.RequestTitle));
        PublicDeliveryText publicText = PublicDelivery.Compose(task, _config, DeliveryConfigText(), prose);
        (var provider, var _) = RemoteProvider();
        var branch = string.IsNullOrWhiteSpace(task.Branch) ? BranchName(task.Id) : task.Branch;
        var worktree = CheckDeliveryWorktree(task);

        DeliveryRecord? previous = DeliveryQueries.Status(task.Id).Delivery;
        var head = Head(worktree);
        // An interrupted delivery-time retarget leaves the worktree at the
        // rebased head, which is neither the reviewed head nor the delivered
        // head; accept it so the retry can resume at the push.
        DeliveryRetargetPlanner.RequireReviewedHead(task.HeadSha, previous, head);

        // An explicit base replaces the stored override; a blank argument keeps
        // it, so a rerun without the argument stays on the chosen base.
        var requestedBase = ResolveRequestedBase(previous, baseBranchOverride);
        previous = previous is null ? null : previous with { BaseBranchOverride = requestedBase };
        DeliveryStackPlan plan = ResolveDeliveryPlan(task, requestedBase);
        EnsureStackParentAvailable(task, previous, plan);
        var retarget = DeliveryRetargetPlanner.ShouldRetarget(
            previous,
            plan,
            RecordedParentCancelled(previous));
        var reviewedTips = new[] { task.HeadSha, previous?.HeadSha, previous?.PendingRetargetHeadSha, head };
        // The remote-tip guard and the required lookup run before the retarget
        // rebase so a refused push or failed lookup leaves the worktree and
        // the saved delivery state untouched. The lease stays pinned to the
        // remote tip read here; a retarget only rewrites the local head.
        var pushArguments = PushArguments(worktree, branch, retarget, reviewedTips);
        DeliveryRecord? existing = FindExistingDeliveryRequest(provider, branch);
        RequireExplanation(prose, DeliveryTitles(task, storedDelivery?.RequestTitle, existing?.RequestTitle));
        head = PushReviewedHead(
            task,
            plan,
            previous,
            branch,
            worktree,
            head,
            retarget,
            pushArguments,
            actor);

        var stackBaseSha = ResolveStackBaseSha(plan, previous, worktree);
        existing = NormalizeExistingDelivery(existing, previous);
        DeliveryRecord record = ReconcileOrCreateDelivery(
            provider,
            existing,
            task,
            branch,
            publicText,
            plan.BaseBranch);
        return SaveDeliveryRecord(record, task, provider, branch, head, stackBaseSha, plan, prose, actor);
    }

    private DeliveryRecord SaveDeliveryRecord(
        DeliveryRecord record,
        FleetTask task,
        string provider,
        string branch,
        string head,
        string? stackBaseSha,
        DeliveryStackPlan plan,
        string? prose,
        string actor)
    {
        record = record with
        {
            TaskId = task.Id,
            Provider = provider,
            BaseBranch = plan.BaseBranch,
            BaseBranchOverride = plan.BaseBranchOverride,
            StackParentId = plan.StackParentId,
            StackOrder = plan.StackOrder,
            StackBaseSha = stackBaseSha,
            Branch = branch,
            HeadSha = head,
            PushedAt = record.PushedAt ?? FleetTime.Format(_clock.UtcNow),
            UpdatedAt = FleetTime.Format(_clock.UtcNow),
            PendingBaseEditFromBranch = null,
            LastError = null,
            Prose = prose,
        };
        record = DeliveryStateCommands.Save(record);
        LogDelivery(task.Id, "delivery_started", actor, record);
        return record;
    }

    DeliveryRecord IDeliveryCommandPort.Deliver(
        string taskId,
        string actor,
        string? body,
        string? baseBranchOverride) =>
        Deliver(taskId, actor, body, baseBranchOverride);

    DeliveryRecord IDeliveryCommandPort.RefreshDelivery(string taskId, string actor) =>
        RefreshDelivery(taskId, actor);

    DeliveryRecord IDeliveryCommandPort.RecordDeliveryReview(
        string taskId,
        ReviewVerdict verdict,
        string reviewer,
        string summary,
        string actor) =>
        RecordDeliveryReview(taskId, verdict, reviewer, summary, actor);

    FleetTask IDeliveryCommandPort.MergeDelivery(string taskId, string actor) =>
        MergeDelivery(taskId, actor);

    private string CheckDeliveryWorktree(FleetTask task)
    {
        if (string.IsNullOrWhiteSpace(task.Worktree) || !_fileSystem.DirectoryExists(task.Worktree))
        {
            throw new FleetException($"task {task.Id} has no worktree to deliver", "no_worktree");
        }

        var worktree = task.Worktree;
        GitResult dirty = _deliveryProcess.Git(worktree, ["status", "--porcelain"]);
        if (!string.IsNullOrWhiteSpace(dirty.StdOut))
        {
            throw new FleetException("worktree has uncommitted changes", "dirty_worktree");
        }

        return worktree;
    }

    private static string? ResolveRequestedBase(DeliveryRecord? previous, string? baseBranchOverride) =>
        string.IsNullOrWhiteSpace(baseBranchOverride)
            ? previous?.BaseBranchOverride
            : baseBranchOverride.Trim();

    private DeliveryRecord? FindExistingDeliveryRequest(string? provider, string branch) =>
        provider == "github"
            ? FindGithubPullRequest(branch, required: true)
            : FindGitlabMergeRequest(branch, required: true);

    private string PushReviewedHead(
        FleetTask task,
        DeliveryStackPlan plan,
        DeliveryRecord? previous,
        string branch,
        string worktree,
        string head,
        bool retarget,
        string[] pushArguments,
        string actor)
    {
        if (retarget)
        {
            head = RebaseRetargetOrResume(task, previous!, plan, worktree, head);
        }

        GitResult push = _deliveryProcess.Git(worktree, pushArguments);
        if (push.ExitCode != 0)
        {
            throw new FleetException($"cannot push {branch}: {push.Detail}", "delivery_push_failed");
        }

        if (retarget)
        {
            // Persist the retargeted state before the provider base edit so a
            // failed reconcile cannot leave the child stacked on the old base
            // and force a second rebase or retarget event on retry.
            PersistRetargetedState(
                task.Id,
                plan,
                head,
                actor,
                RecordedParentCancelled(previous) ? previous!.BaseBranch : null);
        }

        return head;
    }

    private static DeliveryRecord? NormalizeExistingDelivery(
        DeliveryRecord? existing,
        DeliveryRecord? previous)
    {
        if (existing is null)
        {
            return existing;
        }

        // Providers that omit the base in their list output fall back to
        // the base recorded by the previous delivery, so a rerun compares
        // against what the fleet last targeted instead of retargeting.
        return existing with
        {
            BaseBranch = string.IsNullOrWhiteSpace(existing.BaseBranch)
                ? previous?.PendingBaseEditFromBranch ?? previous?.BaseBranch
                : existing.BaseBranch,
        };
    }

    private DeliveryRecord ReconcileOrCreateDelivery(
        string? provider,
        DeliveryRecord? existing,
        FleetTask task,
        string branch,
        PublicDeliveryText publicText,
        string baseBranch)
    {
        if (existing is not null)
        {
            return ReconcileExistingDelivery(provider!, existing, publicText, baseBranch).Record;
        }

        return provider == "github"
            ? CreateGithubPullRequest(task, branch, baseBranch, publicText)
            : CreateGitlabMergeRequest(task, branch, baseBranch, publicText);
    }

    /// <summary>
    /// Return the explanation when it satisfies the configured body policy, or
    /// fail closed with the actionable reason. A disabled gate accepts a
    /// missing explanation and keeps the generated metadata body.
    /// </summary>
    private string? RequireExplanation(string? prose, IReadOnlyList<string?> titles)
    {
        DeliveryBodyVerdict verdict = DeliveryBodyPolicy.Validate(prose, _config.DeliveryBody, titles);
        return verdict.Ok
            ? prose
            : throw new FleetException(
                $"{verdict.Reason} Re-run fleet_deliver with delivery_body set to a why/what/limits explanation.",
                "delivery_body_rejected");
    }

    /// <summary>
    /// Pick the explanation a merge publishes: the stored one when it passes the
    /// body policy, otherwise the already-published request body when that
    /// passes, otherwise fail closed with the actionable reason.
    /// </summary>
    private string? RequireMergeExplanation(
        string? stored,
        string? requestBody,
        IReadOnlyList<string?> titles)
    {
        if (Publishable(stored, titles))
        {
            return stored;
        }

        if (Publishable(requestBody, titles))
        {
            return requestBody;
        }

        return RequireExplanation(stored, titles);
    }

    private bool Publishable(string? body, IReadOnlyList<string?> titles) =>
        DeliveryBodyPolicy.Validate(body, _config.DeliveryBody, titles).Ok
        && (string.IsNullOrWhiteSpace(body)
            || PublicDelivery.IsCleanPublicText(
                body,
                PublicDelivery.SensitiveValues(_config, DeliveryConfigText())));

    /// <summary>
    /// Titles a body must not merely repeat: the generated public title and
    /// the title already published on the request, which a maintainer may have
    /// edited.
    /// </summary>
    private IReadOnlyList<string?> DeliveryTitles(
        FleetTask task,
        string? requestTitle,
        string? liveTitle = null) =>
    [
        PublicDelivery.Compose(task, _config, DeliveryConfigText()).Title,
        requestTitle,
        liveTitle,
    ];

    /// <summary>
    /// A retargeted stacked child always rewrites its branch, so it force
    /// pushes with a lease pinned to the remote tip that was just read, and
    /// only when that tip is a head the fleet itself produced or reviewed;
    /// an unknown remote tip is refused instead of overwritten. Any other push must also force when the remote branch
    /// already exists at a commit the local head does not descend from, which
    /// is what a branch rebased after review looks like: a plain push would be
    /// rejected as non-fast-forward. A brand-new remote branch keeps the plain
    /// upstream push.
    /// </summary>
    private string[] PushArguments(
        string worktree,
        string branch,
        bool retarget,
        IReadOnlyList<string?> trustedTips)
    {
        var remoteHead = RemoteBranchHead(worktree, branch);
        if (retarget)
        {
            return DeliveryRetargetPlanner.RetargetPushArguments(branch, remoteHead, trustedTips);
        }

        var ancestorExit = 0;
        var ancestorDetail = string.Empty;
        if (remoteHead is not null)
        {
            GitResult ancestor = _deliveryProcess.Git(
                worktree,
                ["merge-base", "--is-ancestor", remoteHead, "HEAD"]);
            ancestorExit = ancestor.ExitCode;
            ancestorDetail = ancestor.Detail;
        }

        return DeliveryRetargetPlanner.PushArguments(
            branch,
            remoteHead,
            ancestorExit,
            ancestorDetail);
    }

    /// <summary>
    /// The current head of the remote branch, or null when the branch does not
    /// exist yet. Reading it from the remote (rather than the local
    /// remote-tracking ref) keeps the force decision correct when the tracking
    /// ref is stale or was never fetched. A failed read, or output that does
    /// not name this branch exactly once, fails closed instead of degrading to
    /// a plain push that could be rejected or overwrite the wrong ref.
    /// </summary>
    private string? RemoteBranchHead(string worktree, string branch)
    {
        GitResult listing = _deliveryProcess.Git(
            worktree,
            ["ls-remote", "--heads", "origin", branch]);
        return DeliveryRetargetPlanner.ReadRemoteBranchHead(
            branch,
            listing.ExitCode,
            listing.StdOut,
            listing.Detail);
    }

    /// <summary>
    /// Refresh CI, review, mergeability, and merge state from the remote. A
    /// stacked child whose parent has merged is retargeted here as well, so an
    /// out-of-band parent merge cannot leave the request on a stale base. An
    /// out-of-band merged or closed child request is left alone.
    /// </summary>
    public DeliveryRecord RefreshDelivery(string taskId, string actor = "fleet") =>
        RefreshDeliveryCore(taskId, actor, requireOpen: false);

    private DeliveryRecord RefreshDeliveryCore(
        string taskId,
        string actor,
        bool requireOpen,
        bool failOnProviderError = false,
        bool retargetStack = true)
    {
        DeliveryRecord record = DeliveryQueries.Status(taskId).Delivery ?? DiscoverDelivery(taskId);
        if (string.IsNullOrWhiteSpace(record.BaseBranch))
        {
            record = record with { BaseBranch = BaseBranch() };
        }

        if (record.PullRequestNumber is null)
        {
            throw new FleetException($"delivery for {taskId} has no PR/MR number", "delivery_incomplete");
        }

        // A stacked retarget reads the child request before it writes, so the
        // refreshed record it returns is already current. Every other refresh
        // still reads the request once after the stack handling.
        var skipRefresh = false;
        if (retargetStack)
        {
            (record, skipRefresh) = RetargetRefreshedStack(taskId, record, actor);
        }

        DeliveryRecord updated;
        if (skipRefresh)
        {
            updated = record;
        }
        else if (record.Provider == "gitlab")
        {
            updated = RefreshGitlab(record, requireOpen, failOnProviderError);
        }
        else
        {
            updated = RefreshGithub(record, requireOpen, failOnProviderError);
        }
        updated = updated with
        {
            TaskId = taskId,
            UpdatedAt = FleetTime.Format(_clock.UtcNow),
            LastError = null,
        };
        updated = DeliveryStateCommands.Save(updated);
        LogDelivery(taskId, "delivery_checked", actor, updated);
        return updated;
    }

    /// <summary>
    /// A delivery refresh must land a completed stack: when the recorded parent
    /// has merged, the child request is retargeted to the configured base and
    /// its stack state is cleared. The parent is refreshed first so a request
    /// merged outside the fleet is seen, and the same guards as a delivery run
    /// block an unusable parent before anything is rewritten. A child request
    /// with an explicit base override, or a parent that is still live, leaves
    /// the record untouched, so an ordinary refresh stays a read. Once a
    /// retarget is due the child request is read again strictly before any
    /// write: an out-of-band merged or closed request is returned fresh and
    /// never rebased, pushed, or base-edited.
    /// </summary>
    private (DeliveryRecord Record, bool SkipRefresh) RetargetRefreshedStack(
        string taskId,
        DeliveryRecord record,
        string actor)
    {
        if (!DeliveryRetargetPlanner.CanRetargetOnRefresh(record))
        {
            return (record, false);
        }

        FleetTask task = GetTask(taskId);
        RefreshStackParent(record, actor);
        DeliveryStackPlan plan = ResolveDeliveryPlan(task, record.BaseBranchOverride);
        EnsureStackParentAvailable(task, record, plan);
        if (!DeliveryRetargetPlanner.ShouldRetarget(record, plan, RecordedParentCancelled(record)))
        {
            return (record, false);
        }

        DeliveryRecord current = record.Provider == "gitlab"
            ? RefreshGitlab(record, requireOpen: false, failOnProviderError: true)
            : RefreshGithub(record, requireOpen: false, failOnProviderError: true);
        if (current.Merged || current.Closed)
        {
            return (current, true);
        }

        return (RetargetRefreshedDelivery(task, current, plan, actor), false);
    }

    /// <summary>
    /// Retarget a child found by a refresh. The rebase and lease push move only
    /// the child branch, exactly like a delivery-time retarget, and the
    /// provider edit moves the request base before the cleared stack state is
    /// persisted. The rebased head and base are recorded before the push, so a
    /// failed push or provider edit leaves enough state for the next attempt to
    /// resume the retarget instead of refusing the fleet's own head as
    /// unreviewed; a base that changed inside that window fails closed.
    /// </summary>
    private DeliveryRecord RetargetRefreshedDelivery(
        FleetTask task,
        DeliveryRecord previous,
        DeliveryStackPlan plan,
        string actor)
    {
        var worktree = task.Worktree;
        if (string.IsNullOrWhiteSpace(worktree) || !_fileSystem.DirectoryExists(worktree))
        {
            throw new FleetException($"task {task.Id} has no worktree to retarget", "no_worktree");
        }

        if (!string.IsNullOrWhiteSpace(_deliveryProcess.Git(worktree, ["status", "--porcelain"]).StdOut))
        {
            throw new FleetException("worktree has uncommitted changes", "dirty_worktree");
        }

        // The rebase rewrites the branch and the retarget records the result as
        // the reviewed head, so the worktree must still be the delivered or
        // submitted head, or the head a previous attempt rebased before its
        // push failed. Anything else is unreviewed work that must never be
        // force-pushed under the request.
        var head = Head(worktree);
        DeliveryRetargetPlanner.RequireReviewedHead(task.HeadSha, previous, head);

        var branch = previous.Branch;
        var reviewedHead = head;
        head = RebaseRetargetOrResume(task, previous, plan, worktree, head);

        GitResult push = _deliveryProcess.Git(
            worktree,
            PushArguments(
                worktree,
                branch,
                retarget: true,
                [task.HeadSha, previous.HeadSha, previous.PendingRetargetHeadSha, reviewedHead, head]));
        if (push.ExitCode != 0)
        {
            throw new FleetException($"cannot push {branch}: {push.Detail}", "delivery_push_failed");
        }

        PublicDeliveryText publicText = PublicDelivery.Compose(task, _config, DeliveryConfigText(), previous.Prose);

        // A child delivered without a valid explanation keeps its published
        // body: composing again would publish the generated file list.
        var keepBody = !DeliveryBodyPolicy.Validate(
            previous.Prose,
            _config.DeliveryBody,
            [publicText.Title, previous.RequestTitle]).Ok;
        DeliveryRecord retargeted = ReconcileExistingDelivery(
            previous.Provider,
            previous,
            publicText,
            plan.BaseBranch,
            enforceBodyPolicy: !keepBody).Record;
        PersistRetargetedState(task.Id, plan, head, actor);
        return retargeted with
        {
            TaskId = task.Id,
            Branch = branch,
            BaseBranch = plan.BaseBranch,
            BaseBranchOverride = plan.BaseBranchOverride,
            StackParentId = plan.StackParentId,
            StackOrder = plan.StackOrder,
            StackBaseSha = null,
            PendingRetargetHeadSha = null,
            PendingRetargetBaseBranch = null,
            HeadSha = head,
            PushedAt = FleetTime.Format(_clock.UtcNow),
            UpdatedAt = FleetTime.Format(_clock.UtcNow),
            LastError = null,
        };
    }

    /// <summary>
    /// Record a fleet reviewer's verdict on the delivered PR/MR. This is the
    /// reviewer-model gate for providers where the fleet account cannot approve
    /// its own PR, and it is tied to the reviewed head SHA.
    /// </summary>
    public DeliveryRecord RecordDeliveryReview(
        string taskId,
        ReviewVerdict verdict,
        string reviewer,
        string summary = "",
        string actor = "fleet")
    {
        FleetTask task = ValidateDeliveryReview(taskId, reviewer);
        DeliveryRecord record = DeliveryQueries.Status(taskId).Delivery ?? RefreshDelivery(taskId, actor);
        if (record.Merged)
        {
            return record;
        }

        var head = ValidateDeliveryReviewHead(taskId, task, record);
        var approved = verdict is ReviewVerdict.Approve or ReviewVerdict.ApproveWithNotes;
        var stamp = FleetTime.Format(_clock.UtcNow);
        DeliveryRecord updated = BuildReviewedDelivery(record, approved, reviewer, summary, head, stamp);
        updated = DeliveryStateCommands.Save(updated);
        LogDelivery(taskId, "delivery_reviewed", actor, updated);
        return updated;
    }

    private FleetTask ValidateDeliveryReview(string taskId, string reviewer)
    {
        if (string.IsNullOrWhiteSpace(reviewer))
        {
            throw new FleetException("delivery reviewer is required", "invalid_params");
        }

        FleetTask task = GetTask(taskId);
        if (task.Status != TaskStatus.Review)
        {
            throw new FleetException(
                $"cannot review delivery for {taskId} in status {task.Status.ToDb()}",
                "invalid_state");
        }

        return task;
    }

    private static string ValidateDeliveryReviewHead(
        string taskId,
        FleetTask task,
        DeliveryRecord record)
    {
        var head = record.HeadSha ?? task.HeadSha;
        if (string.IsNullOrWhiteSpace(head))
        {
            throw new FleetException($"{taskId} delivery has no head SHA", "delivery_incomplete");
        }

        if (!string.IsNullOrWhiteSpace(task.HeadSha)
            && !string.Equals(head, task.HeadSha, StringComparison.Ordinal))
        {
            throw new FleetException(
                $"{taskId} worktree moved after the reviewed head",
                "candidate_moved");
        }

        return head;
    }

    private static DeliveryRecord BuildReviewedDelivery(
        DeliveryRecord record,
        bool approved,
        string reviewer,
        string summary,
        string head,
        string stamp) =>
        record with
        {
            ReviewState = approved ? "fleet_approved" : "fleet_blocked",
            Approvals = approved ? Math.Max(1, record.Approvals) : record.Approvals,
            ChangesRequested = approved ? 0 : 1,
            Reviewer = reviewer.Trim(),
            ReviewSummary = summary,
            ReviewedAt = stamp,
            ReviewHeadSha = head,
            UpdatedAt = stamp,
            LastError = null,
        };

    /// <summary>
    /// Merge only when CI is green, the remote review is approved, and the
    /// provider reports the request mergeable. Finish() then records Done.
    /// </summary>
    public FleetTask MergeDelivery(string taskId, string actor = "fleet")
    {
        FleetTask task = GetTask(taskId);

        // Confirm the refreshed request is still live before rewriting or
        // merging it. An already-merged request stays idempotent and is
        // finished below; a closed request fails closed before any write.
        // The merge path owns its stack guard and dependent retarget, so this
        // refresh must not retarget on its own.
        DeliveryRecord record = RefreshDeliveryCore(taskId, actor, requireOpen: true, retargetStack: false);
        if (record.Merged)
        {
            FleetTask alreadyMerged = Finish(taskId, "remote delivery already merged", actor: actor);
            RetargetStackedDependents(taskId, actor);
            return alreadyMerged;
        }

        // Reject a missing or file-list-only explanation before any merge
        // write, so the orchestrator can rewrite it from the diff. A legacy
        // delivery without stored prose falls back to its existing request
        // body when that body is itself a real explanation.
        var prose = RequireMergeExplanation(
            record.Prose,
            record.RequestBody,
            DeliveryTitles(task, record.RequestTitle));

        // A delivered stacked child must not merge after its parent became
        // unusable: the merge would land the child commits on a closed or
        // deleted parent branch and Finish would mark Done although nothing
        // reached the configured base. Refresh the recorded parent first so a
        // request closed outside the fleet is seen on the child's first merge
        // attempt, then run the guard before any rewrite or merge command.
        RefreshStackParent(record, actor);
        EnsureStackParentAvailable(task, record, requireRetargetableParent: true);

        DeliveryMergePolicy.RequireChecks(taskId, record);
        DeliveryMergePolicy.RequireReview(taskId, record);
        DeliveryMergePolicy.RequireMergeable(taskId, record);

        var number = DeliveryNumber(record);
        IReadOnlyList<string> sensitive = PublicDelivery.SensitiveValues(_config, DeliveryConfigText());
        if (!string.IsNullOrWhiteSpace(prose) && !PublicDelivery.IsCleanPublicText(prose, sensitive))
        {
            throw new FleetException(
                "commit body contains internal delivery metadata",
                "delivery_unsafe");
        }

        var checkedBody = string.IsNullOrWhiteSpace(prose) ? null : prose;
        PublicDeliveryText publicText = PublicDelivery.Compose(task, _config, DeliveryConfigText(), prose);

        // Reused requests are reconciled before the merge: a missing or dirty
        // title or body is rewritten from the sanitized text while a clean
        // maintainer-edited field is preserved, and the squash subject is the
        // resolved public title. The reconcile also moves the request onto the
        // override base when one was set directly on the record without a
        // Deliver rerun; otherwise it keeps the recorded base, matching the
        // remote.
        var targetBase = DeliveryMergePolicy.TargetBase(record);
        // A retarget whose provider edit failed leaves the request on its old
        // base. Reconcile from that base so the edit is retried now and the
        // merge is refused when it still fails.
        DeliveryRecord requestState = record.PendingBaseEditFromBranch is { } unconfirmed
            ? record with { BaseBranch = unconfirmed }
            : record;
        (DeliveryRecord Record, PublicDeliveryText Text) reconciled = ReconcileExistingDelivery(record.Provider, requestState, publicText, targetBase);
        record = reconciled.Record with { Prose = prose, PendingBaseEditFromBranch = null };
        publicText = reconciled.Text;
        // The squash commit body is the validated explanation itself, sent
        // unchanged with the resolved title as the separate subject. Only when
        // the gate is off and no explanation exists is the generated template
        // used. The exact text is safety-checked before any provider write.
        var mergeBody = checkedBody ?? PublicDelivery.ComposeBody(
            task,
            publicText.Title,
            _config,
            DeliveryConfigText());
        // The provider now serves the reconciled base, so persist it before the
        // merge and the post-merge refresh read the same target.
        record = DeliveryStateCommands.Save(
            record with { UpdatedAt = FleetTime.Format(_clock.UtcNow) });
        MergeRequestPlan mergePlan = DeliveryMergePolicy.PlanMerge(
            record.Provider,
            number,
            FleetValues.CommitSubject(publicText.Title),
            mergeBody);
        ProcessResult merge = Provider(mergePlan.Command, Root, mergePlan.Arguments);
        if (merge.ExitCode != 0)
        {
            DeliveryRecord failed = record with
            {
                LastError = merge.Combined,
                UpdatedAt = FleetTime.Format(_clock.UtcNow),
            };
            _ = DeliveryStateCommands.Save(failed);
            throw new FleetException($"cannot merge {taskId}: {merge.Combined}", "delivery_merge_failed");
        }

        // The merge command already rewrote the request; read the final state
        // without retargeting the request that just merged.
        record = RefreshDeliveryCore(taskId, actor, requireOpen: false, retargetStack: false);
        DeliveryMergePolicy.RequireMerged(taskId, record);
        AdvanceStackParentHead(record, actor);

        FleetTask finished = Finish(taskId, "remote delivery merged", actor: actor);
        RetargetStackedDependents(taskId, actor);
        return finished;
    }

    private DeliveryRecord DiscoverDelivery(string taskId)
    {
        FleetTask task = GetTask(taskId);
        if (!HasRemote)
        {
            throw new FleetException("this repository has no origin remote", "no_remote");
        }

        (var provider, var _) = RemoteProvider();
        var branch = string.IsNullOrWhiteSpace(task.Branch) ? BranchName(task.Id) : task.Branch;
        DeliveryRecord? found = provider == "gitlab"
            ? FindGitlabMergeRequest(branch)
            : FindGithubPullRequest(branch);
        if (found is null)
        {
            throw new FleetException(
                $"no open pull/merge request found for {branch}",
                "delivery_missing");
        }

        DeliveryRecord record = found with
        {
            TaskId = task.Id,
            Provider = provider,
            Branch = branch,
            BaseBranch = BaseBranch(),
            HeadSha = string.IsNullOrWhiteSpace(found.HeadSha) ? task.HeadSha : found.HeadSha,
            PushedAt = found.PushedAt ?? FleetTime.Format(_clock.UtcNow),
            UpdatedAt = FleetTime.Format(_clock.UtcNow),
            LastError = null,
        };
        record = DeliveryStateCommands.Save(record);
        LogDelivery(task.Id, "delivery_discovered", "fleet", record);
        return record;
    }

    private void EnsureDeliverable(FleetTask task)
    {
        if (task.Status != TaskStatus.Review)
        {
            throw new FleetException(
                $"cannot deliver {task.Id} in status {task.Status.ToDb()}",
                "invalid_state");
        }

        if (task.ReviewCount > 0 && task.Approvals < task.ReviewCount)
        {
            throw new FleetException(
                $"{task.Id} has {task.Approvals}/{task.ReviewCount} approving reviewers",
                "review_incomplete");
        }

        if (task.VerifyRequired && !task.Verified)
        {
            throw new FleetException($"{task.Id} requires a PASS verification", "verify_incomplete");
        }

        if (!HasRemote)
        {
            throw new FleetException("this repository has no origin remote", "no_remote");
        }
    }

    /// <summary>
    /// Resolve the requested base from the board's task graph and the task's
    /// persisted delivery state. The state supplies the explicit override and
    /// the previous stack parent, both of which must survive a rerun.
    /// </summary>
    private DeliveryStackPlan ResolveDeliveryPlan(
        FleetTask task,
        string? baseBranchOverride)
    {
        var records = DeliveryQueries.List().Deliveries
            .ToDictionary(record => record.TaskId, StringComparer.Ordinal);
        var tasks = ListTasks(includeArchived: true)
            .Select(candidate => records.TryGetValue(candidate.Id, out DeliveryRecord? record)
                ? candidate with { Delivery = record }
                : candidate)
            .ToDictionary(candidate => candidate.Id, StringComparer.Ordinal);
        return DeliveryStackPlanner.Resolve(
            task,
            tasks,
            BaseBranch(),
            baseBranchOverride);
    }

    /// <summary>
    /// Capture the commit the child was built on when its stack is created and
    /// reuse it on reruns. The parent's delivery head is mutable because the
    /// parent may itself be retargeted, so it is only a fallback for legacy
    /// records and a first capture. The captured commit is the merge base of
    /// the parent head and HEAD, so the cut point is always an ancestor of the
    /// child branch even when the parent head was itself retargeted.
    /// </summary>
    private string? ResolveStackBaseSha(
        DeliveryStackPlan plan,
        DeliveryRecord? previous,
        string worktree)
    {
        StackBasePlan stackBase = DeliveryRetargetPlanner.PlanStackBase(plan, previous);
        if (stackBase.ParentId is null || stackBase.RecordedSha is not null)
        {
            return stackBase.RecordedSha;
        }

        var parentHead = DeliveryQueries.Status(stackBase.ParentId).Delivery?.HeadSha;
        if (string.IsNullOrWhiteSpace(parentHead))
        {
            return null;
        }

        var mergeBase = _deliveryProcess.GitOutput(worktree, ["merge-base", parentHead, "HEAD"]);
        return DeliveryRetargetPlanner.SelectCapturedStackBase(parentHead, mergeBase);
    }

    /// <summary>
    /// Refresh the recorded stack parent so the merge guard and a delivery
    /// refresh see a request closed or merged outside the fleet. A parent
    /// without a delivery record has nothing remote to read; a recorded parent
    /// that cannot be read fails the attempt before the guard, because the
    /// stored state may be stale and a fail-open guard could merge the child
    /// into an unusable base. The parent refresh never retargets its own stack:
    /// the caller decides how the child moves.
    /// </summary>
    private void RefreshStackParent(DeliveryRecord child, string actor)
    {
        if (child.StackParentId is not { } parentId)
        {
            return;
        }

        // The override path deliberately ignores the parent, so refreshing it
        // would only spend a remote call the guard never consults.
        if (!string.IsNullOrWhiteSpace(child.BaseBranchOverride))
        {
            return;
        }

        if (DeliveryQueries.Status(parentId).Delivery is not null)
        {
            _ = RefreshDeliveryCore(
                parentId,
                actor,
                requireOpen: false,
                failOnProviderError: true,
                retargetStack: false);
        }
    }

    /// <summary>
    /// A recorded stack parent must still be usable before the child pushes or
    /// rewrites anything. The parent task may have been deleted or left without
    /// a branch, and a terminal parent whose request never merged is closed. A
    /// cancelled parent is treated as absent for delivery and refresh, so the
    /// child retargets onto the configured base with only its own commits. A live parent without delivery state is still a branch base.
    /// An explicit base override means the child deliberately targets its own
    /// base, so the parent's availability is irrelevant and the merge reconcile
    /// moves the request onto that base before merging. When the resolved plan
    /// moves the child onto a different parent the recorded parent no longer
    /// gates the delivery. The merge path also requires the parent task to
    /// exist and stay uncancelled after it merged: that path opts out of the
    /// refresh retarget, so it must ask the operator to refresh the child
    /// rather than merge onto a base that is gone.
    /// </summary>
    private void EnsureStackParentAvailable(
        FleetTask task,
        DeliveryRecord? previous,
        DeliveryStackPlan? plan = null,
        bool requireRetargetableParent = false)
    {
        var parentId = DeliveryRetargetPlanner.StackParentToCheck(previous, plan);
        if (parentId is null)
        {
            return;
        }

        FleetTask? parentTask = ListTasks(includeArchived: true)
            .FirstOrDefault(candidate => string.Equals(candidate.Id, parentId, StringComparison.Ordinal));
        DeliveryRecord? parent = DeliveryQueries.Status(parentId).Delivery;
        DeliveryRetargetPlanner.RequireStackParentAvailable(
            task.Id,
            parentId,
            previous!.BaseBranch,
            requireRetargetableParent,
            parentTask,
            parent);
    }

    /// <summary>
    /// True when the recorded stack parent is a cancelled task and the child
    /// has no explicit base override. Such a parent never merges, so the child
    /// must leave it even when another live dependency becomes the planned
    /// parent; otherwise the cancelled parent's commits would be published
    /// under the other base.
    /// </summary>
    private bool RecordedParentCancelled(DeliveryRecord? previous)
    {
        if (previous?.StackParentId is not { } parentId
            || !string.IsNullOrWhiteSpace(previous.BaseBranchOverride))
        {
            return false;
        }

        return ListTasks(includeArchived: true).Any(candidate =>
            string.Equals(candidate.Id, parentId, StringComparison.Ordinal)
            && candidate.Status == TaskStatus.Cancelled);
    }

    /// <summary>
    /// Rebase a stacked child so only its own commits remain. The child's
    /// recorded stack base is the cut point, falling back to the parent's
    /// delivery head for legacy records; the parent must have merged and its
    /// branch is never rewritten.
    /// </summary>
    private string RetargetStackedBranch(
        FleetTask task,
        DeliveryRecord previous,
        DeliveryStackPlan plan,
        string worktree)
    {
        var parentId = previous.StackParentId!;
        FleetTask? parentTask = ListTasks(includeArchived: true)
            .FirstOrDefault(candidate => string.Equals(candidate.Id, parentId, StringComparison.Ordinal));
        DeliveryRecord? parent = DeliveryQueries.Status(parentId).Delivery;
        var parentCancelled = parentTask?.Status == TaskStatus.Cancelled;
        if (parent is null && !parentCancelled)
        {
            throw new FleetException(
                $"stack parent {parentId} of {task.Id} has no delivery state",
                "delivery_parent_unknown");
        }

        var baseSha = DeliveryRetargetPlanner.RetargetBaseSha(
            task.Id,
            parentId,
            previous,
            parent,
            parentCancelled);
        return baseSha is null
            ? Head(worktree)
            : RebaseOntoBase(worktree, plan.BaseBranch, baseSha, requireCutPoint: parentCancelled);
    }

    /// <summary>
    /// Rebase a stacked child unless the worktree already sits at the head an
    /// interrupted retarget produced. The pending marker records both that head
    /// and the base it was rebased onto, so resuming is safe only while the
    /// requested base still matches: pushing an old-base head and moving the
    /// request base without rebasing would publish a diff built on the wrong
    /// base. A fresh rebase records both values before the lease push runs, so
    /// a later attempt resumes at the push instead of replaying the rebase.
    /// </summary>
    private string RebaseRetargetOrResume(
        FleetTask task,
        DeliveryRecord previous,
        DeliveryStackPlan plan,
        string worktree,
        string head)
    {
        if (DeliveryRetargetPlanner.ShouldResumeRetarget(task.Id, previous, plan.BaseBranch, head))
        {
            return head;
        }

        head = RetargetStackedBranch(task, previous, plan, worktree);
        PersistPendingRetarget(task.Id, head, plan.BaseBranch);
        return head;
    }

    /// <summary>
    /// Fetch the new base and replay the child commits that sit above the old
    /// parent head. A recorded cut point that is already gone only counts as an
    /// already-retargeted branch when HEAD already sits on the new base; any
    /// other mismatch fails closed instead of silently skipping the rebase. A
    /// cancelled parent's cut point is never trusted that way: a fresh
    /// retarget must find it in the child history, and only a matching pending
    /// marker (handled before this method) resumes an interrupted rebase.
    /// </summary>
    private string RebaseOntoBase(
        string worktree,
        string baseBranch,
        string parentHead,
        bool requireCutPoint = false)
    {
        GitResult fetch = _deliveryProcess.Git(worktree, ["fetch", "origin", baseBranch]);
        DeliveryRetargetPlanner.RequireFetch(baseBranch, fetch.ExitCode, fetch.Detail);

        GitResult ancestor = _deliveryProcess.Git(
            worktree,
            ["merge-base", "--is-ancestor", parentHead, "HEAD"]);
        RetargetAncestry step = DeliveryRetargetPlanner.AfterParentAncestry(
            parentHead,
            ancestor.ExitCode,
            ancestor.Detail,
            requireCutPoint);
        if (step == RetargetAncestry.CheckBaseAncestor)
        {
            GitResult baseAncestor = _deliveryProcess.Git(
                worktree,
                ["merge-base", "--is-ancestor", "origin/" + baseBranch, "HEAD"]);
            DeliveryRetargetPlanner.RequireBaseAncestry(baseBranch, parentHead, baseAncestor.ExitCode);
            return Head(worktree);
        }

        GitResult rebase = _deliveryProcess.Git(
            worktree,
            ["rebase", "--onto", "origin/" + baseBranch, parentHead]);
        if (DeliveryRetargetPlanner.RebaseFailed(rebase.ExitCode))
        {
            _ = _deliveryProcess.Git(worktree, ["rebase", "--abort"]);
        }

        DeliveryRetargetPlanner.RequireRebase(baseBranch, rebase.ExitCode, rebase.Detail);
        return Head(worktree);
    }

    private string Head(string worktree) =>
        _deliveryProcess.GitOutput(worktree, ["rev-parse", "HEAD"])
        ?? throw new FleetException("cannot read task HEAD", "git_failed");

    /// <summary>
    /// Record the head and base produced by the retarget rebase before the
    /// lease push runs. If the push or the provider edit then fails, the next
    /// delivery or refresh recognizes the worktree as the fleet's own rebased
    /// head, skips the rebase, and retries only the push and the base edit;
    /// without the marker that head would look like unreviewed work and be
    /// refused. The base is part of the marker because a head rebased onto the
    /// old base must never be pushed under a different request base.
    /// </summary>
    private void PersistPendingRetarget(string taskId, string head, string baseBranch) =>
        _ = DeliveryStateCommands.Update(taskId, record => record with
        {
            PendingRetargetHeadSha = head,
            PendingRetargetBaseBranch = baseBranch,
            UpdatedAt = FleetTime.Format(_clock.UtcNow),
        });

    /// <summary>
    /// Persist the retargeted base and head before the provider edit runs. The
    /// delivery file is the idempotency marker: if the remote edit fails, a
    /// retry sees that the child is no longer stacked and neither rebases it
    /// again nor logs a second retarget event. When the old base belonged to a
    /// cancelled parent, that branch is kept as the unconfirmed remote base
    /// until the provider edit succeeds, so a merge cannot land on it.
    /// </summary>
    private void PersistRetargetedState(
        string taskId,
        DeliveryStackPlan plan,
        string head,
        string actor,
        string? unconfirmedBaseBranch = null)
    {
        var stamp = FleetTime.Format(_clock.UtcNow);
        _ = DeliveryStateCommands.Update(taskId, record => record with
        {
            BaseBranch = plan.BaseBranch,
            BaseBranchOverride = plan.BaseBranchOverride,
            StackParentId = plan.StackParentId,
            StackOrder = plan.StackOrder,
            StackBaseSha = null,
            PendingRetargetHeadSha = null,
            PendingRetargetBaseBranch = null,
            PendingBaseEditFromBranch = unconfirmedBaseBranch,
            HeadSha = head,
            PushedAt = stamp,
            UpdatedAt = stamp,
            LastError = null,
        });
        RecordRetargetedHead(taskId, head, actor);
    }

    /// <summary>
    /// A retarget rewrites the child branch, so the board records the new head
    /// as the one under review. Reviews and verifications read against the old
    /// head stop counting, which is what keeps the retargeted diff reviewable.
    /// </summary>
    private void RecordRetargetedHead(
        string taskId,
        string head,
        string actor,
        string eventName = "delivery_retargeted") =>
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = database.Tasks.Single(task => task.Id == taskId);
            entity.HeadSha = head;
            entity.UpdatedAt = FleetTime.Format(_clock.UtcNow);
            database.LogEvent(_clock, taskId, eventName, actor, new { head });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });

    /// <summary>
    /// A merged stacked child lands its commits on the parent's request branch,
    /// so the parent request head moves while the parent task still records the
    /// old head. Without this sync, a delivery review at the new head is
    /// refused as a moved candidate. The task head advances only when it still
    /// equals the head the parent delivery recorded before the merge: a parent
    /// worktree that already diverged for another reason keeps its head and is
    /// still refused. A parent review is not carried over, so the parent needs
    /// a fresh delivery review at the new head. The parent read never fails the
    /// already merged child; a failure is logged and skipped.
    /// </summary>
    private void AdvanceStackParentHead(DeliveryRecord child, string actor)
    {
        if (child.StackParentId is not { } parentId
            || !string.IsNullOrWhiteSpace(child.BaseBranchOverride))
        {
            return;
        }

        DeliveryRecord? before = DeliveryQueries.Status(parentId).Delivery;
        if (before is null)
        {
            return;
        }

        try
        {
            DeliveryRecord refreshed = RefreshDeliveryCore(
                parentId,
                actor,
                requireOpen: false,
                retargetStack: false);
            var taskHead = GetTask(parentId).HeadSha;
            if (!refreshed.Merged
                && !string.IsNullOrWhiteSpace(refreshed.HeadSha)
                && !string.Equals(refreshed.HeadSha, taskHead, StringComparison.Ordinal)
                && string.Equals(taskHead, before.HeadSha, StringComparison.Ordinal))
            {
                RecordRetargetedHead(parentId, refreshed.HeadSha, actor, "delivery_head_advanced");
            }
        }
        catch (Exception exception)
        {
            LogDelivery(
                parentId,
                "delivery_head_advance_failed",
                actor,
                before with { LastError = exception.Message });
        }
    }

    /// <summary>
    /// Rerun delivery for each still-open child of a merged parent. The child
    /// resolves the configured base once the parent's delivery is merged,
    /// rebases only its own commits, and moves its request; a child that
    /// cannot be retargeted records the error on its own delivery instead of
    /// failing the already-merged parent.
    /// </summary>
    private void RetargetStackedDependents(string parentId, string actor)
    {
        IReadOnlyList<RetargetDependent> children = DeliveryRetargetPlanner.SelectRetargetDependents(
            DeliveryQueries.List().Deliveries,
            parentId);
        foreach (RetargetDependent child in children)
        {
            try
            {
                _ = Deliver(child.TaskId, actor);
            }
            catch (Exception exception)
            {
                // A retarget failure belongs to the child. Catch every
                // exception (not just FleetException) so an unexpected failure
                // still isolates the already-merged parent. Recording the
                // failure is best effort: the parent already merged, so a
                // failed write must not surface as a parent delivery failure.
                if (!TryRecordChildFailure(child.TaskId, exception))
                {
                    // The child record could not be updated. Surface the lost
                    // failure on the board event log instead of dropping it.
                    _ = TryLogChildFailure(child.TaskId, child.Provider, exception, actor);
                }
            }
        }
    }

    /// <summary>
    /// Last-resort channel for a child failure that could not be recorded on
    /// its own delivery. The event log is not guaranteed, and a failed write
    /// must not turn an already-merged parent into a failed merge, so the
    /// failure is reported only while the parent keeps its result.
    /// </summary>
    private bool TryLogChildFailure(
        string childId,
        string provider,
        Exception exception,
        string actor)
    {
        try
        {
            LogDelivery(
                childId,
                "delivery_child_failure_unsurfaced",
                actor,
                new DeliveryRecord
                {
                    TaskId = childId,
                    Branch = string.Empty,
                    Provider = provider,
                    LastError = exception.Message,
                });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool TryRecordChildFailure(
        string childId,
        Exception exception)
    {
        try
        {
            _ = DeliveryStateCommands.Update(childId, record => record with
            {
                LastError = exception.Message,
                UpdatedAt = FleetTime.Format(_clock.UtcNow),
            });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Reused requests are reconciled with clean composition and sanitization
    /// while preserving a clean public title or body already on the request,
    /// such as edits made by a maintainer, so a delivery rerun, refresh
    /// retarget, or merge cannot overwrite them. Dirty or missing text is
    /// replaced by freshly composed public text; a retarget also moves the
    /// request base in the same command. Missing numbers or failed updates
    /// fail closed.
    /// </summary>
    private (DeliveryRecord Record, PublicDeliveryText Text) ReconcileExistingDelivery(
        string provider,
        DeliveryRecord existing,
        PublicDeliveryText publicText,
        string? targetBase = null,
        bool enforceBodyPolicy = true)
    {
        var number = RequireExistingRequestNumber(existing);
        IReadOnlyList<string> sensitive = PublicDelivery.SensitiveValues(_config, DeliveryConfigText());
        var rewriteTitle = !PublicDelivery.IsCleanPublicText(existing.RequestTitle, sensitive);
        var bodyClean = PublicDelivery.IsCleanPublicText(existing.RequestBody, sensitive);

        // Keeping the published body means the composed text is a generated
        // file list; an unclean existing body must fail closed, not be
        // replaced by that list.
        if (!enforceBodyPolicy && !bodyClean)
        {
            throw new FleetException(
                "the existing request body is not publishable and no valid explanation is stored; "
                + "re-run fleet_deliver with delivery_body set to a why/what/limits explanation",
                "delivery_body_rejected");
        }

        var rewriteBody = NeedsBodyRewrite(existing, publicText, bodyClean, enforceBodyPolicy);
        var published = new PublicDeliveryText(
            rewriteTitle ? publicText.Title : existing.RequestTitle!,
            rewriteBody ? publicText.Body : existing.RequestBody!);
        var changeBase = !string.IsNullOrWhiteSpace(targetBase)
            && !string.Equals(existing.BaseBranch, targetBase, StringComparison.Ordinal);
        if (!rewriteTitle && !rewriteBody && !changeBase)
        {
            return (existing with
            {
                BaseBranch = targetBase,
                RequestTitle = published.Title,
                RequestBody = published.Body,
            }, published);
        }

        List<string> arguments = ReconcileArguments(
            provider,
            number,
            published,
            targetBase,
            rewriteTitle,
            rewriteBody,
            changeBase);
        RunReconcileEdit(provider, arguments);

        // The provider now serves the edited base and reconciled public text,
        // so callers must not keep merging against stale recorded values.
        return (existing with
        {
            BaseBranch = targetBase,
            RequestTitle = published.Title,
            RequestBody = published.Body,
        }, published);
    }

    private static int RequireExistingRequestNumber(DeliveryRecord existing) =>
        existing.PullRequestNumber is { } number
            ? number
            : throw new FleetException(
                "an existing pull/merge request cannot be sanitized without a number",
                "delivery_unsafe");

    private bool NeedsBodyRewrite(
        DeliveryRecord existing,
        PublicDeliveryText publicText,
        bool bodyClean,
        bool enforceBodyPolicy) =>
        !bodyClean
        || (enforceBodyPolicy
            && !DeliveryBodyPolicy.Validate(
                existing.RequestBody,
                _config.DeliveryBody,
                [publicText.Title, existing.RequestTitle]).Ok);

    private static List<string> ReconcileArguments(
        string provider,
        int number,
        PublicDeliveryText published,
        string? targetBase,
        bool rewriteTitle,
        bool rewriteBody,
        bool changeBase)
    {
        var id = number.ToString(CultureInfo.InvariantCulture);
        List<string> arguments = provider == "github"
            ? ["pr", "edit", id]
            : ["mr", "update", id];
        if (rewriteTitle)
        {
            arguments.AddRange(["--title", published.Title]);
        }

        if (rewriteBody)
        {
            arguments.AddRange(provider == "github"
                ? ["--body", published.Body]
                : ["--description", published.Body]);
        }

        if (changeBase)
        {
            arguments.AddRange(provider == "github"
                ? ["--base", targetBase!]
                : ["--target-branch", targetBase!]);
        }

        return arguments;
    }

    private void RunReconcileEdit(string provider, List<string> arguments)
    {
        ProcessResult edit = provider == "github"
            ? Provider("gh", Root, [.. arguments])
            : Provider("glab", Root, [.. arguments]);
        if (edit.ExitCode != 0)
        {
            throw new FleetException(
                $"cannot replace the existing pull/merge request text: {edit.Combined}",
                "delivery_unsafe");
        }
    }

    /// <summary>
    /// Raw local config text, so model values under keys this build does not
    /// map are still included in delivery sanitization. Unreadable config
    /// fails closed rather than publishing an unknown model value.
    /// </summary>
    private string? DeliveryConfigText()
    {
        var path = Path.Combine(Root, FleetRoot.FleetDir, FleetRoot.ConfigName);
        try
        {
            return _readConfig(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new FleetException(
                $"cannot read the local fleet config for delivery sanitization: {exception.Message}",
                "delivery_unsafe");
        }
    }

    internal static string? ReadConfigFile(string path, IFleetFileSystem fileSystem)
    {
        try
        {
            return fileSystem.ReadAllText(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private string BaseBranch()
    {
        using FleetDbContext database = _store.Create();
        return database.GetMeta("base_branch")
               ?? _config.BaseBranch
               ?? "main";
    }

    private (string Provider, string Remote) RemoteProvider() =>
        DeliveryRefreshMapper.MapRemoteProvider(
            _deliveryProcess.GitOutput(Root, ["remote", "get-url", "origin"]));

    private static void RequireLookup(bool required, ProcessResult result, string branch)
    {
        if (required)
        {
            throw new FleetException(
                $"cannot look up the existing request for {branch}: {result.StdErr}",
                "delivery_lookup_failed");
        }
    }

    private DeliveryRecord? FindGithubPullRequest(string branch, bool required = false)
    {
        ProcessResult result = Provider(
            "gh",
            Root,
            "pr", "list",
            "--head", branch,
            "--state", "all",
            "--json", "number,url,headRefOid,state,baseRefName,title,body",
            "--limit", "100");
        if (result.ExitCode != 0)
        {
            RequireLookup(required, result, branch);
            return null;
        }

        using JsonDocument document = DeliveryRefreshMapper.ParseJson(result.StdOut, "gh pr list");
        return DeliveryRefreshMapper.MapGithubList(document.RootElement, branch);
    }

    private DeliveryRecord CreateGithubPullRequest(
        FleetTask task,
        string branch,
        string baseBranch,
        PublicDeliveryText publicText)
    {
        if (!_deliveryProcess.HasCommand("gh"))
        {
            throw new FleetException("gh is required for GitHub delivery", "provider_missing");
        }

        var args = new List<string>
        {
            "pr", "create",
            "--base", baseBranch,
            "--head", branch,
            "--title", publicText.Title,
            "--body", publicText.Body,
        };
        ProcessResult result = Provider("gh", Root, [.. args]);
        if (result.ExitCode != 0)
        {
            DeliveryRecord? existing = FindGithubPullRequest(branch);
            if (existing is not null)
            {
                return ReconcileExistingDelivery("github", existing, publicText, baseBranch).Record;
            }

            throw new FleetException($"gh pr create failed: {result.Combined}", "delivery_create_failed");
        }

        var url = DeliveryRefreshMapper.ExtractUrl(result.StdOut);
        var number = DeliveryRefreshMapper.NumberFromUrl(url);
        if (number is null)
        {
            DeliveryRecord? existing = FindGithubPullRequest(branch);
            if (existing is not null)
            {
                return ReconcileExistingDelivery("github", existing, publicText, baseBranch).Record;
            }

            throw new FleetException("gh pr create did not return a pull request URL", "delivery_create_failed");
        }

        return new DeliveryRecord
        {
            TaskId = task.Id,
            Branch = branch,
            Provider = "github",
            PullRequestNumber = number,
            Url = url,
            HeadSha = task.HeadSha,
            ReviewState = "pending",
            ChecksState = "pending",
            Mergeable = "UNKNOWN",
        };
    }

    private DeliveryRecord RefreshGithub(DeliveryRecord record, bool requireOpen, bool failOnProviderError)
    {
        var number = DeliveryNumber(record);
        var args = new List<string>
        {
            "pr", "view", number.ToString(CultureInfo.InvariantCulture),
            "--json", "number,url,state,isDraft,reviewDecision,mergeable,mergeStateStatus,"
                      + "statusCheckRollup,reviews,headRefOid,mergedAt,mergeCommit,title,body",
        };
        ProcessResult result = Provider("gh", Root, [.. args]);
        if (result.ExitCode != 0)
        {
            return DeliveryRefreshMapper.HandleProviderFailure(
                "pull request",
                record,
                requireOpen,
                failOnProviderError,
                result.Combined,
                () => FleetTime.Format(_clock.UtcNow));
        }

        using JsonDocument document = DeliveryRefreshMapper.ParseJson(result.StdOut, "gh pr view");
        return DeliveryRefreshMapper.MapGithub(
            document.RootElement,
            record,
            () => FleetTime.Format(_clock.UtcNow),
            requireOpen);
    }

    private DeliveryRecord RefreshGitlab(DeliveryRecord record, bool requireOpen, bool failOnProviderError)
    {
        ProcessResult result = Provider(
            "glab",
            Root,
            "mr", "view", DeliveryNumber(record).ToString(CultureInfo.InvariantCulture),
            "--output", "json");
        if (result.ExitCode != 0)
        {
            return DeliveryRefreshMapper.HandleProviderFailure(
                "merge request",
                record,
                requireOpen,
                failOnProviderError,
                result.Combined,
                () => FleetTime.Format(_clock.UtcNow));
        }

        using JsonDocument document = DeliveryRefreshMapper.ParseJson(result.StdOut, "glab mr view");
        return DeliveryRefreshMapper.MapGitlab(document.RootElement, record, requireOpen);
    }

    private DeliveryRecord? FindGitlabMergeRequest(string branch, bool required = false)
    {
        ProcessResult result = Provider(
            "glab",
            Root,
            "mr", "list",
            "--source-branch", branch,
            "--state", "all",
            "--output", "json");
        if (result.ExitCode != 0)
        {
            RequireLookup(required, result, branch);
            return null;
        }

        using JsonDocument document = DeliveryRefreshMapper.ParseJson(result.StdOut, "glab mr list");
        return DeliveryRefreshMapper.MapGitlabList(document.RootElement, branch);
    }

    private DeliveryRecord CreateGitlabMergeRequest(
        FleetTask task,
        string branch,
        string baseBranch,
        PublicDeliveryText publicText)
    {
        if (!_deliveryProcess.HasCommand("glab"))
        {
            throw new FleetException("glab is required for GitLab delivery", "provider_missing");
        }

        ProcessResult result = Provider(
            "glab",
            Root,
            "mr", "create",
            "--source-branch", branch,
            "--target-branch", baseBranch,
            "--title", publicText.Title,
            "--description", publicText.Body,
            "--yes");
        if (result.ExitCode != 0)
        {
            DeliveryRecord? existing = FindGitlabMergeRequest(branch);
            if (existing is not null)
            {
                return ReconcileExistingDelivery("gitlab", existing, publicText, baseBranch).Record;
            }

            throw new FleetException($"glab mr create failed: {result.Combined}", "delivery_create_failed");
        }

        var url = DeliveryRefreshMapper.ExtractUrl(result.StdOut);
        var number = DeliveryRefreshMapper.NumberFromUrl(url);
        if (number is null)
        {
            DeliveryRecord? existing = FindGitlabMergeRequest(branch);
            if (existing is not null)
            {
                return ReconcileExistingDelivery("gitlab", existing, publicText, baseBranch).Record;
            }

            throw new FleetException("glab mr create did not return a merge request URL", "delivery_create_failed");
        }

        return new DeliveryRecord
        {
            TaskId = task.Id,
            Branch = branch,
            Provider = "gitlab",
            PullRequestNumber = number,
            Url = url,
            HeadSha = task.HeadSha,
            ReviewState = "pending",
            ChecksState = "pending",
            Mergeable = "UNKNOWN",
        };
    }

    private ProcessResult Provider(string command, string cwd, params string[] arguments) =>
        _deliveryProcess.Provider(command, cwd, arguments);

    private static int DeliveryNumber(DeliveryRecord record) => record.PullRequestNumber!.Value;

    private void LogDelivery(string taskId, string kind, string actor, DeliveryRecord record) =>
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            database.LogEvent(_clock, taskId, kind, actor, new
            {
                provider = record.Provider,
                url = record.Url,
                checks = record.ChecksState,
                review = record.ReviewState,
                mergeable = record.Mergeable,
                merged = record.Merged,
                merge_sha = record.MergeSha,
                error = record.LastError,
            });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
}


internal readonly record struct StackBasePlan(string? ParentId, string? RecordedSha);

internal enum RetargetAncestry
{
    Rebase,
    CheckBaseAncestor,
}

internal readonly record struct RetargetDependent(string TaskId, string Provider);

/// <summary>
/// Pure delivery stack and retarget decisions. Inputs and observed values go in
/// and either a decision or the same <see cref="FleetException"/> comes out,
/// keeping the retarget guard and rebase policy independent of git and stores.
/// </summary>
internal static class DeliveryRetargetPlanner
{
    public static bool ShouldRetarget(
        DeliveryRecord? previous,
        DeliveryStackPlan plan,
        bool recordedParentCancelled = false) =>
        previous is { StackParentId: not null }
        && (plan.StackParentId is null || recordedParentCancelled);

    public static bool CanRetargetOnRefresh(DeliveryRecord record) =>
        record.StackParentId is not null
        && !record.Merged
        && !record.Closed
        && string.IsNullOrWhiteSpace(record.BaseBranchOverride);

    public static void RequireReviewedHead(string? taskHead, DeliveryRecord? previous, string head)
    {
        if (!string.IsNullOrWhiteSpace(taskHead)
            && !string.Equals(head, taskHead, StringComparison.Ordinal)
            && !string.Equals(head, previous?.HeadSha, StringComparison.Ordinal)
            && !string.Equals(head, previous?.PendingRetargetHeadSha, StringComparison.Ordinal))
        {
            throw new FleetException(
                $"worktree HEAD {head} does not match reviewed HEAD {taskHead}",
                "candidate_moved");
        }
    }

    public static StackBasePlan PlanStackBase(DeliveryStackPlan plan, DeliveryRecord? previous)
    {
        if (plan.StackParentId is null)
        {
            return default;
        }

        var sameParent = previous is not null
            && string.Equals(previous.StackParentId, plan.StackParentId, StringComparison.Ordinal);
        return sameParent && previous!.StackBaseSha is { } recorded
            ? new StackBasePlan(plan.StackParentId, recorded)
            : new StackBasePlan(plan.StackParentId, null);
    }

    public static string? SelectCapturedStackBase(string parentHead, string? mergeBase) =>
        string.IsNullOrWhiteSpace(mergeBase) ? parentHead : mergeBase;

    /// <summary>
    /// A retarget rewrites the child branch, so the lease is pinned to the
    /// remote tip that was read and must be a head the fleet reviewed or
    /// produced. Any other remote commit is unreviewed work that a force push
    /// would silently discard.
    /// </summary>
    public static string[] RetargetPushArguments(
        string branch,
        string? remoteHead,
        IReadOnlyList<string?> trustedTips)
    {
        if (remoteHead is null)
        {
            return ["push", "-u", "origin", branch];
        }

        if (!trustedTips.Contains(remoteHead, StringComparer.Ordinal))
        {
            throw new FleetException(
                $"the remote branch {branch} is at {remoteHead}, which is not a head the fleet "
                + "reviewed or produced; refusing to overwrite unreviewed remote commits",
                "delivery_remote_changed");
        }

        return ["push", $"--force-with-lease=refs/heads/{branch}:{remoteHead}", "-u", "origin", branch];
    }

    public static string[] PushArguments(
        string branch,
        string? remoteHead,
        int ancestorExitCode,
        string ancestorDetail)
    {
        if (remoteHead is null)
        {
            return ["push", "-u", "origin", branch];
        }

        if (ancestorExitCode == 1)
        {
            // Lease against the exact remote head that was just read, so a
            // remote branch that moved in between still rejects the force push.
            return ["push", $"--force-with-lease=refs/heads/{branch}:{remoteHead}", "-u", "origin", branch];
        }

        if (ancestorExitCode != 0)
        {
            throw new FleetException(
                $"cannot compare remote head {remoteHead} with HEAD: {ancestorDetail}",
                "delivery_remote_unreadable");
        }

        return ["push", "-u", "origin", branch];
    }

    public static string? ReadRemoteBranchHead(
        string branch,
        int exitCode,
        string? stdout,
        string? detail)
    {
        if (exitCode != 0)
        {
            throw new FleetException(
                $"cannot read the remote branch {branch}: {detail}",
                "delivery_remote_unreadable");
        }

        // Only a successful read with no output means the remote branch does
        // not exist yet.
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        var reference = "refs/heads/" + branch;
        var heads = stdout
            .Split('\n')
            .Select(line => line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(tokens => tokens.Length == 2
                             && string.Equals(tokens[1], reference, StringComparison.Ordinal))
            .Select(tokens => tokens[0])
            .ToArray();
        if (heads.Length != 1)
        {
            throw new FleetException(
                $"cannot identify a unique remote head for {branch}",
                "delivery_remote_unreadable");
        }

        return heads[0];
    }

    public static string? StackParentToCheck(DeliveryRecord? previous, DeliveryStackPlan? plan)
    {
        if (previous?.StackParentId is not { } parentId)
        {
            return null;
        }

        // An explicit base override means the child deliberately targets its
        // own base instead of the parent branch, so the parent's availability
        // is irrelevant to this delivery.
        if (!string.IsNullOrWhiteSpace(previous.BaseBranchOverride))
        {
            return null;
        }

        if (plan?.StackParentId is { } plannedParent
            && !string.Equals(plannedParent, parentId, StringComparison.Ordinal))
        {
            return null;
        }

        return parentId;
    }

    public static void RequireStackParentAvailable(
        string taskId,
        string parentId,
        string? previousBaseBranch,
        bool requireRetargetableParent,
        FleetTask? parentTask,
        DeliveryRecord? parent)
    {
        var branch = ResolveParentBranch(parentTask, parent, previousBaseBranch);

        // The merge path opts out of the refresh retarget, so a parent task
        // deleted or cancelled after it merged would otherwise merge the child
        // onto a stale base. Require a refresh retarget instead.
        if (requireRetargetableParent)
        {
            CheckRetargetableParent(taskId, parentId, branch, parentTask, parent);
        }

        // A merged request is already in the configured base even when the
        // parent task was archived or lost its branch after the merge. The
        // child can therefore retarget without the branch.
        if (parent is { Merged: true })
        {
            return;
        }

        if (parentTask is null)
        {
            throw ParentUnavailable(taskId, parentId, branch, "has been deleted from the board", parent);
        }

        // A cancelled parent is treated as absent: the child retargets onto
        // the configured base with only its own commits.
        if (parentTask.Status == TaskStatus.Cancelled)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(parentTask.Branch))
        {
            throw ParentUnavailable(taskId, parentId, branch, "has no branch left", parent);
        }

        if (parent is null)
        {
            if (parentTask.Status is TaskStatus.Done or TaskStatus.Blocked)
            {
                throw ParentUnavailable(taskId, parentId, branch, "has no delivery state", parent);
            }

            return;
        }

        EnsureParentRequestUsable(taskId, parentId, branch, parentTask, parent);
    }

    private static string ResolveParentBranch(
        FleetTask? parentTask,
        DeliveryRecord? parent,
        string? previousBaseBranch)
    {
        var parentBranch = parentTask?.Branch;
        if (string.IsNullOrWhiteSpace(parentBranch))
        {
            parentBranch = parent?.Branch;
        }

        if (string.IsNullOrWhiteSpace(parentBranch))
        {
            parentBranch = previousBaseBranch;
        }

        return parentBranch ?? "unknown branch";
    }

    private static void CheckRetargetableParent(
        string taskId,
        string parentId,
        string branch,
        FleetTask? parentTask,
        DeliveryRecord? parent)
    {
        if (parentTask is null)
        {
            throw ParentUnavailable(taskId, parentId, branch, "has been deleted from the board", parent);
        }

        if (parentTask.Status == TaskStatus.Cancelled)
        {
            throw ParentUnavailable(taskId, parentId, branch, "was cancelled", parent);
        }
    }

    private static void EnsureParentRequestUsable(
        string taskId,
        string parentId,
        string branch,
        FleetTask parentTask,
        DeliveryRecord parent)
    {
        if (parent.Closed)
        {
            throw ParentUnavailable(
                taskId,
                parentId,
                branch,
                "has a closed pull/merge request that never merged",
                parent);
        }

        if (parentTask.Status is TaskStatus.Done or TaskStatus.Blocked)
        {
            throw ParentUnavailable(
                taskId,
                parentId,
                branch,
                $"has no merged pull/merge request (parent status {parentTask.Status.ToDb()})",
                parent);
        }
    }

    public static string? RetargetBaseSha(
        string taskId,
        string parentId,
        DeliveryRecord previous,
        DeliveryRecord? parent,
        bool parentCancelled = false)
    {
        // A cancelled parent never merged, so its commits are not in the base.
        // The child must be rebased down to its own commits unless an explicit
        // base override says it was never cut from the parent branch.
        var cancelledUnmerged = parentCancelled
            && parent?.Merged != true
            && string.IsNullOrWhiteSpace(previous.BaseBranchOverride);
        if (parent?.Merged != true && !cancelledUnmerged)
        {
            // Availability was enforced before this method runs, so only an
            // explicit base override reaches here: the child was never cut
            // from the parent branch. The stale stack metadata is cleared with
            // no rebase and no rewrite of the parent.
            return null;
        }

        var baseSha = previous.StackBaseSha;
        if (string.IsNullOrWhiteSpace(baseSha))
        {
            baseSha = parent?.HeadSha;
        }

        if (string.IsNullOrWhiteSpace(baseSha))
        {
            throw new FleetException(
                $"stack parent {parentId} of {taskId} has no recorded base to rebase from",
                "delivery_parent_unknown");
        }

        return baseSha;
    }

    public static bool ShouldResumeRetarget(
        string taskId,
        DeliveryRecord previous,
        string baseBranch,
        string head)
    {
        if (!string.Equals(head, previous.PendingRetargetHeadSha, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(
                previous.PendingRetargetBaseBranch,
                baseBranch,
                StringComparison.Ordinal))
        {
            throw new FleetException(
                $"{taskId} retarget was interrupted after rebasing onto a base other than "
                + $"{baseBranch}; refusing to push the old-base head",
                "delivery_retarget_base_changed");
        }

        return true;
    }

    public static void RequireFetch(string baseBranch, int exitCode, string detail)
    {
        if (exitCode != 0)
        {
            throw new FleetException(
                $"cannot fetch {baseBranch}: {detail}",
                "delivery_rebase_failed");
        }
    }

    public static RetargetAncestry AfterParentAncestry(
        string parentHead,
        int exitCode,
        string detail,
        bool requireCutPoint = false)
    {
        if (exitCode == 0)
        {
            return RetargetAncestry.Rebase;
        }

        if (exitCode == 1 && requireCutPoint)
        {
            throw new FleetException(
                $"cannot retarget: the recorded cut point {parentHead} is not in the child's "
                + "history, so its own commits cannot be separated from the cancelled parent's",
                "delivery_rebase_failed");
        }

        if (exitCode == 1)
        {
            return RetargetAncestry.CheckBaseAncestor;
        }

        throw new FleetException(
            $"cannot compare {parentHead} with HEAD: {detail}",
            "delivery_rebase_failed");
    }

    public static void RequireBaseAncestry(string baseBranch, string parentHead, int exitCode)
    {
        if (exitCode == 0)
        {
            return;
        }

        throw new FleetException(
            $"cannot rebase onto {baseBranch}: {parentHead} is not in HEAD history "
            + "and HEAD is not already based on the new base",
            "delivery_rebase_failed");
    }

    public static bool RebaseFailed(int exitCode) => exitCode != 0;

    public static void RequireRebase(string baseBranch, int exitCode, string detail)
    {
        if (exitCode != 0)
        {
            throw new FleetException(
                $"cannot rebase onto {baseBranch}: {detail}",
                "delivery_rebase_failed");
        }
    }

    public static IReadOnlyList<RetargetDependent> SelectRetargetDependents(
        IReadOnlyList<DeliveryRecord> deliveries,
        string parentId) =>
        deliveries
            .Where(record => string.Equals(record.StackParentId, parentId, StringComparison.Ordinal)
                             && !record.Merged
                             && record.PullRequestNumber is not null)
            .Select(record => new RetargetDependent(record.TaskId, record.Provider))
            .ToArray();

    private static FleetException ParentUnavailable(
        string taskId,
        string parentId,
        string parentBranch,
        string detail,
        DeliveryRecord? parent) =>
        new(
            $"stack parent {parentId} ({parentBranch}) of {taskId} {detail}; "
            + (parent is { Merged: true }
                ? "refresh the child so the retarget moves it onto the configured base"
                : "restore or reopen the parent and merge it, or rerun fleet_deliver on the child with base_branch set to the branch it should target"),
            "delivery_parent_unavailable");
}

internal sealed record MergeRequestPlan(string Command, string[] Arguments);

/// <summary>
/// Pure merge gate decisions and provider merge-command mapping.
/// </summary>
internal static class DeliveryMergePolicy
{
    public static void RequireChecks(string taskId, DeliveryRecord record)
    {
        if (string.Equals(record.ChecksState, "success", StringComparison.Ordinal))
        {
            return;
        }

        throw new FleetException(
            $"{taskId} delivery checks are {record.ChecksState}: "
            + $"{record.ChecksPassing}/{record.ChecksTotal} passing, {record.ChecksFailing} failing, "
            + $"{record.ChecksPending} pending",
            "delivery_checks");
    }

    public static void RequireReview(string taskId, DeliveryRecord record)
    {
        if (string.Equals(record.ReviewState, "approved", StringComparison.Ordinal)
            || string.Equals(record.ReviewState, "fleet_approved", StringComparison.Ordinal))
        {
            return;
        }

        throw new FleetException(
            $"{taskId} delivery review is {record.ReviewState}; "
            + "record an approving fleet delivery review or wait for an approved PR/MR",
            "delivery_review");
    }

    public static void RequireMergeable(string taskId, DeliveryRecord record)
    {
        if (string.Equals(record.Mergeable, "MERGEABLE", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new FleetException(
            $"{taskId} delivery is not mergeable ({record.Mergeable ?? record.MergeState ?? "unknown"})",
            "delivery_not_mergeable");
    }

    public static string? TargetBase(DeliveryRecord record) =>
        string.IsNullOrWhiteSpace(record.BaseBranchOverride)
            ? record.BaseBranch
            : record.BaseBranchOverride;

    public static MergeRequestPlan PlanMerge(
        string provider,
        int number,
        string subject,
        string body)
    {
        var id = number.ToString(CultureInfo.InvariantCulture);
        return provider == "gitlab"
            ? new MergeRequestPlan(
                "glab",
                [
                    "mr", "merge", id, "--yes", "--squash", "--squash-message",
                    FullCommitMessage(subject, body), "--remove-source-branch",
                ])
            : new MergeRequestPlan(
                "gh",
                ["pr", "merge", id, "--squash", "--delete-branch", "--subject", subject, "--body", body]);
    }

    private static string FullCommitMessage(string subject, string body) =>
        string.IsNullOrWhiteSpace(body) ? subject : subject + "\n\n" + body;

    public static void RequireMerged(string taskId, DeliveryRecord record)
    {
        if (record.Merged)
        {
            return;
        }

        throw new FleetException(
            $"{taskId} was merged remotely but the PR/MR state is not merged yet",
            "delivery_not_merged");
    }
}

/// <summary>
/// Pure provider payload and discovery mapping for delivery refreshes,
/// including checks, reviews, merge state, and fleet-review preservation.
/// </summary>
internal static partial class DeliveryRefreshMapper
{
    [GeneratedRegex(@"/(?:pull|merge_requests)/(\d+)")]
    private static partial Regex PublishedRequestNumber();
    public static (string Provider, string Remote) MapRemoteProvider(string? remote)
    {
        if (string.IsNullOrWhiteSpace(remote))
        {
            throw new FleetException("this repository has no origin remote", "no_remote");
        }

        var lower = remote.ToLowerInvariant();
        if (lower.Contains("github", StringComparison.Ordinal))
        {
            return ("github", remote);
        }

        if (lower.Contains("gitlab", StringComparison.Ordinal))
        {
            return ("gitlab", remote);
        }

        throw new FleetException($"unsupported origin remote: {remote}", "unsupported_remote");
    }

    public static DeliveryRecord HandleProviderFailure(
        string requestLabel,
        DeliveryRecord record,
        bool requireOpen,
        bool failOnProviderError,
        string detail,
        Func<string> now)
    {
        if (requireOpen)
        {
            throw new FleetException(
                $"cannot confirm the {requestLabel} is open: {detail}",
                "delivery_unsafe");
        }

        if (failOnProviderError)
        {
            throw new FleetException(
                $"cannot refresh {requestLabel} state for {record.TaskId}: {detail}",
                "delivery_refresh_failed");
        }

        return record with
        {
            LastError = detail,
            UpdatedAt = now(),
        };
    }

    public static DeliveryRecord MapGithub(
        JsonElement item,
        DeliveryRecord record,
        Func<string> now,
        bool requireOpen)
    {
        (string State, int Total, int Passing, int Failing, int Pending) checks = ReadChecks(item);
        (var approvals, var changes) = ReadReviews(item);
        var reviewDecision = Text(item, "reviewDecision");
        var reviewState = GithubReviewState(reviewDecision, approvals, changes);
        var state = Text(item, "state");
        if (requireOpen)
        {
            RequireOpenOrMerged(state);
        }

        var mergedAt = Text(item, "mergedAt");
        var mergeSha = ReadGithubMergeSha(item);
        var merged = IsGithubMerged(state, mergedAt, mergeSha);
        var closed = IsClosedState(state, merged);

        return PreserveFleetReview(record with
        {
            Url = Text(item, "url") ?? record.Url,
            HeadSha = Text(item, "headRefOid") ?? record.HeadSha,
            ChecksState = checks.State,
            ChecksTotal = checks.Total,
            ChecksPassing = checks.Passing,
            ChecksFailing = checks.Failing,
            ChecksPending = checks.Pending,
            ReviewState = reviewState,
            Approvals = approvals,
            ChangesRequested = changes,
            Mergeable = Text(item, "mergeable"),
            MergeState = Text(item, "mergeStateStatus"),
            RequestTitle = Text(item, "title") ?? record.RequestTitle,
            RequestBody = Text(item, "body") ?? record.RequestBody,
            Merged = merged,
            MergedAt = merged ? mergedAt ?? now() : null,
            MergeSha = mergeSha,
            Closed = closed,
        }, record);
    }

    private static string? ReadGithubMergeSha(JsonElement item) =>
        item.TryGetProperty("mergeCommit", out JsonElement mergeCommit)
        && mergeCommit.ValueKind == JsonValueKind.Object
            ? Text(mergeCommit, "oid")
            : null;

    private static bool IsGithubMerged(string? state, string? mergedAt, string? mergeSha) =>
        string.Equals(state, "MERGED", StringComparison.OrdinalIgnoreCase)
        || !string.IsNullOrWhiteSpace(mergedAt)
        || !string.IsNullOrWhiteSpace(mergeSha);

    private static bool IsClosedState(string? state, bool merged) =>
        !merged && string.Equals(state, "closed", StringComparison.OrdinalIgnoreCase);

    public static DeliveryRecord MapGitlab(
        JsonElement item,
        DeliveryRecord record,
        bool requireOpen)
    {
        var pipeline = ReadGitlabPipeline(item);
        var checksState = GitlabChecksState(pipeline);
        var approvedBy = ReadGitlabApprovedBy(item);
        var state = Text(item, "state");
        if (requireOpen)
        {
            RequireOpenOrMerged(state);
        }

        var detailed = Text(item, "detailed_merge_status");
        var conflicts = HasGitlabConflicts(item);
        var mergedSha = ReadGitlabMergeSha(item);
        var merged = IsGitlabMerged(state, mergedSha);
        var closed = IsClosedState(state, merged);
        (var total, var passing, var failing, var pending) = GitlabCheckCounts(checksState);

        return PreserveFleetReview(record with
        {
            Url = Text(item, "web_url") ?? record.Url,
            HeadSha = Text(item, "sha") ?? record.HeadSha,
            ChecksState = checksState,
            ChecksTotal = total,
            ChecksPassing = passing,
            ChecksFailing = failing,
            ChecksPending = pending,
            ReviewState = GitlabReviewState(approvedBy),
            Approvals = approvedBy,
            Mergeable = GitlabMergeable(conflicts, detailed),
            MergeState = detailed,
            RequestTitle = Text(item, "title") ?? record.RequestTitle,
            RequestBody = Text(item, "description") ?? record.RequestBody,
            Merged = merged,
            MergedAt = Text(item, "merged_at"),
            MergeSha = mergedSha,
            Closed = closed,
        }, record);
    }

    private static string? ReadGitlabPipeline(JsonElement item) =>
        item.TryGetProperty("head_pipeline", out JsonElement headPipeline)
        && headPipeline.ValueKind == JsonValueKind.Object
            ? Text(headPipeline, "status")
            : null;

    private static int ReadGitlabApprovedBy(JsonElement item) =>
        item.TryGetProperty("approved_by", out JsonElement approvals)
        && approvals.ValueKind == JsonValueKind.Array
            ? approvals.GetArrayLength()
            : 0;

    private static bool HasGitlabConflicts(JsonElement item) =>
        item.TryGetProperty("has_conflicts", out JsonElement conflict)
        && conflict.ValueKind == JsonValueKind.True;

    private static string? ReadGitlabMergeSha(JsonElement item) =>
        Text(item, "squash_commit_sha") ?? Text(item, "merge_commit_sha");

    private static bool IsGitlabMerged(string? state, string? mergedSha) =>
        string.Equals(state, "merged", StringComparison.OrdinalIgnoreCase)
        || !string.IsNullOrWhiteSpace(mergedSha);

    private static (int Total, int Passing, int Failing, int Pending) GitlabCheckCounts(string checksState) =>
        (checksState == "none" ? 0 : 1,
         checksState == "success" ? 1 : 0,
         checksState == "failure" ? 1 : 0,
         checksState == "pending" ? 1 : 0);

    private static string GitlabReviewState(int approvedBy) =>
        approvedBy > 0 ? "approved" : "pending";

    private static string GitlabMergeable(bool conflicts, string? detailed)
    {
        if (conflicts)
        {
            return "CONFLICTING";
        }

        return detailed?.ToLowerInvariant() == "mergeable" ? "MERGEABLE" : "UNKNOWN";
    }

    public static string GithubReviewState(string? reviewDecision, int approvals, int changes)
    {
        if (changes > 0)
        {
            return "changes_requested";
        }

        if (string.Equals(reviewDecision, "APPROVED", StringComparison.OrdinalIgnoreCase))
        {
            return "approved";
        }

        if (string.Equals(reviewDecision, "CHANGES_REQUESTED", StringComparison.OrdinalIgnoreCase))
        {
            return "changes_requested";
        }

        if (string.Equals(reviewDecision, "REVIEW_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            return "pending";
        }

        return approvals > 0 ? "approved" : "pending";
    }

    public static string GitlabChecksState(string? pipeline) =>
        pipeline?.ToLowerInvariant() switch
        {
            "success" => "success",
            "failed" => "failure",
            "running" or "pending" or "created" => "pending",
            _ => "none",
        };

    public static DeliveryRecord PreserveFleetReview(
        DeliveryRecord updated,
        DeliveryRecord previous)
    {
        if (previous.ReviewState != "fleet_approved"
            && previous.ReviewState != "fleet_blocked")
        {
            return updated;
        }

        if (updated.ReviewState is "approved" or "changes_requested")
        {
            return updated;
        }

        if (!string.IsNullOrWhiteSpace(previous.ReviewHeadSha)
            && !string.IsNullOrWhiteSpace(updated.HeadSha)
            && !string.Equals(previous.ReviewHeadSha, updated.HeadSha, StringComparison.Ordinal))
        {
            return updated;
        }

        return updated with
        {
            ReviewState = previous.ReviewState,
            Approvals = previous.Approvals,
            ChangesRequested = previous.ChangesRequested,
            Reviewer = previous.Reviewer,
            ReviewSummary = previous.ReviewSummary,
            ReviewedAt = previous.ReviewedAt,
            ReviewHeadSha = previous.ReviewHeadSha,
        };
    }

    public static (string State, int Total, int Passing, int Failing, int Pending) ReadChecks(
        JsonElement item)
    {
        if (!TryReadCheckRollup(item, out JsonElement rollup))
        {
            return ("none", 0, 0, 0, 0);
        }

        var total = 0;
        var passing = 0;
        var failing = 0;
        var pending = 0;
        foreach (JsonElement check in rollup.EnumerateArray())
        {
            total++;
            var value = (Text(check, "conclusion") ?? Text(check, "state") ?? string.Empty)
                .ToUpperInvariant();
            switch (CheckOutcome(value))
            {
                case 0:
                    passing++;
                    break;
                case 1:
                    pending++;
                    break;
                default:
                    failing++;
                    break;
            }
        }

        var state = ChecksState(failing, pending);
        return (state, total, passing, failing, pending);
    }

    private static bool TryReadCheckRollup(JsonElement item, out JsonElement rollup) =>
        item.TryGetProperty("statusCheckRollup", out rollup)
        && rollup.ValueKind == JsonValueKind.Array;

    private static int CheckOutcome(string value) => value switch
    {
        "SUCCESS" or "NEUTRAL" or "SKIPPED" => 0,
        "PENDING" or "QUEUED" or "IN_PROGRESS" or "WAITING" or "EXPECTED" or "" => 1,
        _ => 2,
    };

    private static string ChecksState(int failing, int pending)
    {
        if (failing > 0)
        {
            return "failure";
        }

        if (pending > 0)
        {
            return "pending";
        }

        return "success";
    }

    public static (int Approvals, int ChangesRequested) ReadReviews(JsonElement item)
    {
        if (!item.TryGetProperty("reviews", out JsonElement reviews)
            || reviews.ValueKind != JsonValueKind.Array)
        {
            return (0, 0);
        }

        var latest = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonElement review in reviews.EnumerateArray())
        {
            var author = review.TryGetProperty("author", out JsonElement authorValue)
                         && authorValue.ValueKind == JsonValueKind.Object
                ? Text(authorValue, "login")
                : null;
            var state = Text(review, "state");
            if (!string.IsNullOrWhiteSpace(author) && !string.IsNullOrWhiteSpace(state))
            {
                latest[author] = state.ToUpperInvariant();
            }
        }

        var approvals = latest.Values.Count(state => state == "APPROVED");
        var changes = latest.Values.Count(state => state == "CHANGES_REQUESTED");
        return (approvals, changes);
    }

    public static DeliveryRecord? MapGithubList(JsonElement root, string branch)
    {
        if (root.ValueKind != JsonValueKind.Array
            || root.GetArrayLength() == 0)
        {
            return null;
        }

        JsonElement item = root
            .EnumerateArray()
            .FirstOrDefault(candidate => IsOpenState(Text(candidate, "state")));
        if (item.ValueKind == JsonValueKind.Undefined)
        {
            // Everything for this head branch is closed or merged; fail
            // closed rather than reusing a terminal request.
            throw UnsafeRequest(Text(root[0], "state"));
        }

        return new DeliveryRecord
        {
            TaskId = string.Empty,
            Branch = branch,
            Provider = "github",
            BaseBranch = Text(item, "baseRefName"),
            PullRequestNumber = Int(item, "number"),
            Url = Text(item, "url"),
            RequestTitle = Text(item, "title"),
            RequestBody = Text(item, "body"),
            HeadSha = Text(item, "headRefOid"),
            ReviewState = "pending",
            ChecksState = "pending",
            Mergeable = "UNKNOWN",
        };
    }

    public static DeliveryRecord? MapGitlabList(JsonElement root, string branch)
    {
        if (root.ValueKind != JsonValueKind.Array
            || root.GetArrayLength() == 0)
        {
            return null;
        }

        JsonElement item = root
            .EnumerateArray()
            .FirstOrDefault(candidate => IsOpenState(Text(candidate, "state")));
        if (item.ValueKind == JsonValueKind.Undefined)
        {
            // Everything for this source branch is closed or merged; fail
            // closed rather than reusing a terminal request.
            throw UnsafeRequest(Text(root[0], "state"));
        }

        return new DeliveryRecord
        {
            TaskId = string.Empty,
            Branch = branch,
            Provider = "gitlab",
            BaseBranch = Text(item, "target_branch"),
            PullRequestNumber = Int(item, "iid"),
            Url = Text(item, "web_url"),
            RequestTitle = Text(item, "title"),
            RequestBody = Text(item, "description"),
            HeadSha = Text(item, "sha"),
            ReviewState = "pending",
            ChecksState = "pending",
            Mergeable = "UNKNOWN",
        };
    }

    public static string? ExtractUrl(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return line;
            }
        }

        return null;
    }

    public static int? NumberFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        Match match = PublishedRequestNumber().Match(url);
        return match.Success && int.TryParse(match.Groups[1].Value, out var number)
            ? number
            : null;
    }

    public static JsonDocument ParseJson(string output, string command)
    {
        try
        {
            return JsonDocument.Parse(output);
        }
        catch (JsonException exception)
        {
            throw new FleetException($"{command} returned invalid JSON: {exception.Message}", "provider_failed");
        }
    }

    /// <summary>
    /// Only an open request can be reused. Discovery scans for an open
    /// candidate first and reaches this factory only when every request for
    /// the branch is closed or merged, so the failure is explicit instead of
    /// relying on the provider command to fail later.
    /// </summary>
    public static FleetException UnsafeRequest(string? state) =>
        new(
            $"an existing pull/merge request in state {state ?? "unknown"} cannot be reused",
            "delivery_unsafe");

    public static bool IsOpenState(string? state) =>
        string.Equals(state, "OPEN", StringComparison.OrdinalIgnoreCase)
        || string.Equals(state, "OPENED", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A requested merge only proceeds when the refreshed request is still
    /// open. A merged request stays allowed so an idempotent repeat merge can
    /// finish; a closed request fails closed before any rewrite or merge
    /// command runs.
    /// </summary>
    public static void RequireOpenOrMerged(string? state)
    {
        if (IsOpenState(state)
            || string.Equals(state, "MERGED", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new FleetException(
            $"a refreshed pull/merge request in state {state ?? "unknown"} is not open",
            "delivery_unsafe");
    }

    private static string? Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object
        && item.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? Int(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object
        && item.TryGetProperty(name, out JsonElement value)
        && value.TryGetInt32(out var number)
            ? number
            : null;
}

/// <summary>
/// Command port for delivery workflows. Push, refresh, review recording, and
/// merge all mutate persisted delivery state or the remote request, unlike the
/// read-only delivery query port.
/// </summary>
public interface IDeliveryCommandPort
{
    DeliveryRecord Deliver(
        string taskId,
        string actor,
        string? body = null,
        string? baseBranchOverride = null);

    DeliveryRecord RefreshDelivery(string taskId, string actor);

    DeliveryRecord RecordDeliveryReview(
        string taskId,
        ReviewVerdict verdict,
        string reviewer,
        string summary,
        string actor);

    FleetTask MergeDelivery(string taskId, string actor);
}

/// <summary>
/// Command handler for delivery workflows. The engine dispatches delivery and
/// merge commands here; the handler can only reach the write-side port.
/// </summary>
public sealed class DeliveryCommandHandler(IDeliveryCommandPort commands)
{
    public DeliveryRecord Deliver(
        string taskId,
        string actor,
        string? body = null,
        string? baseBranchOverride = null) =>
        commands.Deliver(taskId, actor, body, baseBranchOverride);

    public DeliveryRecord RefreshDelivery(string taskId, string actor) =>
        commands.RefreshDelivery(taskId, actor);

    public DeliveryRecord RecordDeliveryReview(
        string taskId,
        ReviewVerdict verdict,
        string reviewer,
        string summary,
        string actor) =>
        commands.RecordDeliveryReview(taskId, verdict, reviewer, summary, actor);

    public FleetTask MergeDelivery(string taskId, string actor) =>
        commands.MergeDelivery(taskId, actor);
}

/// <summary>
/// Narrow port over the delivery-side process effects: git reads and the
/// gh/glab provider commands. It is built from the injected process and git
/// ports so delivery tests can collaborate instead of spawning tools.
/// </summary>
public interface IDeliveryProcess
{
    GitResult Git(string root, IReadOnlyList<string> arguments);

    string? GitOutput(string root, IReadOnlyList<string> arguments);

    ProcessResult Provider(string command, string root, IReadOnlyList<string> arguments);

    bool HasCommand(string command);
}

public sealed class SystemDeliveryProcess(IProcessRunner processes, IGit git) : IDeliveryProcess
{
    private static readonly IReadOnlyDictionary<string, string?> Environment =
        new Dictionary<string, string?>
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GH_PROMPT_DISABLED"] = "1",
        };

    public GitResult Git(string root, IReadOnlyList<string> arguments) =>
        git.Run(root, [.. arguments]);

    public string? GitOutput(string root, IReadOnlyList<string> arguments) =>
        git.Out(root, arguments);

    public ProcessResult Provider(string command, string root, IReadOnlyList<string> arguments) =>
        processes.Run(
            command,
            arguments,
            root,
            timeoutMilliseconds: 120_000,
            environment: Environment);

    public bool HasCommand(string command) => processes.Which(command) is not null;
}
