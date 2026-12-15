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

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.Contains(':', StringComparison.Ordinal))
            {
                return false;
            }

            foreach (var character in segment)
            {
                if (char.IsControl(character))
                {
                    return false;
                }
            }
        }

        return true;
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
        foreach (var entry in entries)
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
        var manifestEntries = sorted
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
        var includesConfig = entries.Any(static entry =>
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
        if (string.IsNullOrWhiteSpace(archive))
        {
            throw new FleetException("archive path is required", "invalid_params");
        }

        var plan = handler.Execute(query);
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

        var manifest = ParseManifest(contents.ManifestBytes);
        var manifestEntries = ValidateManifestEntries(manifest);
        var entries = ValidateArchiveEntries(contents.Entries, manifest, manifestEntries);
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
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw InvalidManifest("manifest must be a JSON object");
            }

            EnsureNoDuplicateProperties(root);
            if (!root.TryGetProperty("schema", out var schemaElement))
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
            var warnings = ParseWarnings(root);
            var entries = ParseManifestEntries(root, includesConfig);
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
        foreach (var entry in archiveEntries)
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

            if (!manifestEntries.TryGetValue(path, out var expected))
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
        var entriesElement = root.GetProperty("entries");
        if (entriesElement.ValueKind != JsonValueKind.Array)
        {
            throw InvalidManifest("entries must be an array");
        }

        var entries = new List<BackupManifestEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in entriesElement.EnumerateArray())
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
        var warningsElement = root.GetProperty("warnings");
        if (warningsElement.ValueKind != JsonValueKind.Array)
        {
            throw InvalidManifest("warnings must be an array");
        }

        var warnings = new List<string>();
        foreach (var item in warningsElement.EnumerateArray())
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
        var value = element.GetProperty(name);
        return value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw InvalidManifest($"{name} must be a string");
    }

    private static bool RequireBool(JsonElement element, string name)
    {
        var value = element.GetProperty(name);
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw InvalidManifest($"{name} must be a boolean"),
        };
    }

    private static long RequireInt64(JsonElement element, string name)
    {
        var value = element.GetProperty(name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : throw InvalidManifest($"{name} must be an integer");
    }

    private static void EnsureNoDuplicateProperties(JsonElement element)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name))
            {
                throw InvalidManifest($"duplicate property: {property.Name}");
            }
        }
    }

    private static void EnsureExactProperties(JsonElement element, string[] expected)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!expected.Contains(property.Name, StringComparer.Ordinal))
            {
                throw InvalidManifest($"unexpected property: {property.Name}");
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

        using var held = locks.Acquire(query.Root);
        var state = target.Inspect(query.Root);
        if (!state.IsEmpty)
        {
            throw new FleetException(
                "target fleet root is not empty; replace mode is not supported",
                "target_not_empty");
        }

        var staging = FleetRoot.BackupStagingPath(query.Root);
        try
        {
            var contents = reader.Read(archive);
            var plan = validator.Validate(contents);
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
