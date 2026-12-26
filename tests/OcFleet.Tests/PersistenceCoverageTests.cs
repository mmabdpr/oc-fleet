using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

public sealed class PersistenceCoverageTests : IDisposable
{
    private const string At = "2026-01-02T03:04:05Z";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"oc-fleet-persistence-{Guid.NewGuid():N}");

    public PersistenceCoverageTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private FleetDbContextFactory CreateFactory(bool create = true)
    {
        var factory = new FleetDbContextFactory(_root, create);
        factory.EnsureCreated();
        return factory;
    }

    private static void DropAttachmentSchema(FleetDbContextFactory factory)
    {
        using FleetDbContext context = factory.Create();
        context.Database.ExecuteSqlRaw("DROP INDEX IF EXISTS idx_attachments_task");
        context.Database.ExecuteSqlRaw("DROP TABLE attachments");
    }

    [Fact]
    public void FactoryRequiresExistingBoardUnlessCreateIsRequested()
    {
        var expectedPath = FleetRoot.BoardPath(_root);
        var missing = new FleetDbContextFactory(_root, create: true);
        Assert.Equal(expectedPath, missing.DatabasePath);
        Assert.False(File.Exists(expectedPath));

        FleetException error = Assert.Throws<FleetException>(() => new FleetDbContextFactory(_root));
        Assert.Equal("not_initialized", error.Code);
        Assert.Contains(expectedPath, error.Message, StringComparison.Ordinal);

        missing.EnsureCreated();
        Assert.True(File.Exists(expectedPath));

        var existing = new FleetDbContextFactory(_root);
        Assert.Equal(expectedPath, existing.DatabasePath);
        using FleetDbContext context = existing.Create();
        Assert.True(context.Database.CanConnect());
    }

    [Fact]
    public void MetaRoundTripsInsertUpdateAndFallback()
    {
        FleetDbContextFactory factory = CreateFactory();
        using FleetDbContext context = factory.Create();
        Assert.Null(context.GetMeta("missing"));
        Assert.Equal("fallback", context.GetMeta("missing", "fallback"));

        context.SetMeta("schema", "1");
        context.SaveChanges();
        Assert.Equal("1", context.GetMeta("schema"));

        context.SetMeta("schema", "2");
        context.SaveChanges();
        Assert.Equal("2", context.GetMeta("schema"));
        Assert.Equal("2", Assert.Single(context.Meta).Value);
    }

    [Fact]
    public void LogEventWritesTimestampAndSerializedData()
    {
        FleetDbContextFactory factory = CreateFactory();
        using FleetDbContext context = factory.Create();
        context.LogEvent(new SystemClock(), null, "init");
        context.LogEvent(new SystemClock(), "T-0001", "updated", "tester", new { field = "title" });
        context.SaveChanges();

        var events = context.Events.AsNoTracking().OrderBy(entry => entry.Id).ToList();
        Assert.Equal(2, events.Count);
        Assert.True(events[0].Id > 0);
        Assert.Null(events[0].TaskId);
        Assert.Equal("init", events[0].Kind);
        Assert.Null(events[0].Actor);
        Assert.Equal("{}", events[0].DataJson);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$", events[0].At);

        Assert.Equal("T-0001", events[1].TaskId);
        Assert.Equal("tester", events[1].Actor);
        using var data = JsonDocument.Parse(events[1].DataJson);
        Assert.Equal("title", data.RootElement.GetProperty("field").GetString());
    }

    [Fact]
    public void ParseTouchesHandlesEmptyNullAndMalformedPayloads()
    {
        Assert.Empty(FleetMapping.ParseTouches(string.Empty));
        Assert.Empty(FleetMapping.ParseTouches("   "));
        Assert.Empty(FleetMapping.ParseTouches("null"));
        Assert.Empty(FleetMapping.ParseTouches("[not json"));
        Assert.Empty(FleetMapping.ParseTouches("{}"));
        Assert.Equal(["a", "b"], FleetMapping.ParseTouches("[\"a\",\"b\"]"));
        Assert.Equal(
            "[\"src/A.cs\",\"src/B.cs\"]",
            FleetMapping.SerializeTouches(["./src/B.cs", " src/A.cs "]));
    }

    [Fact]
    public void EntitiesRoundTripEveryMappedValue()
    {
        FleetDbContextFactory factory = CreateFactory();
        using (FleetDbContext context = factory.Create())
        {
            context.Tasks.Add(new TaskEntity
            {
                Id = "T-0001",
                Title = "Title",
                Body = "Body",
                Status = TaskStatus.Review,
                Priority = 42,
                Size = TaskSize.M,
                Risk = TaskRisk.Risky,
                ReviewCount = 3,
                VerifyRequired = true,
                Iteration = 4,
                Acceptance = "Acceptance",
                TouchesJson = FleetMapping.SerializeTouches(["./src/B.cs", "src/A.cs"]),
                ParentId = "T-0000",
                Owner = "owner",
                OwnerSession = "session-1",
                LeaseUntil = "2026-01-03T00:00:00Z",
                Worktree = "worktrees/T-0001",
                Branch = "work/T-0001",
                HeadSha = "abc123",
                Checkpoint = "checkpoint",
                Attempts = 2,
                BlockedReason = "reason",
                IntegratedAt = "2026-01-04T00:00:00Z",
                IntegrationSha = "def456",
                CreatedAt = At,
                UpdatedAt = "2026-01-05T00:00:00Z",
                CompletedAt = "2026-01-06T00:00:00Z",
            });
            context.Dependencies.Add(new DependencyEntity { TaskId = "T-0001", DependsOn = "T-0000" });
            context.Reviews.Add(new ReviewEntity
            {
                TaskId = "T-0001",
                At = At,
                ModelFamily = "fallback",
                ModelId = "model-a",
                Verdict = ReviewVerdict.ApproveWithNotes,
                Summary = "ok",
                Findings = "none",
                Session = "session-1",
                HeadSha = "abc123",
            });
            context.Verifications.Add(new VerificationEntity
            {
                TaskId = "T-0001",
                At = At,
                Status = VerificationStatus.Fail,
                Evidence = "red",
                Session = "session-1",
                HeadSha = "abc123",
            });
            context.Assumptions.Add(new AssumptionEntity
            {
                TaskId = "T-0001",
                At = At,
                Text = "assume",
                Rationale = "why",
                Reversible = false,
                Status = "resolved",
            });
            context.SaveChanges();
        }

        using FleetDbContext read = factory.Create();
        FleetTask task = read.Tasks.AsNoTracking().Single().ToDomain();
        Assert.Equal("T-0001", task.Id);
        Assert.Equal("Title", task.Title);
        Assert.Equal("Body", task.Body);
        Assert.Equal(TaskStatus.Review, task.Status);
        Assert.Equal(42, task.Priority);
        Assert.Equal(TaskSize.M, task.Size);
        Assert.Equal(TaskRisk.Risky, task.Risk);
        Assert.Equal(3, task.ReviewCount);
        Assert.True(task.VerifyRequired);
        Assert.Equal(4, task.Iteration);
        Assert.Equal("Acceptance", task.Acceptance);
        Assert.Equal(["src/A.cs", "src/B.cs"], task.Touches);
        Assert.Equal("T-0000", task.ParentId);
        Assert.Equal("owner", task.Owner);
        Assert.Equal("session-1", task.OwnerSession);
        Assert.Equal("2026-01-03T00:00:00Z", task.LeaseUntil);
        Assert.Equal("worktrees/T-0001", task.Worktree);
        Assert.Equal("work/T-0001", task.Branch);
        Assert.Equal("abc123", task.HeadSha);
        Assert.Equal("checkpoint", task.Checkpoint);
        Assert.Equal(2, task.Attempts);
        Assert.Equal("reason", task.BlockedReason);
        Assert.Equal("2026-01-04T00:00:00Z", task.IntegratedAt);
        Assert.Equal("def456", task.IntegrationSha);
        Assert.Equal(At, task.CreatedAt);
        Assert.Equal("2026-01-05T00:00:00Z", task.UpdatedAt);
        Assert.Equal("2026-01-06T00:00:00Z", task.CompletedAt);

        DependencyEntity dependency = read.Dependencies.AsNoTracking().Single();
        Assert.Equal("T-0001", dependency.TaskId);
        Assert.Equal("T-0000", dependency.DependsOn);

        ReviewEntity review = read.Reviews.AsNoTracking().Single();
        Assert.True(review.Id > 0);
        Assert.Equal("T-0001", review.TaskId);
        Assert.Equal(At, review.At);
        Assert.Equal("fallback", review.ModelFamily);
        Assert.Equal("model-a", review.ModelId);
        Assert.Equal(ReviewVerdict.ApproveWithNotes, review.Verdict);
        Assert.Equal("ok", review.Summary);
        Assert.Equal("none", review.Findings);
        Assert.Equal("session-1", review.Session);
        Assert.Equal("abc123", review.HeadSha);

        VerificationEntity verification = read.Verifications.AsNoTracking().Single();
        Assert.True(verification.Id > 0);
        Assert.Equal("T-0001", verification.TaskId);
        Assert.Equal(At, verification.At);
        Assert.Equal(VerificationStatus.Fail, verification.Status);
        Assert.Equal("red", verification.Evidence);
        Assert.Equal("session-1", verification.Session);
        Assert.Equal("abc123", verification.HeadSha);

        AssumptionEntity assumption = read.Assumptions.AsNoTracking().Single();
        Assert.True(assumption.Id > 0);
        Assert.Equal("T-0001", assumption.TaskId);
        Assert.Equal(At, assumption.At);
        Assert.Equal("assume", assumption.Text);
        Assert.Equal("why", assumption.Rationale);
        Assert.False(assumption.Reversible);
        Assert.Equal("resolved", assumption.Status);
    }

    [Fact]
    public void ExplicitUpdatePersistsEnumZeroValues()
    {
        FleetDbContextFactory factory = CreateFactory();
        using (FleetDbContext context = factory.Create())
        {
            context.Tasks.Add(new TaskEntity
            {
                Id = "T-0001",
                Title = "Title",
                Status = TaskStatus.Review,
                Priority = 10,
                Size = TaskSize.M,
                Risk = TaskRisk.Risky,
                ReviewCount = 2,
                CreatedAt = At,
                UpdatedAt = At,
            });
            context.SaveChanges();
        }

        using (FleetDbContext context = factory.Create())
        {
            TaskEntity entity = context.Tasks.Single(task => task.Id == "T-0001");
            entity.Status = TaskStatus.Backlog;
            entity.Size = TaskSize.Xs;
            entity.Risk = TaskRisk.Trivial;
            context.SaveChanges();
        }

        using FleetDbContext read = factory.Create();
        TaskEntity stored = read.Tasks.AsNoTracking().Single(task => task.Id == "T-0001");
        Assert.Equal(TaskStatus.Backlog, stored.Status);
        Assert.Equal(TaskSize.Xs, stored.Size);
        Assert.Equal(TaskRisk.Trivial, stored.Risk);
    }

    [Fact]
    public void ModelPreservesTablesColumnsDefaultsKeysAndIndexes()
    {
        using FleetDbContext context = new FleetDbContextFactory(_root, create: true).Create();
        IModel model = context.Model;

        AssertColumns<MetaEntity>(model, "meta", ["key", "value"]);
        AssertColumns<TaskEntity>(
            model,
            "tasks",
            [
                "id",
                "title",
                "body",
                "status",
                "priority",
                "size",
                "risk",
                "review_count",
                "verify_required",
                "iteration",
                "acceptance",
                "touches",
                "parent_id",
                "owner",
                "owner_session",
                "lease_until",
                "worktree",
                "branch",
                "head_sha",
                "checkpoint",
                "attempts",
                "blocked_reason",
                "integrated_at",
                "integration_sha",
                "created_at",
                "updated_at",
                "completed_at",
                "tags_json",
            ]);
        AssertColumns<DependencyEntity>(model, "deps", ["task_id", "depends_on"]);
        AssertColumns<EventEntity>(model, "events", ["id", "task_id", "at", "kind", "actor", "data"]);
        AssertColumns<ReviewEntity>(
            model,
            "reviews",
            ["id", "task_id", "at", "model_family", "model_id", "verdict", "summary", "findings", "session", "head_sha"]);
        AssertColumns<VerificationEntity>(
            model,
            "verifications",
            ["id", "task_id", "at", "status", "evidence", "session", "head_sha"]);
        AssertColumns<AssumptionEntity>(
            model,
            "assumptions",
            ["id", "task_id", "at", "text", "rationale", "reversible", "status"]);
        AssertColumns<AttachmentEntity>(
            model,
            "attachments",
            [
                "id",
                "task_id",
                "original_file_name",
                "display_name",
                "media_type",
                "byte_size",
                "sha256",
                "created_at",
                "storage_path",
            ]);

        AssertKey<MetaEntity>(model, "Key");
        AssertKey<TaskEntity>(model, "Id");
        AssertKey<DependencyEntity>(model, "TaskId", "DependsOn");
        AssertKey<EventEntity>(model, "Id");
        AssertKey<ReviewEntity>(model, "Id");
        AssertKey<VerificationEntity>(model, "Id");
        AssertKey<AssumptionEntity>(model, "Id");
        AssertKey<AttachmentEntity>(model, "Id");

        AssertDefault<TaskEntity>(model, nameof(TaskEntity.Body), string.Empty);
        AssertDefault<TaskEntity>(model, nameof(TaskEntity.Status), TaskStatus.Backlog);
        AssertDefault<TaskEntity>(model, nameof(TaskEntity.Priority), 50);
        AssertDefault<TaskEntity>(model, nameof(TaskEntity.Size), TaskSize.S);
        AssertDefault<TaskEntity>(model, nameof(TaskEntity.Risk), TaskRisk.Standard);
        AssertDefault<TaskEntity>(model, nameof(TaskEntity.ReviewCount), 1);
        AssertDefault<TaskEntity>(model, nameof(TaskEntity.Acceptance), string.Empty);
        AssertDefault<TaskEntity>(model, nameof(TaskEntity.TouchesJson), "[]");
        AssertDefault<TaskEntity>(model, nameof(TaskEntity.Checkpoint), string.Empty);
        AssertDefault<EventEntity>(model, nameof(EventEntity.DataJson), "{}");
        AssertDefault<ReviewEntity>(model, nameof(ReviewEntity.Summary), string.Empty);
        AssertDefault<ReviewEntity>(model, nameof(ReviewEntity.Findings), string.Empty);
        AssertDefault<VerificationEntity>(model, nameof(VerificationEntity.Evidence), string.Empty);
        AssertDefault<AssumptionEntity>(model, nameof(AssumptionEntity.Rationale), string.Empty);
        AssertDefault<AssumptionEntity>(model, nameof(AssumptionEntity.Status), "active");

        AssertRequired<TaskEntity>(model, nameof(TaskEntity.Id));
        AssertRequired<TaskEntity>(model, nameof(TaskEntity.Title));
        AssertRequired<TaskEntity>(model, nameof(TaskEntity.Status));
        AssertRequired<TaskEntity>(model, nameof(TaskEntity.Size));
        AssertRequired<TaskEntity>(model, nameof(TaskEntity.Risk));
        AssertRequired<TaskEntity>(model, nameof(TaskEntity.CreatedAt));
        AssertRequired<TaskEntity>(model, nameof(TaskEntity.UpdatedAt));
        Assert.True(Property<TaskEntity>(model, nameof(TaskEntity.ParentId)).IsNullable);
        Assert.True(Property<TaskEntity>(model, nameof(TaskEntity.Owner)).IsNullable);
        Assert.True(Property<TaskEntity>(model, nameof(TaskEntity.BlockedReason)).IsNullable);
        Assert.True(Property<TaskEntity>(model, nameof(TaskEntity.CompletedAt)).IsNullable);
        Assert.True(Property<EventEntity>(model, nameof(EventEntity.TaskId)).IsNullable);
        Assert.True(Property<EventEntity>(model, nameof(EventEntity.Actor)).IsNullable);
        Assert.True(Property<ReviewEntity>(model, nameof(ReviewEntity.ModelId)).IsNullable);
        Assert.True(Property<ReviewEntity>(model, nameof(ReviewEntity.Session)).IsNullable);
        Assert.True(Property<VerificationEntity>(model, nameof(VerificationEntity.HeadSha)).IsNullable);
        Assert.True(Property<AssumptionEntity>(model, nameof(AssumptionEntity.TaskId)).IsNullable);

        AssertIndex<TaskEntity>(model, "idx_tasks_status", "Status");
        AssertIndex<EventEntity>(model, "idx_events_task", "TaskId", "Id");
        AssertIndex<ReviewEntity>(model, "idx_reviews_task", "TaskId", "Id");
        AssertIndex<VerificationEntity>(model, "idx_verifications_task", "TaskId", "Id");
        AssertIndex<AttachmentEntity>(model, "idx_attachments_task", "TaskId");
    }

    [Fact]
    public void AttachmentTableShapeMatchesTheModel()
    {
        FleetDbContextFactory factory = CreateFactory();
        using FleetDbContext context = factory.Create();

        var columns = context.Database
            .SqlQueryRaw<string>("SELECT name AS \"Value\" FROM pragma_table_info('attachments') ORDER BY cid")
            .ToList();
        var indexColumns = context.Database
            .SqlQueryRaw<string>("SELECT name AS \"Value\" FROM pragma_index_info('idx_attachments_task') ORDER BY seqno")
            .ToList();
        var indexNames = context.Database
            .SqlQueryRaw<string>("SELECT name AS \"Value\" FROM pragma_index_list('attachments') ORDER BY name")
            .AsEnumerable()
            .Where(name => name.StartsWith("idx_", StringComparison.Ordinal))
            .ToList();

        Assert.Equal(
            [
                "id",
                "task_id",
                "original_file_name",
                "display_name",
                "media_type",
                "byte_size",
                "sha256",
                "created_at",
                "storage_path",
            ],
            columns);
        Assert.Equal(["task_id"], indexColumns);
        Assert.Equal(["idx_attachments_task"], indexNames);
    }

    [Fact]
    public void ConstructingTheFactoryDoesNotCreateTheAttachmentsTable()
    {
        FleetDbContextFactory factory = CreateFactory();
        DropAttachmentSchema(factory);

        _ = new FleetDbContextFactory(_root);

        using FleetDbContext context = factory.Create();
        Assert.Empty(
            context.Database
                .SqlQueryRaw<string>(
                    "SELECT name AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name = 'attachments'")
                .ToArray());
    }

    [Fact]
    public void ConstructingTheFactoryDoesNotUpgradeAnEmptyBoardFile()
    {
        var boardPath = FleetRoot.BoardPath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(boardPath)!);
        File.WriteAllBytes(boardPath, []);

        _ = new FleetDbContextFactory(_root, create: true);

        Assert.Equal(0, new FileInfo(boardPath).Length);
    }

    [Fact]
    public void EnsureSchemaUpgradedCreatesTheAttachmentsTable()
    {
        FleetDbContextFactory factory = CreateFactory();
        DropAttachmentSchema(factory);

        factory.EnsureSchemaUpgraded();

        using FleetDbContext context = factory.Create();
        Assert.Equal(
            ["attachments"],
            context.Database
                .SqlQueryRaw<string>(
                    "SELECT name AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name = 'attachments'")
                .ToArray());
        Assert.Equal(
            ["task_id"],
            context.Database
                .SqlQueryRaw<string>("SELECT name AS \"Value\" FROM pragma_index_info('idx_attachments_task') ORDER BY seqno")
                .ToArray());
    }

    [Fact]
    public void EnsureCreatedBuildsTheFullSchemaOnAnEmptyBoardFile()
    {
        var boardPath = FleetRoot.BoardPath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(boardPath)!);
        File.WriteAllBytes(boardPath, []);
        var factory = new FleetDbContextFactory(_root, create: true);

        factory.EnsureCreated();

        using FleetDbContext context = factory.Create();
        Assert.True(context.Database.CanConnect());
        Assert.Empty(context.Tasks);
        Assert.Empty(context.Attachments);
        Assert.Equal(
            ["attachments"],
            context.Database
                .SqlQueryRaw<string>(
                    "SELECT name AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name = 'attachments'")
                .ToArray());
    }

    [Fact]
    public void EnsureSchemaUpgradedSkipsAMissingBoardFile()
    {
        var factory = new FleetDbContextFactory(_root, create: true);

        factory.EnsureSchemaUpgraded();

        Assert.False(File.Exists(FleetRoot.BoardPath(_root)));
    }

    [Fact]
    public void EnsureSchemaUpgradedSkipsAnEmptyBoardFile()
    {
        var boardPath = FleetRoot.BoardPath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(boardPath)!);
        File.WriteAllBytes(boardPath, []);
        var factory = new FleetDbContextFactory(_root, create: true);

        factory.EnsureSchemaUpgraded();

        Assert.Equal(0, new FileInfo(boardPath).Length);
    }

    [Fact]
    public void StoreDefaultsFillColumnsOmittedByRawInserts()
    {
        FleetDbContextFactory factory = CreateFactory();
        using FleetDbContext context = factory.Create();
        context.Database.ExecuteSqlRaw(
            "INSERT INTO tasks (id, title, verify_required, iteration, attempts, created_at, updated_at) " +
            "VALUES ('T-0001', 'Title', 0, 0, 0, '2026-01-02T03:04:05Z', '2026-01-02T03:04:05Z')");
        context.Database.ExecuteSqlRaw(
            "INSERT INTO events (at, kind) VALUES ('2026-01-02T03:04:05Z', 'raw')");
        context.Database.ExecuteSqlRaw(
            "INSERT INTO reviews (task_id, at, model_family, verdict) " +
            "VALUES ('T-0001', '2026-01-02T03:04:05Z', 'fallback', 'APPROVE')");
        context.Database.ExecuteSqlRaw(
            "INSERT INTO verifications (task_id, at, status) " +
            "VALUES ('T-0001', '2026-01-02T03:04:05Z', 'PASS')");
        context.Database.ExecuteSqlRaw(
            "INSERT INTO assumptions (at, text, reversible) " +
            "VALUES ('2026-01-02T03:04:05Z', 'assume', 1)");
        context.Database.ExecuteSqlRaw("INSERT INTO meta (\"key\", value) VALUES ('schema', '1')");

        TaskEntity task = context.Tasks.AsNoTracking().Single();
        Assert.Equal(TaskStatus.Backlog, task.Status);
        Assert.Equal(50, task.Priority);
        Assert.Equal(TaskSize.S, task.Size);
        Assert.Equal(TaskRisk.Standard, task.Risk);
        Assert.Equal(1, task.ReviewCount);
        Assert.Equal(string.Empty, task.Body);
        Assert.Equal(string.Empty, task.Acceptance);
        Assert.Equal("[]", task.TouchesJson);
        Assert.Equal(string.Empty, task.Checkpoint);
        Assert.False(task.VerifyRequired);
        Assert.Equal(0, task.Iteration);
        Assert.Equal(0, task.Attempts);
        Assert.Null(task.ParentId);

        EventEntity storedEvent = context.Events.AsNoTracking().Single();
        Assert.True(storedEvent.Id > 0);
        Assert.Null(storedEvent.TaskId);
        Assert.Null(storedEvent.Actor);
        Assert.Equal("{}", storedEvent.DataJson);

        ReviewEntity review = context.Reviews.AsNoTracking().Single();
        Assert.Equal(ReviewVerdict.Approve, review.Verdict);
        Assert.Equal(string.Empty, review.Summary);
        Assert.Equal(string.Empty, review.Findings);
        Assert.Null(review.ModelId);
        Assert.Null(review.Session);
        Assert.Null(review.HeadSha);

        VerificationEntity verification = context.Verifications.AsNoTracking().Single();
        Assert.Equal(VerificationStatus.Pass, verification.Status);
        Assert.Equal(string.Empty, verification.Evidence);
        Assert.Null(verification.Session);
        Assert.Null(verification.HeadSha);

        AssumptionEntity assumption = context.Assumptions.AsNoTracking().Single();
        Assert.Null(assumption.TaskId);
        Assert.Equal(string.Empty, assumption.Rationale);
        Assert.Equal("active", assumption.Status);
        Assert.True(assumption.Reversible);

        Assert.Equal("1", context.GetMeta("schema"));
    }

    private static void AssertColumns<TEntity>(IModel model, string table, string[] columns)
        where TEntity : class
    {
        IEntityType entity = model.FindEntityType(typeof(TEntity))!;
        Assert.Equal(table, entity.GetTableName());
        Assert.Equal(
            columns.Order(StringComparer.Ordinal),
            entity.GetProperties().Select(property => property.GetColumnName()).Order(StringComparer.Ordinal));
    }

    private static void AssertKey<TEntity>(IModel model, params string[] properties)
        where TEntity : class
    {
        IKey key = model.FindEntityType(typeof(TEntity))!.FindPrimaryKey()!;
        Assert.Equal(properties, key.Properties.Select(property => property.Name));
    }

    private static void AssertDefault<TEntity>(IModel model, string propertyName, object? expected)
        where TEntity : class =>
        Assert.Equal(expected, Property<TEntity>(model, propertyName).GetDefaultValue());

    private static void AssertRequired<TEntity>(IModel model, string propertyName)
        where TEntity : class =>
        Assert.False(Property<TEntity>(model, propertyName).IsNullable);

    private static void AssertIndex<TEntity>(IModel model, string name, params string[] properties)
        where TEntity : class
    {
        IIndex index = model.FindEntityType(typeof(TEntity))!
            .GetIndexes()
            .Single(candidate => candidate.GetDatabaseName() == name);
        Assert.Equal(properties, index.Properties.Select(property => property.Name));
    }

    private static IProperty Property<TEntity>(IModel model, string propertyName)
        where TEntity : class =>
        model.FindEntityType(typeof(TEntity))!.FindProperty(propertyName)!;
}

