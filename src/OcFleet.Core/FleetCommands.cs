namespace OcFleet.Core;

/// <summary>
/// The only port a command handler may depend on. Every member mutates board
/// state through the existing write path and returns the resulting task, so
/// routing a write through a handler preserves the public behavior.
/// </summary>
public interface IBoardWritePort
{
    FleetTask AddTask(AddTaskRequest request);

    FleetTask UpdateTask(string taskId, UpdateTaskRequest request);

    FleetTask Refine(string taskId, bool ready, string actor, UpdateTaskRequest changes);

    FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes);

    FleetTask Claim(string taskId, string owner, string? session, int? leaseMinutes);

    FleetTask Submit(
        string taskId,
        string summary,
        string? head,
        string evidence,
        IReadOnlyList<string> tests);

    FleetTask Finish(string taskId, string summary, string? degradedReview, bool force);

    FleetTask Archive(string taskId, string reason, string actor);

    FleetTask Block(string taskId, string reason, string actor);
}

/// <summary>
/// Command handler for board writes: task add, update, refine, claim, submit,
/// finish, archive, and block. It depends only on <see cref="IBoardWritePort"/>,
/// so callers cannot use it to read or mutate a read model.
/// </summary>
public sealed class BoardCommandHandler(IBoardWritePort write)
{
    public FleetTask Add(AddTaskRequest request) => write.AddTask(request);

    public FleetTask Update(string taskId, UpdateTaskRequest request) =>
        write.UpdateTask(taskId, request);

    public FleetTask Refine(
        string taskId,
        bool ready,
        UpdateTaskRequest changes,
        string actor = "fleetctl") =>
        write.Refine(taskId, ready, actor, changes);

    public FleetTask? ClaimNext(
        string owner = "fleet-worker",
        string? session = null,
        int? leaseMinutes = null) =>
        write.ClaimNext(owner, session, leaseMinutes);

    public FleetTask Claim(
        string taskId,
        string owner = "fleet-worker",
        string? session = null,
        int? leaseMinutes = null) =>
        write.Claim(taskId, owner, session, leaseMinutes);

    public FleetTask Submit(
        string taskId,
        string summary,
        string? head,
        string evidence,
        IReadOnlyList<string> tests) =>
        write.Submit(taskId, summary, head, evidence, tests);

    public FleetTask Finish(
        string taskId,
        string summary,
        string? degradedReview,
        bool force) =>
        write.Finish(taskId, summary, degradedReview, force);

    public FleetTask Archive(string taskId, string reason, string actor = "fleet") =>
        write.Archive(taskId, reason, actor);

    public FleetTask Block(string taskId, string reason, string actor = "fleet") =>
        write.Block(taskId, reason, actor);
}

/// <summary>
/// Adapter that implements the write port over the existing board write
/// methods. The board still owns the persistence details; this adapter exposes
/// only the write half to command handlers.
/// </summary>
public sealed class FleetBoardWriteAdapter(FleetBoard board) : IBoardWritePort
{
    public FleetTask AddTask(AddTaskRequest request) => board.AddTask(request);

    public FleetTask UpdateTask(string taskId, UpdateTaskRequest request) =>
        board.UpdateTask(taskId, request);

    public FleetTask Refine(string taskId, bool ready, string actor, UpdateTaskRequest changes) =>
        board.Refine(taskId, ready, actor, changes);

    public FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes) =>
        board.ClaimNext(owner, session, leaseMinutes);

    public FleetTask Claim(string taskId, string owner, string? session, int? leaseMinutes) =>
        board.ClaimTask(taskId, owner, session, leaseMinutes);

    public FleetTask Submit(
        string taskId,
        string summary,
        string? head,
        string evidence,
        IReadOnlyList<string> tests) =>
        board.Submit(taskId, summary, head, evidence, tests);

    public FleetTask Finish(string taskId, string summary, string? degradedReview, bool force) =>
        board.Finish(taskId, summary, degradedReview, force);

    public FleetTask Archive(string taskId, string reason, string actor) =>
        board.ArchiveTask(taskId, reason, actor);

    public FleetTask Block(string taskId, string reason, string actor) =>
        board.BlockTask(taskId, reason, actor);
}
