using System.Text;
using System.Text.Json;

namespace OcFleet.Core;

public static class FleetBackupFormat
{
    public const int Schema = 1;
    public const string Format = "oc-fleet-backup";
    public const string ManifestPath = "manifest.json";
    public const string BoardSnapshotPath = "board.sqlite3";
    public const string ConfigPath = "config.json";
    public const string AttachmentsPrefix = "attachments/";
    public const string ConfigWarning = "config.json may contain local model identifiers and machine paths";

    public static IReadOnlyList<string> DurableFiles { get; } =
    [
        FleetRoot.RulesName,
        FleetRoot.RulesMarkdownName,
        FleetRoot.RuleReviewsName,
        FleetRoot.BoardReviewsName,
        FleetRoot.ArchivesName,
        FleetRoot.DeliveriesName,
        FleetRoot.PostmortemsName,
        FleetRoot.PostmortemsMarkdownName,
        FleetRoot.GlossaryName,
        $"{FleetRoot.SyncDirName}/{FleetRoot.SyncConfigName}",
        $"{FleetRoot.SyncDirName}/{FleetRoot.SyncLinksName}",
        $"{FleetRoot.SyncDirName}/{FleetRoot.SyncEventsName}",
        $"{FleetRoot.SyncDirName}/{FleetRoot.SyncStateName}",
    ];
}

public static class BackupPaths
{
    public const int MaxPathLength = 512;

    public static bool IsValidRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaxPathLength)
        {
            return false;
        }

        if (path[0] == '/' || path.Contains('\\', StringComparison.Ordinal) || path.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        return Array.TrueForAll(path.Split('/'), IsValidSegment);
    }

    private static bool IsValidSegment(string segment)
    {
        if (segment.Length == 0 || segment is "." or ".." || segment.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        return !segment.Any(char.IsControl);
    }

    public static bool IsAllowedEntryPath(string path, bool includeConfig)
    {
        if (!IsValidRelativePath(path))
        {
            return false;
        }

        if (string.Equals(path, FleetBackupFormat.BoardSnapshotPath, StringComparison.Ordinal))
        {
            return true;
        }

        if (FleetBackupFormat.DurableFiles.Contains(path, StringComparer.Ordinal))
        {
            return true;
        }

        if (string.Equals(path, FleetBackupFormat.ConfigPath, StringComparison.Ordinal))
        {
            return includeConfig;
        }

        return IsAttachmentEntryPath(path);
    }

    public static bool IsAttachmentEntryPath(string path)
    {
        if (!path.StartsWith(FleetBackupFormat.AttachmentsPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var segments = path.Split('/');
        return segments.Length == 3
            && AttachmentRules.IsSafeSegment(segments[1])
            && AttachmentRules.IsSafeSegment(segments[2]);
    }

    public static string AttachmentEntryPath(string taskId, string attachmentId)
    {
        var task = AttachmentRules.ValidateSegment(taskId, "task id");
        var attachment = AttachmentRules.ValidateSegment(attachmentId, "attachment id");
        return $"{FleetBackupFormat.AttachmentsPrefix}{task}/{attachment}";
    }

    internal static string RequireAllowedEntryPath(string path, bool includeConfig)
    {
        if (!IsAllowedEntryPath(path, includeConfig))
        {
            throw new FleetException($"backup entry path is not allowed: {path}", "invalid_backup_entry");
        }

        return path;
    }
}

public sealed record BackupArchiveEntry(string Path, byte[] Content);

public sealed record BackupManifestEntry
{
    public required string Path { get; init; }
    public required long ByteSize { get; init; }
    public required string Sha256 { get; init; }
}

public sealed record BackupManifest
{
    public int Schema { get; init; } = FleetBackupFormat.Schema;
    public string Format { get; init; } = FleetBackupFormat.Format;
    public bool IncludesConfig { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<BackupManifestEntry> Entries { get; init; } = [];
}

public sealed record ExportFleetPlan
{
    public required BackupManifest Manifest { get; init; }
    public required byte[] ManifestBytes { get; init; }
    public required IReadOnlyList<BackupArchiveEntry> Entries { get; init; }
}

public interface IBackupSource
{
    IReadOnlyList<BackupArchiveEntry> ReadDurableState(string root, bool includeConfig);
}

public interface IBoardSnapshotPort
{
    byte[] Capture(string root);
}

public interface IBackupAttachmentReader
{
    IReadOnlyList<BackupArchiveEntry> ReadAll(string root, byte[] snapshot);
}

public sealed record ExportFleetQuery
{
    public required string Root { get; init; }
    public bool IncludeConfig { get; init; }
}

public static class BackupArchivePlan
{
    public static ExportFleetPlan Create(
        IReadOnlyList<BackupArchiveEntry> entries,
        bool includesConfig,
        IReadOnlyList<string> warnings)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sorted = new List<BackupArchiveEntry>(entries.Count);
        foreach (BackupArchiveEntry entry in entries)
        {
            var path = BackupPaths.RequireAllowedEntryPath(entry.Path, includesConfig);
            if (entry.Content is null)
            {
                throw new FleetException($"backup entry {path} has no content", "invalid_backup_entry");
            }

            if (!seen.Add(path))
            {
                throw new FleetException($"duplicate backup entry: {path}", "invalid_backup_entry");
            }

            sorted.Add(entry);
        }

        sorted.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Path, right.Path));
        BackupManifestEntry[] manifestEntries = sorted
            .Select(static entry => new BackupManifestEntry
            {
                Path = entry.Path,
                ByteSize = entry.Content.LongLength,
                Sha256 = AttachmentRules.ComputeSha256(entry.Content),
            })
            .ToArray();
        var manifest = new BackupManifest
        {
            Schema = FleetBackupFormat.Schema,
            Format = FleetBackupFormat.Format,
            IncludesConfig = includesConfig,
            Warnings = warnings.ToArray(),
            Entries = manifestEntries,
        };
        var manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, FleetJson.Options));
        return new ExportFleetPlan
        {
            Manifest = manifest,
            ManifestBytes = manifestBytes,
            Entries = sorted,
        };
    }
}

