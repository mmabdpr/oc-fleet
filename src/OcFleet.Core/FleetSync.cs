using System.Security.Cryptography;
using System.Text;

namespace OcFleet.Core;

/// <summary>Read model for the sync plan query.</summary>
public sealed record SyncPlanReadModel(SyncPlan Plan);

/// <summary>Read model for the sync status query.</summary>
public sealed record SyncStatusReadModel(SyncStatus Status);

/// <summary>
/// Read-only port over sync config, links, state, and audit metadata. It has no
/// member that writes, so a query handler cannot mutate sync state.
/// </summary>
internal interface ISyncQueryStore
{
    bool HasConfig { get; }

    FleetSyncConfig LoadConfig();

    SyncLinkBook LoadLinks();

    SyncState LoadState();
}

/// <summary>
/// Write port for sync commands. Commands may read current config, links, and
/// state to validate their change, then persist through the write members.
/// </summary>
internal interface ISyncCommandStore : ISyncQueryStore
{
    void SaveConfig(FleetSyncConfig config);

    void SaveLinks(SyncLinkBook book);

    void SaveState(SyncState state);

    void AppendEvent(SyncEvent syncEvent);

    IDisposable AcquireLock();
}

/// <summary>Read-only port over the remote kanban board.</summary>
internal interface ISyncRemoteReader
{
    string Name { get; }

    RemoteBoard Discover(FleetSyncConfig config);

    IReadOnlyList<RemoteItem> Snapshot(FleetSyncConfig config, RemoteBoard board);
}

/// <summary>Write port for the remote kanban board, used only by sync commands.</summary>
internal interface ISyncRemoteWriter : ISyncRemoteReader
{
    RemoteItem Create(FleetSyncConfig config, RemoteBoard board, RemoteDraft draft);

    void Update(FleetSyncConfig config, RemoteBoard board, RemoteItem item, RemoteDraft draft);
}

/// <summary>Read-only port over the local board, used by sync queries.</summary>
internal interface ISyncBoardReader
{
    FleetTask GetTask(string taskId, bool includeReviews = false, bool includeAttachments = false);

    IReadOnlyList<FleetTask> ListTasks(
        TaskStatus? status = null,
        bool readyOnly = false,
        int? limit = null,
        bool includeArchived = false,
        int? offset = null);
}

/// <summary>Write port over the local board, used only by sync commands.</summary>
internal interface ISyncBoardWriter : ISyncBoardReader
{
    FleetTask AddTask(AddTaskRequest request);

    FleetTask BlockTask(string taskId, string reason, string actor);
}

internal interface ISyncReaderFactory
{
    ISyncRemoteReader CreateReader(string provider);
}

internal interface ISyncWriterFactory : ISyncReaderFactory
{
    ISyncRemoteWriter CreateWriter(string provider);
}

internal sealed class SyncProviderFactory(
    string root,
    IGit git,
    IProcessRunner processes,
    IClock clock) : ISyncWriterFactory
{
    public ISyncRemoteReader CreateReader(string provider) =>
        new KanbanReader(KanbanProviders.Create(root, provider, git, processes, clock));

    public ISyncRemoteWriter CreateWriter(string provider) =>
        new KanbanWriter(KanbanProviders.Create(root, provider, git, processes, clock));
}

internal sealed class FixedSyncProviderFactory(IKanbanProvider provider) : ISyncWriterFactory
{
    public ISyncRemoteReader CreateReader(string _) => new KanbanReader(provider);

    public ISyncRemoteWriter CreateWriter(string _) => new KanbanWriter(provider);
}

internal sealed class KanbanReader(IKanbanProvider provider) : ISyncRemoteReader
{
    public string Name => provider.Name;

    public RemoteBoard Discover(FleetSyncConfig config) => provider.Discover(config);

    public IReadOnlyList<RemoteItem> Snapshot(FleetSyncConfig config, RemoteBoard board) =>
        provider.Snapshot(config, board);
}

internal sealed class KanbanWriter(IKanbanProvider provider) : ISyncRemoteWriter
{
    public string Name => provider.Name;

    public RemoteBoard Discover(FleetSyncConfig config) => provider.Discover(config);

    public IReadOnlyList<RemoteItem> Snapshot(FleetSyncConfig config, RemoteBoard board) =>
        provider.Snapshot(config, board);

    public RemoteItem Create(FleetSyncConfig config, RemoteBoard board, RemoteDraft draft) =>
        provider.Create(config, board, draft);

    public void Update(FleetSyncConfig config, RemoteBoard board, RemoteItem item, RemoteDraft draft) =>
        provider.Update(config, board, item, draft);
}

internal sealed class SyncStoreAccess(FleetSyncStore store) : ISyncCommandStore
{
    public bool HasConfig => store.HasConfig;

    public FleetSyncConfig LoadConfig() => store.LoadConfig();

    public SyncLinkBook LoadLinks() => store.LoadLinks();

