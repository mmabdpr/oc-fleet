using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace OcFleet.Core;

public sealed class MetaEntity
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

public sealed class TaskEntity
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public TaskStatus Status { get; set; }
    public int Priority { get; set; }
    public TaskSize Size { get; set; }
    public TaskRisk Risk { get; set; }
    public int ReviewCount { get; set; }
    public bool VerifyRequired { get; set; }
    public int Iteration { get; set; }
    public string Acceptance { get; set; } = string.Empty;
    public string TouchesJson { get; set; } = "[]";

    /// <summary>
    /// JSON array of normalized tags. Null (a legacy row or a task that never
    /// had tags) reads as no tags; there is no store default.
    /// </summary>
    public string? TagsJson { get; set; }
    public string? ParentId { get; set; }
    public string? Owner { get; set; }
    public string? OwnerSession { get; set; }
    public string? LeaseUntil { get; set; }
    public string? Worktree { get; set; }
    public string? Branch { get; set; }
    public string? HeadSha { get; set; }
    public string Checkpoint { get; set; } = string.Empty;
    public int Attempts { get; set; }
    public string? BlockedReason { get; set; }
    public string? IntegratedAt { get; set; }
    public string? IntegrationSha { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
    public string? CompletedAt { get; set; }
}

public sealed class DependencyEntity
{
    public string TaskId { get; set; } = string.Empty;
    public string DependsOn { get; set; } = string.Empty;
}