public sealed class ExportFleetHandler(
    IBackupSource source,
    IBoardSnapshotPort snapshots,
    IBackupAttachmentReader attachments)
{
    public ExportFleetPlan Execute(ExportFleetQuery query)
    {
        if (string.IsNullOrWhiteSpace(query.Root))
        {
            throw new FleetException("root is required", "invalid_params");
        }

        var snapshot = snapshots.Capture(query.Root);
        var entries = new List<BackupArchiveEntry>
        {
            new(FleetBackupFormat.BoardSnapshotPath, snapshot),
        };
        entries.AddRange(source.ReadDurableState(query.Root, query.IncludeConfig));
        entries.AddRange(attachments.ReadAll(query.Root, snapshot));
        var includesConfig = entries.Exists(static entry =>
            string.Equals(entry.Path, FleetBackupFormat.ConfigPath, StringComparison.Ordinal));
        if (includesConfig && !query.IncludeConfig)
        {
            throw new FleetException(
                "config.json was included without an explicit request",
                "invalid_backup_entry");
        }

        IReadOnlyList<string> warnings = includesConfig ? [FleetBackupFormat.ConfigWarning] : [];
        return BackupArchivePlan.Create(entries, includesConfig, warnings);
    }
}

public sealed record ExportFleetResult
{
    public required string Archive { get; init; }
    public required int Schema { get; init; }
    public required string Format { get; init; }
    public bool IncludesConfig { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<BackupManifestEntry> Entries { get; init; } = [];
}

public static class FleetBackupExport
{
    public static ExportFleetResult Execute(
        string archive,
        ExportFleetQuery query,
        ExportFleetHandler handler,
        IBackupArchiveWriter writer)
    {
        ValidateArchive(archive);
        ExportFleetPlan plan = handler.Execute(query);
        return WriteResult(archive, plan, writer);
    }

    public static ExportFleetResult Execute(
        string archive,
        ExportFleetQuery query,
        ExportFleetHandler handler,
        IBackupArchiveWriter writer,
        IBackupLock locks,
        IBackupRestoreJournalStore? journal = null)
    {
        ValidateArchive(archive);
        using IDisposable held = locks.Acquire(query.Root);
        if (journal?.Read(query.Root) is not null)
        {
            throw new FleetException(
                "an interrupted restore is pending; run replace restore to recover it",
                "restore_failed");
        }

        ExportFleetPlan plan = handler.Execute(query);
        return WriteResult(archive, plan, writer);
    }

    private static void ValidateArchive(string archive)
    {
        if (string.IsNullOrWhiteSpace(archive))
        {
            throw new FleetException("archive path is required", "invalid_params");
        }
    }