    public SyncState LoadState() => store.LoadState();

    public void SaveConfig(FleetSyncConfig config) => store.SaveConfig(config);

    public void SaveLinks(SyncLinkBook book) => store.SaveLinks(book);

    public void SaveState(SyncState state) => store.SaveState(state);

    public void AppendEvent(SyncEvent syncEvent) => store.AppendEvent(syncEvent);

    public IDisposable AcquireLock() => store.AcquireLock();
}

internal sealed class SyncBoardAccess(string root, IBoardSource boards) : ISyncBoardWriter
{
    private FleetBoard? _board;

    private FleetBoard Board => _board ??= boards.Open(root);

    public FleetTask GetTask(
        string taskId,
        bool includeReviews = false,
        bool includeAttachments = false) =>
        Board.GetTask(taskId, includeReviews, includeAttachments);

    public IReadOnlyList<FleetTask> ListTasks(
        TaskStatus? status = null,
        bool readyOnly = false,
        int? limit = null,
        bool includeArchived = false,
        int? offset = null) =>
        Board.ListTasks(status, readyOnly, limit, includeArchived, offset);

    public FleetTask AddTask(AddTaskRequest request) => Board.AddTask(request);

    public FleetTask BlockTask(string taskId, string reason, string actor) =>
        Board.BlockTask(taskId, reason, actor);
}

