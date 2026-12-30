using System.Data;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace OcFleet.Core;

public sealed partial class FleetBoard
{
    private readonly IBoardStore _store;
    private readonly IClock _clock;
    private FleetConfig _config;
    private readonly IGit _git;
    private readonly IAttachmentFileReader _attachmentReader;
    private readonly IAttachmentFileWriter _attachmentWriter;
    private readonly IFleetFileSystem _fileSystem;
    private readonly IVmReceiptPin _receiptPin;
    private readonly IReceiptPreflightQuery _receiptPreflight;
    private readonly DeliveryQueryHandler _deliveryQueries;
    private readonly DeliveryStateCommandHandler _deliveryStateCommands;
    private CapacitySnapshot? _capacitySnapshot;
    private DateTimeOffset _capacitySnapshotAt;
    private bool? _hasRemote;

    internal FleetBoard(
        string root,
        IBoardStore store,
        IClock clock,
        FleetConfig config,
        IAttachmentFileStore attachments,
        IDeliveryProcess deliveryProcess,
        IProcessRunner processes,
        DeliveryQueryHandler deliveryQueries,
        DeliveryStateCommandHandler deliveryStateCommands,
        IGit git,
        IFleetFileSystem fileSystem,
        IVmReceiptPin? receiptPin = null,
        IReceiptPreflightQuery? receiptPreflight = null)
        : this(
            root,
            store,
            clock,
            config,
            attachments,
            attachments,
            deliveryProcess,
            processes,
            deliveryQueries,
            deliveryStateCommands,
            git,
            fileSystem,
            receiptPin ?? new AbsentVmReceiptPin(),
            receiptPreflight ?? new SqliteReceiptPreflightQuery(store.DatabasePath))
    {
    }

    private FleetBoard(
        string root,
        IBoardStore store,
        IClock clock,
        FleetConfig config,
        IAttachmentFileReader attachmentReader,
        IAttachmentFileWriter attachmentWriter,
        IDeliveryProcess deliveryProcess,
        IProcessRunner processes,
        DeliveryQueryHandler deliveryQueries,
        DeliveryStateCommandHandler deliveryStateCommands,
        IGit git,
        IFleetFileSystem fileSystem,
        IVmReceiptPin receiptPin,
        IReceiptPreflightQuery receiptPreflight)
    {
        _receiptPin = receiptPin;
        _receiptPreflight = receiptPreflight;
        Root = root;
        _store = store;
        _clock = clock;
        _config = config;
        _git = git;
        _attachmentReader = attachmentReader;
        _attachmentWriter = attachmentWriter;
        _deliveryProcess = deliveryProcess;
        _processes = processes;
        _deliveryQueries = deliveryQueries;
        _deliveryStateCommands = deliveryStateCommands;
        _fileSystem = fileSystem;
        _readConfig = path => ReadConfigFile(path, fileSystem);
    }

    public string Root { get; }
    public FleetConfig Config => _config;

    /// <summary>
    /// Replaces the board policy with a newly accepted config without reopening
    /// the store. Policy only: no board state is read or written.
    /// </summary>
    public void BindConfig(FleetConfig config) => _config = config;
    public string DatabasePath => _store.DatabasePath;
    public bool HasRemote => _hasRemote ??=
        !string.IsNullOrWhiteSpace(_git.Out(Root, ["remote", "get-url", "origin"]));

    private CapacitySnapshot DetectCapacity()
    {
        DateTimeOffset now = _clock.UtcNow;
        if (_capacitySnapshot is null || now - _capacitySnapshotAt > TimeSpan.FromSeconds(30))
        {
            _capacitySnapshot = CapacitySnapshot.Detect(Root, _git, _fileSystem, _clock);
            _capacitySnapshotAt = now;
        }

        return _capacitySnapshot;
    }

    private string MinutesFromNow(int minutes) => FleetTime.Format(_clock.UtcNow.AddMinutes(minutes));