    private static ExportFleetResult WriteResult(
        string archive,
        ExportFleetPlan plan,
        IBackupArchiveWriter writer)
    {
        writer.Write(archive, plan);
        return new ExportFleetResult
        {
            Archive = archive,
            Schema = plan.Manifest.Schema,
            Format = plan.Manifest.Format,
            IncludesConfig = plan.Manifest.IncludesConfig,
            Warnings = plan.Manifest.Warnings,
            Entries = plan.Manifest.Entries,
        };
    }
}

public sealed record BackupLimits
{
    public int MaxEntries { get; init; } = 4096;
    public long MaxEntryBytes { get; init; } = 64L * 1024 * 1024;
    public long MaxTotalBytes { get; init; } = 256L * 1024 * 1024;
    public int MaxManifestBytes { get; init; } = 1024 * 1024;
}

public sealed record BackupArchiveContents
{
    public required byte[] ManifestBytes { get; init; }
    public IReadOnlyList<BackupArchiveEntry> Entries { get; init; } = [];
}

public sealed record BackupImportPlan
{
    public required BackupManifest Manifest { get; init; }
    public required IReadOnlyList<BackupArchiveEntry> Entries { get; init; }
}

public sealed record BackupImportTargetState
{
    public bool BoardExists { get; init; }
    public bool AttachmentsExist { get; init; }
    public bool DurableStateExists { get; init; }

    public bool IsEmpty => !BoardExists && !AttachmentsExist && !DurableStateExists;
}

public interface IBoardImportTarget
{
    BackupImportTargetState Inspect(string root);

    void Apply(string root, string stagingRoot, BackupImportPlan plan);
}

public interface IBackupRestoreRecovery
{
    void RecoverInterruptedRestore(string root);
}

public interface IBackupLock
{
    IDisposable Acquire(string root);
}

public interface IBackupStagedBoardValidator
{
    void Validate(string stagingRoot, BackupImportPlan plan);
}

public sealed record ImportFleetQuery
{
    public required string Root { get; init; }
}

public sealed record ImportFleetResult
{
    public required string Archive { get; init; }
    public required int Schema { get; init; }
    public required string Format { get; init; }
    public bool IncludesConfig { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<BackupManifestEntry> Entries { get; init; } = [];
}

public sealed class BackupArchiveValidator
{
    private static readonly string[] ManifestProperties =
        ["schema", "format", "includes_config", "warnings", "entries"];

    private static readonly string[] ManifestEntryProperties = ["path", "byte_size", "sha256"];

    private readonly BackupLimits _limits;

    public BackupArchiveValidator()
        : this(new BackupLimits())
    {
    }

    internal BackupArchiveValidator(BackupLimits limits) => _limits = limits;

    public BackupImportPlan Validate(BackupArchiveContents contents)
    {
        if (contents is null)
        {
            throw InvalidManifest("contents are required");
        }

        BackupManifest manifest = ParseManifest(contents.ManifestBytes);
        Dictionary<string, BackupManifestEntry> manifestEntries = ValidateManifestEntries(manifest);
        List<BackupArchiveEntry> entries = ValidateArchiveEntries(contents.Entries, manifest, manifestEntries);
        return new BackupImportPlan
        {
            Manifest = manifest,
            Entries = entries,
        };
    }

    private BackupManifest ParseManifest(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0)
        {
            throw InvalidManifest("manifest is missing");
        }

        if (bytes.LongLength > _limits.MaxManifestBytes)
        {
            throw LimitExceeded("manifest is too large");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes);
        }
        catch (JsonException exception)
        {
            throw InvalidManifest($"manifest is not valid JSON: {exception.Message}");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw InvalidManifest("manifest must be a JSON object");
            }

            EnsureNoDuplicateProperties(root);
            if (!root.TryGetProperty("schema", out JsonElement schemaElement))
            {
                throw InvalidManifest("schema is required");
            }

            if (schemaElement.ValueKind != JsonValueKind.Number || !schemaElement.TryGetInt32(out var schema))
            {
                throw InvalidManifest("schema must be an integer");
            }

            if (schema != FleetBackupFormat.Schema)
            {
                throw new FleetException(
                    $"unsupported backup schema {schema}; supported schema is {FleetBackupFormat.Schema}",
                    "unsupported_backup_schema");
            }

            EnsureExactProperties(root, ManifestProperties);
            var format = RequireString(root, "format");
            if (!string.Equals(format, FleetBackupFormat.Format, StringComparison.Ordinal))
            {
                throw InvalidManifest($"unsupported backup format: {format}");
            }