public sealed class EventEntity
{
    public long Id { get; set; }
    public string? TaskId { get; set; }
    public string At { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string? Actor { get; set; }
    public string DataJson { get; set; } = "{}";
}

public sealed class ReviewEntity
{
    public long Id { get; set; }
    public string TaskId { get; set; } = string.Empty;
    public string At { get; set; } = string.Empty;
    public string ModelFamily { get; set; } = string.Empty;
    public string? ModelId { get; set; }
    public ReviewVerdict Verdict { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string Findings { get; set; } = string.Empty;
    public string? Session { get; set; }
    public string? HeadSha { get; set; }
}

public sealed class VerificationEntity
{
    public long Id { get; set; }
    public string TaskId { get; set; } = string.Empty;
    public string At { get; set; } = string.Empty;
    public VerificationStatus Status { get; set; }
    public string Evidence { get; set; } = string.Empty;
    public string? Session { get; set; }
    public string? HeadSha { get; set; }
}

public sealed class AssumptionEntity
{
    public long Id { get; set; }
    public string? TaskId { get; set; }
    public string At { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string Rationale { get; set; } = string.Empty;
    public bool Reversible { get; set; } = true;
    public string Status { get; set; } = "active";
}

public sealed class AttachmentEntity
{
    public string Id { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public string OriginalFileName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public long ByteSize { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string StoragePath { get; set; } = string.Empty;
}

public sealed class FleetDbContext(DbContextOptions<FleetDbContext> options) : DbContext(options)
{
    // The compiled model in CompiledModels/ is auto-discovered. Regenerate it after
    // changing this model: dotnet ef dbcontext optimize --project src/OcFleet.Core
    // --startup-project src/OcFleet.Core --context FleetDbContext --output-dir
    // CompiledModels --namespace OcFleet.Core.CompiledModels --configuration Release
    public DbSet<MetaEntity> Meta => Set<MetaEntity>();
    public DbSet<TaskEntity> Tasks => Set<TaskEntity>();
    public DbSet<DependencyEntity> Dependencies => Set<DependencyEntity>();
    public DbSet<EventEntity> Events => Set<EventEntity>();
    public DbSet<ReviewEntity> Reviews => Set<ReviewEntity>();
    public DbSet<VerificationEntity> Verifications => Set<VerificationEntity>();
    public DbSet<AssumptionEntity> Assumptions => Set<AssumptionEntity>();
    public DbSet<AttachmentEntity> Attachments => Set<AttachmentEntity>();

    public string? GetMeta(string key, string? fallback = null) =>
        Meta.AsNoTracking().FirstOrDefault(entry => entry.Key == key)?.Value ?? fallback;

    public void SetMeta(string key, string value)
    {
        MetaEntity? entry = Meta.Find(key);
        if (entry is null)
        {
            Meta.Add(new MetaEntity { Key = key, Value = value });
            return;
        }

        entry.Value = value;
    }

    public void LogEvent(IClock clock, string? taskId, string kind, string? actor = null, object? data = null)
    {
        Events.Add(new EventEntity
        {
            TaskId = taskId,
            At = FleetTime.Format(clock.UtcNow),
            Kind = kind,
            Actor = actor,
            DataJson = data is null ? "{}" : JsonSerializer.Serialize(data, FleetJson.Options),
        });
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MetaEntity>(entity =>
        {
            entity.ToTable("meta");
            entity.HasKey(entry => entry.Key);
            entity.Property(entry => entry.Key).HasColumnName("key");
            entity.Property(entry => entry.Value).HasColumnName("value").IsRequired();
        });

        modelBuilder.Entity<TaskEntity>(ConfigureTask);
        modelBuilder.Entity<DependencyEntity>(entity =>
        {
            entity.ToTable("deps");
            entity.HasKey(dependency => new { dependency.TaskId, dependency.DependsOn });
            entity.Property(dependency => dependency.TaskId).HasColumnName("task_id");
            entity.Property(dependency => dependency.DependsOn).HasColumnName("depends_on");
        });
        modelBuilder.Entity<EventEntity>(entity =>
        {
            entity.ToTable("events");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).HasColumnName("id");
            entity.Property(item => item.TaskId).HasColumnName("task_id");
            entity.Property(item => item.At).HasColumnName("at").IsRequired();
            entity.Property(item => item.Kind).HasColumnName("kind").IsRequired();
            entity.Property(item => item.Actor).HasColumnName("actor");
            entity.Property(item => item.DataJson).HasColumnName("data").HasDefaultValue("{}");
            entity.HasIndex(item => new { item.TaskId, item.Id }).HasDatabaseName("idx_events_task");
        });
        modelBuilder.Entity<ReviewEntity>(entity =>
        {
            entity.ToTable("reviews");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).HasColumnName("id");
            entity.Property(item => item.TaskId).HasColumnName("task_id").IsRequired();
            entity.Property(item => item.At).HasColumnName("at").IsRequired();
            entity.Property(item => item.ModelFamily).HasColumnName("model_family").IsRequired();
            entity.Property(item => item.ModelId).HasColumnName("model_id");
            entity.Property(item => item.Verdict)
                .HasColumnName("verdict")
                .HasConversion(value => value.ToDb(), value => FleetValues.ParseVerdict(value))
                .IsRequired();
            entity.Property(item => item.Summary).HasColumnName("summary").HasDefaultValue(string.Empty);
            entity.Property(item => item.Findings).HasColumnName("findings").HasDefaultValue(string.Empty);
            entity.Property(item => item.Session).HasColumnName("session");
            entity.Property(item => item.HeadSha).HasColumnName("head_sha");
            entity.HasIndex(item => new { item.TaskId, item.Id }).HasDatabaseName("idx_reviews_task");
        });
        modelBuilder.Entity<VerificationEntity>(entity =>
        {
            entity.ToTable("verifications");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).HasColumnName("id");
            entity.Property(item => item.TaskId).HasColumnName("task_id").IsRequired();
            entity.Property(item => item.At).HasColumnName("at").IsRequired();
            entity.Property(item => item.Status)
                .HasColumnName("status")
                .HasConversion(value => value.ToDb(), value => FleetValues.ParseVerification(value))
                .IsRequired();
            entity.Property(item => item.Evidence).HasColumnName("evidence").HasDefaultValue(string.Empty);
            entity.Property(item => item.Session).HasColumnName("session");
            entity.Property(item => item.HeadSha).HasColumnName("head_sha");
            entity.HasIndex(item => new { item.TaskId, item.Id }).HasDatabaseName("idx_verifications_task");
        });
        modelBuilder.Entity<AssumptionEntity>(entity =>
        {
            entity.ToTable("assumptions");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).HasColumnName("id");
            entity.Property(item => item.TaskId).HasColumnName("task_id");
            entity.Property(item => item.At).HasColumnName("at").IsRequired();
            entity.Property(item => item.Text).HasColumnName("text").IsRequired();
            entity.Property(item => item.Rationale).HasColumnName("rationale").HasDefaultValue(string.Empty);
            entity.Property(item => item.Reversible).HasColumnName("reversible");
            entity.Property(item => item.Status).HasColumnName("status").HasDefaultValue("active");
        });
        modelBuilder.Entity<AttachmentEntity>(entity =>
        {
            entity.ToTable("attachments");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).HasColumnName("id").IsRequired();
            entity.Property(item => item.TaskId).HasColumnName("task_id").IsRequired();
            entity.Property(item => item.OriginalFileName).HasColumnName("original_file_name").IsRequired();
            entity.Property(item => item.DisplayName).HasColumnName("display_name").IsRequired();
            entity.Property(item => item.MediaType).HasColumnName("media_type").IsRequired();
            entity.Property(item => item.ByteSize).HasColumnName("byte_size");
            entity.Property(item => item.Sha256).HasColumnName("sha256").IsRequired();
            entity.Property(item => item.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(item => item.StoragePath).HasColumnName("storage_path").IsRequired();
            entity.HasIndex(item => item.TaskId).HasDatabaseName("idx_attachments_task");
        });
    }

