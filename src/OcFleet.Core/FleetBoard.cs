using System.Data;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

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
        IFleetFileSystem fileSystem)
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
            fileSystem)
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
        IFleetFileSystem fileSystem)
    {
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
        var now = _clock.UtcNow;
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

        using var check = _store.Create();
        if (request.ParentId is not null)
        {
            _ = GetTask(check, _clock, request.ParentId);
        }

        foreach (var dependency in request.DependsOn ?? [])
        {
            _ = GetTask(check, _clock, dependency);
        }

        var defaults = RiskDefaults(request.Risk);
        var reviewCount = request.ReviewCount is null or < 0
            ? defaults.ReviewCount
            : Math.Clamp(request.ReviewCount.Value, 0, 2);
        var verifyRequired = request.VerifyRequired ?? defaults.VerifyRequired;
        var iteration = request.Iteration
                        ?? int.Parse(check.GetMeta("current_iteration", "1")!, CultureInfo.InvariantCulture);
        var touches = FleetValues.NormalizeTouches(request.Touches);
        var tags = FleetValues.NormalizeTags(request.Tags ?? []);
        var status = request.Ready ? TaskStatus.Ready : TaskStatus.Backlog;
        if (request.Ready)
        {
            ValidateReady(request.Acceptance, request.Size);
        }

        var now = FleetTime.Format(_clock.UtcNow);
        var priority = PriorityScale.Clamp(request.Priority);
        var taskId = WriteWithRetry(_clock, () =>
        {
            using var database = _store.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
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
            database.SaveChanges();
            transaction.Commit();
            return id;
        });

        return GetTask(taskId);
    }

    public FleetTask UpdateTask(string taskId, UpdateTaskRequest request)
    {
        // Validate before any write transaction so a bad tag mutates nothing.
        var newTags = request.Tags is null ? null : FleetValues.NormalizeTags(request.Tags);
        WriteWithRetry(_clock, () =>
        {
            using var database = _store.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var task = RequireTask(database, taskId);

            var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
            var title = request.Title?.Trim() ?? task.Title;
            if (request.Title is not null && string.IsNullOrWhiteSpace(title))
            {
                throw new FleetException("task title is required", "invalid_params");
            }
            var acceptance = request.Acceptance?.Trim() ?? task.Acceptance;
            var touches = request.Touches is null
                ? FleetMapping.ParseTouches(task.TouchesJson)
                : FleetValues.NormalizeTouches(request.Touches);
            var size = request.Size ?? task.Size;
            var risk = request.Risk ?? task.Risk;
            var previousPriority = PriorityScale.Clamp(task.Priority);
            var priority = request.Priority is null
                ? task.Priority
                : PriorityScale.Clamp(request.Priority.Value);
            var iteration = request.Iteration ?? task.Iteration;
            var body = request.Body ?? task.Body;
            var reviewCount = request.ReviewCount is null or < 0
                ? task.ReviewCount
                : Math.Clamp(request.ReviewCount.Value, 0, 2);
            var verifyRequired = request.VerifyRequired ?? task.VerifyRequired;

            if (request.Title is not null)
            {
                fields["title"] = title;
            }

            if (request.Acceptance is not null)
            {
                fields["acceptance"] = acceptance;
            }

            if (request.Touches is not null)
            {
                fields["touches"] = touches;
            }

            if (newTags is not null)
            {
                fields["tags"] = newTags;
            }

            if (request.Size is not null)
            {
                fields["size"] = size.ToDb();
            }

            if (request.Risk is not null)
            {
                fields["risk"] = risk.ToDb();
                if (request.ReviewCount is null && request.VerifyRequired is null)
                {
                    var defaults = RiskDefaults(risk);
                    reviewCount = defaults.ReviewCount;
                    verifyRequired = defaults.VerifyRequired;
                }
            }

            if (request.Priority is not null)
            {
                fields["priority"] = priority;
            }

            if (request.Iteration is not null)
            {
                fields["iteration"] = iteration;
            }

            if (request.ReviewCount is not null)
            {
                fields["review_count"] = reviewCount;
            }

            if (request.VerifyRequired is not null)
            {
                fields["verify_required"] = verifyRequired;
            }

            if (request.Body is not null)
            {
                fields["body"] = body;
            }

            if (fields.Count == 0)
            {
                return false;
            }

            var stamp = FleetTime.Format(_clock.UtcNow);
            fields["updated_at"] = stamp;
            task.Title = title;
            task.Acceptance = acceptance;
            task.TouchesJson = FleetMapping.SerializeTouches(touches);
            if (newTags is not null)
            {
                task.TagsJson = FleetMapping.SerializeTags(newTags);
            }

            task.Size = size;
            task.Risk = risk;
            task.Priority = priority;
            task.Iteration = iteration;
            task.ReviewCount = reviewCount;
            task.VerifyRequired = verifyRequired;
            task.Body = body;
            task.UpdatedAt = stamp;
            if (request.Priority is not null
                && PriorityScale.IsHighPriority(priority)
                && priority > previousPriority
                && task.Status is not (TaskStatus.Done or TaskStatus.Cancelled))
            {
                RescaleActivePriorities(database, taskId, priority);
            }

            database.LogEvent(_clock, taskId, "updated", request.Actor, new { fields });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });

        return GetTask(taskId);
    }

    public FleetTask Refine(
        string taskId,
        bool ready = true,
        string actor = "fleetctl",
        UpdateTaskRequest? changes = null)
    {
        var task = UpdateTask(taskId, changes ?? new UpdateTaskRequest { Actor = actor });
        if (!ready)
        {
            return task;
        }

        ValidateReady(task.Acceptance, task.Size);
        WriteWithRetry(_clock, () =>
        {
            using var database = _store.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var entity = RequireTask(database, taskId);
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
            using var database = _store.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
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
        using var database = _store.Create();
        var task = GetTask(database, _clock, taskId, includeReviews);
        var archived = new FleetArchives(Root, _clock, _fileSystem).Find(taskId);
        var delivery = DeliveryQueries.Status(taskId).Delivery;
        var canFinish = CanFinishTask(task, delivery);
        var result = task with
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

        var attachments = ListAttachments(taskId);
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
        using var database = _store.Create();
        var tasks = HydrateFinishReadiness(ListTasks(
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
        using var database = _store.Create();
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

        var archived = ArchivedIds();
        if (archived.Count > 0)
        {
            rows = rows.Where(row => !archived.Contains(row.Id)).ToList();
        }

        var counts = new StatusCounts
        {
            Backlog = rows.Count(static row => row.Status == TaskStatus.Backlog),
            Ready = rows.Count(static row => row.Status == TaskStatus.Ready),
            Doing = rows.Count(static row => row.Status == TaskStatus.Doing),
            Review = rows.Count(static row => row.Status == TaskStatus.Review),
            Done = rows.Count(static row => row.Status == TaskStatus.Done),
            Blocked = rows.Count(static row => row.Status == TaskStatus.Blocked),
            Cancelled = rows.Count(static row => row.Status == TaskStatus.Cancelled),
        };

        var doing = rows
            .Where(static row => row.Status == TaskStatus.Doing)
            .OrderByDescending(static row => row.Priority)
            .ThenBy(static row => row.CreatedAt, StringComparer.Ordinal)
            .ThenBy(static row => row.Id, StringComparer.Ordinal)
            .ToArray();
        var review = rows
            .Where(static row => row.Status == TaskStatus.Review)
            .OrderByDescending(static row => row.Priority)
            .ThenBy(static row => row.CreatedAt, StringComparer.Ordinal)
            .ThenBy(static row => row.Id, StringComparer.Ordinal)
            .ToArray();
        var doneUnintegrated = rows
            .Where(static row => row.Status == TaskStatus.Done && row.IntegratedAt is null)
            .OrderBy(static row => row.CompletedAt, StringComparer.Ordinal)
            .ToArray();
        var blocked = rows
            .Where(static row => row.Status == TaskStatus.Blocked)
            .OrderByDescending(static row => row.Priority)
            .ThenBy(static row => row.CreatedAt, StringComparer.Ordinal)
            .ThenBy(static row => row.Id, StringComparer.Ordinal)
            .ToArray();
        var readyRows = rows
            .Where(static row => row.Status == TaskStatus.Ready)
            .OrderByDescending(static row => row.Priority)
            .ThenBy(static row => row.CreatedAt, StringComparer.Ordinal)
            .ThenBy(static row => row.Id, StringComparer.Ordinal)
            .ToArray();
        var backlogRows = rows
            .Where(static row => row.Status == TaskStatus.Backlog)
            .OrderByDescending(static row => row.Priority)
            .ThenBy(static row => row.CreatedAt, StringComparer.Ordinal)
            .ThenBy(static row => row.Id, StringComparer.Ordinal)
            .ToArray();

        var readyIds = readyRows.Select(static row => row.Id).ToArray();
        var backlogIds = backlogRows
            .Where(static row => !string.IsNullOrWhiteSpace(row.Acceptance))
            .Select(static row => row.Id)
            .ToArray();
        var trackedIds = readyIds.Concat(backlogIds).ToArray();
        var deps = trackedIds.Length == 0
            ? new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            : database.Dependencies
                .AsNoTracking()
                .Where(dependency => trackedIds.Contains(dependency.TaskId))
                .OrderBy(dependency => dependency.DependsOn)
                .Select(dependency => new { dependency.TaskId, dependency.DependsOn })
                .ToArray()
                .GroupBy(static dependency => dependency.TaskId, StringComparer.Ordinal)
                .ToDictionary(
                    static group => group.Key,
                    static group => (IReadOnlyList<string>)group.Select(static dependency => dependency.DependsOn).ToArray(),
                    StringComparer.Ordinal);

        var allDepIds = deps.Values
            .SelectMany(static values => values)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var depStatuses = allDepIds.Length == 0
            ? new Dictionary<string, TaskStatus>(StringComparer.Ordinal)
            : ReadDependencyStatuses(database, allDepIds);
        var depsDone = new Dictionary<string, bool>(trackedIds.Length, StringComparer.Ordinal);
        foreach (var id in trackedIds)
        {
            var values = deps.GetValueOrDefault(id);
            depsDone[id] = values is null || DependenciesSatisfied(values, depStatuses);
        }

        var reviewIds = review.Select(static row => row.Id).ToArray();
        var reviewRows = reviewIds.Length == 0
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
        var verificationRows = reviewIds.Length == 0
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

        var active = doing
            .Select(static row => new ActiveWork(
                row.Id,
                row.Size,
                FleetMapping.ParseTouches(row.TouchesJson)))
            .ToArray();
        var capacity = FleetCapacity.Plan(
            _config,
            DetectCapacity(),
            active.Select(static task => task.Size));

        var waits = ReadQuotaWaitByTask(
            database,
            readyRows.Concat(review).ToDictionary(
                static row => row.Id,
                static row => row.Status,
                StringComparer.Ordinal));
        var quotaWaiting = readyRows.Concat(review)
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
        var ready = new List<ReadyTask>(readyRows.Length);
        var claimableIds = new HashSet<string>(StringComparer.Ordinal);
        var readyBlockers = new List<string>();
        foreach (var row in readyRows)
        {
            var depsComplete = depsDone.GetValueOrDefault(row.Id);
            var touches = FleetMapping.ParseTouches(row.TouchesJson);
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

        var actionableBacklog = backlogRows.Count(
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

        var reviewsPending = new List<ReviewPendingTask>();
        foreach (var row in review)
        {
            var stats = ReviewStatsFor(reviewsByTask.GetValueOrDefault(row.Id) ?? [], row.HeadSha);
            var verified = verifiedByTask.TryGetValue(row.Id, out var heads)
                           && heads.Any(head => row.HeadSha is null || head is null || head == row.HeadSha);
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

        var expired = doing
            .Where(row => FleetTime.Parse(row.LeaseUntil) is { } lease && lease < _clock.UtcNow)
            .Select(static row => row.Id)
            .ToArray();

        var deliveries = DeliveryQueries.List().Deliveries
            .GroupBy(static delivery => delivery.TaskId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
        var deliveryPending = review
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

        var backlogNeedingRefinement = rows.Count(
            static row => row.Status == TaskStatus.Backlog && string.IsNullOrWhiteSpace(row.Acceptance));

        var stalled = claimableIds.Count == 0
                      && (readyRows.Length > 0 || actionableBacklog > 0);
        string? stallReason = null;
        if (stalled)
        {
            var parts = new List<string>();
            if (readyRows.Length == 0)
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

            stallReason = string.Join("; ", parts);
        }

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
                doing.Length,
                capacity))
        {
            reasons.Add($"{backlogNeedingRefinement} backlog task(s) lack acceptance criteria");
        }

        if (expired.Length > 0)
        {
            reasons.Add($"{expired.Length} expired lease(s)");
        }

        var leaseNow = _clock.UtcNow;
        var tddByTask = ReadTddPhaseByTask(database, doing.Select(static row => row.Id).ToArray());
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
                LeaseExpired = FleetTime.Parse(row.LeaseUntil) is { } lease && lease < leaseNow,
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

    public IReadOnlyList<BoardTask> BoardTasks()
    {
        using var database = _store.Create();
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
        var archived = ArchivedIds();
        if (archived.Count > 0)
        {
            rows = rows.Where(row => !archived.Contains(row.Id)).ToList();
        }

        if (rows.Count == 0)
        {
            return [];
        }

        var ids = rows.Select(static row => row.Id).ToArray();
        var startedByTask = ReadStartedAtByTask(database, ids);
        var waitsByTask = ReadQuotaWaitByTask(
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
        var reviewRows = database.Reviews
            .AsNoTracking()
            .Where(review => ids.Contains(review.TaskId))
            .OrderBy(review => review.Id)
            .Select(review => new StatusReviewRow(review.TaskId, review.ModelFamily, review.Verdict, review.HeadSha))
            .ToArray();
        var reviewsByTask = reviewRows
            .GroupBy(static review => review.TaskId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.ToArray(), StringComparer.Ordinal);

        var now = _clock.UtcNow;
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
        var entity = database.Tasks.AsNoTracking().SingleOrDefault(task => task.Id == taskId)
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
        var query = database.Tasks.AsNoTracking();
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
        var depStatuses = allDeps.Length == 0
            ? new Dictionary<string, TaskStatus>(StringComparer.Ordinal)
            : ReadDependencyStatuses(database, allDeps);

        var reviewRows = database.Reviews
            .AsNoTracking()
            .Where(review => ids.Contains(review.TaskId))
            .OrderBy(review => review.Id)
            .Select(review => new StatusReviewRow(review.TaskId, review.ModelFamily, review.Verdict, review.HeadSha))
            .ToArray();
        var reviewsByTask = reviewRows
            .GroupBy(static review => review.TaskId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.ToArray(), StringComparer.Ordinal);
        var verificationRows = database.Verifications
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
        var startedByTask = ReadStartedAtByTask(database, ids);
        var tddByTask = ReadTddPhaseByTask(database, ids);
        var waitsByTask = ReadQuotaWaitByTask(
            database,
            entities.ToDictionary(static entity => entity.Id, static entity => entity.Status, StringComparer.Ordinal));

        var now = clock.UtcNow;
        var hydrated = new FleetTask[entities.Count];
        for (var index = 0; index < entities.Count; index++)
        {
            var entity = entities[index];
            var task = entity.ToDomain();
            var deps = depsByTask.GetValueOrDefault(task.Id) ?? [];
            var depsDone = DependenciesSatisfied(deps, depStatuses);
            var stats = ReviewStatsFor(reviewsByTask.GetValueOrDefault(task.Id) ?? [], task.HeadSha);
            var verified = verifiedByTask.TryGetValue(task.Id, out var heads)
                           && heads.Any(head => task.HeadSha is null || head is null || head == task.HeadSha);
            hydrated[index] = task with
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
                LeaseExpired = FleetTime.Parse(task.LeaseUntil) is { } lease && lease < now,
                CanFinish = task.Status == TaskStatus.Review
                            && stats.Approvals >= task.ReviewCount
                            && (!task.VerifyRequired || verified),
            };
        }

        return hydrated;
    }

    internal static FleetTask Hydrate(
        FleetDbContext database,
        TaskEntity entity,
        bool includeReviews,
        IClock clock)
    {
        var task = entity.ToDomain();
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
        var stats = ReadReviewStats(database, task.Id, task.HeadSha);
        var verified = ReadVerified(database, task.Id, task.HeadSha);
        var startedAt = ReadStartedAtByTask(database, [task.Id]).GetValueOrDefault(task.Id);
        var quotaWait = ReadQuotaWaitByTask(
            database,
            new Dictionary<string, TaskStatus>(StringComparer.Ordinal) { [task.Id] = task.Status })
            .GetValueOrDefault(task.Id);
        var leaseExpired = FleetTime.Parse(task.LeaseUntil) is { } lease
                           && lease < clock.UtcNow;
        var hydrated = task with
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
            .ToArray()
            .ToDictionary(static task => task.Id, static task => task.Status, StringComparer.Ordinal);

    private static ReviewStats ReviewStatsFor(IReadOnlyList<StatusReviewRow> rows, string? headSha)
    {
        var relevant = headSha is null
            ? rows
            : rows.Where(row => row.HeadSha is null || row.HeadSha == headSha).ToArray();
        var families = new SortedSet<string>(StringComparer.Ordinal);
        var blocks = 0;
        foreach (var row in relevant)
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
        var relevant = headSha is null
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
        var active = database.Tasks
            .Where(task => task.Id != changedTaskId
                           && task.Status != TaskStatus.Done
                           && task.Status != TaskStatus.Cancelled)
            .ToArray();
        var entries = active
            .Select(static task => new PriorityScaleEntry(task.Id, task.Priority, task.CreatedAt))
            .ToArray();
        var result = PriorityScale.Rescale(targetPriority, entries);
        foreach (var task in active)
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
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception exception) when (IsBusy(exception) && attempt < 7)
            {
                clock.Sleep(TimeSpan.FromMilliseconds(Math.Min(2_000, 25 * (1 << Math.Min(attempt, 6)))));
            }
        }
    }

    internal sealed record ActiveWork(string Id, TaskSize Size, IReadOnlyList<string> Touches);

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