            var includesConfig = RequireBool(root, "includes_config");
            List<string> warnings = ParseWarnings(root);
            List<BackupManifestEntry> entries = ParseManifestEntries(root, includesConfig);
            return new BackupManifest
            {
                Schema = schema,
                Format = format,
                IncludesConfig = includesConfig,
                Warnings = warnings,
                Entries = entries,
            };
        }
    }

    private Dictionary<string, BackupManifestEntry> ValidateManifestEntries(BackupManifest manifest)
    {
        if (manifest.Entries.Count > _limits.MaxEntries)
        {
            throw LimitExceeded($"backup manifest has more than {_limits.MaxEntries} entries");
        }

        if (!manifest.Entries.Any(entry =>
                string.Equals(entry.Path, FleetBackupFormat.BoardSnapshotPath, StringComparison.Ordinal)))
        {
            throw InvalidEntry("backup is missing board.sqlite3");
        }

        return manifest.Entries.ToDictionary(static entry => entry.Path, StringComparer.Ordinal);
    }

    private List<BackupArchiveEntry> ValidateArchiveEntries(
        IReadOnlyList<BackupArchiveEntry> archiveEntries,
        BackupManifest manifest,
        IReadOnlyDictionary<string, BackupManifestEntry> manifestEntries)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var validated = new List<BackupArchiveEntry>();
        long total = 0;
        foreach (BackupArchiveEntry entry in archiveEntries)
        {
            if (entry.Content is null)
            {
                throw InvalidEntry($"backup entry {entry.Path} has no content");
            }

            var path = BackupPaths.RequireAllowedEntryPath(entry.Path, manifest.IncludesConfig);
            if (!seen.Add(path))
            {
                throw InvalidEntry($"duplicate backup entry: {path}");
            }

            if (!manifestEntries.TryGetValue(path, out BackupManifestEntry? expected))
            {
                throw InvalidEntry($"unexpected backup entry: {path}");
            }

            var length = entry.Content.LongLength;
            if (length > _limits.MaxEntryBytes || length > _limits.MaxTotalBytes - total)
            {
                throw LimitExceeded($"backup entry {path} exceeds size limits");
            }

            total += length;
            if (length != expected.ByteSize)
            {
                throw new FleetException($"backup entry {path} size mismatch", "backup_size_mismatch");
            }

            if (!string.Equals(AttachmentRules.ComputeSha256(entry.Content), expected.Sha256, StringComparison.Ordinal))
            {
                throw new FleetException($"backup entry {path} checksum mismatch", "backup_checksum_mismatch");
            }

            validated.Add(new BackupArchiveEntry(path, entry.Content));
        }

        if (seen.Count != manifestEntries.Count)
        {
            var missing = manifestEntries.Keys.First(path => !seen.Contains(path));
            throw InvalidEntry($"backup archive is missing entry: {missing}");
        }

        validated.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Path, right.Path));
        return validated;
    }

    private static List<BackupManifestEntry> ParseManifestEntries(JsonElement root, bool includesConfig)
    {
        JsonElement entriesElement = root.GetProperty("entries");
        if (entriesElement.ValueKind != JsonValueKind.Array)
        {
            throw InvalidManifest("entries must be an array");
        }

        var entries = new List<BackupManifestEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement item in entriesElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw InvalidManifest("manifest entry must be an object");
            }

            EnsureNoDuplicateProperties(item);
            EnsureExactProperties(item, ManifestEntryProperties);
            var path = RequireString(item, "path");
            if (!BackupPaths.IsAllowedEntryPath(path, includesConfig))
            {
                throw InvalidEntry($"backup entry path is not allowed: {path}");
            }

            if (!seen.Add(path))
            {
                throw InvalidEntry($"duplicate backup entry: {path}");
            }

            var byteSize = RequireInt64(item, "byte_size");
            if (byteSize < 0)
            {
                throw InvalidManifest("byte_size must not be negative");
            }

            var sha256 = RequireString(item, "sha256");
            if (!IsSha256(sha256))
            {
                throw InvalidManifest("sha256 must be 64 lowercase hex characters");
            }

            if (BackupPaths.IsAttachmentEntryPath(path) && byteSize > AttachmentRules.MaxByteSize)
            {
                throw LimitExceeded($"backup attachment {path} exceeds the attachment size limit");
            }

            entries.Add(new BackupManifestEntry
            {
                Path = path,
                ByteSize = byteSize,
                Sha256 = sha256,
            });
        }

        return entries;
    }

    private static List<string> ParseWarnings(JsonElement root)
    {
        JsonElement warningsElement = root.GetProperty("warnings");
        if (warningsElement.ValueKind != JsonValueKind.Array)
        {
            throw InvalidManifest("warnings must be an array");
        }

        var warnings = new List<string>();
        foreach (JsonElement item in warningsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw InvalidManifest("warnings must contain strings");
            }

            warnings.Add(item.GetString()!);
        }

        return warnings;
    }

    private static string RequireString(JsonElement element, string name)
    {
        JsonElement value = element.GetProperty(name);
        return value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw InvalidManifest($"{name} must be a string");
    }

    private static bool RequireBool(JsonElement element, string name)
    {
        JsonElement value = element.GetProperty(name);
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw InvalidManifest($"{name} must be a boolean"),
        };
    }

    private static long RequireInt64(JsonElement element, string name)
    {
        JsonElement value = element.GetProperty(name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : throw InvalidManifest($"{name} must be an integer");
    }

    private static void EnsureNoDuplicateProperties(JsonElement element)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in element.EnumerateObject().Select(static property => property.Name))
        {
            if (!seen.Add(name))
            {
                throw InvalidManifest($"duplicate property: {name}");
            }
        }
    }

    private static void EnsureExactProperties(JsonElement element, string[] expected)
    {
        foreach (var name in element.EnumerateObject().Select(static property => property.Name))
        {
            if (!expected.Contains(name, StringComparer.Ordinal))
            {
                throw InvalidManifest($"unexpected property: {name}");
            }
        }

        foreach (var name in expected)
        {
            if (!element.TryGetProperty(name, out _))
            {
                throw InvalidManifest($"missing property: {name}");
            }
        }
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(static character => char.IsAsciiHexDigitLower(character));

    private static FleetException InvalidManifest(string message) =>
        new($"invalid backup manifest: {message}", "invalid_backup_manifest");

    private static FleetException InvalidEntry(string message) =>
        new(message, "invalid_backup_entry");

    private static FleetException LimitExceeded(string message) =>
        new(message, "backup_limit_exceeded");
}