public sealed class ModelsCoverageTests
{
    private const string At = "2026-01-02T03:04:05Z";

    [Fact]
    public void PendingQueueRecordsExposeState()
    {
        var review = new ReviewPendingTask
        {
            Id = "T-0001",
            Title = "Review",
            Approvals = 1,
            Required = 2,
            Verified = true,
            VerifyRequired = true,
            HeadSha = "abc123",
        };
        Assert.Equal("T-0001", review.Id);
        Assert.Equal("Review", review.Title);
        Assert.Equal(1, review.Approvals);
        Assert.Equal(2, review.Required);
        Assert.True(review.Verified);
        Assert.True(review.VerifyRequired);
        Assert.Equal("abc123", review.HeadSha);

        var delivery = new DeliveryPendingTask
        {
            Id = "T-0002",
            Title = "Deliver",
            Url = "https://example.test/pr/1",
            ChecksState = "success",
            ChecksTotal = 4,
            ChecksPassing = 3,
            ChecksFailing = 1,
            ChecksPending = 0,
            ReviewState = "approved",
            Approvals = 2,
            ChangesRequested = 1,
            Mergeable = "mergeable",
            MergeState = "clean",
        };
        Assert.Equal("T-0002", delivery.Id);
        Assert.Equal("Deliver", delivery.Title);
        Assert.Equal("https://example.test/pr/1", delivery.Url);
        Assert.Equal("success", delivery.ChecksState);
        Assert.Equal(4, delivery.ChecksTotal);
        Assert.Equal(3, delivery.ChecksPassing);
        Assert.Equal(1, delivery.ChecksFailing);
        Assert.Equal(0, delivery.ChecksPending);
        Assert.Equal("approved", delivery.ReviewState);
        Assert.Equal(2, delivery.Approvals);
        Assert.Equal(1, delivery.ChangesRequested);
        Assert.Equal("mergeable", delivery.Mergeable);
        Assert.Equal("clean", delivery.MergeState);
    }

