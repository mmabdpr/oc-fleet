using System.Security.Cryptography;
using System.Text;

namespace OcFleet.Core;

/// <summary>
/// Opt-in, plan-first synchronization between the Fleet board and a remote
/// GitHub/GitLab board. Planning and status are read-only; only <see cref="Now"/>
/// mutates remote items, and only linked, mapped fields.
/// </summary>
public sealed class FleetSyncService
{
    private const string Actor = "fleet-sync";

    private readonly string _root;
    private readonly IKanbanProvider? _provider;
    private readonly FleetSyncStore _store;
    private readonly ISyncLock _lock;
    private readonly IBoardSource _boards;
    private FleetBoard? _board;

    public FleetSyncService(string root, IKanbanProvider? provider = null)
        : this(root, provider, (ISyncLock?)null)
    {
    }

    public FleetSyncService(string root, IKanbanProvider? provider, IBoardSource boards)
        : this(root, provider, null, boards)
    {
    }

    internal FleetSyncService(string root, IKanbanProvider? provider, ISyncLock? syncLock)
        : this(root, provider, syncLock, new SqliteBoardSource())
    {
    }

    internal FleetSyncService(
        string root,
        IKanbanProvider? provider,
        ISyncLock? syncLock,
        IBoardSource boards)
    {
        _root = root;
        _provider = provider;
        _store = new FleetSyncStore(root);
        _lock = syncLock ?? new StoreSyncLock(_store);
        _boards = boards;
    }

    /// <summary>
    /// Read-only plan. When <paramref name="proposal"/> is supplied it is used for
    /// discovery without being persisted, so a user can review a configuration
    /// before enabling it.
    /// </summary>
    public SyncPlan Plan(FleetSyncConfig? proposal = null)
    {
        var explicitPlan = proposal is not null;
        var config = Sanitize(proposal ?? _store.LoadConfig());
        var provider = ResolveProvider(config.Provider);
        if (!explicitPlan && !config.Enabled)
        {
            return new SyncPlan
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
            };
        }

        var board = provider.Discover(config);
        var actions = new List<SyncAction>();
        var warnings = new List<string>();
        if (!string.IsNullOrWhiteSpace(board.Error))
        {
            warnings.Add(board.Error);
        }

        if (!board.Exists)
        {
            warnings.Add("remote board is unavailable; no import or export is possible");
            return new SyncPlan
            {
                Provider = provider.Name,
                Board = board,
                Enabled = config.Enabled,
                Discovered = false,
                Mode = config.Mode,
                Actions = actions,
                Warnings = warnings,
                RequiresConfirmation = true,
            };
        }

        var remote = provider.Snapshot(config, board);
        var links = _store.LoadLinks();
        var providerLinks = links.Links
            .Where(link => SameProvider(link.Provider, provider.Name))
            .ToList();
        AddModeWarnings(config, remote, warnings);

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
            foreach (var task in ExportCandidates(linkedTaskIds))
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

        var itemsById = IndexRemote(remote);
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

