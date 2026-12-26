using System.IO.Compression;

namespace OcFleet.Core;

public interface IBackupArchiveWriter
{
    void Write(string destination, ExportFleetPlan plan);
}

public interface IBackupArchiveReader
{
    BackupArchiveContents Read(string archive);

    void Extract(BackupImportPlan plan, string stagingRoot);

    void CleanupStaging(string stagingRoot);
}

internal interface IBackupFileSystem
{
    bool FileExists(string path);

    bool DirectoryExists(string path);

    string NewTemporaryPath(string prefix, string extension);

    byte[] ReadAllBytes(string path);

    void WriteAllBytes(string path, byte[] content);

    void DeleteFile(string path);

    void CreateDirectory(string path);

    void CreatePrivateDirectory(string path);

    void DeleteDirectory(string path);

    void DeleteEmptyDirectory(string path);

    void Move(string source, string destination);

    IReadOnlyList<string> GetFileSystemEntries(string path);
}

internal sealed class SystemBackupFileSystem : IBackupFileSystem
{
    private readonly IFleetFileSystem _files;
    private readonly Action<string, string>? _beforeMove;
    private readonly Action<string>? _beforePartialDelete;

    public SystemBackupFileSystem()
        : this(new SystemFleetFileSystem(), null, null)
    {
    }

    internal SystemBackupFileSystem(IFleetFileSystem files)
        : this(files, null, null)
    {
    }

    internal SystemBackupFileSystem(
        Action<string, string>? beforeMove,
        Action<string>? beforePartialDelete = null)
        : this(new SystemFleetFileSystem(), beforeMove, beforePartialDelete)
    {
    }

    internal SystemBackupFileSystem(
        IFleetFileSystem files,
        Action<string, string>? beforeMove,
        Action<string>? beforePartialDelete)
    {
        _files = files;
        _beforeMove = beforeMove;
        _beforePartialDelete = beforePartialDelete;
    }

    public bool FileExists(string path) => _files.FileExists(path);

    public bool DirectoryExists(string path) => _files.DirectoryExists(path);

    public string NewTemporaryPath(string prefix, string extension) =>
        _files.NewTemporaryPath(prefix, extension);

    public byte[] ReadAllBytes(string path) => _files.ReadAllBytes(path);

    public void WriteAllBytes(string path, byte[] content) => _files.WriteAllBytes(path, content);

    public void DeleteFile(string path) => _files.DeleteFile(path);

    public void CreateDirectory(string path) => _files.CreateDirectory(path);

    public void CreatePrivateDirectory(string path) => _files.CreatePrivateDirectory(path);

    public void DeleteDirectory(string path) => _files.DeleteDirectory(path, recursive: true);

    public void DeleteEmptyDirectory(string path) => _files.DeleteDirectory(path, recursive: false);

    public void Move(string source, string destination)
    {
        try
        {
            _beforeMove?.Invoke(source, destination);
            _files.MoveWithoutOverwrite(source, destination);
        }
        catch (IOException)
        {
            CopyAndDelete(source, destination);
        }
    }

    public IReadOnlyList<string> GetFileSystemEntries(string path) =>
        _files.GetFileSystemEntries(path);

    private void CopyAndDelete(string source, string destination)
    {
        var created = false;
        try
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                var buffer = new byte[81920];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    output.Write(buffer, 0, read);
                }
            }

            File.Delete(source);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            TryDeletePartial(destination, created);
            throw;
        }
    }

    private void TryDeletePartial(string destination, bool created)
    {
        try
        {
            _beforePartialDelete?.Invoke(destination);
            if (created)
            {
                File.Delete(destination);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Preserve the original move failure when partial cleanup also fails.
        }
    }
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
                foreach (BackupArchiveEntry entry in plan.Entries)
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
        ZipArchiveEntry entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        entry.LastWriteTime = FixedTimestamp;
        using Stream output = entry.Open();
        output.Write(content, 0, content.Length);
    }
}

