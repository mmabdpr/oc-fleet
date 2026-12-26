using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace OcFleet.Core;

public sealed partial class FleetBoard
{
    public AssumptionRecord AddAssumption(
        string text,
        string rationale = "",
        string? taskId = null,
        bool reversible = true,
        string actor = "fleet")
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new FleetException("assumption text is required", "invalid_assumption");
        }

        if (taskId is not null)
        {
            _ = GetTask(taskId);
        }

        var stamp = FleetTime.Format(_clock.UtcNow);
        AssumptionEntity assumption = WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var entity = new AssumptionEntity
            {
                TaskId = taskId,
                At = stamp,
                Text = text.Trim(),
                Rationale = rationale.Trim(),
                Reversible = reversible,
            };
            database.Assumptions.Add(entity);
            database.LogEvent(_clock, taskId, "assumption", actor, new { text, reversible });
            database.SaveChanges();
            transaction.Commit();
            return entity;
        });

        return new AssumptionRecord
        {
            Id = assumption.Id,
            TaskId = assumption.TaskId,
            At = assumption.At,
            Text = assumption.Text,
            Rationale = assumption.Rationale,
            Reversible = assumption.Reversible,
            Status = assumption.Status,
        };
    }

    public IReadOnlyList<AssumptionRecord> ListAssumptions()
    {
        using FleetDbContext database = _store.Create();
        return database.Assumptions
            .AsNoTracking()
            .Where(assumption => assumption.Status == "active")
            .OrderBy(assumption => assumption.Id)
            .Select(assumption => new AssumptionRecord
            {
                Id = assumption.Id,
                TaskId = assumption.TaskId,
                At = assumption.At,
                Text = assumption.Text,
                Rationale = assumption.Rationale,
                Reversible = assumption.Reversible,
                Status = assumption.Status,
            })
            .ToList();
    }

    public StatsResult Stats()
    {
        IReadOnlyList<FleetTask> tasks = ListTasks();
        FleetTask[] done = tasks.Where(static task => task.Status == TaskStatus.Done && task.CompletedAt is not null).ToArray();
        var cycleSeconds = new List<double>();
        foreach (FleetTask? task in done)
        {
            DateTimeOffset? start = FleetTime.Parse(task.CreatedAt);
            DateTimeOffset? end = FleetTime.Parse(task.CompletedAt);
            if (start is not null && end is not null)
            {
                cycleSeconds.Add((end.Value - start.Value).TotalSeconds);
            }
        }

        DateTimeOffset weekAgo = _clock.UtcNow.AddDays(-7);
        var throughput = done.Count(task => CompletedSince(task, weekAgo));

        List<ReviewVerdict> reviewVerdicts;
        using (FleetDbContext database = _store.Create())
        {
            var activeIds = tasks.Select(static task => task.Id).ToArray();
            reviewVerdicts = activeIds.Length == 0
                ? []
                : database.Reviews
                    .AsNoTracking()
                    .Where(review => activeIds.Contains(review.TaskId))
                    .Select(review => review.Verdict)
                    .ToList();
        }

        var blockRate = reviewVerdicts.Count == 0
            ? 0.0
            : reviewVerdicts.Count(static verdict => verdict == ReviewVerdict.Block) / (double)reviewVerdicts.Count;
        var blockedReasons = tasks
            .Where(static task => task.Status == TaskStatus.Blocked && task.BlockedReason is not null)
            .GroupBy(static task => task.BlockedReason!, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.Ordinal);
        var byRisk = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["trivial"] = tasks.Count(static task => task.Risk == TaskRisk.Trivial),
            ["standard"] = tasks.Count(static task => task.Risk == TaskRisk.Standard),
            ["risky"] = tasks.Count(static task => task.Risk == TaskRisk.Risky),
        };

        return new StatsResult
        {
            Total = tasks.Count,
            Counts = StatusSummary().Counts,
            Throughput7d = throughput,
            CycleTimeMedianMinutes = cycleSeconds.Count == 0
                ? null
                : Math.Round(Median(cycleSeconds) / 60.0, 1),
            ReviewBlockRate = Math.Round(blockRate, 3),
            BlockedReasons = blockedReasons,
            ActiveAssumptions = ListAssumptions().Count,
            ByRisk = byRisk,
        };
    }

    private static bool CompletedSince(FleetTask task, DateTimeOffset since)
    {
        DateTimeOffset? completed = FleetTime.Parse(task.CompletedAt);
        if (completed is null)
        {
            return false;
        }

        return completed.Value >= since;
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 0
            ? (values[middle - 1] + values[middle]) / 2.0
            : values[middle];
    }
}