    private static void ConfigureTask(EntityTypeBuilder<TaskEntity> entity)
    {
        entity.ToTable("tasks");
        entity.HasKey(task => task.Id);
        entity.Property(task => task.Id).HasColumnName("id");
        entity.Property(task => task.Title).HasColumnName("title").IsRequired();
        entity.Property(task => task.Body).HasColumnName("body").HasDefaultValue(string.Empty);
        entity.Property(task => task.Status)
            .HasColumnName("status")
            .HasConversion(value => value.ToDb(), value => FleetValues.ParseStatus(value))
            .HasDefaultValue(TaskStatus.Backlog)
            .ValueGeneratedNever()
            .IsRequired();
        // Priority 0, Trivial risk, Xs size, a 0 review count and Backlog status
        // are legitimate values that coincide with the CLR defaults. The store
        // defaults remain for raw inserts and existing databases, but
        // ValueGeneratedNever makes EF write the real values instead of silently
        // replacing them with 50, Standard, S or 1 (and keeps status explicit).
        entity.Property(task => task.Priority)
            .HasColumnName("priority")
            .HasDefaultValue(50)
            .ValueGeneratedNever();
        entity.Property(task => task.Size)
            .HasColumnName("size")
            .HasConversion(value => value.ToDb(), value => FleetValues.ParseSize(value))
            .HasDefaultValue(TaskSize.S)
            .ValueGeneratedNever()
            .IsRequired();
        entity.Property(task => task.Risk)
            .HasColumnName("risk")
            .HasConversion(value => value.ToDb(), value => FleetValues.ParseRisk(value))
            .HasDefaultValue(TaskRisk.Standard)
            .ValueGeneratedNever()
            .IsRequired();
        entity.Property(task => task.ReviewCount)
            .HasColumnName("review_count")
            .HasDefaultValue(1)
            .ValueGeneratedNever();
        entity.Property(task => task.VerifyRequired).HasColumnName("verify_required");
        entity.Property(task => task.Iteration).HasColumnName("iteration");
        entity.Property(task => task.Acceptance).HasColumnName("acceptance").HasDefaultValue(string.Empty);
        entity.Property(task => task.TouchesJson).HasColumnName("touches").HasDefaultValue("[]");
        entity.Property(task => task.TagsJson).HasColumnName("tags_json");
        entity.Property(task => task.ParentId).HasColumnName("parent_id");
        entity.Property(task => task.Owner).HasColumnName("owner");
        entity.Property(task => task.OwnerSession).HasColumnName("owner_session");
        entity.Property(task => task.LeaseUntil).HasColumnName("lease_until");
        entity.Property(task => task.Worktree).HasColumnName("worktree");
        entity.Property(task => task.Branch).HasColumnName("branch");
        entity.Property(task => task.HeadSha).HasColumnName("head_sha");
        entity.Property(task => task.Checkpoint).HasColumnName("checkpoint").HasDefaultValue(string.Empty);
        entity.Property(task => task.Attempts).HasColumnName("attempts");
        entity.Property(task => task.BlockedReason).HasColumnName("blocked_reason");
        entity.Property(task => task.IntegratedAt).HasColumnName("integrated_at");
        entity.Property(task => task.IntegrationSha).HasColumnName("integration_sha");
        entity.Property(task => task.CreatedAt).HasColumnName("created_at").IsRequired();
        entity.Property(task => task.UpdatedAt).HasColumnName("updated_at").IsRequired();
        entity.Property(task => task.CompletedAt).HasColumnName("completed_at");
        entity.HasIndex(task => task.Status).HasDatabaseName("idx_tasks_status");
    }
}

public sealed class FleetDbContextFactory : IBoardStore
{
    private const string CreateAttachmentsTableSql =
        """
        CREATE TABLE IF NOT EXISTS "attachments" (
            "id" TEXT NOT NULL CONSTRAINT "PK_attachments" PRIMARY KEY,
            "task_id" TEXT NOT NULL,
            "original_file_name" TEXT NOT NULL,
            "display_name" TEXT NOT NULL,
            "media_type" TEXT NOT NULL,
            "byte_size" INTEGER NOT NULL,
            "sha256" TEXT NOT NULL,
            "created_at" TEXT NOT NULL,
            "storage_path" TEXT NOT NULL
        )
        """;

    private const string CreateAttachmentsIndexSql =
        """CREATE INDEX IF NOT EXISTS "idx_attachments_task" ON "attachments" ("task_id")""";

    private const int BusyTimeoutSeconds = 30;
    private readonly DbContextOptions<FleetDbContext> _options;

    public FleetDbContextFactory(string root, bool create = false)
    {
        DatabasePath = FleetRoot.BoardPath(root);
        if (!File.Exists(DatabasePath) && !create)
        {
            throw new FleetException(
                $"no fleet board at {DatabasePath}; run `fleetctl init`",
                "not_initialized");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = BusyTimeoutSeconds,
            Pooling = true,
        }.ToString();
        _options = new DbContextOptionsBuilder<FleetDbContext>()
            .UseSqlite(connectionString)
            .Options;
    }