/// <summary>
/// Query handler for sync plan and status. It depends only on read ports, so it
/// cannot change sync config, links, state, the local board, or the remote
/// board.
/// </summary>
internal sealed class SyncQueryHandler(
    ISyncQueryStore store,
    ISyncReaderFactory providers,
    ISyncBoardReader board)
{
    /// <summary>
    /// Read-only plan. When <paramref name="proposal"/> is supplied it is used for
    /// discovery without being persisted, so a user can review a configuration
    /// before enabling it.
    /// </summary>
    public SyncPlanReadModel Plan(FleetSyncConfig? proposal = null)
    {
        var explicitPlan = proposal is not null;
        var config = SyncRules.Sanitize(proposal ?? store.LoadConfig());
        var provider = providers.CreateReader(config.Provider);
        if (!explicitPlan && !config.Enabled)
        {
            return new SyncPlanReadModel(new SyncPlan
            {
                Provider = provider.Name,
                Board = new RemoteBoard
                {
                    Provider = provider.Name,
                    Exists = false,
                    Error = "sync is disabled",
                },
                Enabled = false,
                Discovered = false,
                Mode = config.Mode,
                Actions = [],
                Warnings = ["sync is disabled; no remote discovery, board mutation, or config change"],
                RequiresConfirmation = true,
            });
        }

        var remoteBoard = provider.Discover(config);
        var actions = new List<SyncAction>();
        var warnings = new List<string>();
        if (!string.IsNullOrWhiteSpace(remoteBoard.Error))
        {
            warnings.Add(remoteBoard.Error);
        }

        if (!remoteBoard.Exists)
        {
            warnings.Add("remote board is unavailable; no import or export is possible");
            return new SyncPlanReadModel(new SyncPlan
            {
                Provider = provider.Name,
                Board = remoteBoard,
                Enabled = config.Enabled,
                Discovered = false,
                Mode = config.Mode,
                Actions = actions,
                Warnings = warnings,
                RequiresConfirmation = true,
            });
        }

        var remote = provider.Snapshot(config, remoteBoard);
        var links = store.LoadLinks();
        var providerLinks = links.Links
            .Where(link => SyncRules.SameProvider(link.Provider, provider.Name))
            .ToList();
        SyncRules.AddModeWarnings(config, remote, warnings);

        var linkedRemoteIds = providerLinks
            .Select(static link => link.RemoteId)
            .ToHashSet(StringComparer.Ordinal);
        var linkedTaskIds = providerLinks
            .Select(static link => link.TaskId)
            .ToHashSet(StringComparer.Ordinal);
        if (config.ImportNew && config.Mode is "import" or "bidirectional")
        {
            foreach (var item in remote.Where(item =>
                         !item.IsPullRequest
                         && !item.IsClosed
                         && !linkedRemoteIds.Contains(item.Id)))
            {
                actions.Add(new SyncAction
                {
                    Action = "import_to_backlog",
                    RemoteId = item.Id,
                    Title = item.Title,
                    Reason = "unlinked open remote item",
                });
            }
        }

        if (config.ExportNew && config.Mode is "export" or "bidirectional")
        {
            foreach (var task in SyncRules.ExportCandidates(board, linkedTaskIds))
            {
                actions.Add(new SyncAction
                {
                    Action = "export_new",
                    TaskId = task.Id,
                    Title = task.Title,
                    Reason = "unlinked local task; export_new enabled",
                });
            }
        }

        var itemsById = SyncRules.IndexRemote(remote);
        foreach (var link in providerLinks)
        {
            if (!itemsById.TryGetValue(link.RemoteId, out var item))
            {
                actions.Add(new SyncAction
                {
                    Action = "remote_missing",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                    Reason = "remote item was deleted or is inaccessible; fleet task preserved",
                });
                continue;
            }

            if (item.IsPullRequest)
            {
                actions.Add(new SyncAction
                {
                    Action = "noop",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                    Reason = "pull requests are not synced",
                });
                continue;
            }

            if (item.IsClosed)
            {
                actions.Add(new SyncAction
                {
                    Action = "noop",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                    Reason = "remote item is closed; fleet task and remote history preserved",
                });
                continue;
            }

            var task = SyncRules.TryTask(board, link.TaskId);
            if (task is null)
            {
                actions.Add(new SyncAction
                {
                    Action = "noop",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                    Reason = "local task is missing; remote item preserved",
                });
                continue;
            }

            if (SyncMapping.IsDoneColumn(config, item.Status)
                && task.Status != TaskStatus.Done
                && task.Delivery?.Merged != true)
            {
                actions.Add(SyncRules.Conflict(
                    link,
                    task,
                    SyncRules.ConflictReason(config, "remote item is Done but Fleet has no merged delivery evidence")));
                continue;
            }

            var fleetHash = SyncRules.FleetHash(config, task);
            var remoteHash = SyncRules.RemoteHash(config, item);
            var hasBaseline = SyncRules.HasBaseline(link);
            if (!hasBaseline)
            {
                actions.Add(new SyncAction
                {
                    Action = "noop",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                    Title = task.Title,
                    Reason = "baseline pending; the next sync records hashes without writing",
                });
                continue;
            }

            var fleetChanged = !string.Equals(link.LastFleetHash, fleetHash, StringComparison.Ordinal);
            var remoteChanged = !string.Equals(link.LastRemoteHash, remoteHash, StringComparison.Ordinal);
            if (fleetChanged && remoteChanged)
            {
                actions.Add(SyncRules.Conflict(
                    link,
                    task,
                    SyncRules.ConflictReason(config, "both Fleet and remote changed; no write")));
                continue;
            }

            if (remoteChanged)
            {
                if (SyncMapping.IsDoneColumn(config, item.Status) && task.Delivery?.Merged == true)
                {
                    actions.Add(new SyncAction
                    {
                        Action = "pull_remote",
                        TaskId = link.TaskId,
                        RemoteId = link.RemoteId,
                        Title = task.Title,
                        Reason = "remote Done backed by merged delivery evidence; Fleet lifecycle owns Done",
                    });
                }
                else
                {
                    actions.Add(SyncRules.Conflict(
                        link,
                        task,
                        SyncRules.ConflictReason(config, "remote changed while Fleet did not; no automatic pull")));
                }

                continue;
            }

            if (fleetChanged)
            {
                if (config.Mode == "import")
                {
                    actions.Add(new SyncAction
                    {
                        Action = "noop",
                        TaskId = link.TaskId,
                        RemoteId = link.RemoteId,
                        Title = task.Title,
                        Reason = "export is disabled by import mode",
                    });
                }
                else
                {
                    actions.Add(new SyncAction
                    {
                        Action = "export_local",
                        TaskId = link.TaskId,
                        RemoteId = link.RemoteId,
                        Title = task.Title,
                        Reason = "local mapped fields changed",
                    });
                }

                continue;
            }

            actions.Add(new SyncAction
            {
                Action = "noop",
                TaskId = link.TaskId,
                RemoteId = link.RemoteId,
                Title = task.Title,
                Reason = "in sync",
            });
        }

        return new SyncPlanReadModel(new SyncPlan
        {
            Provider = provider.Name,
            Board = remoteBoard,
            Enabled = config.Enabled,
            Discovered = true,
            Mode = config.Mode,
            RemoteCount = remote.Count,
            LinkedCount = providerLinks.Count,
            Actions = actions,
            Warnings = warnings,
            RequiresConfirmation = true,
        });
    }

    public SyncStatusReadModel Status() => new(SyncStatusProjection.Project(store));
}