public sealed class ImportFleetHandler(
    IBackupArchiveReader reader,
    BackupArchiveValidator validator,
    IBackupStagedBoardValidator stagedBoards,
    IBoardImportTarget target,
    IBackupLock locks)
{
    public ImportFleetResult Execute(string archive, ImportFleetQuery query)
    {
        if (string.IsNullOrWhiteSpace(query.Root))
        {
            throw new FleetException("root is required", "invalid_params");
        }

        using IDisposable held = locks.Acquire(query.Root);
        if (target is IBackupRestoreRecovery recovery)
        {
            recovery.RecoverInterruptedRestore(query.Root);
        }

        BackupImportTargetState state = target.Inspect(query.Root);
        if (!state.IsEmpty)
        {
            throw new FleetException(
                "target fleet root is not empty; replace mode is not supported",
                "target_not_empty");
        }

        var staging = FleetRoot.BackupStagingPath(query.Root);
        try
        {
            BackupArchiveContents contents = reader.Read(archive);
            BackupImportPlan plan = validator.Validate(contents);
            reader.Extract(plan, staging);
            stagedBoards.Validate(staging, plan);
            target.Apply(query.Root, staging, plan);
            return new ImportFleetResult
            {
                Archive = archive,
                Schema = plan.Manifest.Schema,
                Format = plan.Manifest.Format,
                IncludesConfig = plan.Manifest.IncludesConfig,
                Warnings = plan.Manifest.Warnings,
                Entries = plan.Manifest.Entries,
            };
        }
        finally
        {
            try
            {
                reader.CleanupStaging(staging);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Cleanup is best effort and must not mask the import result or failure.
            }
        }
    }
}

public static class FleetBackupImport
{
    public static ImportFleetResult Execute(
        string archive,
        ImportFleetQuery query,
        ImportFleetHandler handler)
    {
        if (string.IsNullOrWhiteSpace(archive))
        {
            throw new FleetException("archive path is required", "invalid_params");
        }

        return handler.Execute(archive, query);
    }
}


public sealed record VerifyFleetQuery
{
    public required string Archive { get; init; }
}

public sealed record BackupVerifyStatus
{
    public required string Manifest { get; init; }
    public required string Checksums { get; init; }
    public required string Attachments { get; init; }
}

