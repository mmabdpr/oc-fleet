using System.Text.Json;
using System.Text.Json.Serialization;

namespace OcFleet.Core;

public sealed record DeliveryRecord
{
    public required string TaskId { get; init; }
    public required string Branch { get; init; }
    public string Provider { get; init; } = "github";

    /// <summary>
    /// Base branch recorded for the request. Older persisted records may not
    /// have the field, so absence is represented as null and resolved by the
    /// board from its configured base branch.
    /// </summary>
    public string? BaseBranch { get; init; }

    /// <summary>
    /// Explicit base-branch override for this task or branch. When set it wins
    /// over both the derived stack base and the configured base.
    /// </summary>
    public string? BaseBranchOverride { get; init; }

    /// <summary>
    /// Task whose unmerged branch this delivery is stacked on. Null for
    /// single-root delivery.
    /// </summary>
    public string? StackParentId { get; init; }

    /// <summary>
    /// One-based position of this task in its delivery stack. Null when the
    /// task is a single-root task.
    /// </summary>
    public int? StackOrder { get; init; }

    /// <summary>
    /// Commit on the stack parent branch that the child commits were built on.
    /// Captured when the stack is created so a later retarget of the parent,
    /// which overwrites its delivery head, cannot move the child cut point.
    /// </summary>
    public string? StackBaseSha { get; init; }

    /// <summary>
    /// Head produced by a retarget rebase before its lease push was observed to
    /// succeed. Persisting it lets a refresh interrupted after the rebase
    /// recognize the fleet's own rewritten head instead of refusing it as
    /// unreviewed work. Cleared when the retarget completes.
    /// </summary>
    public string? PendingRetargetHeadSha { get; init; }

    /// <summary>
    /// Base branch the pending retarget head was rebased onto. Recorded with
    /// <see cref="PendingRetargetHeadSha"/> so a retry resumes only while the
    /// requested base still matches; a changed base would push an old-base
    /// head and move the request without rebasing. Cleared when the retarget
    /// completes.
    /// </summary>
    public string? PendingRetargetBaseBranch { get; init; }

    /// <summary>
    /// Base branch the provider request may still target after a retarget
    /// away from a cancelled parent, recorded until the provider edit that
    /// moves the request succeeds. While set, the request base is
    /// unconfirmed and a merge first retries the edit.
    /// </summary>
    public string? PendingBaseEditFromBranch { get; init; }

    /// <summary>
    /// Worker-written explanation (why, what, limits) published as the request
    /// and squash-commit body. Persisted so the merge reuses the text that was
    /// validated at delivery.
    /// </summary>
    public string? Prose { get; init; }

    public int? PullRequestNumber { get; init; }
    public string? Url { get; init; }

    /// <summary>
    /// Public title last observed on the remote request. It is provider read
    /// data for one delivery operation, not persisted board state, and is
    /// used to preserve clean edits instead of overwriting them.
    /// </summary>
    [JsonIgnore]
    public string? RequestTitle { get; init; }

    /// <summary>
    /// Public body last observed on the remote request. Like
    /// <see cref="RequestTitle"/>, it is transient provider read data.
    /// </summary>
    [JsonIgnore]
    public string? RequestBody { get; init; }

    public string? HeadSha { get; init; }
    public string? PushedAt { get; init; }
    public string ChecksState { get; init; } = "pending";
    public int ChecksTotal { get; init; }
    public int ChecksPassing { get; init; }
    public int ChecksFailing { get; init; }
    public int ChecksPending { get; init; }
    public string ReviewState { get; init; } = "pending";
    public int Approvals { get; init; }
    public int ChangesRequested { get; init; }
    public string? Reviewer { get; init; }
    public string? ReviewSummary { get; init; }
    public string? ReviewedAt { get; init; }
    public string? ReviewHeadSha { get; init; }
    public string? Mergeable { get; init; }
    public string? MergeState { get; init; }
    public bool Merged { get; init; }
    public string? MergedAt { get; init; }
    public string? MergeSha { get; init; }

    /// <summary>
    /// True when the provider reports the request closed without merging. A
    /// closed request can never carry the stacked child, so its branch is
    /// unavailable even while the parent task is still in review.
    /// </summary>
    public bool Closed { get; init; }
    public string? UpdatedAt { get; init; }
    public string? LastError { get; init; }
}

public sealed class DeliveryBook
{
    public int Schema { get; init; } = 1;
    public List<DeliveryRecord> Tasks { get; init; } = [];
}