    public string DatabasePath { get; }

    public FleetDbContext Create() => new(_options);

    /// <summary>
    /// Applies the idempotent attachment schema upgrade to a populated board.
    /// Board open and board initialization own this step; constructing the
    /// factory performs no database I/O, so a read-only board can be inspected
    /// without running DDL.
    /// </summary>
    internal void EnsureSchemaUpgraded()
    {
        // Boards created before attachments existed already have a populated
        // database file, so EnsureCreated is a no-op for them. The DDL is
        // idempotent, so every open can repeat it safely.
        if (!File.Exists(DatabasePath) || new FileInfo(DatabasePath).Length == 0)
        {
            return;
        }

        using FleetDbContext context = Create();
        UpgradeSchema(context);
    }

    public void EnsureCreated()
    {
        using (FleetDbContext context = Create())
        {
            context.Database.EnsureCreated();
        }

        EnsureSchemaUpgraded();
        // The receipt table is part of a new board's current schema; opening an existing
        // board never creates it.
        using FleetDbContext initialized = Create();
        initialized.Database.ExecuteSqlRaw(VmReceiptRows.CreateTableSql);
    }

    private static void UpgradeSchema(FleetDbContext context)
    {
        context.Database.ExecuteSqlRaw(CreateAttachmentsTableSql);
        context.Database.ExecuteSqlRaw(CreateAttachmentsIndexSql);

        var connection = (SqliteConnection)context.Database.GetDbConnection();
        connection.Open();
        // An immediate transaction takes the write lock before the column
        // check, so two processes opening the same legacy board cannot both
        // decide the column is missing.
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        TaskTagsColumn.Ensure(connection, transaction);
        transaction.Commit();
    }
}

/// <summary>
/// The additive <c>tags_json</c> task column shared by every upgrade path: a
/// writable board open or init, and a staged import or restore snapshot. The
/// column is nullable with no store default, and the schema version does not
/// change. Callers run it inside the write transaction that owns the upgrade.
/// </summary>
internal static class TaskTagsColumn
{
    internal const string AddColumnSql = """ALTER TABLE "tasks" ADD COLUMN "tags_json" TEXT NULL""";

    internal static void Ensure(SqliteConnection connection, SqliteTransaction transaction)
    {
        var hasTasksTable = false;
        var hasColumn = false;
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """SELECT "name" FROM pragma_table_info('tasks')""";
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                hasTasksTable = true;
                hasColumn |= string.Equals(reader.GetString(0), "tags_json", StringComparison.Ordinal);
            }
        }

        if (!hasTasksTable || hasColumn)
        {
            return;
        }

        using SqliteCommand alter = connection.CreateCommand();
        alter.Transaction = transaction;
        alter.CommandText = AddColumnSql;
        _ = alter.ExecuteNonQuery();
    }
}

public static class FleetMapping
{
    public static FleetTask ToDomain(this TaskEntity entity) => new()
    {
        Id = entity.Id,
        Title = entity.Title,
        Body = entity.Body,
        Status = entity.Status,
        Priority = entity.Priority,
        Size = entity.Size,
        Risk = entity.Risk,
        ReviewCount = entity.ReviewCount,
        VerifyRequired = entity.VerifyRequired,
        Iteration = entity.Iteration,
        Acceptance = entity.Acceptance,
        Touches = ParseTouches(entity.TouchesJson),
        Tags = ParseTags(entity.TagsJson),
        ParentId = entity.ParentId,
        Owner = entity.Owner,
        OwnerSession = entity.OwnerSession,
        LeaseUntil = entity.LeaseUntil,
        Worktree = entity.Worktree,
        Branch = entity.Branch,
        HeadSha = entity.HeadSha,
        Checkpoint = entity.Checkpoint,
        Attempts = entity.Attempts,
        BlockedReason = entity.BlockedReason,
        IntegratedAt = entity.IntegratedAt,
        IntegrationSha = entity.IntegrationSha,
        CreatedAt = entity.CreatedAt,
        UpdatedAt = entity.UpdatedAt,
        CompletedAt = entity.CompletedAt,
    };

    public static IReadOnlyList<string> ParseTouches(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Reads stored tags. A null, blank, or unreadable value is no tags, so a
    /// legacy row never fails a read.
    /// </summary>
    public static IReadOnlyList<string> ParseTags(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string SerializeTags(IReadOnlyList<string> tags) =>
        JsonSerializer.Serialize(tags);

    public static string SerializeTouches(IEnumerable<string> touches) =>
        JsonSerializer.Serialize(FleetValues.NormalizeTouches(touches));
}