public sealed record VerifyFleetResult
{
    public required string Archive { get; init; }
    public required int Schema { get; init; }
    public required string Format { get; init; }
    public bool IncludesConfig { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public required BackupVerifyStatus Status { get; init; }
    public int EntryCount { get; init; }
    public IReadOnlyList<string> Attachments { get; init; } = [];
    public IReadOnlyList<BackupManifestEntry> Entries { get; init; } = [];
}

public sealed class VerifyFleetHandler(
    IBackupArchiveReader reader,
    BackupArchiveValidator validator)
{
    public VerifyFleetResult Execute(VerifyFleetQuery query)
    {
        if (string.IsNullOrWhiteSpace(query.Archive))
        {
            throw new FleetException("archive path is required", "invalid_params");
        }

        BackupArchiveContents contents = reader.Read(query.Archive);
        BackupImportPlan plan = validator.Validate(contents);
        var attachments = plan.Manifest.Entries
            .Where(static entry => BackupPaths.IsAttachmentEntryPath(entry.Path))
            .Select(static entry => entry.Path)
            .ToArray();
        return new VerifyFleetResult
        {
            Archive = query.Archive,
            Schema = plan.Manifest.Schema,
            Format = plan.Manifest.Format,
            IncludesConfig = plan.Manifest.IncludesConfig,
            Warnings = plan.Manifest.Warnings,
            Status = new BackupVerifyStatus
            {
                Manifest = "valid",
                Checksums = "valid",
                Attachments = attachments.Length == 0 ? "none" : "valid",
            },
            EntryCount = plan.Manifest.Entries.Count,
            Attachments = attachments,
            Entries = plan.Manifest.Entries,
        };
    }
}

public static class FleetBackupVerify
{
    public static VerifyFleetResult Execute(string archive, VerifyFleetHandler handler) =>
        handler.Execute(new VerifyFleetQuery { Archive = archive });
}

public enum RestorePhase
{
    Prepared,
    Stashed,
    Installed,
    Verified,
    Committed,
    RolledBack,
}

public sealed record BackupRestoreJournal
{
    public const int CurrentSchema = 1;

    public int Schema { get; init; } = CurrentSchema;

    public RestorePhase Phase { get; init; } = RestorePhase.Prepared;

    public IReadOnlyList<string> Paths { get; init; } = [];

    public IReadOnlyList<string> BackedUpPaths { get; init; } = [];

    public BackupRestoreJournal Advance(RestorePhase next)
    {
        // Schema 1 stays backward compatible: older journals without backed_up
        // parse with an empty list, and new journals always persist the paths
        // that existed before stashing so recovery is idempotent.
        var allowed = (Phase, next) switch
        {
            (RestorePhase.Prepared, RestorePhase.Stashed or RestorePhase.RolledBack) => true,
            (RestorePhase.Stashed, RestorePhase.Installed or RestorePhase.RolledBack) => true,
            (RestorePhase.Installed, RestorePhase.Verified or RestorePhase.RolledBack) => true,
            (RestorePhase.Verified, RestorePhase.Committed or RestorePhase.RolledBack) => true,
            _ => false,
        };
        if (!allowed)
        {
            throw new FleetException(
                $"invalid restore transition from {BackupRestoreJournalCodec.PhaseCode(Phase)} to {BackupRestoreJournalCodec.PhaseCode(next)}",
                "restore_failed");
        }

        return this with { Phase = next };
    }
}

public static class BackupRestoreJournalCodec
{
    private static readonly string[] JournalProperties = ["schema", "phase", "paths"];
    private static readonly string[] OptionalJournalProperties = ["backed_up"];

    public static string Serialize(BackupRestoreJournal journal)
    {
        if (journal is null)
        {
            throw Invalid("journal is required");
        }

        var payload = new
        {
            schema = journal.Schema,
            phase = PhaseCode(journal.Phase),
            paths = journal.Paths,
            backed_up = journal.BackedUpPaths,
        };
        return JsonSerializer.Serialize(payload, FleetJson.Options);
    }

    public static BackupRestoreJournal Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw Invalid("restore journal is empty");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw Invalid($"restore journal is not valid JSON: {exception.Message}");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw Invalid("restore journal must be a JSON object");
            }