/// <summary>
/// Resolved delivery target for one task. The base branch is the branch the
/// request targets; stack metadata is populated only when the task is built on
/// a parent or dependency that has not merged yet.
/// </summary>
public sealed record DeliveryStackPlan(
    string BaseBranch,
    string? StackParentId,
    int? StackOrder,
    string? BaseBranchOverride);

/// <summary>
/// Derives a task's delivery base and stack position from its parent and
/// dependency metadata. A parent or dependency whose branch still holds
/// unmerged work is a stack parent; one whose delivery already merged into the
/// configured base is not. An explicit override always wins over the derived
/// base.
/// </summary>
public static class DeliveryStackPlanner
{
    public static DeliveryStackPlan Resolve(
        FleetTask task,
        IReadOnlyDictionary<string, FleetTask> tasks,
        string configuredBase,
        string? baseBranchOverride = null)
    {
        var overrideBranch = string.IsNullOrWhiteSpace(baseBranchOverride)
            ? null
            : baseBranchOverride.Trim();
        FleetTask? parent = FindStackParent(task, tasks);
        var baseBranch = overrideBranch ?? parent?.Branch ?? configuredBase;
        return new DeliveryStackPlan(
            baseBranch,
            parent?.Id,
            parent is null ? null : StackOrder(task, tasks),
            overrideBranch);
    }

