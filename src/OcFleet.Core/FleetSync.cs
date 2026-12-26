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

internal sealed class FixedSyncProviderFactory(IKanbanProvider kanban) : ISyncWriterFactory
{
    public ISyncRemoteReader CreateReader(string provider) => new KanbanReader(kanban);

    public ISyncRemoteWriter CreateWriter(string provider) => new KanbanWriter(kanban);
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
        FleetSyncConfig config = SyncRules.Sanitize(proposal ?? store.LoadConfig());
        ISyncRemoteReader provider = providers.CreateReader(config.Provider);
        if (!explicitPlan && !config.Enabled)
        {
            return DisabledPlan(provider, config);
        }

        RemoteBoard remoteBoard = provider.Discover(config);
        var actions = new List<SyncAction>();
        var warnings = new List<string>();
        if (!string.IsNullOrWhiteSpace(remoteBoard.Error))
        {
            warnings.Add(remoteBoard.Error);
        }

        if (!remoteBoard.Exists)
        {
            warnings.Add("remote board is unavailable; no import or export is possible");
            return UnavailablePlan(provider, config, remoteBoard, actions, warnings);
        }

        IReadOnlyList<RemoteItem> remote = provider.Snapshot(config, remoteBoard);
        SyncLinkBook links = store.LoadLinks();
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
        AddPlanImportActions(config, remote, linkedRemoteIds, actions);
        AddPlanExportActions(config, board, linkedTaskIds, actions);