/// <summary>
/// Command handler for sync enable, disable, and one controlled reconciliation.
/// Remote writes happen only in <see cref="Now"/>.
/// </summary>
internal sealed class SyncCommandHandler(
    ISyncCommandStore store,
    ISyncWriterFactory providers,
    ISyncBoardWriter board,
    IClock clock,
    ISyncLock syncLock)
{
    public SyncStatus Enable(FleetSyncConfig config, bool confirmed)
    {
        if (!confirmed)
        {
            throw new FleetException(
                "sync enable requires explicit confirmation after reviewing sync_plan",
                "confirmation_required");
        }

        var normalized = SyncRules.Normalize(config) with { Enabled = true };
        using var guard = syncLock.Acquire();
        store.SaveConfig(normalized);
        store.AppendEvent(new SyncEvent
        {
            At = FleetTime.Format(clock.UtcNow),
            Kind = "enable",
            Provider = normalized.Provider,
            Action = "enable",
            Detail = $"mode={normalized.Mode}",
        });
        return SyncStatusProjection.Project(store);
    }

    /// <summary>One controlled reconciliation. Remote writes happen only here.</summary>
    public SyncRunResult Now(bool dryRun = false)
    {
        var config = store.LoadConfig();
        if (!config.Enabled)
        {
            throw new FleetException(
                "sync is disabled; review sync_plan, then call sync_enable with confirmed=true",
                "sync_disabled");
        }

        using var guard = dryRun ? null : syncLock.Acquire();
        config = SyncRules.Sanitize(store.LoadConfig());
        if (!config.Enabled)
        {
            throw new FleetException("sync was disabled by another process", "sync_disabled");
        }

        var provider = providers.CreateWriter(config.Provider);
        var remoteBoard = provider.Discover(config);
        if (!remoteBoard.Exists)
        {
            throw new FleetException(
                remoteBoard.Error ?? "remote board is unavailable",
                "sync_board_missing");
        }

        var remote = provider.Snapshot(config, remoteBoard);
        var links = store.LoadLinks();
        var state = store.LoadState();
        var actions = new List<SyncAction>();
        var warnings = new List<string>();
        SyncRules.AddModeWarnings(config, remote, warnings);

        var now = FleetTime.Format(clock.UtcNow);
        var itemsById = SyncRules.IndexRemote(remote);
        var providerLinks = links.Links
            .Where(link => SyncRules.SameProvider(link.Provider, provider.Name))
            .ToList();
        var linkedRemoteIds = providerLinks
            .Select(static link => link.RemoteId)
            .ToHashSet(StringComparer.Ordinal);
        var linkedTaskIds = providerLinks
            .Select(static link => link.TaskId)
            .ToHashSet(StringComparer.Ordinal);
        var importedRemoteIds = new HashSet<string>(StringComparer.Ordinal);
        var imported = 0;
        var pushed = 0;
        var pulled = 0;
        var conflicts = 0;
        var skipped = 0;

        if (config.ImportNew && config.Mode is "import" or "bidirectional")
        {
            foreach (var item in itemsById.Values
                         .Where(item => !item.IsPullRequest
                                        && !item.IsClosed
                                        && !linkedRemoteIds.Contains(item.Id))
                         .OrderBy(static item => item.Number, StringComparer.Ordinal))
            {
                actions.Add(new SyncAction
                {
                    Action = "import_to_backlog",
                    RemoteId = item.Id,
                    Title = item.Title,
                    Reason = "unlinked open remote item",
                });
                importedRemoteIds.Add(item.Id);
                imported++;
                if (dryRun)
                {
                    continue;
                }

                var task = board.AddTask(new AddTaskRequest
                {
                    Title = item.Title,
                    Body = item.Body,
                    Acceptance = string.Empty,
                    Touches = [],
                    Size = TaskSize.S,
                    Risk = TaskRisk.Standard,
                    Priority = 50,
                    Ready = false,
                    Actor = "fleet-sync",
                });
                links.Links.Add(new SyncLink
                {
                    TaskId = task.Id,
                    Provider = provider.Name,
                    RemoteId = item.Id,
                    RemoteNumber = item.Number,
                    RemoteUrl = item.Url,
                    RemoteColumn = item.Status,
                    LastFleetHash = SyncRules.FleetHash(config, task),
                    LastRemoteHash = SyncRules.RemoteHash(config, item),
                    RemoteUpdatedAt = item.UpdatedAt,
                    Status = "active",
                    LastSyncedAt = now,
                });
                store.SaveLinks(links);
                store.AppendEvent(new SyncEvent
                {
                    At = now,
                    Kind = "import",
                    Provider = provider.Name,
                    Action = "import_to_backlog",
                    TaskId = task.Id,
                    RemoteId = item.Id,
                    Detail = item.Title,
                });
                linkedTaskIds.Add(task.Id);
            }
        }

        if (config.ExportNew && config.Mode is "export" or "bidirectional")
        {
            foreach (var task in SyncRules.ExportCandidates(board, linkedTaskIds))
            {
                var column = SyncMapping.ColumnFor(config, task.Status);
                var draft = new RemoteDraft
                {
                    Title = task.Title,
                    Body = task.Body,
                    Status = column,
                };
                actions.Add(new SyncAction
                {
                    Action = "export_new",
                    TaskId = task.Id,
                    Title = task.Title,
                    Reason = "unlinked local task; export_new enabled",
                });
                pushed++;
                if (dryRun)
                {
                    continue;
                }

                var created = provider.Create(config, remoteBoard, draft);
                links.Links.Add(new SyncLink
                {
                    TaskId = task.Id,
                    Provider = provider.Name,
                    RemoteId = created.Id,
                    RemoteNumber = created.Number,
                    RemoteUrl = created.Url,
                    RemoteColumn = created.Status,
                    LastFleetHash = SyncRules.FleetHash(config, task),
                    LastRemoteHash = SyncRules.RemoteHash(config, created),
                    RemoteUpdatedAt = created.UpdatedAt,
                    Status = "active",
                    LastSyncedAt = now,
                });
                linkedTaskIds.Add(task.Id);
                itemsById[created.Id] = created;
                store.SaveLinks(links);
                store.AppendEvent(new SyncEvent
                {
                    At = now,
                    Kind = "export_new",
                    Provider = provider.Name,
                    Action = "export_new",
                    TaskId = task.Id,
                    RemoteId = created.Id,
                    Detail = task.Title,
                });
            }
        }

        for (var index = 0; index < links.Links.Count; index++)
        {
            var link = links.Links[index];
            if (!SyncRules.SameProvider(link.Provider, provider.Name))
            {
                continue;
            }

            if (importedRemoteIds.Contains(link.RemoteId))
            {
                continue;
            }

            if (!itemsById.TryGetValue(link.RemoteId, out var item))
            {
                skipped++;
                actions.Add(new SyncAction
                {
                    Action = "remote_missing",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                    Reason = "remote item was deleted or is inaccessible; fleet task preserved",
                });
                if (!dryRun && !string.Equals(link.Status, "remote_closed", StringComparison.Ordinal))
                {
                    links.Links[index] = link with { Status = "remote_closed" };
                    store.AppendEvent(new SyncEvent
                    {
                        At = now,
                        Kind = "remote_missing",
                        Provider = provider.Name,
                        Action = "remote_missing",
                        TaskId = link.TaskId,
                        RemoteId = link.RemoteId,
                    });
                }

                continue;
            }

            if (item.IsPullRequest)
            {
                skipped++;
                actions.Add(new SyncAction
                {
                    Action = "noop",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                    Reason = "pull requests are not synced",
                });
                continue;
            }

            if (item.IsClosed)
            {
                skipped++;
                if (!dryRun && !string.Equals(link.Status, "remote_closed", StringComparison.Ordinal))
                {
                    links.Links[index] = link with { Status = "remote_closed" };
                }

                actions.Add(new SyncAction
                {
                    Action = "noop",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                    Reason = "remote item is closed; fleet task preserved",
                });
                continue;
            }

            var task = SyncRules.TryTask(board, link.TaskId);
            if (task is null)
            {
                skipped++;
                if (!dryRun && !string.Equals(link.Status, "stale", StringComparison.Ordinal))
                {
                    links.Links[index] = link with { Status = "stale" };
                }

                actions.Add(new SyncAction
                {
                    Action = "noop",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                    Reason = "local task is missing; remote item preserved",
                });
                continue;
            }

            var fleetHash = SyncRules.FleetHash(config, task);
            var remoteHash = SyncRules.RemoteHash(config, item);
            var remoteDone = SyncMapping.IsDoneColumn(config, item.Status);
            var hasBaseline = SyncRules.HasBaseline(link);
            var fleetChanged = hasBaseline
                               && !string.Equals(link.LastFleetHash, fleetHash, StringComparison.Ordinal);
            var remoteChanged = hasBaseline
                                && !string.Equals(link.LastRemoteHash, remoteHash, StringComparison.Ordinal);
            if (remoteDone && task.Status != TaskStatus.Done && task.Delivery?.Merged != true)
            {
                conflicts++;
                links.Links[index] = link with
                {
                    Status = "conflict",
                    RemoteColumn = item.Status,
                };
                var conflictReason = SyncRules.ConflictReason(
                    config,
                    "remote item is Done but Fleet has no merged delivery evidence");
                actions.Add(SyncRules.Conflict(link, task, conflictReason));
                if (!dryRun)
                {
                    store.AppendEvent(new SyncEvent
                    {
                        At = now,
                        Kind = "conflict",
                        Provider = provider.Name,
                        Action = "conflict",
                        TaskId = link.TaskId,
                        RemoteId = link.RemoteId,
                        Detail = conflictReason,
                    });
                    ApplyConflictPolicy(config, task, conflictReason);
                }

                continue;
            }

            if (!hasBaseline)
            {
                skipped++;
                if (!dryRun)
                {
                    links.Links[index] = link with
                    {
                        LastFleetHash = fleetHash,
                        LastRemoteHash = remoteHash,
                        RemoteUpdatedAt = item.UpdatedAt,
                        RemoteColumn = item.Status,
                        Status = "active",
                        LastSyncedAt = now,
                    };
                }

                actions.Add(new SyncAction
                {
                    Action = "noop",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                    Title = task.Title,
                    Reason = "baseline established; no write",
                });
                continue;
            }

            if (!fleetChanged && !remoteChanged)
            {
                skipped++;
                actions.Add(new SyncAction
                {
                    Action = "noop",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                    Title = task.Title,
                    Reason = "in sync",
                });
                continue;
            }

            if (remoteChanged)
            {
                if (!fleetChanged && remoteDone && task.Status != TaskStatus.Done)
                {
                    pulled++;
                    if (!dryRun)
                    {
                        links.Links[index] = link with
                        {
                            LastFleetHash = fleetHash,
                            LastRemoteHash = remoteHash,
                            RemoteUpdatedAt = item.UpdatedAt,
                            RemoteColumn = item.Status,
                            Status = "active",
                            LastSyncedAt = now,
                        };
                    }

                    actions.Add(new SyncAction
                    {
                        Action = "pull_remote",
                        TaskId = link.TaskId,
                        RemoteId = link.RemoteId,
                        Title = task.Title,
                        Reason = "remote Done backed by merged delivery evidence; Fleet lifecycle owns Done",
                    });
                    continue;
                }

                conflicts++;
                links.Links[index] = link with
                {
                    Status = "conflict",
                    RemoteColumn = item.Status,
                };
                var reason = SyncRules.ConflictReason(
                    config,
                    fleetChanged
                        ? "both Fleet and remote changed; no write"
                        : "remote changed while Fleet did not; no automatic pull");
                actions.Add(SyncRules.Conflict(link, task, reason));
                if (!dryRun)
                {
                    store.AppendEvent(new SyncEvent
                    {
                        At = now,
                        Kind = "conflict",
                        Provider = provider.Name,
                        Action = "conflict",
                        TaskId = link.TaskId,
                        RemoteId = link.RemoteId,
                        Detail = reason,
                    });
                    ApplyConflictPolicy(config, task, reason);
                }

                continue;
            }

            if (config.Mode == "import")
            {
                skipped++;
                actions.Add(new SyncAction
                {
                    Action = "noop",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                    Title = task.Title,
                    Reason = "export is disabled by import mode",
                });
                continue;
            }

            var column = SyncMapping.ColumnFor(config, task.Status);
            var exportDraft = new RemoteDraft
            {
                Title = task.Title,
                Body = task.Body,
                Status = column.Length > 0 ? column : item.Status,
                Labels = item.Labels,
            };
            actions.Add(new SyncAction
            {
                Action = "export_local",
                TaskId = link.TaskId,
                RemoteId = link.RemoteId,
                Title = task.Title,
                Reason = "local mapped fields changed",
            });
            pushed++;
            if (dryRun)
            {
                continue;
            }

            provider.Update(config, remoteBoard, item, exportDraft);
            links.Links[index] = link with
            {
                LastFleetHash = fleetHash,
                LastRemoteHash = SyncRules.RemoteHash(
                    config,
                    item with { Title = exportDraft.Title, Status = exportDraft.Status }),
                RemoteUpdatedAt = item.UpdatedAt,
                RemoteColumn = exportDraft.Status,
                Status = "active",
                LastSyncedAt = now,
            };
            store.SaveLinks(links);
            store.AppendEvent(new SyncEvent
            {
                At = now,
                Kind = "push",
                Provider = provider.Name,
                Action = "export_local",
                TaskId = link.TaskId,
                RemoteId = link.RemoteId,
                Detail = task.Title,
            });
        }

        var summary = $"imported={imported} pushed={pushed} pulled={pulled} conflicts={conflicts} skipped={skipped}";
        if (!dryRun)
        {
            store.SaveLinks(links);
            store.SaveState(state with
            {
                LastRunAt = now,
                LastResult = summary,
                Conflicts = state.Conflicts + conflicts,
            });
        }

        return new SyncRunResult
        {
            Provider = provider.Name,
            Imported = imported,
            Pushed = pushed,
            Pulled = pulled,
            Conflicts = conflicts,
            Skipped = skipped,
            Actions = actions,
            Warnings = warnings,
        };
    }

    public SyncStatus Disable()
    {
        using var guard = syncLock.Acquire();
        var config = SyncRules.Sanitize(store.LoadConfig());
        store.SaveConfig(config with { Enabled = false });
        store.AppendEvent(new SyncEvent
        {
            At = FleetTime.Format(clock.UtcNow),
            Kind = "disable",
            Provider = config.Provider,
            Action = "disable",
            Detail = "sync disabled by user",
        });
        return SyncStatusProjection.Project(store);
    }

    private void ApplyConflictPolicy(FleetSyncConfig config, FleetTask task, string reason)
    {
        if (!SyncRules.IsBlockPolicy(config)
            || task.Status is TaskStatus.Done or TaskStatus.Cancelled or TaskStatus.Blocked)
        {
            return;
        }

        _ = board.BlockTask(task.Id, $"sync conflict: {reason}", "fleet-sync");
    }
}