    [Fact]
    public void BoardQueueAndRecoveryRecordsExposeState()
    {
        var integratedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var boardTask = new BoardTask(
            "T-0001",
            "Title",
            TaskStatus.Review,
            TaskSize.M,
            TaskRisk.Risky,
            42,
            1,
            2,
            ["T-0000"],
            "blocked",
            true,
            integratedAt,
            "owner",
            At);
        Assert.Equal("T-0001", boardTask.Id);
        Assert.Equal("Title", boardTask.Title);
        Assert.Equal(TaskStatus.Review, boardTask.Status);
        Assert.Equal(TaskSize.M, boardTask.Size);
        Assert.Equal(TaskRisk.Risky, boardTask.Risk);
        Assert.Equal(42, boardTask.Priority);
        Assert.Equal(1, boardTask.Approvals);
        Assert.Equal(2, boardTask.ReviewCount);
        Assert.Equal(["T-0000"], boardTask.Deps);
        Assert.Equal("blocked", boardTask.BlockedReason);
        Assert.True(boardTask.LeaseExpired);
        Assert.Equal(integratedAt, boardTask.IntegratedAt);
        Assert.Equal("owner", boardTask.Owner);
        Assert.Equal(At, boardTask.UpdatedAt);
        Assert.Null(boardTask.Delivery);

        var blocked = new BlockedTask { Id = "T-0002", Title = "Blocked", Reason = "waiting" };
        Assert.Equal("T-0002", blocked.Id);
        Assert.Equal("Blocked", blocked.Title);
        Assert.Equal("waiting", blocked.Reason);

        var recovered = new RecoveredTask
        {
            Id = "T-0003",
            Status = TaskStatus.Ready,
            Reason = "lease expired",
        };
        Assert.Equal("T-0003", recovered.Id);
        Assert.Equal(TaskStatus.Ready, recovered.Status);
        Assert.Equal("lease expired", recovered.Reason);

        var assumption = new AssumptionRecord
        {
            Id = 7,
            TaskId = "T-0004",
            At = At,
            Text = "assume",
            Rationale = "why",
            Reversible = false,
            Status = "resolved",
        };
        Assert.Equal(7, assumption.Id);
        Assert.Equal("T-0004", assumption.TaskId);
        Assert.Equal(At, assumption.At);
        Assert.Equal("assume", assumption.Text);
        Assert.Equal("why", assumption.Rationale);
        Assert.False(assumption.Reversible);
        Assert.Equal("resolved", assumption.Status);
    }