        Dictionary<string, RemoteItem> itemsById = SyncRules.IndexRemote(remote);
        foreach (SyncLink link in providerLinks)
        {
            actions.Add(PlanLinkAction(config, board, itemsById, link));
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

    private static SyncPlanReadModel DisabledPlan(ISyncRemoteReader provider, FleetSyncConfig config) =>
        new(new SyncPlan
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

    private static SyncPlanReadModel UnavailablePlan(
        ISyncRemoteReader provider,
        FleetSyncConfig config,
        RemoteBoard remoteBoard,
        List<SyncAction> actions,
        List<string> warnings) =>
        new(new SyncPlan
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

    private static void AddPlanImportActions(
        FleetSyncConfig config,
        IReadOnlyList<RemoteItem> remote,
        HashSet<string> linkedRemoteIds,
        List<SyncAction> actions)
    {
        if (!config.ImportNew || config.Mode is not ("import" or "bidirectional"))
        {
            return;
        }

        foreach (RemoteItem item in remote.Where(item =>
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

    private static void AddPlanExportActions(
        FleetSyncConfig config,
        ISyncBoardReader board,
        HashSet<string> linkedTaskIds,
        List<SyncAction> actions)
    {
        if (!config.ExportNew || config.Mode is not ("export" or "bidirectional"))
        {
            return;
        }

        foreach (FleetTask task in SyncRules.ExportCandidates(board, linkedTaskIds))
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

    private static SyncAction PlanLinkAction(
        FleetSyncConfig config,
        ISyncBoardReader board,
        Dictionary<string, RemoteItem> itemsById,
        SyncLink link)
    {
        if (!itemsById.TryGetValue(link.RemoteId, out RemoteItem? item))
        {
            return new SyncAction
            {
                Action = "remote_missing",
                TaskId = link.TaskId,
                RemoteId = link.RemoteId,
                Reason = "remote item was deleted or is inaccessible; fleet task preserved",
            };
        }

        if (item.IsPullRequest)
        {
            return NoopPlanAction(link, "pull requests are not synced");
        }

        if (item.IsClosed)
        {
            return NoopPlanAction(link, "remote item is closed; fleet task and remote history preserved");
        }

        FleetTask? task = SyncRules.TryTask(board, link.TaskId);
        if (task is null)
        {
            return NoopPlanAction(link, "local task is missing; remote item preserved");
        }

        return PlanAvailableLinkAction(config, link, item, task);
    }

    private static SyncAction NoopPlanAction(SyncLink link, string reason) => new()
    {
        Action = "noop",
        TaskId = link.TaskId,
        RemoteId = link.RemoteId,
        Reason = reason,
    };

    private static SyncAction PlanAvailableLinkAction(
        FleetSyncConfig config,
        SyncLink link,
        RemoteItem item,
        FleetTask task)
    {
        if (SyncMapping.IsDoneColumn(config, item.Status)
            && task.Status != TaskStatus.Done
            && task.Delivery?.Merged != true)
        {
            return SyncRules.Conflict(
                link,
                task,
                SyncRules.ConflictReason(config, "remote item is Done but Fleet has no merged delivery evidence"));
        }

        var fleetHash = SyncRules.FleetHash(config, task);
        var remoteHash = SyncRules.RemoteHash(config, item);
        var hasBaseline = SyncRules.HasBaseline(link);
        if (!hasBaseline)
        {
            return new SyncAction
            {
                Action = "noop",
                TaskId = link.TaskId,
                RemoteId = link.RemoteId,
                Title = task.Title,
                Reason = "baseline pending; the next sync records hashes without writing",
            };
        }

        var fleetChanged = !string.Equals(link.LastFleetHash, fleetHash, StringComparison.Ordinal);
        var remoteChanged = !string.Equals(link.LastRemoteHash, remoteHash, StringComparison.Ordinal);
        if (fleetChanged && remoteChanged)
        {
            return SyncRules.Conflict(
                link,
                task,
                SyncRules.ConflictReason(config, "both Fleet and remote changed; no write"));
        }

        return PlanChangedLinkAction(config, link, item, task, fleetChanged, remoteChanged);
    }

    private static SyncAction PlanChangedLinkAction(
        FleetSyncConfig config,
        SyncLink link,
        RemoteItem item,
        FleetTask task,
        bool fleetChanged,
        bool remoteChanged)
    {
        if (remoteChanged)
        {
            if (SyncMapping.IsDoneColumn(config, item.Status) && task.Delivery?.Merged == true)
            {
                return new SyncAction
                {
                    Action = "pull_remote",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                    Title = task.Title,
                    Reason = "remote Done backed by merged delivery evidence; Fleet lifecycle owns Done",
                };
            }

            return SyncRules.Conflict(
                link,
                task,
                SyncRules.ConflictReason(config, "remote changed while Fleet did not; no automatic pull"));
        }

        if (fleetChanged)
        {
            if (config.Mode == "import")
            {
                return new SyncAction
                {
                    Action = "noop",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                    Title = task.Title,
                    Reason = "export is disabled by import mode",
                };
            }

            return new SyncAction
            {
                Action = "export_local",
                TaskId = link.TaskId,
                RemoteId = link.RemoteId,
                Title = task.Title,
                Reason = "local mapped fields changed",
            };
        }

        return new SyncAction
        {
            Action = "noop",
            TaskId = link.TaskId,
            RemoteId = link.RemoteId,
            Title = task.Title,
            Reason = "in sync",
        };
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

        FleetSyncConfig normalized = SyncRules.Normalize(config) with { Enabled = true };
        using IDisposable guard = syncLock.Acquire();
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
        FleetSyncConfig config = store.LoadConfig();
        if (!config.Enabled)
        {
            throw new FleetException(
                "sync is disabled; review sync_plan, then call sync_enable with confirmed=true",
                "sync_disabled");
        }

        using IDisposable? guard = dryRun ? null : syncLock.Acquire();
        config = SyncRules.Sanitize(store.LoadConfig());
        if (!config.Enabled)
        {
            throw new FleetException("sync was disabled by another process", "sync_disabled");
        }

        ISyncRemoteWriter provider = providers.CreateWriter(config.Provider);
        RemoteBoard remoteBoard = DiscoverRequiredBoard(provider, config);
        IReadOnlyList<RemoteItem> remote = provider.Snapshot(config, remoteBoard);
        SyncLinkBook links = store.LoadLinks();
        SyncState state = store.LoadState();
        var actions = new List<SyncAction>();
        var warnings = new List<string>();
        SyncRules.AddModeWarnings(config, remote, warnings);

        var now = FleetTime.Format(clock.UtcNow);
        Dictionary<string, RemoteItem> itemsById = SyncRules.IndexRemote(remote);
        var providerLinks = links.Links
            .Where(link => SyncRules.SameProvider(link.Provider, provider.Name))
            .ToList();
        var linkedRemoteIds = providerLinks
            .Select(static link => link.RemoteId)
            .ToHashSet(StringComparer.Ordinal);
        var linkedTaskIds = providerLinks
            .Select(static link => link.TaskId)
            .ToHashSet(StringComparer.Ordinal);
        var run = new SyncRunContext(
            config,
            provider,
            remoteBoard,
            links,
            itemsById,
            [with(StringComparer.Ordinal)],
            now,
            dryRun,
            actions);
        ImportNewRemoteItems(run, linkedRemoteIds, linkedTaskIds);
        ExportNewTasks(run, linkedTaskIds);
        ReconcileLinks(run);

        var summary = $"imported={run.Imported} pushed={run.Pushed} pulled={run.Pulled} conflicts={run.Conflicts} skipped={run.Skipped}";
        if (!dryRun)
        {
            store.SaveLinks(run.Links);
            store.SaveState(state with
            {
                LastRunAt = now,
                LastResult = summary,
                Conflicts = state.Conflicts + run.Conflicts,
            });
        }

        return new SyncRunResult
        {
            Provider = provider.Name,
            Imported = run.Imported,
            Pushed = run.Pushed,
            Pulled = run.Pulled,
            Conflicts = run.Conflicts,
            Skipped = run.Skipped,
            Actions = run.Actions,
            Warnings = warnings,
        };
    }

    private static RemoteBoard DiscoverRequiredBoard(ISyncRemoteWriter provider, FleetSyncConfig config)
    {
        RemoteBoard remoteBoard = provider.Discover(config);
        if (!remoteBoard.Exists)
        {
            throw new FleetException(
                remoteBoard.Error ?? "remote board is unavailable",
                "sync_board_missing");
        }

        return remoteBoard;
    }

    private void ImportNewRemoteItems(
        SyncRunContext run,
        HashSet<string> linkedRemoteIds,
        HashSet<string> linkedTaskIds)
    {
        if (!run.Config.ImportNew || run.Config.Mode is not ("import" or "bidirectional"))
        {
            return;
        }

        foreach (RemoteItem item in run.ItemsById.Values
                     .Where(item => !item.IsPullRequest
                                    && !item.IsClosed
                                    && !linkedRemoteIds.Contains(item.Id))
                     .OrderBy(static item => item.Number, StringComparer.Ordinal))
        {
            run.Actions.Add(new SyncAction
            {
                Action = "import_to_backlog",
                RemoteId = item.Id,
                Title = item.Title,
                Reason = "unlinked open remote item",
            });
            run.ImportedRemoteIds.Add(item.Id);
            run.Imported++;
            if (run.DryRun)
            {
                continue;
            }

            FleetTask task = board.AddTask(new AddTaskRequest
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
            run.Links.Links.Add(new SyncLink
            {
                TaskId = task.Id,
                Provider = run.Provider.Name,
                RemoteId = item.Id,
                RemoteNumber = item.Number,
                RemoteUrl = item.Url,
                RemoteColumn = item.Status,
                LastFleetHash = SyncRules.FleetHash(run.Config, task),
                LastRemoteHash = SyncRules.RemoteHash(run.Config, item),
                RemoteUpdatedAt = item.UpdatedAt,
                Status = "active",
                LastSyncedAt = run.Now,
            });
            store.SaveLinks(run.Links);
            store.AppendEvent(new SyncEvent
            {
                At = run.Now,
                Kind = "import",
                Provider = run.Provider.Name,
                Action = "import_to_backlog",
                TaskId = task.Id,
                RemoteId = item.Id,
                Detail = item.Title,
            });
            linkedTaskIds.Add(task.Id);
        }
    }

    private void ExportNewTasks(SyncRunContext run, HashSet<string> linkedTaskIds)
    {
        if (!run.Config.ExportNew || run.Config.Mode is not ("export" or "bidirectional"))
        {
            return;
        }

        foreach (FleetTask task in SyncRules.ExportCandidates(board, linkedTaskIds))
        {
            var column = SyncMapping.ColumnFor(run.Config, task.Status);
            var draft = new RemoteDraft
            {
                Title = task.Title,
                Body = task.Body,
                Status = column,
            };
            run.Actions.Add(new SyncAction
            {
                Action = "export_new",
                TaskId = task.Id,
                Title = task.Title,
                Reason = "unlinked local task; export_new enabled",
            });
            run.Pushed++;
            if (run.DryRun)
            {
                continue;
            }

            RemoteItem created = run.Provider.Create(run.Config, run.RemoteBoard, draft);
            run.Links.Links.Add(new SyncLink
            {
                TaskId = task.Id,
                Provider = run.Provider.Name,
                RemoteId = created.Id,
                RemoteNumber = created.Number,
                RemoteUrl = created.Url,
                RemoteColumn = created.Status,
                LastFleetHash = SyncRules.FleetHash(run.Config, task),
                LastRemoteHash = SyncRules.RemoteHash(run.Config, created),
                RemoteUpdatedAt = created.UpdatedAt,
                Status = "active",
                LastSyncedAt = run.Now,
            });
            linkedTaskIds.Add(task.Id);
            run.ItemsById[created.Id] = created;
            store.SaveLinks(run.Links);
            store.AppendEvent(new SyncEvent
            {
                At = run.Now,
                Kind = "export_new",
                Provider = run.Provider.Name,
                Action = "export_new",
                TaskId = task.Id,
                RemoteId = created.Id,
                Detail = task.Title,
            });
        }
    }

    private void ReconcileLinks(SyncRunContext run)
    {
        for (var index = 0; index < run.Links.Links.Count; index++)
        {
            SyncLink link = run.Links.Links[index];
            if (!SyncRules.SameProvider(link.Provider, run.Provider.Name))
            {
                continue;
            }

            if (run.ImportedRemoteIds.Contains(link.RemoteId))
            {
                continue;
            }

            ReconcileLink(run, index, link);
        }
    }

    private void ReconcileLink(SyncRunContext run, int index, SyncLink link)
    {
        if (TryHandleUnavailableLink(run, index, link, out RemoteItem? item))
        {
            return;
        }

        FleetTask? task = SyncRules.TryTask(board, link.TaskId);
        if (task is null)
        {
            run.Skipped++;
            if (!run.DryRun && !string.Equals(link.Status, "stale", StringComparison.Ordinal))
            {
                run.Links.Links[index] = link with { Status = "stale" };
            }

            run.Actions.Add(new SyncAction
            {
                Action = "noop",
                TaskId = link.TaskId,
                RemoteId = link.RemoteId,
                Reason = "local task is missing; remote item preserved",
            });
            return;
        }

        ReconcileAvailableLink(run, index, link, item!, task);
    }

    private bool TryHandleUnavailableLink(
        SyncRunContext run,
        int index,
        SyncLink link,
        out RemoteItem? item)
    {
        if (!run.ItemsById.TryGetValue(link.RemoteId, out item))
        {
            run.Skipped++;
            run.Actions.Add(new SyncAction
            {
                Action = "remote_missing",
                TaskId = link.TaskId,
                RemoteId = link.RemoteId,
                Reason = "remote item was deleted or is inaccessible; fleet task preserved",
            });
            if (!run.DryRun && !string.Equals(link.Status, "remote_closed", StringComparison.Ordinal))
            {
                run.Links.Links[index] = link with { Status = "remote_closed" };
                store.AppendEvent(new SyncEvent
                {
                    At = run.Now,
                    Kind = "remote_missing",
                    Provider = run.Provider.Name,
                    Action = "remote_missing",
                    TaskId = link.TaskId,
                    RemoteId = link.RemoteId,
                });
            }

            return true;
        }

        if (item.IsPullRequest)
        {
            run.Skipped++;
            run.Actions.Add(new SyncAction
            {
                Action = "noop",
                TaskId = link.TaskId,
                RemoteId = link.RemoteId,
                Reason = "pull requests are not synced",
            });
            return true;
        }

        if (!item.IsClosed)
        {
            return false;
        }

        run.Skipped++;
        if (!run.DryRun && !string.Equals(link.Status, "remote_closed", StringComparison.Ordinal))
        {
            run.Links.Links[index] = link with { Status = "remote_closed" };
        }

        run.Actions.Add(new SyncAction
        {
            Action = "noop",
            TaskId = link.TaskId,
            RemoteId = link.RemoteId,
            Reason = "remote item is closed; fleet task preserved",
        });
        return true;
    }

    private void ReconcileAvailableLink(
        SyncRunContext run,
        int index,
        SyncLink link,
        RemoteItem item,
        FleetTask task)
    {
        var fleetHash = SyncRules.FleetHash(run.Config, task);
        var remoteHash = SyncRules.RemoteHash(run.Config, item);
        var remoteDone = SyncMapping.IsDoneColumn(run.Config, item.Status);
        var hasBaseline = SyncRules.HasBaseline(link);
        var fleetChanged = ChangedHash(link.LastFleetHash, fleetHash, hasBaseline);
        var remoteChanged = ChangedHash(link.LastRemoteHash, remoteHash, hasBaseline);
        if (IsDoneConflict(remoteDone, task))
        {
            ApplyDoneConflict(run, index, link, item, task);
            return;
        }

        if (!hasBaseline)
        {
            ApplyBaseline(run, index, link, item, task, fleetHash, remoteHash);
            return;
        }

        if (!fleetChanged && !remoteChanged)
        {
            ApplyInSync(run, link, task);
            return;
        }

        if (remoteChanged)
        {
            ApplyRemoteChanged(run, index, link, item, task, fleetHash, remoteHash, remoteDone, fleetChanged);
            return;
        }

        if (run.Config.Mode == "import")
        {
            ApplyExportDisabled(run, link, task);
            return;
        }

        ApplyExportLocal(run, index, link, item, task, fleetHash);
    }

    private static bool ChangedHash(string? lastHash, string currentHash, bool hasBaseline) =>
        hasBaseline && !string.Equals(lastHash, currentHash, StringComparison.Ordinal);

    private static bool IsDoneConflict(bool remoteDone, FleetTask task) =>
        remoteDone && task.Status != TaskStatus.Done && task.Delivery?.Merged != true;

    private void ApplyDoneConflict(
        SyncRunContext run,
        int index,
        SyncLink link,
        RemoteItem item,
        FleetTask task)
    {
        run.Conflicts++;
        run.Links.Links[index] = link with
        {
            Status = "conflict",
            RemoteColumn = item.Status,
        };
        var conflictReason = SyncRules.ConflictReason(
            run.Config,
            "remote item is Done but Fleet has no merged delivery evidence");
        run.Actions.Add(SyncRules.Conflict(link, task, conflictReason));
        if (!run.DryRun)
        {
            store.AppendEvent(new SyncEvent
            {
                At = run.Now,
                Kind = "conflict",
                Provider = run.Provider.Name,
                Action = "conflict",
                TaskId = link.TaskId,
                RemoteId = link.RemoteId,
                Detail = conflictReason,
            });
            ApplyConflictPolicy(run.Config, task, conflictReason);
        }
    }

    private static void ApplyBaseline(
        SyncRunContext run,
        int index,
        SyncLink link,
        RemoteItem item,
        FleetTask task,
        string fleetHash,
        string remoteHash)
    {
        run.Skipped++;
        if (!run.DryRun)
        {
            run.Links.Links[index] = link with
            {
                LastFleetHash = fleetHash,
                LastRemoteHash = remoteHash,
                RemoteUpdatedAt = item.UpdatedAt,
                RemoteColumn = item.Status,
                Status = "active",
                LastSyncedAt = run.Now,
            };
        }

        run.Actions.Add(new SyncAction
        {
            Action = "noop",
            TaskId = link.TaskId,
            RemoteId = link.RemoteId,
            Title = task.Title,
            Reason = "baseline established; no write",
        });
    }

    private static void ApplyInSync(SyncRunContext run, SyncLink link, FleetTask task)
    {
        run.Skipped++;
        run.Actions.Add(new SyncAction
        {
            Action = "noop",
            TaskId = link.TaskId,
            RemoteId = link.RemoteId,
            Title = task.Title,
            Reason = "in sync",
        });
    }

    private void ApplyRemoteChanged(
        SyncRunContext run,
        int index,
        SyncLink link,
        RemoteItem item,
        FleetTask task,
        string fleetHash,
        string remoteHash,
        bool remoteDone,
        bool fleetChanged)
    {
        if (!fleetChanged && remoteDone && task.Status != TaskStatus.Done)
        {
            run.Pulled++;
            if (!run.DryRun)
            {
                run.Links.Links[index] = link with
                {
                    LastFleetHash = fleetHash,
                    LastRemoteHash = remoteHash,
                    RemoteUpdatedAt = item.UpdatedAt,
                    RemoteColumn = item.Status,
                    Status = "active",
                    LastSyncedAt = run.Now,
                };
            }

            run.Actions.Add(new SyncAction
            {
                Action = "pull_remote",
                TaskId = link.TaskId,
                RemoteId = link.RemoteId,
                Title = task.Title,
                Reason = "remote Done backed by merged delivery evidence; Fleet lifecycle owns Done",
            });
            return;
        }

        ApplyChangedConflict(run, index, link, item, task, fleetChanged);
    }

    private void ApplyChangedConflict(
        SyncRunContext run,
        int index,
        SyncLink link,
        RemoteItem item,
        FleetTask task,
        bool fleetChanged)
    {
        run.Conflicts++;
        run.Links.Links[index] = link with
        {
            Status = "conflict",
            RemoteColumn = item.Status,
        };
        var reason = SyncRules.ConflictReason(
            run.Config,
            fleetChanged
                ? "both Fleet and remote changed; no write"
                : "remote changed while Fleet did not; no automatic pull");
        run.Actions.Add(SyncRules.Conflict(link, task, reason));
        if (!run.DryRun)
        {
            store.AppendEvent(new SyncEvent
            {
                At = run.Now,
                Kind = "conflict",
                Provider = run.Provider.Name,
                Action = "conflict",
                TaskId = link.TaskId,
                RemoteId = link.RemoteId,
                Detail = reason,
            });
            ApplyConflictPolicy(run.Config, task, reason);
        }
    }

    private static void ApplyExportDisabled(SyncRunContext run, SyncLink link, FleetTask task)
    {
        run.Skipped++;
        run.Actions.Add(new SyncAction
        {
            Action = "noop",
            TaskId = link.TaskId,
            RemoteId = link.RemoteId,
            Title = task.Title,
            Reason = "export is disabled by import mode",
        });
    }

    private void ApplyExportLocal(
        SyncRunContext run,
        int index,
        SyncLink link,
        RemoteItem item,
        FleetTask task,
        string fleetHash)
    {
        var column = SyncMapping.ColumnFor(run.Config, task.Status);
        var exportDraft = new RemoteDraft
        {
            Title = task.Title,
            Body = task.Body,
            Status = column.Length > 0 ? column : item.Status,
            Labels = item.Labels,
        };
        run.Actions.Add(new SyncAction
        {
            Action = "export_local",
            TaskId = link.TaskId,
            RemoteId = link.RemoteId,
            Title = task.Title,
            Reason = "local mapped fields changed",
        });
        run.Pushed++;
        if (run.DryRun)
        {
            return;
        }

        run.Provider.Update(run.Config, run.RemoteBoard, item, exportDraft);
        run.Links.Links[index] = link with
        {
            LastFleetHash = fleetHash,
            LastRemoteHash = SyncRules.RemoteHash(
                run.Config,
                item with { Title = exportDraft.Title, Status = exportDraft.Status }),
            RemoteUpdatedAt = item.UpdatedAt,
            RemoteColumn = exportDraft.Status,
            Status = "active",
            LastSyncedAt = run.Now,
        };
        store.SaveLinks(run.Links);
        store.AppendEvent(new SyncEvent
        {
            At = run.Now,
            Kind = "push",
            Provider = run.Provider.Name,
            Action = "export_local",
            TaskId = link.TaskId,
            RemoteId = link.RemoteId,
            Detail = task.Title,
        });
    }

    private sealed class SyncRunContext(
        FleetSyncConfig config,
        ISyncRemoteWriter provider,
        RemoteBoard remoteBoard,
        SyncLinkBook links,
        Dictionary<string, RemoteItem> itemsById,
        HashSet<string> importedRemoteIds,
        string now,
        bool dryRun,
        List<SyncAction> actions)
    {
        public FleetSyncConfig Config { get; } = config;
        public ISyncRemoteWriter Provider { get; } = provider;
        public RemoteBoard RemoteBoard { get; } = remoteBoard;
        public SyncLinkBook Links { get; } = links;
        public Dictionary<string, RemoteItem> ItemsById { get; } = itemsById;
        public HashSet<string> ImportedRemoteIds { get; } = importedRemoteIds;
        public string Now { get; } = now;
        public bool DryRun { get; } = dryRun;
        public List<SyncAction> Actions { get; } = actions;
        public int Imported { get; set; }
        public int Pushed { get; set; }
        public int Pulled { get; set; }
        public int Conflicts { get; set; }
        public int Skipped { get; set; }
    }

    public SyncStatus Disable()
    {
        using IDisposable guard = syncLock.Acquire();
        FleetSyncConfig config = SyncRules.Sanitize(store.LoadConfig());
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
        FleetSyncConfig config = SyncRules.Sanitize(store.LoadConfig());
        SyncLinkBook links = store.LoadLinks();
        SyncState state = store.LoadState();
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
        foreach (RemoteItem item in remote)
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
        var provider = NormalizeProvider(config.Provider);
        var mode = NormalizeMode(config.Mode);
        Dictionary<string, string> mapping = NormalizeMapping(config.Mapping);
        var conflictPolicy = NormalizeConflictPolicy(config.ConflictPolicy);
        return config with
        {
            Schema = 1,
            Provider = provider,
            Mode = mode,
            Mapping = mapping,
            ConflictPolicy = conflictPolicy,
        };
    }

    private static string NormalizeProvider(string? provider)
    {
        var value = string.IsNullOrWhiteSpace(provider)
            ? "github"
            : provider.Trim().ToLowerInvariant();
        if (value is not ("github" or "gitlab"))
        {
            throw new FleetException(
                $"unsupported kanban provider '{provider}'; expected github or gitlab",
                "sync_unsupported");
        }

        return value;
    }

    private static Dictionary<string, string> NormalizeMapping(IReadOnlyDictionary<string, string> source)
    {
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in source)
        {
            var key = pair.Key.Trim().ToLowerInvariant();
            if (key.Length > 0)
            {
                mapping[key] = pair.Value?.Trim() ?? string.Empty;
            }
        }

        foreach (KeyValuePair<string, string> pair in FleetSyncConfig.DefaultMapping())
        {
            if (!mapping.TryGetValue(pair.Key, out var value) || string.IsNullOrWhiteSpace(value))
            {
                mapping[pair.Key] = pair.Value;
            }
        }

        return mapping;
    }

    private static string NormalizeConflictPolicy(string? conflictPolicy)
    {
        var value = (conflictPolicy ?? string.Empty).Trim().ToLowerInvariant();
        if (value is "" or "skip")
        {
            return "skip";
        }

        if (value == "block")
        {
            return "block";
        }

        throw new FleetException(
            "conflict_policy must be skip or block",
            "invalid_params");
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