/// <summary>
/// Shared projection of sync status over the read-only store port. Both the
/// query handler and command responses use it, so the read shape stays in one
/// place and never writes.
/// </summary>
internal static class SyncStatusProjection
{
    public static SyncStatus Project(ISyncQueryStore store)
    {
        var config = SyncRules.Sanitize(store.LoadConfig());
        var links = store.LoadLinks();
        var state = store.LoadState();
        var byStatus = links.Links
            .GroupBy(static link => string.IsNullOrWhiteSpace(link.Status) ? "active" : link.Status)
            .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.Ordinal);
        return new SyncStatus
        {
            ConfigExists = store.HasConfig,
            Config = config,
            State = state,
            LinkCount = links.Links.Count,
            ByStatus = byStatus,
        };
    }
}

/// <summary>
/// Stateless sync rules shared by the query and command handlers. Nothing here
/// writes; the policy and hashing helpers are pure projections.
/// </summary>
internal static class SyncRules
{
    public static void AddModeWarnings(
        FleetSyncConfig config,
        IReadOnlyList<RemoteItem> remote,
        List<string> warnings)
    {
        if (!config.ImportNew && config.Mode is "import" or "bidirectional")
        {
            warnings.Add("import_new is disabled; unlinked remote items are not imported");
        }

        if (config.Mode == "import")
        {
            warnings.Add("export is disabled by import mode");
        }
        else if (config.Mode == "export")
        {
            warnings.Add("import is disabled by export mode");
        }

        if (config.ExportNew && config.Mode == "import")
        {
            warnings.Add("export_new is ignored while mode is import");
        }

        if (config.CloseRemoteOnDone)
        {
            warnings.Add("close_remote_on_done is accepted but never applied; remote items are never closed");
        }

        if (IsBlockPolicy(config))
        {
            warnings.Add("conflict_policy=block will block the Fleet task on a sync conflict; remote items are never changed");
        }

        var pullRequests = remote.Count(static item => item.IsPullRequest);
        if (pullRequests > 0)
        {
            warnings.Add($"{pullRequests} pull request(s) skipped; only issues are synced");
        }
    }