    public FleetTask AddTask(AddTaskRequest request)
    {
        var title = request.Title.Trim();
        if (title.Length == 0)
        {
            throw new FleetException("task title is required", "invalid_task");
        }

        using FleetDbContext check = _store.Create();
        ValidateTaskReferences(check, request);
        (int ReviewCount, bool VerifyRequired) defaults = RiskDefaults(request.Risk);
        var reviewCount = ResolveReviewCount(request.ReviewCount, defaults.ReviewCount);
        var verifyRequired = request.VerifyRequired ?? defaults.VerifyRequired;
        var iteration = request.Iteration
                        ?? int.Parse(check.GetMeta("current_iteration", "1")!, CultureInfo.InvariantCulture);
        IReadOnlyList<string> touches = FleetValues.NormalizeTouches(request.Touches);
        IReadOnlyList<string> tags = FleetValues.NormalizeTags(request.Tags ?? []);
        TaskStatus status = request.Ready ? TaskStatus.Ready : TaskStatus.Backlog;
        if (request.Ready)
        {
            ValidateReady(request.Acceptance, request.Size);
        }

        var now = FleetTime.Format(_clock.UtcNow);
        var priority = PriorityScale.Clamp(request.Priority);
        var taskId = WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var id = InsertTask(database, request, title, status, priority, reviewCount, verifyRequired, iteration, touches, tags, now);
            database.SaveChanges();
            transaction.Commit();
            return id;
        });

        return GetTask(taskId);
    }

    private void ValidateTaskReferences(FleetDbContext check, AddTaskRequest request)
    {
        if (request.ParentId is not null)
        {
            _ = GetTask(check, _clock, request.ParentId);
        }

        foreach (var dependency in request.DependsOn ?? [])
        {
            _ = GetTask(check, _clock, dependency);
        }
    }

    private static int ResolveReviewCount(int? requested, int fallback) =>
        requested is null or < 0 ? fallback : Math.Clamp(requested.Value, 0, 2);

    private static string ResolveTaskTitle(string? requested, string current)
    {
        var title = requested?.Trim() ?? current;
        if (requested is not null && string.IsNullOrWhiteSpace(title))
        {
            throw new FleetException("task title is required", "invalid_params");
        }

        return title;
    }

    private string InsertTask(
        FleetDbContext database,
        AddTaskRequest request,
        string title,
        TaskStatus status,
        int priority,
        int reviewCount,
        bool verifyRequired,
        int iteration,
        IReadOnlyList<string> touches,
        IReadOnlyList<string> tags,
        string now)
    {
        var next = int.Parse(
            database.GetMeta("next_task", "1")!,
            CultureInfo.InvariantCulture);
        var id = $"T-{next:0000}";
        database.SetMeta("next_task", (next + 1).ToString(CultureInfo.InvariantCulture));
        RescaleActivePriorities(database, id, priority);
        database.Tasks.Add(new TaskEntity
        {
            Id = id,
            Title = title,
            Body = request.Body,
            Status = status,
            Priority = priority,
            Size = request.Size,
            Risk = request.Risk,
            ReviewCount = reviewCount,
            VerifyRequired = verifyRequired,
            Iteration = iteration,
            Acceptance = request.Acceptance.Trim(),
            TouchesJson = FleetMapping.SerializeTouches(touches),
            TagsJson = FleetMapping.SerializeTags(tags),
            ParentId = request.ParentId,
            CreatedAt = now,
            UpdatedAt = now,
        });
        foreach (var dependency in request.DependsOn ?? [])
        {
            database.Dependencies.Add(new DependencyEntity { TaskId = id, DependsOn = dependency });
        }

        database.LogEvent(_clock,
            id,
            "added",
            request.Actor,
            new
            {
                title,
                size = request.Size.ToDb(),
                risk = request.Risk.ToDb(),
                status = status.ToDb(),
                touches,
                tags,
            });
        return id;
    }

    public FleetTask UpdateTask(string taskId, UpdateTaskRequest request)
    {
        // Validate before any write transaction so a bad tag mutates nothing.
        IReadOnlyList<string>? newTags = request.Tags is null ? null : FleetValues.NormalizeTags(request.Tags);
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            if (ApplyTaskUpdate(database, taskId, request, newTags))
            {
                database.SaveChanges();
                transaction.Commit();
                return true;
            }

            return false;
        });

        return GetTask(taskId);
    }

    private bool ApplyTaskUpdate(
        FleetDbContext database,
        string taskId,
        UpdateTaskRequest request,
        IReadOnlyList<string>? newTags)
    {
        TaskEntity task = RequireTask(database, taskId);
        TaskChange change = ReadTaskChange(task, request);
        Dictionary<string, object?> fields = BuildTaskFields(change, request, newTags);
        if (fields.Count == 0)
        {
            return false;
        }

        var stamp = FleetTime.Format(_clock.UtcNow);
        fields["updated_at"] = stamp;
        AssignTask(task, change, newTags, stamp);
        if (request.Priority is not null
            && PriorityScale.IsHighPriority(change.Priority)
            && change.Priority > change.PreviousPriority
            && task.Status is not (TaskStatus.Done or TaskStatus.Cancelled))
        {
            RescaleActivePriorities(database, taskId, change.Priority);
        }

        database.LogEvent(_clock, taskId, "updated", request.Actor, new { fields });
        return true;
    }

    private static TaskChange ReadTaskChange(TaskEntity task, UpdateTaskRequest request)
    {
        var title = ResolveTaskTitle(request.Title, task.Title);
        var acceptance = request.Acceptance?.Trim() ?? task.Acceptance;
        IReadOnlyList<string> touches = request.Touches is null
            ? FleetMapping.ParseTouches(task.TouchesJson)
            : FleetValues.NormalizeTouches(request.Touches);
        TaskSize size = request.Size ?? task.Size;
        TaskRisk risk = request.Risk ?? task.Risk;
        var previousPriority = PriorityScale.Clamp(task.Priority);
        var priority = request.Priority is null
            ? task.Priority
            : PriorityScale.Clamp(request.Priority.Value);
        var iteration = request.Iteration ?? task.Iteration;
        var body = request.Body ?? task.Body;
        var reviewCount = ResolveReviewCount(request.ReviewCount, task.ReviewCount);
        var verifyRequired = request.VerifyRequired ?? task.VerifyRequired;
        return new TaskChange
        {
            Title = title,
            Acceptance = acceptance,
            Touches = touches,
            Size = size,
            Risk = risk,
            PreviousPriority = previousPriority,
            Priority = priority,
            Iteration = iteration,
            Body = body,
            ReviewCount = reviewCount,
            VerifyRequired = verifyRequired,
        };
    }

    private static Dictionary<string, object?> BuildTaskFields(
        TaskChange change,
        UpdateTaskRequest request,
        IReadOnlyList<string>? newTags)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        AddIfPresent(fields, "title", request.Title is not null, change.Title);
        AddIfPresent(fields, "acceptance", request.Acceptance is not null, change.Acceptance);
        AddIfPresent(fields, "touches", request.Touches is not null, change.Touches);
        AddIfPresent(fields, "tags", newTags is not null, newTags);
        AddIfPresent(fields, "size", request.Size is not null, change.Size.ToDb());
        if (request.Risk is not null)
        {
            fields["risk"] = change.Risk.ToDb();
            if (request.ReviewCount is null && request.VerifyRequired is null)
            {
                (int ReviewCount, bool VerifyRequired) defaults = RiskDefaults(change.Risk);
                change.ReviewCount = defaults.ReviewCount;
                change.VerifyRequired = defaults.VerifyRequired;
            }
        }

        AddIfPresent(fields, "priority", request.Priority is not null, change.Priority);
        AddIfPresent(fields, "iteration", request.Iteration is not null, change.Iteration);
        AddIfPresent(fields, "review_count", request.ReviewCount is not null, change.ReviewCount);
        AddIfPresent(fields, "verify_required", request.VerifyRequired is not null, change.VerifyRequired);
        AddIfPresent(fields, "body", request.Body is not null, change.Body);
        return fields;
    }

    private static void AddIfPresent(
        Dictionary<string, object?> fields,
        string key,
        bool present,
        object? value)
    {
        if (present)
        {
            fields[key] = value;
        }
    }

    private static void AssignTask(
        TaskEntity task,
        TaskChange change,
        IReadOnlyList<string>? newTags,
        string stamp)
    {
        task.Title = change.Title;
        task.Acceptance = change.Acceptance;
        task.TouchesJson = FleetMapping.SerializeTouches(change.Touches);
        if (newTags is not null)
        {
            task.TagsJson = FleetMapping.SerializeTags(newTags);
        }

        task.Size = change.Size;
        task.Risk = change.Risk;
        task.Priority = change.Priority;
        task.Iteration = change.Iteration;
        task.ReviewCount = change.ReviewCount;
        task.VerifyRequired = change.VerifyRequired;
        task.Body = change.Body;
        task.UpdatedAt = stamp;
    }

    public FleetTask Refine(
        string taskId,
        bool ready = true,
        string actor = "fleetctl",
        UpdateTaskRequest? changes = null)
    {
        FleetTask task = UpdateTask(taskId, changes ?? new UpdateTaskRequest { Actor = actor });
        if (!ready)
        {
            return task;
        }

        ValidateReady(task.Acceptance, task.Size);
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            TaskEntity entity = RequireTask(database, taskId);
            if (entity.Status == TaskStatus.Backlog)
            {
                entity.Status = TaskStatus.Ready;
                entity.UpdatedAt = FleetTime.Format(_clock.UtcNow);
            }

            database.LogEvent(_clock, taskId, "refined", actor);
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask AddDependency(string taskId, string dependsOn, string actor = "fleetctl")
    {
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            ValidateDependency(database, taskId, dependsOn);
            var exists = database.Dependencies.Any(
                dependency => dependency.TaskId == taskId && dependency.DependsOn == dependsOn);
            if (!exists)
            {
                database.Dependencies.Add(new DependencyEntity { TaskId = taskId, DependsOn = dependsOn });
            }

            database.LogEvent(_clock, taskId, "dependency_added", actor, new { depends_on = dependsOn });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
        return GetTask(taskId);
    }

    public FleetTask GetTask(string taskId, bool includeReviews = false, bool includeAttachments = false)
    {
        using FleetDbContext database = _store.Create();
        FleetTask task = GetTask(database, _clock, taskId, includeReviews);
        ArchiveRecord? archived = new FleetArchives(Root, _clock, _fileSystem).Find(taskId);
        DeliveryRecord? delivery = DeliveryQueries.Status(taskId).Delivery;
        var canFinish = CanFinishTask(task, delivery);
        FleetTask result = task with
        {
            Delivery = delivery,
            SyncReference = LoadSyncReference(taskId),
            CanFinish = canFinish,
            ArchivedAt = archived?.ArchivedAt,
        };

        if (!includeAttachments)
        {
            return result;
        }

        IReadOnlyList<FleetAttachment> attachments = ListAttachments(taskId);
        return result with
        {
            Attachments = attachments,
            AttachmentCount = attachments.Count,
        };
    }

    /// <summary>
    /// The single finish-readiness predicate shared by task detail, task lists,
    /// and the finish command. A remote-backed task may finish only when its
    /// delivery merged or its branch carries no commits ahead of the delivery
    /// base. <see cref="NoDiffBase"/> is the one no-diff proof.
    /// </summary>
    private bool CanFinishTask(FleetTask task, DeliveryRecord? delivery) =>
        task.CanFinish
        && (!HasRemote || delivery?.Merged == true || NoDiffBase(task, delivery, out _) is not null);

    private string? LoadSyncReference(string taskId)
    {
        try
        {
            return new FleetSyncStore(Root, _clock, _fileSystem).Reference(taskId);
        }
        catch (FleetException exception)
            when (exception.Code is "invalid_sync" or "sync_io")
        {
            // Board sync is auxiliary metadata. A corrupt links file must not
            // make core board reads or lifecycle operations unavailable.
            return null;
        }
    }

    public IReadOnlyList<FleetTask> ListTasks(
        TaskStatus? status = null,
        bool readyOnly = false,
        int? limit = null,
        bool includeArchived = false,
        int? offset = null,
        string? tag = null)
    {
        var normalizedTag = tag is null ? null : FleetValues.NormalizeTag(tag);
        using FleetDbContext database = _store.Create();
        IReadOnlyList<FleetTask> tasks = HydrateFinishReadiness(ListTasks(
            database,
            _clock,
            status,
            readyOnly,
            limit,
            includeArchived ? null : ArchivedIds(),
            offset,
            normalizedTag));
        if (!includeArchived || tasks.Count == 0)
        {
            return tasks;
        }

        var archives = new FleetArchives(Root, _clock, _fileSystem);
        return tasks
            .Select(task => archives.Find(task.Id) is { } record
                ? task with { ArchivedAt = record.ArchivedAt }
                : task)
            .ToArray();
    }

    /// <summary>
    /// Re-applies the finish-readiness predicate to list results so list and
    /// detail reads agree about remote deliveries and no-diff branches.
    /// </summary>
    private IReadOnlyList<FleetTask> HydrateFinishReadiness(IReadOnlyList<FleetTask> tasks)
    {
        if (!HasRemote)
        {
            return tasks;
        }

        var deliveries = DeliveryQueries.List().Deliveries
            .GroupBy(static delivery => delivery.TaskId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
        return tasks
            .Select(task => task with
            {
                CanFinish = CanFinishTask(task, deliveries.GetValueOrDefault(task.Id)),
            })
            .ToArray();
    }

    public BoardStatus StatusSummary()
    {
        using FleetDbContext database = _store.Create();
        List<StatusRow> rows = LoadStatusRows(database);
        StatusCounts counts = BuildCounts(rows);
        StatusRowSets sets = SelectStatusRows(rows);
        StatusRow[] doing = sets.Doing;
        StatusRow[] review = sets.Review;
        StatusRow[] doneUnintegrated = sets.DoneUnintegrated;
        StatusRow[] blocked = sets.Blocked;
        StatusRow[] readyRows = sets.Ready;
        StatusRow[] backlogRows = sets.Backlog;

        var readyIds = readyRows.Select(static row => row.Id).ToArray();
        var backlogIds = backlogRows
            .Where(static row => !string.IsNullOrWhiteSpace(row.Acceptance))
            .Select(static row => row.Id)
            .ToArray();
        var trackedIds = readyIds.Concat(backlogIds).ToArray();
        DependencyState dependencyState = ReadDependencyState(database, trackedIds);
        Dictionary<string, IReadOnlyList<string>> deps = dependencyState.Deps;
        Dictionary<string, bool> depsDone = dependencyState.DepsDone;

        StatusReviewData reviewData = ReadStatusReviewData(database, review);
        Dictionary<string, StatusReviewRow[]> reviewsByTask = reviewData.ReviewsByTask;
        Dictionary<string, string?[]> verifiedByTask = reviewData.VerifiedByTask;

        ActiveWork[] active = doing
            .Select(static row => new ActiveWork(
                row.Id,
                row.Size,
                FleetMapping.ParseTouches(row.TouchesJson)))
            .ToArray();
        CapacityPlan capacity = FleetCapacity.Plan(
            _config,
            DetectCapacity(),
            active.Select(static task => task.Size));

        Dictionary<string, QuotaWait> waits = ReadQuotaWaitByTask(
            database,
            readyRows.Concat(review).ToDictionary(
                static row => row.Id,
                static row => row.Status,
                StringComparer.Ordinal));
        QuotaWaitingTask[] quotaWaiting = BuildQuotaWaiting(readyRows.Concat(review), waits);
        (List<ReadyTask> ready, HashSet<string> claimableIds, List<string> readyBlockers) = BuildReady(
            readyRows,
            deps,
            depsDone,
            waits,
            active,
            capacity);

        var actionableBacklog = CountActionableBacklog(backlogRows, depsDone, active, capacity);
        List<ReviewPendingTask> reviewsPending = BuildReviewsPending(review, reviewsByTask, verifiedByTask);

        var expired = ReadExpiredLeases(doing);

        var deliveries = DeliveryQueries.List().Deliveries
            .GroupBy(static delivery => delivery.TaskId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
        DeliveryPendingTask[] deliveryPending = review
            .Select(row => new { Row = row, Delivery = deliveries.GetValueOrDefault(row.Id) })
            .Where(static item => item.Delivery is { Merged: false, PullRequestNumber: not null })
            .Select(static item => new DeliveryPendingTask
            {
                Id = item.Row.Id,
                Title = item.Row.Title,
                Url = item.Delivery!.Url,
                BaseBranch = item.Delivery.BaseBranch,
                StackParentId = item.Delivery.StackParentId,
                StackOrder = item.Delivery.StackOrder,
                ChecksState = item.Delivery.ChecksState,
                ChecksTotal = item.Delivery.ChecksTotal,
                ChecksPassing = item.Delivery.ChecksPassing,
                ChecksFailing = item.Delivery.ChecksFailing,
                ChecksPending = item.Delivery.ChecksPending,
                ReviewState = item.Delivery.ReviewState,
                Approvals = item.Delivery.Approvals,
                ChangesRequested = item.Delivery.ChangesRequested,
                Mergeable = item.Delivery.Mergeable,
                MergeState = item.Delivery.MergeState,
            })
            .ToArray();

        var backlogNeedingRefinement = CountBacklogNeedingRefinement(rows);
        (var stalled, var stallReason) = BuildStallReason(
            readyRows.Length,
            actionableBacklog,
            claimableIds.Count,
            readyBlockers);
        List<string> reasons = BuildReasons(
            reviewsPending,
            deliveryPending,
            doneUnintegrated,
            claimableIds,
            actionableBacklog,
            backlogNeedingRefinement,
            doing.Length,
            capacity,
            expired);

        DateTimeOffset leaseNow = _clock.UtcNow;
        Dictionary<string, string> tddByTask = ReadTddPhaseByTask(database, doing.Select(static row => row.Id).ToArray());
        return new BoardStatus
        {
            Root = Root,
            Counts = counts,
            Wip = new WipStatus
            {
                Doing = doing.Length,
                Max = capacity.MaxTasks,
                Review = review.Length,
                Load = capacity.Load,
                MaxLoad = capacity.MaxLoad,
                Mode = capacity.Mode,
            },
            Capacity = capacity.ToStatus(),
            NeedsTick = reasons.Count > 0,
            ActionableBacklog = actionableBacklog,
            Stalled = stalled,
            StallReason = stallReason,
            Reasons = reasons,
            InFlight = doing.Select(row => new InFlightTask
            {
                Id = row.Id,
                Title = row.Title,
                Size = row.Size,
                Owner = row.Owner,
                OwnerSession = row.OwnerSession,
                LeaseUntil = row.LeaseUntil,
                LeaseExpired = IsLeaseExpired(row.LeaseUntil, leaseNow),
                Worktree = row.Worktree,
                Attempts = row.Attempts,
                TddPhase = tddByTask.GetValueOrDefault(row.Id, TddRules.NoPhase),
            }).ToArray(),
            ReviewsPending = reviewsPending.ToArray(),
            QuotaWaiting = quotaWaiting,
            DeliveryPending = deliveryPending,
            Ready = ready.ToArray(),
            ClaimableReady = readyRows
                .Where(row => claimableIds.Contains(row.Id))
                .Select(static row => row.Id)
                .ToArray(),
            RequiredClaims = ClaimRules.RequiredClaims(claimableIds.Count, capacity, doing.Length),
            Blocked = blocked.Select(static row => new BlockedTask
            {
                Id = row.Id,
                Title = row.Title,
                Reason = row.BlockedReason,
            }).ToArray(),
            DoneUnintegrated = doneUnintegrated.Select(static row => new DoneTask
            {
                Id = row.Id,
                Title = row.Title,
                HeadSha = row.HeadSha,
            }).ToArray(),
            ExpiredLeases = expired,
            GeneratedAt = FleetTime.Format(_clock.UtcNow),
        };
    }

    private List<StatusRow> LoadStatusRows(FleetDbContext database)
    {
        var rows = database.Tasks
            .AsNoTracking()
            .Select(task => new StatusRow
            {
                Id = task.Id,
                Title = task.Title,
                Status = task.Status,
                Acceptance = task.Acceptance,
                Priority = task.Priority,
                Size = task.Size,
                Risk = task.Risk,
                ReviewCount = task.ReviewCount,
                VerifyRequired = task.VerifyRequired,
                TouchesJson = task.TouchesJson,
                TagsJson = task.TagsJson,
                Owner = task.Owner,
                OwnerSession = task.OwnerSession,
                LeaseUntil = task.LeaseUntil,
                Worktree = task.Worktree,
                HeadSha = task.HeadSha,
                Attempts = task.Attempts,
                BlockedReason = task.BlockedReason,
                IntegratedAt = task.IntegratedAt,
                CreatedAt = task.CreatedAt,
                CompletedAt = task.CompletedAt,
            })
            .ToList();

        IReadOnlySet<string> archived = ArchivedIds();
        if (archived.Count > 0)
        {
            rows = rows.Where(row => !archived.Contains(row.Id)).ToList();
        }

        return rows;
    }

    private static StatusCounts BuildCounts(List<StatusRow> rows) => new()
    {
        Backlog = rows.Count(static row => row.Status == TaskStatus.Backlog),
        Ready = rows.Count(static row => row.Status == TaskStatus.Ready),
        Doing = rows.Count(static row => row.Status == TaskStatus.Doing),
        Review = rows.Count(static row => row.Status == TaskStatus.Review),
        Done = rows.Count(static row => row.Status == TaskStatus.Done),
        Blocked = rows.Count(static row => row.Status == TaskStatus.Blocked),
        Cancelled = rows.Count(static row => row.Status == TaskStatus.Cancelled),
    };

    private static StatusRowSets SelectStatusRows(List<StatusRow> rows)
    {
        StatusRow[] doing = rows
            .Where(static row => row.Status == TaskStatus.Doing)
            .OrderByDescending(static row => row.Priority)
            .ThenBy(static row => row.CreatedAt, StringComparer.Ordinal)
            .ThenBy(static row => row.Id, StringComparer.Ordinal)
            .ToArray();
        StatusRow[] review = rows
            .Where(static row => row.Status == TaskStatus.Review)
            .OrderByDescending(static row => row.Priority)
            .ThenBy(static row => row.CreatedAt, StringComparer.Ordinal)
            .ThenBy(static row => row.Id, StringComparer.Ordinal)
            .ToArray();
        StatusRow[] doneUnintegrated = rows
            .Where(static row => row.Status == TaskStatus.Done && row.IntegratedAt is null)
            .OrderBy(static row => row.CompletedAt, StringComparer.Ordinal)
            .ToArray();
        StatusRow[] blocked = rows
            .Where(static row => row.Status == TaskStatus.Blocked)
            .OrderByDescending(static row => row.Priority)
            .ThenBy(static row => row.CreatedAt, StringComparer.Ordinal)
            .ThenBy(static row => row.Id, StringComparer.Ordinal)
            .ToArray();
        StatusRow[] readyRows = rows
            .Where(static row => row.Status == TaskStatus.Ready)
            .OrderByDescending(static row => row.Priority)
            .ThenBy(static row => row.CreatedAt, StringComparer.Ordinal)
            .ThenBy(static row => row.Id, StringComparer.Ordinal)
            .ToArray();
        StatusRow[] backlogRows = rows
            .Where(static row => row.Status == TaskStatus.Backlog)
            .OrderByDescending(static row => row.Priority)
            .ThenBy(static row => row.CreatedAt, StringComparer.Ordinal)
            .ThenBy(static row => row.Id, StringComparer.Ordinal)
            .ToArray();
        return new StatusRowSets(doing, review, doneUnintegrated, blocked, readyRows, backlogRows);
    }

    private static DependencyState ReadDependencyState(FleetDbContext database, string[] trackedIds)
    {
        Dictionary<string, IReadOnlyList<string>> deps = trackedIds.Length == 0
            ? [with(StringComparer.Ordinal)]
            : database.Dependencies
                .AsNoTracking()
                .Where(dependency => trackedIds.Contains(dependency.TaskId))
                .OrderBy(dependency => dependency.DependsOn)
                .Select(dependency => new { dependency.TaskId, dependency.DependsOn })
                .AsEnumerable()
                .GroupBy(static dependency => dependency.TaskId, StringComparer.Ordinal)
                .ToDictionary(
                    static group => group.Key,
                    static group => (IReadOnlyList<string>)group.Select(static dependency => dependency.DependsOn).ToArray(),
                    StringComparer.Ordinal);

        var allDepIds = deps.Values
            .SelectMany(static values => values)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Dictionary<string, TaskStatus> depStatuses = allDepIds.Length == 0
            ? [with(StringComparer.Ordinal)]
            : ReadDependencyStatuses(database, allDepIds);
        var depsDone = new Dictionary<string, bool>(trackedIds.Length, StringComparer.Ordinal);
        foreach (var id in trackedIds)
        {
            IReadOnlyList<string>? values = deps.GetValueOrDefault(id);
            depsDone[id] = values is null || DependenciesSatisfied(values, depStatuses);
        }

        return new DependencyState(deps, depsDone);
    }

    private static StatusReviewData ReadStatusReviewData(FleetDbContext database, StatusRow[] review)
    {
        var reviewIds = review.Select(static row => row.Id).ToArray();
        StatusReviewRow[] reviewRows = reviewIds.Length == 0
            ? []
            : database.Reviews
                .AsNoTracking()
                .Where(item => reviewIds.Contains(item.TaskId))
                .OrderBy(item => item.Id)
                .Select(item => new StatusReviewRow(item.TaskId, item.ModelFamily, item.Verdict, item.HeadSha))
                .ToArray();
        var reviewsByTask = reviewRows
            .GroupBy(static row => row.TaskId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.ToArray(), StringComparer.Ordinal);
        StatusVerificationRow[] verificationRows = reviewIds.Length == 0
            ? []
            : database.Verifications
                .AsNoTracking()
                .Where(item => reviewIds.Contains(item.TaskId))
                .Select(item => new StatusVerificationRow(item.TaskId, item.Status, item.HeadSha))
                .ToArray();
        var verifiedByTask = verificationRows
            .Where(static row => row.Status == VerificationStatus.Pass)
            .GroupBy(static row => row.TaskId, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.Select(static row => row.HeadSha).ToArray(),
                StringComparer.Ordinal);
        return new StatusReviewData(reviewsByTask, verifiedByTask);
    }

    private static QuotaWaitingTask[] BuildQuotaWaiting(
        IEnumerable<StatusRow> rows,
        Dictionary<string, QuotaWait> waits) =>
        rows.Where(row => waits.ContainsKey(row.Id))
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

    private (List<ReadyTask> Ready, HashSet<string> ClaimableIds, List<string> ReadyBlockers) BuildReady(
        StatusRow[] readyRows,
        Dictionary<string, IReadOnlyList<string>> deps,
        Dictionary<string, bool> depsDone,
        Dictionary<string, QuotaWait> waits,
        ActiveWork[] active,
        CapacityPlan capacity)
    {
        var ready = new List<ReadyTask>(readyRows.Length);
        var claimableIds = new HashSet<string>(StringComparer.Ordinal);
        var readyBlockers = new List<string>();
        foreach (StatusRow row in readyRows)
        {
            var depsComplete = depsDone.GetValueOrDefault(row.Id);
            IReadOnlyList<string> touches = FleetMapping.ParseTouches(row.TouchesJson);
            var reason = ClaimReason(
                row.Id,
                row.Status,
                depsComplete,
                row.Attempts,
                row.Size,
                touches,
                active,
                capacity,
                _config.MaxAttempts,
                FleetMapping.ParseTags(row.TagsJson));
            if (reason is null && waits.ContainsKey(row.Id))
            {
                reason = "waiting for quota";
            }

            if (reason is null)
            {
                claimableIds.Add(row.Id);
            }
            else
            {
                readyBlockers.Add($"{row.Id}: {reason}");
            }

            if (!depsComplete)
            {
                continue;
            }

            ready.Add(new ReadyTask
            {
                Id = row.Id,
                Title = row.Title,
                Priority = row.Priority,
                Size = row.Size,
                Risk = row.Risk,
                Touches = touches,
                Deps = deps.GetValueOrDefault(row.Id) ?? [],
                Claimable = claimableIds.Contains(row.Id),
            });
        }

        return (ready, claimableIds, readyBlockers);
    }

    private int CountActionableBacklog(
        StatusRow[] backlogRows,
        Dictionary<string, bool> depsDone,
        ActiveWork[] active,
        CapacityPlan capacity) =>
        backlogRows.Count(
            row => BacklogPromotionReason(
                row.Id,
                row.Acceptance,
                row.Attempts,
                row.Size,
                row.Owner,
                depsDone.GetValueOrDefault(row.Id),
                FleetMapping.ParseTouches(row.TouchesJson),
                active,
                capacity,
                _config.MaxAttempts,
                FleetMapping.ParseTags(row.TagsJson)) is null);

    private static List<ReviewPendingTask> BuildReviewsPending(
        StatusRow[] review,
        Dictionary<string, StatusReviewRow[]> reviewsByTask,
        Dictionary<string, string?[]> verifiedByTask)
    {
        var reviewsPending = new List<ReviewPendingTask>();
        foreach (StatusRow row in review)
        {
            ReviewStats stats = ReviewStatsFor(reviewsByTask.GetValueOrDefault(row.Id) ?? [], row.HeadSha);
            var verified = IsVerified(row.Id, row.HeadSha, verifiedByTask);
            if (stats.Approvals < row.ReviewCount || (row.VerifyRequired && !verified))
            {
                reviewsPending.Add(new ReviewPendingTask
                {
                    Id = row.Id,
                    Title = row.Title,
                    Approvals = stats.Approvals,
                    Required = row.ReviewCount,
                    Verified = verified,
                    VerifyRequired = row.VerifyRequired,
                    HeadSha = row.HeadSha,
                });
            }
        }

        return reviewsPending;
    }

    private string[] ReadExpiredLeases(StatusRow[] doing) =>
        doing
            .Where(row => FleetTime.Parse(row.LeaseUntil) is { } lease && lease < _clock.UtcNow)
            .Select(static row => row.Id)
            .ToArray();

    private static int CountBacklogNeedingRefinement(List<StatusRow> rows) =>
        rows.Count(
            static row => row.Status == TaskStatus.Backlog && string.IsNullOrWhiteSpace(row.Acceptance));

    private static (bool Stalled, string? StallReason) BuildStallReason(
        int readyCount,
        int actionableBacklog,
        int claimableCount,
        List<string> readyBlockers)
    {
        var stalled = claimableCount == 0
                      && (readyCount > 0 || actionableBacklog > 0);
        if (!stalled)
        {
            return (false, null);
        }

        var parts = new List<string>();
        if (readyCount == 0)
        {
            parts.Add("no ready tasks");
        }
        else
        {
            parts.Add($"no ready task is claimable: {string.Join(", ", readyBlockers)}");
        }

        if (actionableBacklog > 0)
        {
            parts.Add($"{actionableBacklog} actionable backlog task(s) can be promoted");
        }

        return (true, string.Join("; ", parts));
    }

    private static List<string> BuildReasons(
        List<ReviewPendingTask> reviewsPending,
        DeliveryPendingTask[] deliveryPending,
        StatusRow[] doneUnintegrated,
        HashSet<string> claimableIds,
        int actionableBacklog,
        int backlogNeedingRefinement,
        int doingCount,
        CapacityPlan capacity,
        string[] expired)
    {
        var reasons = new List<string>();
        if (reviewsPending.Count > 0)
        {
            reasons.Add($"{reviewsPending.Count} task(s) awaiting review or verification");
        }

        if (deliveryPending.Length > 0)
        {
            reasons.Add($"{deliveryPending.Length} pull request(s) awaiting checks, review, or merge");
        }

        if (doneUnintegrated.Length > 0)
        {
            reasons.Add($"{doneUnintegrated.Length} finished task(s) awaiting integration");
        }

        if (claimableIds.Count > 0)
        {
            reasons.Add($"{claimableIds.Count} ready task(s)");
        }

        if (actionableBacklog > 0 && claimableIds.Count == 0)
        {
            reasons.Add($"{actionableBacklog} actionable backlog task(s)");
        }

        if (ShouldReportBacklogRefinement(
                backlogNeedingRefinement,
                claimableIds.Count,
                doingCount,
                capacity))
        {
            reasons.Add($"{backlogNeedingRefinement} backlog task(s) lack acceptance criteria");
        }

        if (expired.Length > 0)
        {
            reasons.Add($"{expired.Length} expired lease(s)");
        }

        return reasons;
    }

    private static bool IsLeaseExpired(string? leaseUntil, DateTimeOffset now) =>
        FleetTime.Parse(leaseUntil) is { } lease && lease < now;

    private static bool IsVerified(
        string taskId,
        string? headSha,
        Dictionary<string, string?[]> verifiedByTask) =>
        verifiedByTask.TryGetValue(taskId, out var heads)
        && heads is not null
        && Array.Exists(heads, head => MatchesHead(headSha, head));

    private static bool MatchesHead(string? expected, string? actual) =>
        expected is null || actual is null || expected == actual;

    public IReadOnlyList<BoardTask> BoardTasks()
    {
        using FleetDbContext database = _store.Create();
        var rows = database.Tasks
            .AsNoTracking()
            .OrderByDescending(task => task.Priority)
            .ThenBy(task => task.CreatedAt)
            .ThenBy(task => task.Id)
            .Select(task => new
            {
                task.Id,
                task.Title,
                task.Status,
                task.Size,
                task.Risk,
                task.Priority,
                task.ReviewCount,
                task.BlockedReason,
                task.LeaseUntil,
                task.IntegratedAt,
                task.HeadSha,
                task.Owner,
                task.CreatedAt,
                task.UpdatedAt,
                task.CompletedAt,
                task.TagsJson,
            })
            .ToList();
        IReadOnlySet<string> archived = ArchivedIds();
        if (archived.Count > 0)
        {
            rows = rows.Where(row => !archived.Contains(row.Id)).ToList();
        }

        if (rows.Count == 0)
        {
            return [];
        }

        var ids = rows.Select(static row => row.Id).ToArray();
        Dictionary<string, string> startedByTask = ReadStartedAtByTask(database, ids);
        Dictionary<string, QuotaWait> waitsByTask = ReadQuotaWaitByTask(
            database,
            rows.ToDictionary(static row => row.Id, static row => row.Status, StringComparer.Ordinal));
        var dependencies = database.Dependencies
            .AsNoTracking()
            .Where(dependency => ids.Contains(dependency.TaskId))
            .OrderBy(dependency => dependency.DependsOn)
            .Select(dependency => new { dependency.TaskId, dependency.DependsOn })
            .ToArray();
        var depsByTask = dependencies
            .GroupBy(static dependency => dependency.TaskId, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => (IReadOnlyList<string>)group.Select(static dependency => dependency.DependsOn).ToArray(),
                StringComparer.Ordinal);
        StatusReviewRow[] reviewRows = database.Reviews
            .AsNoTracking()
            .Where(review => ids.Contains(review.TaskId))
            .OrderBy(review => review.Id)
            .Select(review => new StatusReviewRow(review.TaskId, review.ModelFamily, review.Verdict, review.HeadSha))
            .ToArray();
        var reviewsByTask = reviewRows
            .GroupBy(static review => review.TaskId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.ToArray(), StringComparer.Ordinal);

        DateTimeOffset now = _clock.UtcNow;
        var deliveries = DeliveryQueries.List().Deliveries
            .GroupBy(static delivery => delivery.TaskId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
        var tasks = new BoardTask[rows.Count];
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            tasks[index] = new BoardTask(
                row.Id,
                row.Title,
                row.Status,
                row.Size,
                row.Risk,
                row.Priority,
                ReviewStatsFor(reviewsByTask.GetValueOrDefault(row.Id) ?? [], row.HeadSha).Approvals,
                row.ReviewCount,
                depsByTask.GetValueOrDefault(row.Id) ?? [],
                row.BlockedReason,
                FleetTime.Parse(row.LeaseUntil) is { } lease && lease < now,
                FleetTime.Parse(row.IntegratedAt),
                row.Owner,
                row.UpdatedAt,
                deliveries.GetValueOrDefault(row.Id),
                row.CreatedAt,
                row.CompletedAt,
                startedByTask.GetValueOrDefault(row.Id),
                waitsByTask.GetValueOrDefault(row.Id))
            {
                Tags = FleetMapping.ParseTags(row.TagsJson),
            };
        }

        return tasks;
    }

    internal FleetConfig Configuration => _config;
    internal IBoardStore Contexts => _store;
    internal FleetDbContext NewContext() => _store.Create();

    internal static FleetTask GetTask(
        FleetDbContext database,
        IClock clock,
        string taskId,
        bool includeReviews = false)
    {
        TaskEntity entity = database.Tasks.AsNoTracking().SingleOrDefault(task => task.Id == taskId)
                     ?? throw new FleetException($"unknown task {taskId}", "unknown_task");
        return Hydrate(database, entity, includeReviews, clock);
    }

    internal static IReadOnlyList<FleetTask> ListTasks(
        FleetDbContext database,
        IClock clock,
        TaskStatus? status = null,
        bool readyOnly = false,
        int? limit = null,
        IReadOnlySet<string>? archived = null,
        int? offset = null,
        string? tag = null)
    {
        IQueryable<TaskEntity> query = database.Tasks.AsNoTracking();
        if (status is not null)
        {
            query = query.Where(task => task.Status == status.Value);
        }

        if (readyOnly)
        {
            query = query.Where(task => task.Status == TaskStatus.Ready);
        }

        query = query
            .OrderByDescending(task => task.Priority)
            .ThenBy(task => task.CreatedAt)
            .ThenBy(task => task.Id);
        var rows = query.ToList();
        if (archived is { Count: > 0 })
        {
            rows = rows.Where(row => !archived.Contains(row.Id)).ToList();
        }

        if (tag is not null)
        {
            // Whole-tag match on candidate rows, before paging and hydration.
            rows = rows
                .Where(row => FleetMapping.ParseTags(row.TagsJson).Contains(tag, StringComparer.Ordinal))
                .ToList();
        }

        if (offset is > 0)
        {
            rows = rows.Skip(offset.Value).ToList();
        }

        if (limit is not null)
        {
            rows = rows.Take(limit.Value).ToList();
        }

        return HydrateMany(database, rows, clock);
    }

    private static FleetTask[] HydrateMany(
        FleetDbContext database,
        List<TaskEntity> entities,
        IClock clock)
    {
        if (entities.Count == 0)
        {
            return [];
        }

        var ids = entities.Select(static entity => entity.Id).ToArray();
        var dependencies = database.Dependencies
            .AsNoTracking()
            .Where(dependency => ids.Contains(dependency.TaskId))
            .OrderBy(dependency => dependency.DependsOn)
            .Select(dependency => new { dependency.TaskId, dependency.DependsOn })
            .ToArray();
        var depsByTask = dependencies
            .GroupBy(static dependency => dependency.TaskId, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.Select(static dependency => dependency.DependsOn).ToArray(),
                StringComparer.Ordinal);
        var dependents = database.Dependencies
            .AsNoTracking()
            .Where(dependency => ids.Contains(dependency.DependsOn))
            .OrderBy(dependency => dependency.TaskId)
            .Select(dependency => new { dependency.TaskId, dependency.DependsOn })
            .ToArray();
        var dependentsByTask = dependents
            .GroupBy(static dependency => dependency.DependsOn, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.Select(static dependency => dependency.TaskId).ToArray(),
                StringComparer.Ordinal);
        var allDeps = dependencies
            .Select(static dependency => dependency.DependsOn)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Dictionary<string, TaskStatus> depStatuses = allDeps.Length == 0
            ? [with(StringComparer.Ordinal)]
            : ReadDependencyStatuses(database, allDeps);

        StatusReviewRow[] reviewRows = database.Reviews
            .AsNoTracking()
            .Where(review => ids.Contains(review.TaskId))
            .OrderBy(review => review.Id)
            .Select(review => new StatusReviewRow(review.TaskId, review.ModelFamily, review.Verdict, review.HeadSha))
            .ToArray();
        var reviewsByTask = reviewRows
            .GroupBy(static review => review.TaskId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.ToArray(), StringComparer.Ordinal);
        StatusVerificationRow[] verificationRows = database.Verifications
            .AsNoTracking()
            .Where(verification => ids.Contains(verification.TaskId))
            .Select(verification => new StatusVerificationRow(verification.TaskId, verification.Status, verification.HeadSha))
            .ToArray();
        var verifiedByTask = verificationRows
            .Where(static verification => verification.Status == VerificationStatus.Pass)
            .GroupBy(static verification => verification.TaskId, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.Select(static verification => verification.HeadSha).ToArray(),
                StringComparer.Ordinal);
        Dictionary<string, string> startedByTask = ReadStartedAtByTask(database, ids);
        Dictionary<string, string> tddByTask = ReadTddPhaseByTask(database, ids);
        Dictionary<string, QuotaWait> waitsByTask = ReadQuotaWaitByTask(
            database,
            entities.ToDictionary(static entity => entity.Id, static entity => entity.Status, StringComparer.Ordinal));

        DateTimeOffset now = clock.UtcNow;
        var hydrated = new FleetTask[entities.Count];
        for (var index = 0; index < entities.Count; index++)
        {
            hydrated[index] = HydrateEntity(
                entities[index],
                depsByTask,
                dependentsByTask,
                depStatuses,
                reviewsByTask,
                verifiedByTask,
                startedByTask,
                waitsByTask,
                tddByTask,
                now);
        }

        return hydrated;
    }

    private static FleetTask HydrateEntity(
        TaskEntity entity,
        Dictionary<string, string[]> depsByTask,
        Dictionary<string, string[]> dependentsByTask,
        Dictionary<string, TaskStatus> depStatuses,
        Dictionary<string, StatusReviewRow[]> reviewsByTask,
        Dictionary<string, string?[]> verifiedByTask,
        Dictionary<string, string> startedByTask,
        Dictionary<string, QuotaWait> waitsByTask,
        Dictionary<string, string> tddByTask,
        DateTimeOffset now)
    {
        FleetTask task = entity.ToDomain();
        var deps = depsByTask.GetValueOrDefault(task.Id) ?? [];
        var depsDone = DependenciesSatisfied(deps, depStatuses);
        ReviewStats stats = ReviewStatsFor(reviewsByTask.GetValueOrDefault(task.Id) ?? [], task.HeadSha);
        var verified = IsVerified(task.Id, task.HeadSha, verifiedByTask);
        return task with
        {
            Deps = deps,
            Dependents = dependentsByTask.GetValueOrDefault(task.Id) ?? [],
            DepsDone = depsDone,
            Approvals = stats.Approvals,
            ApprovingFamilies = stats.Families,
            BlockCount = stats.BlockCount,
            ReviewTotal = stats.Total,
            Verified = verified,
            StartedAt = startedByTask.GetValueOrDefault(task.Id),
            QuotaWait = waitsByTask.GetValueOrDefault(task.Id),
            TddPhase = tddByTask.GetValueOrDefault(task.Id, TddRules.NoPhase),
            LeaseExpired = IsLeaseExpired(task.LeaseUntil, now),
            CanFinish = CanFinishHydrated(task, stats, verified),
        };
    }

    private static bool CanFinishHydrated(FleetTask task, ReviewStats stats, bool verified) =>
        task.Status == TaskStatus.Review
        && stats.Approvals >= task.ReviewCount
        && (!task.VerifyRequired || verified);

    internal static FleetTask Hydrate(
        FleetDbContext database,
        TaskEntity entity,
        bool includeReviews,
        IClock clock)
    {
        FleetTask task = entity.ToDomain();
        var depIds = database.Dependencies
            .AsNoTracking()
            .Where(dependency => dependency.TaskId == task.Id)
            .OrderBy(dependency => dependency.DependsOn)
            .Select(dependency => dependency.DependsOn)
            .ToList();
        var dependents = database.Dependencies
            .AsNoTracking()
            .Where(dependency => dependency.DependsOn == task.Id)
            .OrderBy(dependency => dependency.TaskId)
            .Select(dependency => dependency.TaskId)
            .ToList();
        var children = database.Tasks
            .AsNoTracking()
            .Where(candidate => candidate.ParentId == task.Id)
            .OrderBy(candidate => candidate.CreatedAt)
            .Select(candidate => new FleetTaskLink
            {
                Id = candidate.Id,
                Title = candidate.Title,
                Status = candidate.Status,
            })
            .ToList();
        var depsDone = depIds.Count == 0
                       || DependenciesSatisfied(depIds, ReadDependencyStatuses(database, depIds));
        ReviewStats stats = ReadReviewStats(database, task.Id, task.HeadSha);
        var verified = ReadVerified(database, task.Id, task.HeadSha);
        var startedAt = ReadStartedAtByTask(database, [task.Id]).GetValueOrDefault(task.Id);
        QuotaWait? quotaWait = ReadQuotaWaitByTask(
            database,
            new Dictionary<string, TaskStatus>(StringComparer.Ordinal) { [task.Id] = task.Status })
            .GetValueOrDefault(task.Id);
        var leaseExpired = FleetTime.Parse(task.LeaseUntil) is { } lease
                           && lease < clock.UtcNow;
        FleetTask hydrated = task with
        {
            Deps = depIds,
            Dependents = dependents,
            Children = children,
            DepsDone = depsDone,
            Approvals = stats.Approvals,
            ApprovingFamilies = stats.Families,
            BlockCount = stats.BlockCount,
            ReviewTotal = stats.Total,
            Verified = verified,
            StartedAt = startedAt,
            QuotaWait = quotaWait,
            TddPhase = ReadTddPhaseByTask(database, [task.Id]).GetValueOrDefault(task.Id, TddRules.NoPhase),
            LeaseExpired = leaseExpired,
            CanFinish = task.Status == TaskStatus.Review
                        && stats.Approvals >= task.ReviewCount
                        && (!task.VerifyRequired || verified),
        };

        if (!includeReviews)
        {
            return hydrated;
        }

        return hydrated with
        {
            Reviews = ReadReviews(database, task.Id),
            Verifications = ReadVerifications(database, task.Id),
            Events = ReadEvents(database, task.Id),
        };
    }

    /// <summary>
    /// Earliest `claimed` event per task, shared by the list, board, and detail
    /// read models so the started timestamp cannot drift between them.
    /// </summary>
    private static Dictionary<string, string> ReadStartedAtByTask(FleetDbContext database, string[] ids)
    {
        var rows = database.Events
            .AsNoTracking()
            .Where(item => item.TaskId != null && ids.Contains(item.TaskId) && item.Kind == "claimed")
            .Select(item => new { item.TaskId, item.At })
            .ToArray();
        return rows
            .GroupBy(static row => row.TaskId!, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.Select(static row => row.At).Min(StringComparer.Ordinal)!,
                StringComparer.Ordinal);
    }

    /// <summary>
    /// Latest test-first record per task; the newest tdd event decides the phase.
    /// Tasks without a record are absent, which reads as no phase.
    /// </summary>
    private static Dictionary<string, string> ReadTddPhaseByTask(FleetDbContext database, string[] ids)
    {
        var rows = database.Events
            .AsNoTracking()
            .Where(item => item.TaskId != null && ids.Contains(item.TaskId) && item.Kind.StartsWith("tdd_"))
            .OrderBy(item => item.Id)
            .Select(item => new { item.TaskId, item.Kind })
            .ToArray();
        var phases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            phases[row.TaskId!] = TddRules.PhaseOf(row.Kind);
        }

        return phases;
    }

    /// <summary>
    /// A dependency is satisfied when it is done or cancelled. A cancelled
    /// prerequisite was deliberately abandoned, so it no longer gates its
    /// dependents; the dependent stays responsible for re-scoping around the
    /// missing work. Every other dependency status still requires Done.
    /// </summary>
    private static bool DependenciesSatisfied(
        IReadOnlyList<string> dependencies,
        IReadOnlyDictionary<string, TaskStatus> statuses) =>
        dependencies.All(dependency =>
            statuses.GetValueOrDefault(dependency) is TaskStatus.Done or TaskStatus.Cancelled);

    private static Dictionary<string, TaskStatus> ReadDependencyStatuses(
        FleetDbContext database,
        IReadOnlyList<string> dependencyIds) =>
        database.Tasks
            .AsNoTracking()
            .Where(candidate => dependencyIds.Contains(candidate.Id))
            .Select(candidate => new { candidate.Id, candidate.Status })
            .AsEnumerable()
            .ToDictionary(static task => task.Id, static task => task.Status, StringComparer.Ordinal);

    private static ReviewStats ReviewStatsFor(IReadOnlyList<StatusReviewRow> rows, string? headSha)
    {
        IReadOnlyList<StatusReviewRow> relevant = headSha is null
            ? rows
            : rows.Where(row => row.HeadSha is null || row.HeadSha == headSha).ToArray();
        var families = new SortedSet<string>(StringComparer.Ordinal);
        var blocks = 0;
        foreach (StatusReviewRow row in relevant)
        {
            if (row.Verdict.IsApproving())
            {
                families.Add(row.Family);
            }
            else if (row.Verdict == ReviewVerdict.Block)
            {
                blocks++;
            }
        }

        return new ReviewStats(families.Count, [.. families], blocks, relevant.Count);
    }

    private static ReviewStats ReadReviewStats(FleetDbContext database, string taskId, string? headSha)
    {
        var rows = database.Reviews
            .AsNoTracking()
            .Where(review => review.TaskId == taskId)
            .OrderBy(review => review.Id)
            .Select(review => new ReviewRow(review.ModelFamily, review.Verdict, review.HeadSha))
            .ToList();
        ReviewRow[] relevant = headSha is null
            ? rows.ToArray()
            : rows.Where(row => row.HeadSha is null || row.HeadSha == headSha).ToArray();
        var families = relevant
            .Where(static row => row.Verdict.IsApproving())
            .Select(static row => row.Family)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return new ReviewStats(
            families.Length,
            families,
            relevant.Count(static row => row.Verdict == ReviewVerdict.Block),
            relevant.Length);
    }

    private static bool ReadVerified(FleetDbContext database, string taskId, string? headSha) =>
        database.Verifications.AsNoTracking().Any(
            verification => verification.TaskId == taskId
                            && verification.Status == VerificationStatus.Pass
                            && (headSha == null
                                || verification.HeadSha == null
                                || verification.HeadSha == headSha));

    private static List<ReviewRecord> ReadReviews(FleetDbContext database, string taskId) =>
        database.Reviews
            .AsNoTracking()
            .Where(review => review.TaskId == taskId)
            .OrderBy(review => review.Id)
            .Select(review => new ReviewRecord
            {
                Id = review.Id,
                TaskId = review.TaskId,
                At = review.At,
                ModelFamily = review.ModelFamily,
                ModelId = review.ModelId,
                Verdict = review.Verdict,
                Summary = review.Summary,
                Findings = review.Findings,
                Session = review.Session,
                HeadSha = review.HeadSha,
            })
            .ToList();

    private static List<VerificationRecord> ReadVerifications(FleetDbContext database, string taskId) =>
        database.Verifications
            .AsNoTracking()
            .Where(verification => verification.TaskId == taskId)
            .OrderBy(verification => verification.Id)
            .Select(verification => new VerificationRecord
            {
                Id = verification.Id,
                TaskId = verification.TaskId,
                At = verification.At,
                Status = verification.Status,
                Evidence = verification.Evidence,
                Session = verification.Session,
                HeadSha = verification.HeadSha,
            })
            .ToList();

    private static List<TaskEventRecord> ReadEvents(FleetDbContext database, string taskId) =>
        database.Events
            .AsNoTracking()
            .Where(item => item.TaskId == taskId)
            .OrderByDescending(item => item.Id)
            .Take(40)
            .AsEnumerable()
            .Select(item => new TaskEventRecord
            {
                Id = item.Id,
                TaskId = item.TaskId,
                At = item.At,
                Kind = item.Kind,
                Actor = item.Actor,
                Data = System.Text.Json.JsonElement.Parse(item.DataJson),
            })
            .ToList();

    internal IReadOnlyList<ActiveWork> ActiveWorkItems(
        FleetDbContext? database = null)
    {
        var owned = database is null;
        database ??= _store.Create();
        try
        {
            return database.Tasks
                .AsNoTracking()
                .Where(task => task.Status == TaskStatus.Doing)
                .OrderBy(task => task.Id)
                .Select(task => new { task.Id, task.Size, task.TouchesJson })
                .AsEnumerable()
                .Select(task => new ActiveWork(
                    task.Id,
                    task.Size,
                    FleetMapping.ParseTouches(task.TouchesJson)))
                .ToArray();
        }
        finally
        {
            if (owned)
            {
                database.Dispose();
            }
        }
    }

    internal string? ClaimReason(
        FleetTask task,
        IReadOnlyList<ActiveWork> active,
        CapacityPlan capacity) =>
        ClaimReason(
            task.Id,
            task.Status,
            task.DepsDone,
            task.Attempts,
            task.Size,
            task.Touches,
            active,
            capacity,
            _config.MaxAttempts,
            task.Tags);

    internal static string? ClaimReason(
        string taskId,
        TaskStatus status,
        bool depsDone,
        int attempts,
        TaskSize size,
        IReadOnlyList<string> touches,
        IReadOnlyList<ActiveWork> active,
        CapacityPlan capacity,
        int maxAttempts,
        IReadOnlyList<string>? tags = null) =>
        ClaimRules.ReadyReason(
            taskId,
            status,
            depsDone,
            attempts,
            size,
            touches,
            active,
            capacity,
            maxAttempts,
            tags);

    internal static TaskEntity RequireTask(FleetDbContext database, string taskId) =>
        database.Tasks.SingleOrDefault(item => item.Id == taskId)
        ?? throw new FleetException($"unknown task {taskId}", "unknown_task");

    internal static (int ReviewCount, bool VerifyRequired) RiskDefaults(TaskRisk risk) => risk switch
    {
        TaskRisk.Trivial => (0, false),
        TaskRisk.Standard => (1, false),
        TaskRisk.Risky => (2, true),
        _ => (1, false),
    };

    internal static bool ShouldReportBacklogRefinement(
        int backlogNeedingRefinement,
        int claimableCount,
        int doingCount,
        CapacityPlan capacity) =>
        backlogNeedingRefinement > 0
        && claimableCount == 0
        && !capacity.HardBlock
        && (doingCount == 0 || capacity.Load < capacity.MaxLoad);

    internal static void ValidateReady(string acceptance, TaskSize size)
    {
        if (string.IsNullOrWhiteSpace(acceptance))
        {
            throw new FleetException("a ready task needs acceptance criteria (`--accept`)", "not_refined");
        }

        if (size == TaskSize.L)
        {
            throw new FleetException(
                "an L task is too large to start; split it into thin slices first",
                "too_large");
        }
    }

    private static void ValidateDependency(FleetDbContext database, string taskId, string dependsOn)
    {
        _ = RequireTask(database, taskId);
        _ = RequireTask(database, dependsOn);
        if (taskId == dependsOn)
        {
            throw new FleetException("a task cannot depend on itself", "invalid_dep");
        }

        if (WouldCycle(database, taskId, dependsOn))
        {
            throw new FleetException(
                $"dependency {taskId} -> {dependsOn} would create a cycle",
                "invalid_dep");
        }
    }

    private static bool WouldCycle(FleetDbContext database, string taskId, string dependsOn)
    {
        var stack = new Stack<string>();
        stack.Push(dependsOn);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current == taskId)
            {
                return true;
            }

            if (!seen.Add(current))
            {
                continue;
            }

            var next = database.Dependencies
                .AsNoTracking()
                .Where(dependency => dependency.TaskId == current)
                .Select(dependency => dependency.DependsOn)
                .ToList();
            foreach (var dependency in next)
            {
                stack.Push(dependency);
            }
        }

        return false;
    }

    private static bool IsBusy(Exception exception) => exception switch
    {
        SqliteException sqlite => sqlite.SqliteErrorCode is 5 or 6,
        DbUpdateException { InnerException: SqliteException sqlite } => sqlite.SqliteErrorCode is 5 or 6,
        _ => false,
    };

    private static void RescaleActivePriorities(
        FleetDbContext database,
        string changedTaskId,
        int targetPriority)
    {
        TaskEntity[] active = database.Tasks
            .Where(task => task.Id != changedTaskId
                           && task.Status != TaskStatus.Done
                           && task.Status != TaskStatus.Cancelled)
            .ToArray();
        PriorityScaleEntry[] entries = active
            .Select(static task => new PriorityScaleEntry(task.Id, task.Priority, task.CreatedAt))
            .ToArray();
        PriorityScaleResult result = PriorityScale.Rescale(targetPriority, entries);
        foreach (TaskEntity? task in active)
        {
            var priority = result.Priorities[task.Id];
            if (task.Priority != priority)
            {
                task.Priority = priority;
            }
        }
    }

    internal static T WriteWithRetry<T>(IClock clock, Func<T> action)
    {
        var attempt = 0;
        while (true)
        {
            try
            {
                return action();
            }
            catch (Exception exception) when (IsBusy(exception) && attempt < 7)
            {
                clock.Sleep(TimeSpan.FromMilliseconds(Math.Min(2_000, 25 * (1 << Math.Min(attempt, 6)))));
                attempt++;
            }
        }
    }

    internal sealed record ActiveWork(string Id, TaskSize Size, IReadOnlyList<string> Touches);

    private sealed class TaskChange
    {
        public required string Title { get; init; }
        public required string Acceptance { get; init; }
        public required IReadOnlyList<string> Touches { get; init; }
        public required TaskSize Size { get; init; }
        public required TaskRisk Risk { get; init; }
        public required int PreviousPriority { get; init; }
        public required int Priority { get; init; }
        public required int Iteration { get; init; }
        public required string Body { get; init; }
        public required int ReviewCount { get; set; }
        public required bool VerifyRequired { get; set; }
    }

    private sealed record StatusRowSets(
        StatusRow[] Doing,
        StatusRow[] Review,
        StatusRow[] DoneUnintegrated,
        StatusRow[] Blocked,
        StatusRow[] Ready,
        StatusRow[] Backlog);

    private sealed record DependencyState(
        Dictionary<string, IReadOnlyList<string>> Deps,
        Dictionary<string, bool> DepsDone);

    private sealed record StatusReviewData(
        Dictionary<string, StatusReviewRow[]> ReviewsByTask,
        Dictionary<string, string?[]> VerifiedByTask);

    private sealed class StatusRow
    {
        public string Id { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public TaskStatus Status { get; init; }
        public string Acceptance { get; init; } = string.Empty;
        public int Priority { get; init; }
        public TaskSize Size { get; init; }
        public TaskRisk Risk { get; init; }
        public int ReviewCount { get; init; }
        public bool VerifyRequired { get; init; }
        public string TouchesJson { get; init; } = "[]";
        public string? TagsJson { get; init; }
        public string? Owner { get; init; }
        public string? OwnerSession { get; init; }
        public string? LeaseUntil { get; init; }
        public string? Worktree { get; init; }
        public string? HeadSha { get; init; }
        public int Attempts { get; init; }
        public string? BlockedReason { get; init; }
        public string? IntegratedAt { get; init; }
        public string CreatedAt { get; init; } = string.Empty;
        public string? CompletedAt { get; init; }
    }

    private sealed record StatusReviewRow(string TaskId, string Family, ReviewVerdict Verdict, string? HeadSha);

    private sealed record StatusVerificationRow(string TaskId, VerificationStatus Status, string? HeadSha);

    private sealed record ReviewRow(string Family, ReviewVerdict Verdict, string? HeadSha);

    private sealed record ReviewStats(int Approvals, IReadOnlyList<string> Families, int BlockCount, int Total);
}

