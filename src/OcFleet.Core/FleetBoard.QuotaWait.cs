using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace OcFleet.Core;

/// <summary>
/// A task that is held in its current lane because the model quota its next
/// stage needs is exhausted. The marker never changes the task status.
/// </summary>
/// <param name="Role">The role that has no available model, for example reviewer or architect.</param>
/// <param name="Stage">The lane the task was in when it began waiting; the marker is ignored in any other lane.</param>
/// <param name="Since">When the wait began, as a UTC timestamp.</param>
/// <param name="Reason">The confirmed exhaustion detail recorded with the wait.</param>
public sealed record QuotaWait(string Role, string Stage, string Since, string Reason);

/// <summary>A waiting task as listed by the status read model.</summary>
public sealed record QuotaWaitingTask
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Stage { get; init; }
    public required string Role { get; init; }
    public required string Since { get; init; }
    public string Reason { get; init; } = string.Empty;
}

public sealed partial class FleetBoard
{
    internal const string QuotaWaitEvent = "quota_wait";
    internal const string QuotaResumedEvent = "quota_resumed";

    /// <summary>
    /// Events that move a task into a lane or hand it to a new attempt. A quota
    /// wait belongs to the lane entry that recorded it, so any of these ends it.
    /// </summary>
    private static readonly string[] LaneEntryEvents =
    [
        "claimed", "submitted", "handoff", "review_blocked", "verification", "unblocked", "retry",
        "restored", "lease_expired", "dead_owner_requeued", "blocked", "cancelled", "finished",
    ];

    /// <summary>
    /// Marks a task as waiting for quota while it keeps its lane, attempts,
    /// worktree, and review evidence. The write is conditional on the task
    /// still being in the expected stage; repeating an identical wait is a
    /// no-op so a retrying tick cannot grow the event log.
    /// </summary>
    public FleetTask WaitForQuota(
        string taskId,
        string role,
        string stage,
        string reason,
        string actor = "opencode")
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            throw new FleetException("a quota wait needs a role", "invalid_quota_wait");
        }

        if (stage is not ("ready" or "review"))
        {
            throw new FleetException(
                $"a task can wait for quota only in the ready or review lane, not {stage}",
                "invalid_quota_wait");
        }

        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = database.Tasks.SingleOrDefault(task => task.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            if (!string.Equals(entity.Status.ToDb(), stage, StringComparison.Ordinal))
            {
                throw new FleetException(
                    $"{taskId} is {entity.Status.ToDb()}, not {stage}",
                    "stale_stage");
            }

            Dictionary<string, QuotaWait> current = ReadQuotaWaitByTask(
                database,
                new Dictionary<string, TaskStatus>(StringComparer.Ordinal) { [taskId] = entity.Status });
            if (current.TryGetValue(taskId, out QuotaWait? existing)
                && string.Equals(existing.Role, role, StringComparison.Ordinal))
            {
                return true;
            }

            database.LogEvent(_clock, taskId, QuotaWaitEvent, actor, new { role, stage, reason });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    /// <summary>
    /// Clears a quota wait so the task is dispatched again from the same stage.
    /// Clearing a task that is not waiting changes nothing, so a repeated
    /// recovery pass resumes a task at most once.
    /// </summary>
    public FleetTask ResumeFromQuota(string taskId, string actor = "opencode")
    {
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = database.Tasks.SingleOrDefault(task => task.Id == taskId)
                         ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
            Dictionary<string, QuotaWait> current = ReadQuotaWaitByTask(
                database,
                new Dictionary<string, TaskStatus>(StringComparer.Ordinal) { [taskId] = entity.Status });
            if (!current.TryGetValue(taskId, out QuotaWait? wait))
            {
                return true;
            }

            database.LogEvent(_clock, taskId, QuotaResumedEvent, actor, new { role = wait.Role, stage = wait.Stage });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    /// <summary>Lists the tasks currently waiting for quota, oldest wait first.</summary>
    public IReadOnlyList<QuotaWaitingTask> QuotaWaiting()
    {
        using FleetDbContext database = _store.Create();
        IReadOnlySet<string> archived = ArchivedIds();
        var rows = database.Tasks
            .AsNoTracking()
            .Where(task => task.Status == TaskStatus.Ready || task.Status == TaskStatus.Review)
            .Select(task => new { task.Id, task.Title, task.Status })
            .AsEnumerable()
            .Where(task => !archived.Contains(task.Id))
            .ToArray();
        Dictionary<string, QuotaWait> waits = ReadQuotaWaitByTask(
            database,
            rows.ToDictionary(static row => row.Id, static row => row.Status, StringComparer.Ordinal));
        return rows
            .Where(row => waits.ContainsKey(row.Id))
            .Select(row => new QuotaWaitingTask
            {
                Id = row.Id,
                Title = row.Title,
                Stage = waits[row.Id].Stage,
                Role = waits[row.Id].Role,
                Since = waits[row.Id].Since,
                Reason = waits[row.Id].Reason,
            })
            .OrderBy(static task => task.Since, StringComparer.Ordinal)
            .ThenBy(static task => task.Id, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Derives the active wait per task from the activity log: the latest
    /// wait, resume, or lane-entry event decides, and a wait recorded for another lane than
    /// the task is in now is stale and ignored. No schema column is needed.
    /// </summary>
    internal static Dictionary<string, QuotaWait> ReadQuotaWaitByTask(
        FleetDbContext database,
        IReadOnlyDictionary<string, TaskStatus> statuses)
    {
        var ids = statuses.Keys.ToArray();
        var rows = database.Events
            .AsNoTracking()
            .Where(item => item.TaskId != null
                           && ids.Contains(item.TaskId)
                           && (item.Kind == QuotaWaitEvent
                               || item.Kind == QuotaResumedEvent
                               || LaneEntryEvents.Contains(item.Kind)))
            .OrderBy(item => item.Id)
            .Select(item => new { item.TaskId, item.Kind, item.At, item.DataJson })
            .ToArray();
        var result = new Dictionary<string, QuotaWait>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!string.Equals(row.Kind, QuotaWaitEvent, StringComparison.Ordinal))
            {
                result.Remove(row.TaskId!);
                continue;
            }

            using var document = JsonDocument.Parse(row.DataJson);
            JsonElement data = document.RootElement;
            var stage = ReadText(data, "stage");
            if (!string.Equals(stage, statuses[row.TaskId!].ToDb(), StringComparison.Ordinal))
            {
                result.Remove(row.TaskId!);
                continue;
            }

            result[row.TaskId!] = new QuotaWait(ReadText(data, "role"), stage, row.At, ReadText(data, "reason"));
        }

        return result;
    }

    private static string ReadText(JsonElement data, string name) =>
        data.GetProperty(name).GetString()!;
}
