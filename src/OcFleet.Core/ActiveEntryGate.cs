namespace OcFleet.Core;

/// <summary>
/// Narrow read port for the Active-entry gate: the task body/events/verification
/// evidence and the active-entry configuration. It performs no writes.
/// </summary>
public interface IActiveEntrySource
{
    FleetTask Task(string taskId);

    ActiveEntryConfig Config();
}

/// <summary>Read adapter exposing task declarations and active-entry config from the board.</summary>
public sealed class FleetBoardActiveEntrySource(FleetBoard board) : IActiveEntrySource
{
    public FleetTask Task(string taskId) => board.GetTask(taskId, includeReviews: true);

    public ActiveEntryConfig Config() => board.Config.ActiveEntry;
}

/// <summary>
/// Narrow port that returns the changed files of a task branch against its base.
/// A null result means the diff could not be read and the gate fails closed.
/// </summary>
public interface IActiveEntryDiffSource
{
    IReadOnlyList<string>? ChangedPaths(string taskId, string? head);
}

/// <summary>
/// Diff adapter over the existing git port. It reads the task branch diff
/// against the configured base and refuses oversized or failed diffs.
/// </summary>
public sealed class GitActiveEntryDiffSource : IActiveEntryDiffSource
{
    private readonly IGit _git;
    private readonly string _root;
    private readonly Func<string> _resolveBase;
    private readonly int _maxBytes;

    public GitActiveEntryDiffSource(
        IGit git,
        string root,
        Func<string> resolveBase,
        int maxBytes = 4 * 1024 * 1024)
    {
        _git = git;
        _root = root;
        _resolveBase = resolveBase;
        _maxBytes = maxBytes;
    }

    public IReadOnlyList<string>? ChangedPaths(string taskId, string? head)
    {
        var tip = string.IsNullOrWhiteSpace(head) ? FleetBoard.BranchName(taskId) : head;
        GitResult result = _git.Run(
            _root,
            "-c",
            "core.quotepath=off",
            "diff",
            "--name-only",
            "--no-renames",
            "--no-ext-diff",
            $"{_resolveBase()}...{tip}");
        if (!result.Ok || result.StdOut.Length > _maxBytes)
        {
            return null;
        }

        return
        [
            .. result.StdOut
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal),
        ];
    }
}

/// <summary>Port the write-side decorators call before a gated command runs.</summary>
public interface IActiveEntryGate
{
    void Check(string taskId, string command, string? head, string? evidence = null);
}

/// <summary>
/// Enforces the Active-entry declaration and shipped-entry proof for runtime
/// changes. Submit requires the exact proof command in evidence and runs it in
/// the task worktree; Finish, Deliver, and Merge validate recorded proof
/// evidence and re-run the proof against the shipped artifact.
/// </summary>
public sealed class ActiveEntryGate : IActiveEntryGate
{
    private readonly IActiveEntrySource _source;
    private readonly IActiveEntryDiffSource _diffs;
    private readonly IProcessRunner _processes;

    public ActiveEntryGate(
        IActiveEntrySource source,
        IActiveEntryDiffSource diffs,
        IProcessRunner processes)
    {
        _source = source;
        _diffs = diffs;
        _processes = processes;
    }

    public void Check(string taskId, string command, string? head, string? evidence = null)
    {
        ActiveEntryConfig config = _source.Config();
        if (!config.Enabled)
        {
            return;
        }

        ActiveEntryPolicy.ValidateConfig(config);
        FleetTask task = _source.Task(taskId);
        // Submit may omit the head and rely on the task branch; never diff the
        // stale stored head there. Finish, Deliver, and Merge validate the
        // recorded submitted head.
        string? diffHead = command.Equals("submit", StringComparison.OrdinalIgnoreCase)
            ? head
            : task.HeadSha;
        IReadOnlyList<string>? changed = _diffs.ChangedPaths(taskId, diffHead);
        if (changed is null)
        {
            throw new FleetException(
                $"could not read changed files for task {taskId} against the base branch; "
                + "fetch or update the task branch with the base branch and retry",
                ActiveEntryPolicy.ErrorDiffUnavailable);
        }

        IReadOnlyList<string> runtime = ActiveEntryPolicy.RuntimeChanges(changed, config);
        if (runtime.Count == 0)
        {
            return;
        }

        ActiveEntryDeclaration declaration = RequireDeclaration(task, taskId, runtime);
        var entry = declaration.Entry!;
        var proof = declaration.Proof!;
        ValidateEntry(taskId, entry, config);
        ValidateProof(taskId, entry, proof);
        RequireEvidence(task, taskId, command, proof, evidence);
        RequireWorktree(task, taskId);
        RunProof(task, proof, config);
    }