    public static IEnumerable<FleetTask> ExportCandidates(
        ISyncBoardReader board,
        HashSet<string> linkedTaskIds) =>
        board.ListTasks()
            .Where(task => !linkedTaskIds.Contains(task.Id)
                           && task.Status is not (TaskStatus.Done or TaskStatus.Cancelled))
            .OrderByDescending(static task => task.Priority)
            .ThenBy(static task => task.CreatedAt)
            .ThenBy(static task => task.Id, StringComparer.Ordinal);

    public static bool IsBlockPolicy(FleetSyncConfig config) =>
        string.Equals(config.ConflictPolicy?.Trim(), "block", StringComparison.OrdinalIgnoreCase);

    public static string ConflictReason(FleetSyncConfig config, string reason) =>
        IsBlockPolicy(config)
            ? $"{reason}; conflict_policy=block"
            : $"{reason}; conflict_policy=skip";

    public static SyncAction Conflict(SyncLink link, FleetTask task, string reason) => new()
    {
        Action = "conflict",
        TaskId = link.TaskId,
        RemoteId = link.RemoteId,
        Title = task.Title,
        Reason = reason,
    };

    public static Dictionary<string, RemoteItem> IndexRemote(IReadOnlyList<RemoteItem> remote)
    {
        var result = new Dictionary<string, RemoteItem>(StringComparer.Ordinal);
        foreach (var item in remote)
        {
            result.TryAdd(item.Id, item);
        }

        return result;
    }

