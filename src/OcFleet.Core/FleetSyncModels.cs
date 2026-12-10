using System.Text.Json.Serialization;

namespace OcFleet.Core;

public sealed record SyncBoardRef
{
    public string? Owner { get; init; }
    public string? Repo { get; init; }
    public int? Number { get; init; }
    public string? Name { get; init; }
    public string? Url { get; init; }
}

public sealed record FleetSyncConfig
{
    public int Schema { get; init; } = 1;
    public bool Enabled { get; init; }
    public string Provider { get; init; } = "github";
    public string Mode { get; init; } = "bidirectional";
    public SyncBoardRef Board { get; init; } = new();
    public Dictionary<string, string> Mapping { get; init; } = DefaultMapping();
    public bool ImportNew { get; init; } = true;
    public bool ExportNew { get; init; }
    public bool CloseRemoteOnDone { get; init; }
    public string ConflictPolicy { get; init; } = "skip";

    public static Dictionary<string, string> DefaultMapping() => new(StringComparer.Ordinal)
    {
        ["backlog"] = "Todo",
        ["ready"] = "Todo",
        ["doing"] = "In Progress",
        ["review"] = "In Review",
        ["blocked"] = "Blocked",
        ["done"] = "Done",
    };
}

public sealed record SyncLink
{
    public required string TaskId { get; init; }
    public required string Provider { get; init; }
    public required string RemoteId { get; init; }
    public string? RemoteNumber { get; init; }
    public string? RemoteUrl { get; init; }
    public string? RemoteColumn { get; init; }
    public string? LastFleetHash { get; init; }
    public string? LastRemoteHash { get; init; }
    public string? RemoteUpdatedAt { get; init; }
    public string Status { get; init; } = "active";
    public string? LastSyncedAt { get; init; }
}

public sealed record SyncLinkBook
{
    public int Schema { get; init; } = 1;
    public List<SyncLink> Links { get; init; } = [];
}

public sealed record SyncState
{
    public int Schema { get; init; } = 1;
    public string? LastRunAt { get; init; }
    public string? LastResult { get; init; }
    public int Conflicts { get; init; }
}

public sealed record RemoteBoard
{
    public required string Provider { get; init; }
    public bool Exists { get; init; }
    public string? Name { get; init; }
    public string? Url { get; init; }
    public string? Owner { get; init; }
    public string? Repo { get; init; }
    public int? Number { get; init; }
    public string? Error { get; init; }
    public bool UsedIssuesFallback { get; init; }
}

public sealed record RemoteItem
{
    public required string Id { get; init; }
    public string? Number { get; init; }
    public required string Title { get; init; }
    public string Body { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string? UpdatedAt { get; init; }
    public bool IsPullRequest { get; init; }
    public bool IsClosed { get; init; }
    public IReadOnlyList<string> Labels { get; init; } = [];
}

public sealed record RemoteDraft
{
    public required string Title { get; init; }
    public string Body { get; init; } = string.Empty;
    public string Status { get; init; } = "Todo";
    public IReadOnlyList<string> Labels { get; init; } = [];
}

public sealed record SyncAction
{
    public required string Action { get; init; }
    public string? TaskId { get; init; }
    public string? RemoteId { get; init; }
    public string? Title { get; init; }
    public string Reason { get; init; } = string.Empty;
}

public sealed record SyncPlan
{
    public required string Provider { get; init; }
    public required RemoteBoard Board { get; init; }
    public bool Enabled { get; init; }
    public bool Discovered { get; init; }
    public string Mode { get; init; } = "bidirectional";
    public int RemoteCount { get; init; }
    public int LinkedCount { get; init; }
    public IReadOnlyList<SyncAction> Actions { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public bool RequiresConfirmation { get; init; } = true;
}

public sealed record SyncRunResult
{
    public required string Provider { get; init; }
    public int Imported { get; init; }
    public int Pushed { get; init; }
    public int Pulled { get; init; }
    public int Conflicts { get; init; }
    public int Skipped { get; init; }
    public IReadOnlyList<SyncAction> Actions { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed record SyncStatus
{
    public bool ConfigExists { get; init; }
    public required FleetSyncConfig Config { get; init; }
    public required SyncState State { get; init; }
    public int LinkCount { get; init; }
    public IReadOnlyDictionary<string, int> ByStatus { get; init; } =
        new Dictionary<string, int>(StringComparer.Ordinal);
}

/// <summary>
/// Fleet status &lt;-&gt; remote column mapping. Mapping keys are Fleet statuses
/// (backlog, ready, doing, review, blocked, done); values are board columns or
/// issue labels.
/// </summary>
public static class SyncMapping
{
    public static string ColumnFor(FleetSyncConfig config, TaskStatus status)
    {
        var key = status.ToDb();
        if (config.Mapping is not null
            && config.Mapping.TryGetValue(key, out var column)
            && !string.IsNullOrWhiteSpace(column))
        {
            return column.Trim();
        }

        return FleetSyncConfig.DefaultMapping().TryGetValue(key, out var fallback)
            ? fallback
            : string.Empty;
    }

    public static string DefaultColumn(FleetSyncConfig config)
    {
        var column = ColumnFor(config, TaskStatus.Backlog);
        return column.Length > 0 ? column : "Todo";
    }

    public static string? ColumnFromLabels(FleetSyncConfig config, IReadOnlyList<string> labels)
    {
        if (config.Mapping is null)
        {
            return null;
        }

        foreach (var label in labels)
        {
            foreach (var column in config.Mapping.Values)
            {
                if (string.Equals(label.Trim(), column.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return column.Trim();
                }
            }
        }

        return null;
    }

    public static bool IsDoneColumn(FleetSyncConfig config, string? column)
    {
        var done = ColumnFor(config, TaskStatus.Done);
        return done.Length > 0
               && !string.IsNullOrWhiteSpace(column)
               && string.Equals(column.Trim(), done, StringComparison.OrdinalIgnoreCase);
    }

    public static string Normalize(string? column) =>
        (column ?? string.Empty).Trim().ToLowerInvariant();
}

public interface IKanbanProvider
{
    string Name { get; }

    RemoteBoard Discover(FleetSyncConfig config);

    IReadOnlyList<RemoteItem> Snapshot(FleetSyncConfig config, RemoteBoard board);

    RemoteItem Create(FleetSyncConfig config, RemoteBoard board, RemoteDraft draft);

    void Update(FleetSyncConfig config, RemoteBoard board, RemoteItem item, RemoteDraft draft);
}