    private static ActiveEntryDeclaration RequireDeclaration(
        FleetTask task,
        string taskId,
        IReadOnlyList<string> runtime)
    {
        ActiveEntryDeclaration declaration = ActiveEntryPolicy.Parse(task.Body);
        if (declaration.Kind == ActiveEntryDeclarationKind.Declared)
        {
            return declaration;
        }

        if (declaration.Kind == ActiveEntryDeclarationKind.Missing)
        {
            throw new FleetException(
                $"task {taskId} changes runtime files ({string.Join(", ", runtime)}) but its body has no "
                + "Active-entry: declaration; add an Active-entry block with Entry: and Proof: lines naming "
                + "the shipped entrypoint and exact proof command",
                ActiveEntryPolicy.ErrorMissingDeclaration);
        }

        if (declaration.Kind == ActiveEntryDeclarationKind.NotApplicable)
        {
            throw new FleetException(
                $"task {taskId} changes runtime files ({string.Join(", ", runtime)}), so "
                + $"Active-entry: not applicable ({declaration.Detail}) is not allowed; declare the shipped "
                + "entrypoint and exact proof command instead",
                ActiveEntryPolicy.ErrorNotApplicable);
        }

        throw new FleetException(
            $"task {taskId} Active-entry declaration is invalid: {declaration.Detail}",
            ActiveEntryPolicy.ErrorInvalidDeclaration);
    }

    private static void ValidateEntry(string taskId, string entry, ActiveEntryConfig config)
    {
        if (!ActiveEntryPolicy.IsValidEntryPath(entry, out var pathProblem))
        {
            throw new FleetException(
                $"task {taskId} Active-entry Entry '{entry}' is invalid: {pathProblem}",
                ActiveEntryPolicy.ErrorInvalidDeclaration);
        }

        if (!ActiveEntryPolicy.IsShippedEntry(entry, config))
        {
            throw new FleetException(
                $"task {taskId} Active-entry Entry '{entry}' does not resolve to a shipped entrypoint "
                + "(for example a package export, built CLI, service, or release artifact). Declare the "
                + "artifact the runtime actually loads, not an unexported or experimental source file.",
                ActiveEntryPolicy.ErrorUnexported);
        }
    }

    private static void ValidateProof(string taskId, string entry, string proof)
    {
        if (!ActiveEntryPolicy.ProofReferencesEntry(proof, entry))
        {
            throw new FleetException(
                $"task {taskId} Active-entry Proof '{proof}' does not reference the declared entry '{entry}'; "
                + "the proof command must exercise the shipped entrypoint",
                ActiveEntryPolicy.ErrorProofMismatch);
        }
    }

    private static void RequireEvidence(
        FleetTask task,
        string taskId,
        string command,
        string proof,
        string? evidence)
    {
        if (command.Equals("submit", StringComparison.OrdinalIgnoreCase))
        {
            if (!ActiveEntryPolicy.ContainsProof(evidence, proof))
            {
                throw new FleetException(
                    $"task {taskId} submit evidence must include the exact Active-entry proof command '{proof}'; "
                    + "the gate runs that command in the task worktree before accepting the submission",
                    ActiveEntryPolicy.ErrorEvidenceMissing);
            }

            return;
        }

        if (!ActiveEntryPolicy.HasRecordedProof(task, proof))
        {
            throw new FleetException(
                $"task {taskId} has runtime changes but no recorded Active-entry proof evidence for '{proof}'; "
                + "Submit must include the exact proof command before Finish or Deliver accepts the task",
                ActiveEntryPolicy.ErrorEvidenceMissing);
        }
    }