    [Fact]
    public void IntegrationGcAndDoctorRecordsExposeState()
    {
        var conflict = new IntegrationConflict
        {
            Id = "T-0001",
            Reason = "conflict",
            Files = ["src/A.cs"],
            Resolver = "worker",
        };
        Assert.Equal("T-0001", conflict.Id);
        Assert.Equal("conflict", conflict.Reason);
        Assert.Equal(["src/A.cs"], conflict.Files);
        Assert.Equal("worker", conflict.Resolver);

        var test = new IntegrationTestResult
        {
            Command = "dotnet test",
            ExitCode = 1,
            Output = "failed",
        };
        Assert.Equal("dotnet test", test.Command);
        Assert.Equal(1, test.ExitCode);
        Assert.Equal("failed", test.Output);

        var integration = new IntegrationResult
        {
            Merged = [new MergedTask { Id = "T-0001", Sha = "abc123" }],
            Conflicts = [conflict],
            Test = test,
            Promoted = new PromotionResult { Ok = true, Sha = "def456" },
            IntegrationBranch = "integration",
            IntegrationWorktree = "worktrees/integration",
            Message = "done",
        };
        Assert.Single(integration.Merged);
        Assert.Single(integration.Conflicts);
        Assert.Same(test, integration.Test);
        Assert.Equal("def456", integration.Promoted!.Sha);
        Assert.Equal("integration", integration.IntegrationBranch);
        Assert.Equal("worktrees/integration", integration.IntegrationWorktree);
        Assert.Equal("done", integration.Message);

        var skipped = new GcSkipped { Id = "T-0002", Reason = "dirty" };
        Assert.Equal("T-0002", skipped.Id);
        Assert.Equal("dirty", skipped.Reason);

        var gc = new GcResult
        {
            Removed = ["worktrees/T-0001"],
            Skipped = [skipped],
            DryRun = true,
        };
        Assert.Equal(["worktrees/T-0001"], gc.Removed);
        Assert.Single(gc.Skipped);
        Assert.True(gc.DryRun);

        var check = new DoctorCheck
        {
            Check = "board",
            Ok = false,
            Path = "board.sqlite3",
            Detail = "missing",
        };
        Assert.Equal("board", check.Check);
        Assert.False(check.Ok);
        Assert.Equal("board.sqlite3", check.Path);
        Assert.Equal("missing", check.Detail);

        var doctor = new DoctorResult { Ok = false, Checks = [check] };
        Assert.False(doctor.Ok);
        Assert.Single(doctor.Checks);
    }