    public static bool HasBaseline(SyncLink link) =>
        !string.IsNullOrWhiteSpace(link.LastFleetHash)
        && !string.IsNullOrWhiteSpace(link.LastRemoteHash);

    public static bool SameProvider(string? linkProvider, string provider) =>
        string.Equals(linkProvider, provider, StringComparison.OrdinalIgnoreCase);

    public static string FleetHash(FleetSyncConfig config, FleetTask task) =>
        Hash(task.Title, SyncMapping.ColumnFor(config, task.Status));

    public static string RemoteHash(FleetSyncConfig config, RemoteItem item) =>
        Hash(
            item.Title,
            string.IsNullOrWhiteSpace(item.Status)
                ? SyncMapping.DefaultColumn(config)
                : item.Status);

    public static FleetTask? TryTask(ISyncBoardReader board, string taskId)
    {
        try
        {
            return board.GetTask(taskId);
        }
        catch (FleetException exception) when (exception.Code == "unknown_task")
        {
            return null;
        }
    }

    public static FleetSyncConfig Sanitize(FleetSyncConfig config) => config with
    {
        Board = config.Board ?? new SyncBoardRef(),
        Mapping = config.Mapping is { Count: > 0 }
            ? config.Mapping
            : FleetSyncConfig.DefaultMapping(),
    };

    public static FleetSyncConfig Normalize(FleetSyncConfig config)
    {
        config = Sanitize(config);
        var provider = string.IsNullOrWhiteSpace(config.Provider)
            ? "github"
            : config.Provider.Trim().ToLowerInvariant();
        if (provider is not ("github" or "gitlab"))
        {
            throw new FleetException(
                $"unsupported kanban provider '{config.Provider}'; expected github or gitlab",
                "sync_unsupported");
        }

        var mode = NormalizeMode(config.Mode);
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in config.Mapping)
        {
            var key = pair.Key.Trim().ToLowerInvariant();
            if (key.Length > 0)
            {
                mapping[key] = pair.Value?.Trim() ?? string.Empty;
            }
        }