    private static void RequireWorktree(FleetTask task, string taskId)
    {
        if (string.IsNullOrWhiteSpace(task.Worktree))
        {
            throw new FleetException(
                $"task {taskId} has runtime changes but no worktree path; cannot run the Active-entry proof "
                + "against the shipped artifact",
                ActiveEntryPolicy.ErrorWorktreeMissing);
        }
    }

    private void RunProof(FleetTask task, string proof, ActiveEntryConfig config)
    {
        ProcessResult result = _processes.RunShell(
            proof,
            task.Worktree!,
            config.ProofTimeoutSeconds * 1000);
        if (!result.TimedOut && result.ExitCode == 0)
        {
            return;
        }

        var reason = result.TimedOut
            ? $"timed out after {config.ProofTimeoutSeconds}s"
            : $"exited {result.ExitCode}";
        var output = Truncate(result.Combined, 500);
        throw new FleetException(
            $"Active-entry proof command '{proof}' {reason}; output: {output}",
            ActiveEntryPolicy.ErrorProofFailed);
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}

/// <summary>
/// Write-port decorator: Submit and Finish are checked before the inner write
/// runs. Force and other commands cannot bypass the gate, while non-gated
/// lifecycle commands pass straight through.
/// </summary>
public sealed class ActiveEntryBoardWritePort(IBoardWritePort inner, IActiveEntryGate gate) : IBoardWritePort
{
    public FleetTask AddTask(AddTaskRequest request) => inner.AddTask(request);

    public FleetTask UpdateTask(string taskId, UpdateTaskRequest request) => inner.UpdateTask(taskId, request);

    public FleetTask Refine(string taskId, bool ready, string actor, UpdateTaskRequest changes) =>
        inner.Refine(taskId, ready, actor, changes);

    public FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes) =>
        inner.ClaimNext(owner, session, leaseMinutes);

    public FleetTask Claim(string taskId, string owner, string? session, int? leaseMinutes) =>
        inner.Claim(taskId, owner, session, leaseMinutes);

    public FleetTask Submit(
        string taskId,
        string summary,
        string? head,
        string evidence,
        IReadOnlyList<string> tests)
    {
        gate.Check(taskId, "submit", head, evidence);
        return inner.Submit(taskId, summary, head, evidence, tests);
    }

    public FleetTask Finish(string taskId, string summary, string? degradedReview, bool force)
    {
        gate.Check(taskId, "finish", null, null);
        return inner.Finish(taskId, summary, degradedReview, force);
    }

    public FleetTask Archive(string taskId, string reason, string actor) => inner.Archive(taskId, reason, actor);

    public FleetTask Block(string taskId, string reason, string actor) => inner.Block(taskId, reason, actor);
}

/// <summary>
/// Delivery-port decorator: Deliver and MergeDelivery are checked before the
/// push, provider merge write, and internal task finish; other delivery
/// commands pass straight through.
/// </summary>
public sealed class ActiveEntryDeliveryPort(IDeliveryCommandPort inner, IActiveEntryGate gate) : IDeliveryCommandPort
{
    public DeliveryRecord Deliver(
        string taskId,
        string actor,
        string? body = null,
        string? baseBranchOverride = null)
    {
        gate.Check(taskId, "deliver", null, null);
        return inner.Deliver(taskId, actor, body, baseBranchOverride);
    }

    public DeliveryRecord RefreshDelivery(string taskId, string actor) => inner.RefreshDelivery(taskId, actor);

    public DeliveryRecord RecordDeliveryReview(
        string taskId,
        ReviewVerdict verdict,
        string reviewer,
        string summary,
        string actor) =>
        inner.RecordDeliveryReview(taskId, verdict, reviewer, summary, actor);

    public FleetTask MergeDelivery(string taskId, string actor)
    {
        gate.Check(taskId, "merge", null, null);
        return inner.MergeDelivery(taskId, actor);
    }
}