    [Fact]
    public void DaemonAndTickRecordsExposeState()
    {
        var state = new DaemonState
        {
            Failures = 1,
            Ticks = 2,
            LastTickAt = At,
            LastExitCode = 1,
            LastDurationSeconds = 1.5,
            LastLog = "log",
            TimedOut = false,
        };
        Assert.Equal(1, state.Failures);
        Assert.Equal(2, state.Ticks);
        Assert.Equal(At, state.LastTickAt);
        Assert.Equal(1, state.LastExitCode);
        Assert.Equal(1.5, state.LastDurationSeconds);
        Assert.Equal("log", state.LastLog);
        Assert.False(state.TimedOut);

        var status = new DaemonStatus
        {
            Running = true,
            Pid = 123,
            Session = "session-1",
            State = state,
            Log = "daemon.log",
            LastTickLogs = ["tick"],
        };
        Assert.True(status.Running);
        Assert.Equal(123, status.Pid);
        Assert.Equal("session-1", status.Session);
        Assert.Same(state, status.State);
        Assert.Equal("daemon.log", status.Log);
        Assert.Equal(["tick"], status.LastTickLogs);

        var boardStatus = new BoardStatus
        {
            Root = "repo-root",
            Counts = new StatusCounts { Ready = 1 },
            Wip = new WipStatus { Doing = 1, Max = 2 },
            GeneratedAt = At,
        };
        var tick = new TickResult
        {
            Ran = true,
            Reason = "due",
            DryRun = false,
            Command = ["dotnet", "test"],
            ExitCode = 0,
            DurationSeconds = 2.5,
            Session = "session-1",
            Log = "tick.log",
            TimedOut = false,
            Status = boardStatus,
            Error = "none",
        };
        Assert.True(tick.Ran);
        Assert.Equal("due", tick.Reason);
        Assert.False(tick.DryRun);
        Assert.Equal(["dotnet", "test"], tick.Command);
        Assert.Equal(0, tick.ExitCode);
        Assert.Equal(2.5, tick.DurationSeconds);
        Assert.Equal("session-1", tick.Session);
        Assert.Equal("tick.log", tick.Log);
        Assert.False(tick.TimedOut);
        Assert.Same(boardStatus, tick.Status);
        Assert.Equal("none", tick.Error);
    }

