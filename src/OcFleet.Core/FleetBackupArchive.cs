using System.IO.Compression;
using System.Text;

namespace OcFleet.Core;

public interface IBackupArchiveWriter
{
    void Write(string destination, ExportFleetPlan plan);
}

internal interface IBackupFileSystem
{
    bool FileExists(string path);

    long GetFileLength(string path);

    string NewTemporaryPath(string prefix, string extension);

    byte[] ReadAllBytes(string path);

    void DeleteFile(string path);
}

internal sealed class SystemBackupFileSystem : IBackupFileSystem
{
    public bool FileExists(string path) => File.Exists(path);

    public long GetFileLength(string path) => new FileInfo(path).Length;

    public string NewTemporaryPath(string prefix, string extension) =>
        Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}{extension}");

    public byte[] ReadAllBytes(string path) => File.ReadAllBytes(path);

    public void DeleteFile(string path) => File.Delete(path);
}

/// <summary>
/// Writes a portable zip archive from an export plan. Entries are deterministic
/// (sorted by the plan, fixed timestamp) and the destination is replaced only
/// after a complete temporary archive beside it has been written.
/// </summary>
public sealed class ZipBackupArchive : IBackupArchiveWriter
{
    private static readonly DateTimeOffset FixedTimestamp = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public void Write(string destination, ExportFleetPlan plan)
    {
        if (string.IsNullOrWhiteSpace(destination))
        {
            throw new FleetException("archive path is required", "invalid_params");
        }

        var fullPath = Path.GetFullPath(destination);
        var temporary = $"{fullPath}.tmp-{Guid.NewGuid():N}";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                WriteEntry(archive, FleetBackupFormat.ManifestPath, plan.ManifestBytes);
                foreach (var entry in plan.Entries)
                {
                    WriteEntry(archive, entry.Path, entry.Content);
                }
            }

            File.Move(temporary, fullPath, overwrite: true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }

            throw new FleetException(
                $"cannot write backup archive {destination}: {exception.Message}",
                "backup_write_failed");
        }
    }

    private static void WriteEntry(ZipArchive archive, string path, byte[] content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        entry.LastWriteTime = FixedTimestamp;
        using var output = entry.Open();
        output.Write(content, 0, content.Length);
    }
}

/// <summary>
/// Reads the durable file-backed fleet state through the filesystem port. Only
/// the allowlisted durable files are ever read; worktrees, integration checkouts,
/// leases, logs, and caches are never touched. Configuration is included only
/// when explicitly requested.
/// </summary>
public sealed class FleetBackupSource(IFleetFileSystem files) : IBackupSource
{
    public IReadOnlyList<BackupArchiveEntry> ReadDurableState(string root, bool includeConfig)
    {
        var entries = new List<BackupArchiveEntry>();
        AddText(entries, FleetRoot.RulesName, FleetRules.ReadBackupJson(root, files));
        AddText(entries, FleetRoot.RulesMarkdownName, FleetRules.ReadBackupMarkdown(root, files));
        AddPath(entries, FleetRoot.RuleReviewsName, FleetRoot.RuleReviewsPath(root));
        AddPath(entries, FleetRoot.BoardReviewsName, FleetRoot.BoardReviewsPath(root));
        AddPath(entries, FleetRoot.ArchivesName, FleetRoot.ArchivesPath(root));
        AddPath(entries, FleetRoot.DeliveriesName, FleetRoot.DeliveriesPath(root));
        AddText(entries, FleetRoot.PostmortemsName, FleetPostmortems.ReadBackupJson(root, files));
        AddText(entries, FleetRoot.PostmortemsMarkdownName, FleetPostmortems.ReadBackupMarkdown(root, files));
        AddPath(entries, $"{FleetRoot.SyncDirName}/{FleetRoot.SyncConfigName}", FleetRoot.SyncConfigPath(root));
        AddPath(entries, $"{FleetRoot.SyncDirName}/{FleetRoot.SyncLinksName}", FleetRoot.SyncLinksPath(root));
        AddPath(entries, $"{FleetRoot.SyncDirName}/{FleetRoot.SyncEventsName}", FleetRoot.SyncEventsPath(root));
        AddPath(entries, $"{FleetRoot.SyncDirName}/{FleetRoot.SyncStateName}", FleetRoot.SyncStatePath(root));
        if (includeConfig)
        {
            AddPath(entries, FleetRoot.ConfigName, FleetRoot.ConfigPath(root));
        }

        return entries;
    }

    private void AddPath(List<BackupArchiveEntry> entries, string archivePath, string diskPath)
    {
        if (!files.FileExists(diskPath))
        {
            return;
        }

        entries.Add(new BackupArchiveEntry(
            archivePath,
            Encoding.UTF8.GetBytes(files.ReadAllText(diskPath, Encoding.UTF8))));
    }

    private static void AddText(List<BackupArchiveEntry> entries, string archivePath, string? text)
    {
        if (text is null)
        {
            return;
        }

        entries.Add(new BackupArchiveEntry(archivePath, Encoding.UTF8.GetBytes(text)));
    }
}