            EnsureNoDuplicateProperties(root);
            EnsureExactProperties(root);
            var schema = ParseSchema(root);
            RestorePhase phase = ParsePhaseElement(root.GetProperty("phase"));
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            ParsePaths(root.GetProperty("paths"), paths, seen);
            List<string> backedUpPaths = ParseBackedUpPaths(root, seen);
            return new BackupRestoreJournal
            {
                Schema = schema,
                Phase = phase,
                Paths = paths,
                BackedUpPaths = backedUpPaths,
            };
        }
    }

    private static int ParseSchema(JsonElement root)
    {
        JsonElement schemaElement = root.GetProperty("schema");
        if (schemaElement.ValueKind != JsonValueKind.Number
            || !schemaElement.TryGetInt32(out var schema)
            || schema != BackupRestoreJournal.CurrentSchema)
        {
            throw Invalid("unsupported restore journal schema");
        }

        return schema;
    }

    private static RestorePhase ParsePhaseElement(JsonElement phaseElement)
    {
        if (phaseElement.ValueKind != JsonValueKind.String)
        {
            throw Invalid("restore phase must be a string");
        }

        return ParsePhase(phaseElement.GetString());
    }

    private static void ParsePaths(JsonElement pathsElement, List<string> paths, HashSet<string> seen)
    {
        if (pathsElement.ValueKind != JsonValueKind.Array)
        {
            throw Invalid("restore paths must be an array");
        }

        foreach (JsonElement item in pathsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw Invalid("restore paths must contain strings");
            }

            var path = item.GetString()!;
            if (!IsJournalPath(path))
            {
                throw Invalid($"restore path is not allowed: {path}");
            }

            if (!seen.Add(path))
            {
                throw Invalid($"duplicate restore path: {path}");
            }

            paths.Add(path);
        }

        if (paths.Count == 0)
        {
            throw Invalid("restore paths are required");
        }
    }

    private static List<string> ParseBackedUpPaths(JsonElement root, HashSet<string> seen)
    {
        var backedUpPaths = new List<string>();
        if (!root.TryGetProperty("backed_up", out JsonElement backedUpElement))
        {
            return backedUpPaths;
        }

        if (backedUpElement.ValueKind != JsonValueKind.Array)
        {
            throw Invalid("restore backed_up paths must be an array");
        }

        var backedUpSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement item in backedUpElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw Invalid("restore backed_up paths must contain strings");
            }

            var path = item.GetString()!;
            if (!IsJournalPath(path))
            {
                throw Invalid($"restore backed_up path is not allowed: {path}");
            }

            if (!backedUpSeen.Add(path))
            {
                throw Invalid($"duplicate restore backed_up path: {path}");
            }

            if (!seen.Contains(path))
            {
                throw Invalid($"restore backed_up path is not listed in paths: {path}");
            }

            backedUpPaths.Add(path);
        }

        return backedUpPaths;
    }

    internal static string PhaseCode(RestorePhase phase) =>
        phase switch
        {
            RestorePhase.Prepared => "prepared",
            RestorePhase.Stashed => "stashed",
            RestorePhase.Installed => "installed",
            RestorePhase.Verified => "verified",
            RestorePhase.Committed => "committed",
            RestorePhase.RolledBack => "rolled_back",
            _ => throw Invalid($"unknown restore phase: {phase}"),
        };

    private static RestorePhase ParsePhase(string? value) =>
        value switch
        {
            "prepared" => RestorePhase.Prepared,
            "stashed" => RestorePhase.Stashed,
            "installed" => RestorePhase.Installed,
            "verified" => RestorePhase.Verified,
            "committed" => RestorePhase.Committed,
            "rolled_back" => RestorePhase.RolledBack,
            _ => throw Invalid($"unknown restore phase: {value}"),
        };

    private static bool IsJournalPath(string path) =>
        string.Equals(path, "attachments", StringComparison.Ordinal)
        || string.Equals(path, $"{FleetBackupFormat.BoardSnapshotPath}-wal", StringComparison.Ordinal)
        || string.Equals(path, $"{FleetBackupFormat.BoardSnapshotPath}-shm", StringComparison.Ordinal)
        || string.Equals(path, $"{FleetBackupFormat.BoardSnapshotPath}-journal", StringComparison.Ordinal)
        || BackupPaths.IsAllowedEntryPath(path, includeConfig: true);

    private static void EnsureNoDuplicateProperties(JsonElement element)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in element.EnumerateObject().Select(static property => property.Name))
        {
            if (!seen.Add(name))
            {
                throw Invalid($"duplicate restore journal property: {name}");
            }
        }
    }

    private static void EnsureExactProperties(JsonElement element)
    {
        foreach (var name in element.EnumerateObject().Select(static property => property.Name))
        {
            if (!JournalProperties.Contains(name, StringComparer.Ordinal)
                && !OptionalJournalProperties.Contains(name, StringComparer.Ordinal))
            {
                throw Invalid($"unexpected restore journal property: {name}");
            }
        }

        foreach (var name in JournalProperties)
        {
            if (!element.TryGetProperty(name, out _))
            {
                throw Invalid($"missing restore journal property: {name}");
            }
        }
    }

    private static FleetException Invalid(string message) =>
        new($"invalid restore journal: {message}", "restore_failed");
}

public interface IBackupRestoreJournalStore
{
    BackupRestoreJournal? Read(string root);

    void Write(string root, BackupRestoreJournal journal);

    void Delete(string root);
}