    [Fact]
    public void StatsRecordExposesStateAndEmptyDictionaries()
    {
        var stats = new StatsResult
        {
            Total = 3,
            Counts = new StatusCounts { Done = 3 },
            Throughput7d = 2,
            CycleTimeMedianMinutes = 12.5,
            ReviewBlockRate = 0.25,
            ActiveAssumptions = 1,
        };
        Assert.Equal(3, stats.Total);
        Assert.Equal(3, stats.Counts.Done);
        Assert.Equal(2, stats.Throughput7d);
        Assert.Equal(12.5, stats.CycleTimeMedianMinutes);
        Assert.Equal(0.25, stats.ReviewBlockRate);
        Assert.Equal(1, stats.ActiveAssumptions);
        Assert.Empty(stats.BlockedReasons);
        Assert.Empty(stats.ByRisk);
    }

    [Fact]
    public void FleetTaskSerializesSnakeCaseAndOmitsNullSections()
    {
        FleetTask task = NewTask();
        var json = JsonSerializer.Serialize(task, FleetJson.Options);
        using var document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        Assert.Equal("T-0001", root.GetProperty("id").GetString());
        Assert.Equal("Title", root.GetProperty("title").GetString());
        Assert.Equal("Body", root.GetProperty("body").GetString());
        Assert.Equal("review", root.GetProperty("status").GetString());
        Assert.Equal(42, root.GetProperty("priority").GetInt32());
        Assert.Equal("M", root.GetProperty("size").GetString());
        Assert.Equal("risky", root.GetProperty("risk").GetString());
        Assert.Equal(2, root.GetProperty("review_count").GetInt32());
        Assert.True(root.GetProperty("verify_required").GetBoolean());
        Assert.Equal(3, root.GetProperty("iteration").GetInt32());
        Assert.Equal("Acceptance", root.GetProperty("acceptance").GetString());
        Assert.Equal("src/A.cs", root.GetProperty("touches")[0].GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("parent_id").ValueKind);
        Assert.Empty(root.GetProperty("deps").EnumerateArray());
        Assert.Empty(root.GetProperty("dependents").EnumerateArray());
        Assert.True(root.GetProperty("deps_done").GetBoolean());
        Assert.False(root.GetProperty("verified").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("delivery").ValueKind);
        Assert.False(root.TryGetProperty("sync_reference", out _));
        Assert.False(root.TryGetProperty("reviews", out _));
        Assert.False(root.TryGetProperty("verifications", out _));
        Assert.False(root.TryGetProperty("events", out _));
    }