public sealed record AddTaskRequest
{
    public required string Title { get; init; }
    public string Body { get; init; } = string.Empty;
    public string Acceptance { get; init; } = string.Empty;
    public IReadOnlyList<string>? Touches { get; init; }

    /// <summary>Tags for the new task; omitted means none.</summary>
    public IReadOnlyList<string>? Tags { get; init; }
    public TaskSize Size { get; init; } = TaskSize.S;
    public TaskRisk Risk { get; init; } = TaskRisk.Standard;
    public int Priority { get; init; } = 50;
    public int? Iteration { get; init; }
    public string? ParentId { get; init; }
    public IReadOnlyList<string>? DependsOn { get; init; }
    public int? ReviewCount { get; init; }
    public bool? VerifyRequired { get; init; }
    public bool Ready { get; init; }
    public string Actor { get; init; } = "fleetctl";
}

public sealed record UpdateTaskRequest
{
    public string? Title { get; init; }
    public string? Acceptance { get; init; }
    public IReadOnlyList<string>? Touches { get; init; }

    /// <summary>Replacement tags; omitted leaves tags unchanged, empty clears them.</summary>
    public IReadOnlyList<string>? Tags { get; init; }
    public TaskSize? Size { get; init; }
    public TaskRisk? Risk { get; init; }
    public int? Priority { get; init; }
    public int? Iteration { get; init; }
    public int? ReviewCount { get; init; }
    public bool? VerifyRequired { get; init; }
    public string? Body { get; init; }
    public string Actor { get; init; } = "fleetctl";
}