/// <summary>
/// Canonicalizes archive entry destinations and verifies they stay under the
/// resolved destination root before any file operation uses them.
/// </summary>
internal static class BackupPathResolver
{
    internal static string RequireContainedPath(string root, string relativePath)
    {
        var fullRoot = Path.GetFullPath(root + Path.DirectorySeparatorChar);
        var destination = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (destination.StartsWith(fullRoot, StringComparison.Ordinal))
        {
            return destination;
        }

        throw new FleetException(
            $"backup entry path escapes the destination root: {relativePath}",
            "invalid_backup_entry");
    }
}

/// <summary>
/// Reads and extracts portable archives. Entry names are validated at this
/// adapter boundary before any bytes are accepted, and extraction writes only
/// allowlisted paths below the caller-provided staging root.
/// </summary>
public sealed class ZipBackupArchiveReader : IBackupArchiveReader
{
    private readonly BackupLimits _limits;
    private readonly IBackupFileSystem _files;

    public ZipBackupArchiveReader()
        : this(new BackupLimits())
    {
    }

    public ZipBackupArchiveReader(IFleetFileSystem files)
        : this(new BackupLimits(), new SystemBackupFileSystem(files))
    {
    }

    internal ZipBackupArchiveReader(BackupLimits limits)
        : this(limits, new SystemBackupFileSystem())
    {
    }

    internal ZipBackupArchiveReader(BackupLimits limits, IBackupFileSystem files)
    {
        _limits = limits;
        _files = files;
    }

    public BackupArchiveContents Read(string archive)
    {
        if (string.IsNullOrWhiteSpace(archive))
        {
            throw new FleetException("archive path is required", "invalid_params");
        }

        try
        {
            var fullPath = Path.GetFullPath(archive);
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            return ReadArchive(zip);
        }
        catch (FleetException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new FleetException(
                $"cannot read backup archive {archive}: {exception.Message}",
                "backup_read_failed");
        }
    }

    public void Extract(BackupImportPlan plan, string stagingRoot)
    {
        if (string.IsNullOrWhiteSpace(stagingRoot))
        {
            throw new FleetException("staging root is required", "invalid_params");
        }

        var root = Path.GetFullPath(stagingRoot);
        try
        {
            if (_files.DirectoryExists(root))
            {
                _files.DeleteDirectory(root);
            }

            _files.CreatePrivateDirectory(Path.GetDirectoryName(root)!);
            _files.CreatePrivateDirectory(root);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (BackupArchiveEntry entry in plan.Entries)
            {
                var path = BackupPaths.RequireAllowedEntryPath(entry.Path, plan.Manifest.IncludesConfig);
                if (!seen.Add(path))
                {
                    throw new FleetException($"duplicate backup entry: {path}", "invalid_backup_entry");
                }

                if (entry.Content is null)
                {
                    throw new FleetException($"backup entry {path} has no content", "invalid_backup_entry");
                }

                var target = BackupPathResolver.RequireContainedPath(root, path);
                _files.CreateDirectory(Path.GetDirectoryName(target)!);
                _files.WriteAllBytes(target, entry.Content);
            }
        }
        catch (FleetException)
        {
            TryCleanupStaging(root);
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            TryCleanupStaging(root);
            throw new FleetException(
                $"cannot extract backup archive into staging: {exception.Message}",
                "backup_extract_failed");
        }
    }