    [Fact]
    public void FleetTaskDeserializesNestedSections()
    {
        FleetTask original = NewTask() with
        {
            SyncReference = "#24",
            Reviews =
            [
                new ReviewRecord
                {
                    Id = 7,
                    TaskId = "T-0001",
                    At = At,
                    ModelFamily = "fallback",
                    ModelId = "model-a",
                    Verdict = ReviewVerdict.ApproveWithNotes,
                    Summary = "ok",
                    Findings = "none",
                    Session = "session-1",
                    HeadSha = "abc123",
                },
            ],
            Verifications =
            [
                new VerificationRecord
                {
                    Id = 8,
                    TaskId = "T-0001",
                    At = At,
                    Status = VerificationStatus.Pass,
                    Evidence = "green",
                    Session = "session-1",
                    HeadSha = "abc123",
                },
            ],
            Events =
            [
                new TaskEventRecord
                {
                    Id = 9,
                    TaskId = "T-0001",
                    At = At,
                    Kind = "added",
                    Actor = "worker",
                    Data = JsonElement.Parse("{\"n\":1}"),
                },
            ],
        };

        var json = JsonSerializer.Serialize(original, FleetJson.Options);
        FleetTask? parsed = JsonSerializer.Deserialize<FleetTask>(json, FleetJson.Options);
        Assert.NotNull(parsed);
        Assert.Equal("T-0001", parsed.Id);
        Assert.Equal("#24", parsed.SyncReference);
        Assert.Equal(TaskStatus.Review, parsed.Status);
        Assert.Equal(["src/A.cs"], parsed.Touches);
        ReviewRecord review = Assert.Single(parsed.Reviews!);
        Assert.Equal(ReviewVerdict.ApproveWithNotes, review.Verdict);
        Assert.Equal("model-a", review.ModelId);
        VerificationRecord verification = Assert.Single(parsed.Verifications!);
        Assert.Equal(VerificationStatus.Pass, verification.Status);
        TaskEventRecord storedEvent = Assert.Single(parsed.Events!);
        Assert.Equal("added", storedEvent.Kind);
        Assert.Equal(1, storedEvent.Data.GetProperty("n").GetInt32());
    }