            var task = TryTask(link.TaskId);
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
                actions.Add(Conflict(link, task, ConflictReason(config, "remote item is Done but Fleet has no merged delivery evidence")));
                continue;
            }

            var fleetHash = FleetHash(config, task);
            var remoteHash = RemoteHash(config, item);
            var hasBaseline = HasBaseline(link);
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
                actions.Add(Conflict(link, task, ConflictReason(config, "both Fleet and remote changed; no write")));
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
                    actions.Add(Conflict(link, task, ConflictReason(config, "remote changed while Fleet did not; no automatic pull")));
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

        _store.AppendEvent(new SyncEvent
        {
            At = FleetTime.UtcNow(),
            Kind = "plan",
            Provider = provider.Name,
            Detail = $"actions={actions.Count} remote={remote.Count} links={providerLinks.Count}",
        });

        return new SyncPlan
        {
            Provider = provider.Name,
            Board = board,
            Enabled = config.Enabled,
            Discovered = true,
            Mode = config.Mode,
            RemoteCount = remote.Count,
            LinkedCount = providerLinks.Count,
            Actions = actions,
            Warnings = warnings,
            RequiresConfirmation = true,
        };
    }

    public SyncStatus Enable(FleetSyncConfig config, bool confirmed)
    {
        if (!confirmed)
        {
            throw new FleetException(
                "sync enable requires explicit confirmation after reviewing sync_plan",
                "confirmation_required");
        }

        var normalized = Normalize(config) with { Enabled = true };
        using var guard = _lock.Acquire();
        _store.SaveConfig(normalized);
        _store.AppendEvent(new SyncEvent
        {
            At = FleetTime.UtcNow(),
            Kind = "enable",
            Provider = normalized.Provider,
            Action = "enable",
            Detail = $"mode={normalized.Mode}",
        });
        return Status();
    }

    public SyncStatus Status()
    {
        var config = Sanitize(_store.LoadConfig());
        var links = _store.LoadLinks();
        var state = _store.LoadState();
        var byStatus = links.Links
            .GroupBy(static link => string.IsNullOrWhiteSpace(link.Status) ? "active" : link.Status)
            .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.Ordinal);
        return new SyncStatus
        {
            ConfigExists = _store.HasConfig,
            Config = config,
            State = state,
            LinkCount = links.Links.Count,
            ByStatus = byStatus,
        };
    }

    /// <summary>One controlled reconciliation. Remote writes happen only here.</summary>
    public SyncRunResult Now(bool dryRun = false)
    {
        var config = _store.LoadConfig();
        if (!config.Enabled)
        {
            throw new FleetException(
                "sync is disabled; review sync_plan, then call sync_enable with confirmed=true",
                "sync_disabled");
        }

        using var guard = dryRun ? null : _lock.Acquire();
        config = Sanitize(_store.LoadConfig());
        if (!config.Enabled)
        {
            throw new FleetException("sync was disabled by another process", "sync_disabled");
        }

        var provider = ResolveProvider(config.Provider);
        var board = provider.Discover(config);
        if (!board.Exists)
        {
            throw new FleetException(
                board.Error ?? "remote board is unavailable",
                "sync_board_missing");
        }

        var remote = provider.Snapshot(config, board);
        var links = _store.LoadLinks();
        var state = _store.LoadState();
        var actions = new List<SyncAction>();
        var warnings = new List<string>();
        AddModeWarnings(config, remote, warnings);

        var now = FleetTime.UtcNow();
        var itemsById = IndexRemote(remote);
        var providerLinks = links.Links
            .Where(link => SameProvider(link.Provider, provider.Name))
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

                var task = Board().AddTask(new AddTaskRequest
                {
                    Title = item.Title,
                    Body = item.Body,
                    Acceptance = string.Empty,
                    Touches = [],
                    Size = TaskSize.S,
                    Risk = TaskRisk.Standard,
                    Priority = 50,
                    Ready = false,
                    Actor = Actor,
                });
                links.Links.Add(new SyncLink
                {
                    TaskId = task.Id,
                    Provider = provider.Name,
                    RemoteId = item.Id,
                    RemoteNumber = item.Number,
                    RemoteUrl = item.Url,
                    RemoteColumn = item.Status,
                    LastFleetHash = FleetHash(config, task),
                    LastRemoteHash = RemoteHash(config, item),
                    RemoteUpdatedAt = item.UpdatedAt,
                    Status = "active",
                    LastSyncedAt = now,
                });
                _store.SaveLinks(links);
                _store.AppendEvent(new SyncEvent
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
            foreach (var task in ExportCandidates(linkedTaskIds))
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

                var created = provider.Create(config, board, draft);
                links.Links.Add(new SyncLink
                {
                    TaskId = task.Id,
                    Provider = provider.Name,
                    RemoteId = created.Id,
                    RemoteNumber = created.Number,
                    RemoteUrl = created.Url,
                    RemoteColumn = created.Status,
                    LastFleetHash = FleetHash(config, task),
                    LastRemoteHash = RemoteHash(config, created),
                    RemoteUpdatedAt = created.UpdatedAt,
                    Status = "active",
                    LastSyncedAt = now,
                });
                linkedTaskIds.Add(task.Id);
                itemsById[created.Id] = created;
                _store.SaveLinks(links);
                _store.AppendEvent(new SyncEvent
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
            if (!SameProvider(link.Provider, provider.Name))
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
                    _store.AppendEvent(new SyncEvent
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

            var task = TryTask(link.TaskId);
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

            var fleetHash = FleetHash(config, task);
            var remoteHash = RemoteHash(config, item);
            var remoteDone = SyncMapping.IsDoneColumn(config, item.Status);
            var hasBaseline = HasBaseline(link);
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
                var conflictReason = ConflictReason(
                    config,
                    "remote item is Done but Fleet has no merged delivery evidence");
                actions.Add(Conflict(link, task, conflictReason));
                if (!dryRun)
                {
                    _store.AppendEvent(new SyncEvent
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
                var reason = ConflictReason(
                    config,
                    fleetChanged
                        ? "both Fleet and remote changed; no write"
                        : "remote changed while Fleet did not; no automatic pull");
                actions.Add(Conflict(link, task, reason));
                if (!dryRun)
                {
                    _store.AppendEvent(new SyncEvent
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
            var draft = new RemoteDraft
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

            provider.Update(config, board, item, draft);
            links.Links[index] = link with
            {
                LastFleetHash = fleetHash,
                LastRemoteHash = RemoteHash(config, item with { Title = draft.Title, Status = draft.Status }),
                RemoteUpdatedAt = item.UpdatedAt,
                RemoteColumn = draft.Status,
                Status = "active",
                LastSyncedAt = now,
            };
            _store.SaveLinks(links);
            _store.AppendEvent(new SyncEvent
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
            _store.SaveLinks(links);
            _store.SaveState(state with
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
        using var guard = _lock.Acquire();
        var config = Sanitize(_store.LoadConfig());
        _store.SaveConfig(config with { Enabled = false });
        _store.AppendEvent(new SyncEvent
        {
            At = FleetTime.UtcNow(),
            Kind = "disable",
            Provider = config.Provider,
            Action = "disable",
            Detail = "sync disabled by user",
        });
        return Status();
    }

    private static void AddModeWarnings(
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

    private IEnumerable<FleetTask> ExportCandidates(HashSet<string> linkedTaskIds) =>
        Board().ListTasks()
            .Where(task => !linkedTaskIds.Contains(task.Id)
                           && task.Status is not (TaskStatus.Done or TaskStatus.Cancelled))
            .OrderBy(static task => task.Priority)
            .ThenBy(static task => task.CreatedAt)
            .ThenBy(static task => task.Id, StringComparer.Ordinal);

    private static bool IsBlockPolicy(FleetSyncConfig config) =>
        string.Equals(config.ConflictPolicy?.Trim(), "block", StringComparison.OrdinalIgnoreCase);

    private static string ConflictReason(FleetSyncConfig config, string reason) =>
        IsBlockPolicy(config)
            ? $"{reason}; conflict_policy=block"
            : $"{reason}; conflict_policy=skip";

    private void ApplyConflictPolicy(FleetSyncConfig config, FleetTask task, string reason)
    {
        if (!IsBlockPolicy(config) || task.Status is TaskStatus.Done or TaskStatus.Cancelled or TaskStatus.Blocked)
        {
            return;
        }

        _ = Board().BlockTask(task.Id, $"sync conflict: {reason}", Actor);
    }

    private static SyncAction Conflict(SyncLink link, FleetTask task, string reason) => new()
    {
        Action = "conflict",
        TaskId = link.TaskId,
        RemoteId = link.RemoteId,
        Title = task.Title,
        Reason = reason,
    };

    private static Dictionary<string, RemoteItem> IndexRemote(IReadOnlyList<RemoteItem> remote)
    {
        var result = new Dictionary<string, RemoteItem>(StringComparer.Ordinal);
        foreach (var item in remote)
        {
            result.TryAdd(item.Id, item);
        }

        return result;
    }

    private static bool HasBaseline(SyncLink link) =>
        !string.IsNullOrWhiteSpace(link.LastFleetHash)
        && !string.IsNullOrWhiteSpace(link.LastRemoteHash);

    private static bool SameProvider(string? linkProvider, string provider) =>
        string.Equals(linkProvider, provider, StringComparison.OrdinalIgnoreCase);

    private static string FleetHash(FleetSyncConfig config, FleetTask task) =>
        Hash(task.Title, SyncMapping.ColumnFor(config, task.Status));

    private static string RemoteHash(FleetSyncConfig config, RemoteItem item) =>
        Hash(
            item.Title,
            string.IsNullOrWhiteSpace(item.Status)
                ? SyncMapping.DefaultColumn(config)
                : item.Status);

    private static string Hash(string title, string column)
    {
        var text = $"{title.Trim()}\u001f{SyncMapping.Normalize(column)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private FleetTask? TryTask(string taskId)
    {
        try
        {
            return Board().GetTask(taskId);
        }
        catch (FleetException exception) when (exception.Code == "unknown_task")
        {
            return null;
        }
    }

    private FleetBoard Board() =>
        _board ??= _boards.Open(_root);

    private IKanbanProvider ResolveProvider(string provider) =>
        _provider ?? KanbanProviders.Create(_root, provider);

    private static FleetSyncConfig Sanitize(FleetSyncConfig config) => config with
    {
        Board = config.Board ?? new SyncBoardRef(),
        Mapping = config.Mapping is { Count: > 0 }
            ? config.Mapping
            : FleetSyncConfig.DefaultMapping(),
    };

    private static FleetSyncConfig Normalize(FleetSyncConfig config)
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