    public void CleanupStaging(string stagingRoot)
    {
        if (string.IsNullOrWhiteSpace(stagingRoot))
        {
            throw new FleetException("staging root is required", "invalid_params");
        }

        var root = Path.GetFullPath(stagingRoot);
        try
        {
            if (_files.DirectoryExists(root))
            {
                _files.DeleteDirectory(root);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new FleetException(
                $"cannot clean backup staging: {exception.Message}",
                "backup_cleanup_failed");
        }
    }

    private void TryCleanupStaging(string stagingRoot)
    {
        try
        {
            CleanupStaging(stagingRoot);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Cleanup is best effort while preserving the extraction failure.
        }
    }

    private BackupArchiveContents ReadArchive(ZipArchive zip)
    {
        if (zip.Entries.Count > _limits.MaxEntries + 1)
        {
            throw new FleetException(
                $"backup archive has more than {_limits.MaxEntries} entries",
                "backup_limit_exceeded");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        byte[]? manifest = null;
        var entries = new List<BackupArchiveEntry>();
        long total = 0;
        foreach (ZipArchiveEntry archiveEntry in zip.Entries)
        {
            var path = archiveEntry.FullName;
            var mode = (archiveEntry.ExternalAttributes >> 16) & 0xF000;
            if (!BackupPaths.IsValidRelativePath(path) || mode is 0xA000 or 0x4000)
            {
                throw new FleetException($"unsafe backup entry: {path}", "invalid_backup_entry");
            }

            if (!seen.Add(path))
            {
                throw new FleetException($"duplicate backup entry: {path}", "invalid_backup_entry");
            }

            if (archiveEntry.Length > _limits.MaxEntryBytes
                || archiveEntry.Length > _limits.MaxTotalBytes - total)
            {
                throw new FleetException(
                    $"backup entry {path} exceeds archive size limits",
                    "backup_limit_exceeded");
            }

            var limit = Math.Min(_limits.MaxEntryBytes, _limits.MaxTotalBytes - total);
            var content = ReadEntry(archiveEntry, path, limit);
            total += content.LongLength;
            if (string.Equals(path, FleetBackupFormat.ManifestPath, StringComparison.Ordinal))
            {
                manifest = content;
            }
            else
            {
                entries.Add(new BackupArchiveEntry(path, content));
            }
        }

        if (manifest is null)
        {
            throw new FleetException("backup archive is missing manifest.json", "invalid_backup_manifest");
        }

        return new BackupArchiveContents
        {
            ManifestBytes = manifest,
            Entries = entries,
        };
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry, string path, long maxBytes)
    {
        using Stream input = entry.Open();
        return ReadEntry(input, path, maxBytes);
    }

    internal static byte[] ReadEntry(Stream input, string path, long maxBytes)
    {
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        long read = 0;
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            read += count;
            if (read > maxBytes)
            {
                throw new FleetException(
                    $"backup entry {path} exceeds archive size limits",
                    "backup_limit_exceeded");
            }

            output.Write(buffer, 0, count);
        }

        return output.ToArray();
    }
}

/// <summary>
/// Reads the durable file-backed fleet state through the filesystem port. Only
/// the allowlisted durable files are ever read; worktrees, integration checkouts,
/// leases, logs, and caches are never touched. Configuration is included only
/// when explicitly requested.
/// </summary>
public sealed class FleetBackupSource : IBackupSource
{
    private readonly IBackupFileSystem _files;

    public FleetBackupSource()
        : this(new SystemBackupFileSystem())
    {
    }

    internal FleetBackupSource(IBackupFileSystem files) => _files = files;

    public IReadOnlyList<BackupArchiveEntry> ReadDurableState(string root, bool includeConfig)
    {
        var entries = new List<BackupArchiveEntry>();
        AddPath(entries, FleetRoot.RulesName, FleetRoot.RulesPath(root));
        AddPath(entries, FleetRoot.RulesMarkdownName, FleetRoot.RulesMarkdownPath(root));
        AddPath(entries, FleetRoot.RuleReviewsName, FleetRoot.RuleReviewsPath(root));
        AddPath(entries, FleetRoot.BoardReviewsName, FleetRoot.BoardReviewsPath(root));
        AddPath(entries, FleetRoot.ArchivesName, FleetRoot.ArchivesPath(root));
        AddPath(entries, FleetRoot.DeliveriesName, FleetRoot.DeliveriesPath(root));
        AddPath(entries, FleetRoot.PostmortemsName, FleetRoot.PostmortemsPath(root));
        AddPath(entries, FleetRoot.PostmortemsMarkdownName, FleetRoot.PostmortemsMarkdownPath(root));
        AddPath(entries, FleetRoot.GlossaryName, FleetRoot.GlossaryPath(root));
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
        if (!_files.FileExists(diskPath))
        {
            return;
        }

        entries.Add(new BackupArchiveEntry(archivePath, _files.ReadAllBytes(diskPath)));
    }
}