    [Fact]
    public void BoardStatusSerializesConfiguredSections()
    {
        var status = new BoardStatus
        {
            Root = "repo-root",
            Counts = new StatusCounts { Ready = 1 },
            Wip = new WipStatus(),
            GeneratedAt = At,
        };
        var json = JsonSerializer.Serialize(status, FleetJson.Options);
        using var document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        Assert.Equal("repo-root", root.GetProperty("root").GetString());
        Assert.Equal(1, root.GetProperty("counts").GetProperty("ready").GetInt32());
        Assert.Equal("auto", root.GetProperty("wip").GetProperty("mode").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("capacity").ValueKind);
        Assert.False(root.TryGetProperty("quota", out _));
        Assert.False(root.TryGetProperty("engine_version", out _));
        Assert.False(root.TryGetProperty("engine_protocol", out _));
        Assert.Equal(At, root.GetProperty("generated_at").GetString());
        Assert.Empty(root.GetProperty("reasons").EnumerateArray());
    }

    private static FleetTask NewTask() => new()
    {
        Id = "T-0001",
        Title = "Title",
        Body = "Body",
        Status = TaskStatus.Review,
        Priority = 42,
        Size = TaskSize.M,
        Risk = TaskRisk.Risky,
        ReviewCount = 2,
        VerifyRequired = true,
        Iteration = 3,
        Acceptance = "Acceptance",
        Touches = ["src/A.cs"],
        CreatedAt = At,
        UpdatedAt = At,
    };
}
