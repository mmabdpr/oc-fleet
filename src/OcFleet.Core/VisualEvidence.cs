using System.Text.RegularExpressions;

namespace OcFleet.Core;

/// <summary>
/// Pure acceptance policy for visual bug tasks. A task carrying the visual tag
/// (or the visual-bug marker tag) may not be submitted, finished, or delivered
/// until it has one attachment labelled "before" and one labelled "after".
/// The policy touches no storage: it only inspects the values it is given.
/// </summary>
public static class VisualEvidencePolicy
{
    public const string ErrorCode = "visual_evidence_missing";

    private static readonly string[] Markers = ["visual", "visual-bug"];
    private static readonly string[] Labels = ["before", "after"];

    /// <summary>True when the task is tagged as a visual bug.</summary>
    public static bool IsVisual(FleetTask task) =>
        task.Tags.Any(tag => Markers.Contains(tag.Trim(), StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The screenshot labels still missing for the task, in before/after order.
    /// Empty when the task is not visual or the evidence is complete.
    /// </summary>
    public static IReadOnlyList<string> Check(FleetTask task, IReadOnlyList<FleetAttachment> attachments)
    {
        if (!IsVisual(task))
        {
            return [];
        }

        return
        [
            .. Labels.Where(label => !attachments.Any(attachment => HasLabel(attachment.DisplayName, label))),
        ];
    }

    private static bool HasLabel(string displayName, string label) =>
        Regex.IsMatch(
            displayName,
            $"(?<![A-Za-z0-9]){label}(?![A-Za-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}

/// <summary>Narrow read port the evidence gate uses; it never mutates the board.</summary>
public interface IVisualEvidenceSource
{
    FleetTask Task(string taskId);

    IReadOnlyList<FleetAttachment> Attachments(string taskId);
}

/// <summary>Read adapter exposing only the task and its attachment names.</summary>
public sealed class FleetBoardVisualEvidenceSource(FleetBoard board) : IVisualEvidenceSource
{
    public FleetTask Task(string taskId) => board.GetTask(taskId);

    public IReadOnlyList<FleetAttachment> Attachments(string taskId) => board.ListAttachments(taskId);
}

/// <summary>Port the write-side decorators call before a gated command runs.</summary>
public interface IVisualEvidenceGate
{
    void Require(string taskId);
}

/// <summary>Fails closed with a stable error code when visual evidence is missing.</summary>
public sealed class VisualEvidenceGate(IVisualEvidenceSource source) : IVisualEvidenceGate
{
    public void Require(string taskId)
    {
        FleetTask task = source.Task(taskId);
        if (!VisualEvidencePolicy.IsVisual(task))
        {
            return;
        }

        IReadOnlyList<string> missing = VisualEvidencePolicy.Check(task, source.Attachments(taskId));
        if (missing.Count == 0)
        {
            return;
        }

        throw new FleetException(
            $"task {task.Id} is a visual bug and needs before and after screenshots from the selected VM "
            + $"attached; missing: {string.Join(", ", missing)}. If the VM is unavailable, block the task "
            + "with a VM-unavailable reason instead of finishing it",
            VisualEvidencePolicy.ErrorCode);
    }
}

/// <summary>
/// Write-port decorator: Submit is checked before the inner write runs. Every
/// other command passes straight through, so blocking a task (the VM-unavailable
/// escape) is never gated.
/// </summary>
public sealed class VisualEvidenceBoardWritePort(IBoardWritePort inner, IVisualEvidenceGate gate) : IBoardWritePort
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
        gate.Require(taskId);
        return inner.Submit(taskId, summary, head, evidence, tests);
    }

    public FleetTask Finish(string taskId, string summary, string? degradedReview, bool force)
    {
        gate.Require(taskId);
        return inner.Finish(taskId, summary, degradedReview, force);
    }

    public FleetTask Archive(string taskId, string reason, string actor) => inner.Archive(taskId, reason, actor);

    public FleetTask Block(string taskId, string reason, string actor) => inner.Block(taskId, reason, actor);
}

/// <summary>Delivery-port decorator: Deliver is checked before the push; other commands pass through.</summary>
public sealed class VisualEvidenceDeliveryPort(IDeliveryCommandPort inner, IVisualEvidenceGate gate) : IDeliveryCommandPort
{
    public DeliveryRecord Deliver(
        string taskId,
        string actor,
        string? body = null,
        string? baseBranchOverride = null)
    {
        gate.Require(taskId);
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

    public FleetTask MergeDelivery(string taskId, string actor) => inner.MergeDelivery(taskId, actor);
}