    /// <summary>
    /// A parent link wins over dependency links. Dependencies are considered
    /// in declaration order (the board stores them ordinally), so a task with
    /// several unmerged dependencies has one deterministic stack parent. A
    /// self link is a malformed cycle and is ignored rather than targeting the
    /// task's own branch.
    /// </summary>
    private static FleetTask? FindStackParent(
        FleetTask task,
        IReadOnlyDictionary<string, FleetTask> tasks)
    {
        if (task.ParentId is { } parentId
            && !string.Equals(parentId, task.Id, StringComparison.Ordinal)
            && tasks.TryGetValue(parentId, out FleetTask? parent)
            && IsStackParent(parent))
        {
            return parent;
        }

        foreach (var dependency in task.Deps)
        {
            if (string.Equals(dependency, task.Id, StringComparison.Ordinal))
            {
                continue;
            }

            if (tasks.TryGetValue(dependency, out FleetTask? candidate) && IsStackParent(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// The persisted delivery merge state is authoritative: a Done task whose
    /// delivery has not merged still needs its branch as the child base, while
    /// a merged delivery is already in the configured base regardless of the
    /// task status. A request closed without merging will never land in the
    /// base either, so its branch is not a usable stack base. Tasks that never
    /// produced delivery state fall back to their in-flight status.
    /// </summary>
    private static bool IsStackParent(FleetTask task) =>
        !string.IsNullOrWhiteSpace(task.Branch)
        && task.Status != TaskStatus.Cancelled
        && task.Delivery is not { Merged: true }
        && task.Delivery is not { Closed: true }
        && (task.Delivery is not null || task.Status is TaskStatus.Doing or TaskStatus.Review);

    /// <summary>
    /// Counts the task and each stack ancestor. The seen set stops a malformed
    /// parent cycle instead of looping forever.
    /// </summary>
    private static int StackOrder(FleetTask task, IReadOnlyDictionary<string, FleetTask> tasks)
    {
        var order = 1;
        FleetTask current = task;
        var seen = new HashSet<string>(StringComparer.Ordinal) { task.Id };
        while (FindStackParent(current, tasks) is { } parent && seen.Add(parent.Id))
        {
            order++;
            current = parent;
        }

        return order;
    }
}

/// <summary>
/// Read model for one task's persisted delivery state.
/// </summary>
public sealed record DeliveryStatusReadModel(DeliveryRecord? Delivery);

/// <summary>
/// Read model for the persisted delivery list.
/// </summary>
public sealed record DeliveryListReadModel(IReadOnlyList<DeliveryRecord> Deliveries);

/// <summary>
/// Read-only delivery port. Every member reads persisted delivery state and
/// none of them write it.
/// </summary>
public interface IDeliveryReadPort
{
    DeliveryRecord? ReadDelivery(string taskId);

    IReadOnlyList<DeliveryRecord> ReadDeliveries();
}

/// <summary>
/// Narrow write port for persisted delivery state. Reads stay out of this port
/// so a command handler cannot accidentally depend on the query side.
/// </summary>
public interface IDeliveryWritePort
{
    DeliveryRecord SaveDelivery(DeliveryRecord record);

    DeliveryRecord UpdateDelivery(string taskId, Func<DeliveryRecord, DeliveryRecord> change);
}

/// <summary>
/// Query handler for delivery status and list. It depends only on the
/// read-only port, so it cannot mutate delivery state.
/// </summary>
public sealed class DeliveryQueryHandler(IDeliveryReadPort read)
{
    public DeliveryStatusReadModel Status(string taskId) => new(read.ReadDelivery(taskId));

    public DeliveryListReadModel List() => new(read.ReadDeliveries());
}

/// <summary>
/// Command handler for persisted delivery state writes.
/// </summary>
public sealed class DeliveryStateCommandHandler(IDeliveryWritePort write)
{
    public DeliveryRecord Save(DeliveryRecord record) => write.SaveDelivery(record);

    public DeliveryRecord Update(string taskId, Func<DeliveryRecord, DeliveryRecord> change) =>
        write.UpdateDelivery(taskId, change);
}

/// <summary>
/// Remote delivery state kept beside the board. It is deliberately a file
/// instead of a database column so existing boards do not need a migration.
/// The class is the adapter for both delivery ports; query handlers receive
/// only <see cref="IDeliveryReadPort"/>.
/// </summary>
public sealed class FleetDeliveries : IDeliveryReadPort, IDeliveryWritePort
{
    private readonly string _path;
    private readonly string _lockPath;
    private readonly IClock _clock;
    private readonly IFleetFileSystem _files;

    public FleetDeliveries(string root, IClock clock, IFleetFileSystem files)
    {
        _clock = clock;
        _files = files;
        _path = FleetRoot.DeliveriesPath(root);
        _lockPath = FleetRoot.DeliveriesLockPath(root);
    }

    public DeliveryRecord? Get(string taskId) => ReadDelivery(taskId);

    public IReadOnlyList<DeliveryRecord> All() => ReadDeliveries();

    public DeliveryRecord? ReadDelivery(string taskId) =>
        Load().Tasks.Find(task => string.Equals(task.TaskId, taskId, StringComparison.Ordinal));

    public IReadOnlyList<DeliveryRecord> ReadDeliveries() => Load().Tasks;

    public DeliveryRecord Save(DeliveryRecord record) => SaveDelivery(record);

    public DeliveryRecord SaveDelivery(DeliveryRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.TaskId))
        {
            throw new FleetException("delivery task id is required", "invalid_params");
        }

        using Stream guard = Acquire();
        DeliveryBook book = Load();
        var index = book.Tasks.FindIndex(task =>
            string.Equals(task.TaskId, record.TaskId, StringComparison.Ordinal));
        if (index >= 0)
        {
            book.Tasks[index] = record;
        }
        else
        {
            book.Tasks.Add(record);
        }

        Write(book);
        return record;
    }

    public DeliveryRecord Update(string taskId, Func<DeliveryRecord, DeliveryRecord> change) =>
        UpdateDelivery(taskId, change);

    public DeliveryRecord UpdateDelivery(string taskId, Func<DeliveryRecord, DeliveryRecord> change)
    {
        DeliveryRecord existing = ReadDelivery(taskId)
                       ?? throw new FleetException($"no delivery for {taskId}", "delivery_missing");
        return SaveDelivery(change(existing));
    }

    private DeliveryBook Load()
    {
        if (!_files.FileExists(_path))
        {
            return new DeliveryBook();
        }

        try
        {
            DeliveryBook? book = JsonSerializer.Deserialize<DeliveryBook>(
                _files.ReadAllText(_path),
                FleetJson.Options);
            return book ?? new DeliveryBook();
        }
        catch (JsonException exception)
        {
            throw new FleetException(
                $"invalid delivery state at {_path}: {exception.Message}",
                "invalid_deliveries");
        }
    }

    private void Write(DeliveryBook book)
    {
        _files.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = $"{_path}.{_files.ProcessId}.tmp";
        _files.WriteAllText(temporary, JsonSerializer.Serialize(book, FleetJson.Options));
        _files.Move(temporary, _path);
    }

    private Stream Acquire()
    {
        _files.CreateDirectory(Path.GetDirectoryName(_lockPath)!);
        DateTimeOffset deadline = _clock.UtcNow.AddSeconds(3);
        while (true)
        {
            try
            {
                return _files.OpenExclusive(_lockPath);
            }
            catch (IOException) when (_clock.UtcNow < deadline)
            {
                _clock.Sleep(TimeSpan.FromMilliseconds(50));
            }
            catch (IOException)
            {
                throw new FleetException("delivery state is locked", "deliveries_locked");
            }
        }
    }
}