public sealed class FileBackupRestoreJournalStore : IBackupRestoreJournalStore
{
    private readonly IFleetFileSystem _files;
    private readonly string? _restoreDirectory;
    private readonly bool _caseInsensitive;

    public FileBackupRestoreJournalStore(IFleetFileSystem files)
        : this(files, null, FleetRoot.CaseInsensitivePaths)
    {
    }

    internal FileBackupRestoreJournalStore(IFleetFileSystem files, string restoreDirectory)
        : this(files, restoreDirectory, FleetRoot.CaseInsensitivePaths)
    {
    }

    internal FileBackupRestoreJournalStore(
        IFleetFileSystem files,
        string? restoreDirectory,
        bool caseInsensitive)
    {
        _files = files;
        _restoreDirectory = restoreDirectory;
        _caseInsensitive = caseInsensitive;
    }

    private string RestoreDirectory(string root) =>
        _restoreDirectory ?? FleetRoot.BackupRestoreDirectory(root);

    public BackupRestoreJournal? Read(string root)
    {
        var path = FleetRoot.BackupRestoreJournalPath(root, RestoreDirectory(root), _caseInsensitive);
        var text = OptionalReads.ReadAllText(_files, path);
        return text is null ? null : BackupRestoreJournalCodec.Parse(text);
    }

    public void Write(string root, BackupRestoreJournal journal)
    {
        var restoreDirectory = RestoreDirectory(root);
        var path = FleetRoot.BackupRestoreJournalPath(root, restoreDirectory, _caseInsensitive);
        var temporary = $"{path}.tmp-{Guid.NewGuid():N}";
        try
        {
            _files.CreatePrivateDirectory(restoreDirectory);
            _files.WriteAllText(temporary, BackupRestoreJournalCodec.Serialize(journal));
            _files.Move(temporary, path);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            TryDeleteTemporary(temporary);
            throw new FleetException(
                $"cannot write restore journal: {exception.Message}",
                "restore_failed");
        }
    }

    public void Delete(string root)
    {
        var path = FleetRoot.BackupRestoreJournalPath(root, RestoreDirectory(root), _caseInsensitive);
        try
        {
            _files.DeleteFile(path);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new FleetException(
                $"cannot remove restore journal: {exception.Message}",
                "restore_failed");
        }
    }

    private void TryDeleteTemporary(string temporary)
    {
        try
        {
            _files.DeleteFile(temporary);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Preserve the original journal write failure.
        }
    }
}

public sealed record RestoreFleetQuery
{
    public required string Root { get; init; }
    public bool Replace { get; init; }
}

public sealed class RestoreFleetHandler(
    IBackupArchiveReader reader,
    BackupArchiveValidator validator,
    IBackupStagedBoardValidator stagedBoards,
    IBoardReplaceTarget target,
    IBackupLock locks)
{
    public ImportFleetResult Execute(string archive, RestoreFleetQuery query)
    {
        if (string.IsNullOrWhiteSpace(query.Root))
        {
            throw new FleetException("root is required", "invalid_params");
        }

        using IDisposable held = locks.Acquire(query.Root);
        target.RecoverInterruptedRestore(query.Root);
        BackupImportTargetState state = target.Inspect(query.Root);
        if (!state.IsEmpty && !query.Replace)
        {
            throw new FleetException(
                "target fleet root is not empty; pass replace: true to overwrite it",
                "target_not_empty");
        }

        var staging = FleetRoot.BackupStagingPath(query.Root);
        try
        {
            BackupArchiveContents contents = reader.Read(archive);
            BackupImportPlan plan = validator.Validate(contents);
            reader.Extract(plan, staging);
            stagedBoards.Validate(staging, plan);
            target.ApplyReplace(query.Root, staging, plan);
            return new ImportFleetResult
            {
                Archive = archive,
                Schema = plan.Manifest.Schema,
                Format = plan.Manifest.Format,
                IncludesConfig = plan.Manifest.IncludesConfig,
                Warnings = plan.Manifest.Warnings,
                Entries = plan.Manifest.Entries,
            };
        }
        finally
        {
            try
            {
                reader.CleanupStaging(staging);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Cleanup is best effort and must not mask the restore result or failure.
            }
        }
    }
}

public static class FleetBackupRestore
{
    public static ImportFleetResult Execute(
        string archive,
        RestoreFleetQuery query,
        RestoreFleetHandler handler)
    {
        if (string.IsNullOrWhiteSpace(archive))
        {
            throw new FleetException("archive path is required", "invalid_params");
        }

        return handler.Execute(archive, query);
    }
}
