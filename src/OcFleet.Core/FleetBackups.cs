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
