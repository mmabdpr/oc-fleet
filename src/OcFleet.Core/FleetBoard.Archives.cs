using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace OcFleet.Core;

public sealed partial class FleetBoard
{
    private IReadOnlySet<string> ArchivedIds() => new FleetArchives(Root, _clock, _fileSystem).Ids();

    public FleetTask ArchiveTask(string taskId, string reason, string actor = "fleet")
    {
        FleetTask task = GetTask(taskId);
        if (task.ArchivedAt is not null)
        {
            return task;
        }

        if (task.Status == TaskStatus.Done && task.IntegratedAt is null)
        {
            throw new FleetException(
                "a done task must be integrated before it can be archived",
                "not_integrated");
        }

        if (task.Status is not (TaskStatus.Done or TaskStatus.Cancelled))
        {
            throw new FleetException(
                "only done or cancelled tasks can be archived",
                "invalid_archive");
        }

        ArchiveRecord record = new FleetArchives(Root, _clock, _fileSystem).Archive(taskId, task.Status, reason, actor);
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            database.LogEvent(_clock,
                taskId,
                "archived",
                actor,
                new { reason = record.Reason, previous_status = record.PreviousStatus });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask RestoreTask(string taskId, string actor = "fleet")
    {
        var restored = new FleetArchives(Root, _clock, _fileSystem).Restore(taskId);
        if (restored)
        {
            WriteWithRetry(_clock, () =>
            {
                using FleetDbContext database = _store.Create();
                using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
                database.LogEvent(_clock, taskId, "restored", actor);
                database.SaveChanges();
                transaction.Commit();
                return true;
            });
        }

        return GetTask(taskId);
    }
}