        foreach (var pair in FleetSyncConfig.DefaultMapping())
        {
            if (!mapping.TryGetValue(pair.Key, out var value) || string.IsNullOrWhiteSpace(value))
            {
                mapping[pair.Key] = pair.Value;
            }
        }

        var conflictPolicy = (config.ConflictPolicy ?? string.Empty).Trim().ToLowerInvariant();
        conflictPolicy = conflictPolicy switch
        {
            "" or "skip" => "skip",
            "block" => "block",
            _ => throw new FleetException(
                "conflict_policy must be skip or block",
                "invalid_params"),
        };

        return config with
        {
            Schema = 1,
            Provider = provider,
            Mode = mode,
            Mapping = mapping,
            ConflictPolicy = conflictPolicy,
        };
    }

    private static string NormalizeMode(string? mode)
    {
        var value = (mode ?? string.Empty).Trim().ToLowerInvariant();
        return value switch
        {
            "" or "bidirectional" => "bidirectional",
            "plan" => "bidirectional",
            "pull" or "import" => "import",
            "push" or "export" => "export",
            _ => throw new FleetException(
                "sync mode must be plan, pull, push, or bidirectional",
                "invalid_params"),
        };
    }

    private static string Hash(string title, string column)
    {
        var text = $"{title.Trim()}\u001f{SyncMapping.Normalize(column)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}

/// <summary>
/// Facade that preserves the existing service API while delegating reads to the
/// query handler and writes to the command handler. Entry points may construct
/// the handlers directly instead of using this compatibility surface.
/// </summary>
public sealed class FleetSyncService
{
    private readonly SyncQueryHandler _queries;
    private readonly SyncCommandHandler _commands;

    public FleetSyncService(
        string root,
        IClock clock,
        IGit git,
        IProcessRunner processes,
        IDeliveryProcess deliveryProcess,
        IFleetFileSystem files,
        IKanbanProvider? provider = null)
        : this(root, clock, provider, (ISyncLock?)null, git, processes, deliveryProcess, files)
    {
    }

    public FleetSyncService(
        string root,
        IClock clock,
        IGit git,
        IProcessRunner processes,
        IFleetFileSystem files,
        IKanbanProvider? provider,
        IBoardSource boards)
        : this(root, clock, provider, null, boards, git, processes, files)
    {
    }

    internal FleetSyncService(
        string root,
        IClock clock,
        IKanbanProvider? provider,
        ISyncLock? syncLock,
        IGit git,
        IProcessRunner processes,
        IDeliveryProcess deliveryProcess,
        IFleetFileSystem files)
        : this(
            root,
            clock,
            provider,
            syncLock,
            new SqliteBoardSource(git, processes, deliveryProcess, files, clock),
            git,
            processes,
            files)
    {
    }

    internal FleetSyncService(
        string root,
        IClock clock,
        IKanbanProvider? provider,
        ISyncLock? syncLock,
        IBoardSource boards,
        IGit git,
        IProcessRunner processes,
        IFleetFileSystem files)
    {
        var store = new FleetSyncStore(root, clock, files);
        var stores = new SyncStoreAccess(store);
        ISyncWriterFactory providers = provider is null
            ? new SyncProviderFactory(root, git, processes, clock)
            : new FixedSyncProviderFactory(provider);
        var board = new SyncBoardAccess(root, boards);
        _queries = new SyncQueryHandler(stores, providers, board);
        _commands = new SyncCommandHandler(
            stores,
            providers,
            board,
            clock,
            syncLock ?? new StoreSyncLock(store));
    }

    /// <summary>
    /// Read-only plan, delegated to the query handler. A proposal is used for
    /// discovery without being persisted.
    /// </summary>
    public SyncPlan Plan(FleetSyncConfig? proposal = null) => _queries.Plan(proposal).Plan;

    public SyncStatus Enable(FleetSyncConfig config, bool confirmed) =>
        _commands.Enable(config, confirmed);

    public SyncStatus Status() => _queries.Status().Status;

    /// <summary>One controlled reconciliation. Remote writes happen only here.</summary>
    public SyncRunResult Now(bool dryRun = false) => _commands.Now(dryRun);

    public SyncStatus Disable() => _commands.Disable();
}

/// <summary>
/// Narrow boundary around the sync-state lock so callers that must coordinate
/// with another process can supply an explicit handshake instead of racing.
/// </summary>
internal interface ISyncLock
{
    IDisposable Acquire();
}

internal sealed class StoreSyncLock(FleetSyncStore store) : ISyncLock
{
    public IDisposable Acquire() => store.AcquireLock();
}
