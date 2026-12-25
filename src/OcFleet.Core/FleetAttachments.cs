using System.Security.Cryptography;

namespace OcFleet.Core;

/// <summary>
/// Validation and naming rules shared by the board API and the filesystem adapter.
/// Attachment bytes are always addressed by an opaque attachment id, never by the
/// user-supplied filename, so a hostile or duplicate name can never become a path.
/// </summary>
public static class AttachmentRules
{
    public const int MaxByteSize = 10 * 1024 * 1024;
    public const int MaxFileNameLength = 255;
    public const string DirectoryName = "attachments";

    private static readonly char[] WindowsReservedCharacters = [':', '*', '?', '"', '<', '>', '|'];

    private static readonly HashSet<string> AllowedMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/gif",
        "image/webp",
        SvgAttachmentContent.MediaType,
        "application/pdf",
        "application/json",
        "text/plain",
        "text/markdown",
        "text/csv",
    };

    public static IReadOnlyCollection<string> AllowedMediaTypeNames =>
        Array.AsReadOnly(AllowedMediaTypes.ToArray());

    public static string ValidateFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new FleetException("attachment filename is required", "invalid_attachment_name");
        }

        if (fileName.Length > MaxFileNameLength)
        {
            throw new FleetException(
                $"attachment filename is longer than {MaxFileNameLength} characters",
                "invalid_attachment_name");
        }

        if (fileName is "." or "..")
        {
            throw new FleetException(
                $"attachment filename {fileName} is not a regular file name",
                "invalid_attachment_name");
        }

        if (Path.IsPathRooted(fileName))
        {
            throw new FleetException(
                "attachment filename must not be an absolute path",
                "invalid_attachment_name");
        }

        if (fileName.IndexOfAny(['/', '\\']) >= 0)
        {
            throw new FleetException(
                "attachment filename must not contain path separators",
                "invalid_attachment_name");
        }

        if (fileName.Contains('\0', StringComparison.Ordinal))
        {
            throw new FleetException(
                "attachment filename must not contain NUL characters",
                "invalid_attachment_name");
        }

        return fileName;
    }

    public static string BuildDisplayName(string fileName)
    {
        var characters = fileName.ToCharArray();
        for (var index = 0; index < characters.Length; index++)
        {
            var character = characters[index];
            if (char.IsControl(character))
            {
                characters[index] = '_';
            }
            else if (Array.IndexOf(Path.GetInvalidFileNameChars(), character) >= 0)
            {
                characters[index] = '_';
            }
            else if (Array.IndexOf(WindowsReservedCharacters, character) >= 0)
            {
                characters[index] = '_';
            }
        }

        var display = new string(characters).Trim();
        return display.Length == 0 || display is "." or ".."
            ? "attachment"
            : display;
    }

    public static string NormalizeMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            throw new FleetException("attachment media type is required", "invalid_attachment_type");
        }

        var normalized = mediaType.Trim().ToLowerInvariant();
        if (!AllowedMediaTypes.Contains(normalized))
        {
            throw new FleetException(
                $"attachment media type {normalized} is not allowed",
                "invalid_attachment_type");
        }

        return normalized;
    }

    public static void ValidateSize(long byteSize)
    {
        if (byteSize < 0)
        {
            throw new FleetException("attachment size must not be negative", "invalid_attachment_size");
        }

        if (byteSize > MaxByteSize)
        {
            throw new FleetException(
                $"attachment is {byteSize} bytes; the limit is {MaxByteSize} bytes",
                "attachment_too_large");
        }
    }

    public static string ComputeSha256(byte[] content) =>
        Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    public static string NewAttachmentId() => $"A-{Guid.NewGuid():N}";

    public static string StoragePath(string taskId, string attachmentId) =>
        $"{FleetRoot.FleetDir}/{DirectoryName}/{taskId}/{attachmentId}";

    internal static string ValidateSegment(string? value, string label)
    {
        if (IsInvalidSegment(value))
        {
            throw new FleetException(
                $"attachment {label} must be a single safe path segment",
                "invalid_attachment_path");
        }

        return value!;
    }

    internal static bool IsSafeSegment(string value) => !IsInvalidSegment(value);

    private static bool IsInvalidSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (value is "." or "..")
        {
            return true;
        }

        if (Path.IsPathRooted(value))
        {
            return true;
        }

        if (value.IndexOfAny(['/', '\\']) >= 0)
        {
            return true;
        }

        return value.Contains('\0', StringComparison.Ordinal);
    }

    internal static bool IsAttachmentId(string value) =>
        value.StartsWith("A-", StringComparison.Ordinal)
        && value.Length > 2
        && value.All(static character => char.IsAsciiLetterOrDigit(character) || character == '-');

    internal static void EnsureContained(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root);
        var prefix = fullRoot + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new FleetException(
                "attachment path escapes the attachments root",
                "invalid_attachment_path");
        }
    }
}

public sealed record AttachmentFileEntry(string TaskId, string AttachmentId);

/// <summary>Read side of attachment bytes. Queries must not mutate storage.</summary>
public interface IAttachmentFileReader
{
    byte[] Read(string taskId, string attachmentId);

    bool Exists(string taskId, string attachmentId);
}

/// <summary>Write side of attachment bytes. Commands mutate through this port.</summary>
public interface IAttachmentFileWriter
{
    void Write(string taskId, string attachmentId, byte[] content);

    void Remove(string taskId, string attachmentId);

    IReadOnlyList<AttachmentFileEntry> ListFiles();

    IReadOnlyList<string> ListTaskDirectories();

    bool PruneEmptyTaskDirectory(string taskId);

    /// <summary>
    /// Removes abandoned temporary files older than <paramref name="olderThan"/>
    /// and returns how many were deleted. Safe to repeat.
    /// </summary>
    int RemoveStaleTemporaryFiles(DateTimeOffset olderThan);
}

public interface IAttachmentFileStore : IAttachmentFileReader, IAttachmentFileWriter;

/// <summary>
/// Stores attachment bytes under .fleet/attachments/&lt;task-id&gt;/&lt;attachment-id&gt;.
/// Names are opaque ids, writes rename a fully flushed temporary file, and every
/// path is checked against the attachments root before it is used.
/// </summary>
public sealed class FileSystemAttachmentStore : IAttachmentFileStore
{
    private readonly string _root;
    private readonly IAttachmentFileSystem _files;

    public FileSystemAttachmentStore(string root)
        : this(root, new SystemAttachmentFileSystem())
    {
    }

    internal FileSystemAttachmentStore(string root, IAttachmentFileSystem files)
    {
        _root = Path.GetFullPath(Path.Combine(root, FleetRoot.FleetDir, AttachmentRules.DirectoryName));
        _files = files;
    }

    public string Root => _root;

    public void Write(string taskId, string attachmentId, byte[] content)
    {
        AttachmentRules.ValidateSize(content.LongLength);
        var target = FilePath(taskId, attachmentId);
        var directory = Path.GetDirectoryName(target)!;
        EnsureDirectory(directory);
        var temporary = Path.Combine(directory, $".{attachmentId}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = _files.CreateNew(temporary))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            _files.Move(temporary, target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _files.DeleteFile(temporary);
            throw IoError("write", AttachmentRules.StoragePath(taskId, attachmentId), exception);
        }
    }

    public byte[] Read(string taskId, string attachmentId)
    {
        var target = FilePath(taskId, attachmentId);
        if (_files.DirectoryExists(target))
        {
            throw IoError(
                "read",
                AttachmentRules.StoragePath(taskId, attachmentId),
                new IOException("target is a directory"));
        }

        try
        {
            var length = _files.GetFileLength(target);
            if (length > AttachmentRules.MaxByteSize)
            {
                throw new FleetException(
                    $"attachment is {length} bytes; the limit is {AttachmentRules.MaxByteSize} bytes",
                    "attachment_too_large");
            }

            return _files.ReadAllBytes(target);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw IntegrityError(AttachmentRules.StoragePath(taskId, attachmentId));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw IoError("read", AttachmentRules.StoragePath(taskId, attachmentId), exception);
        }
    }

    public bool Exists(string taskId, string attachmentId) =>
        _files.FileExists(FilePath(taskId, attachmentId));

    public void Remove(string taskId, string attachmentId)
    {
        var target = FilePath(taskId, attachmentId);
        if (!_files.FileExists(target) && !_files.DirectoryExists(target))
        {
            throw IntegrityError(AttachmentRules.StoragePath(taskId, attachmentId));
        }

        try
        {
            _files.DeleteFile(target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw IoError("remove", AttachmentRules.StoragePath(taskId, attachmentId), exception);
        }

        _ = PruneEmptyTaskDirectory(taskId);
    }

    public IReadOnlyList<AttachmentFileEntry> ListFiles()
    {
        if (!_files.DirectoryExists(_root))
        {
            return [];
        }

        EnsureRootSafe();
        var entries = new List<AttachmentFileEntry>();
        foreach (var directoryPath in EnumerateDirectoriesOrEmpty(_root, _files))
        {
            if (_files.IsDirectorySymbolicLink(directoryPath)
                || !AttachmentRules.IsSafeSegment(Path.GetFileName(directoryPath)))
            {
                continue;
            }

            foreach (var filePath in EnumerateFilesOrEmpty(directoryPath, _files))
            {
                if (_files.IsFileSymbolicLink(filePath)
                    || !AttachmentRules.IsAttachmentId(Path.GetFileName(filePath)))
                {
                    continue;
                }

                entries.Add(new AttachmentFileEntry(
                    Path.GetFileName(directoryPath),
                    Path.GetFileName(filePath)));
            }
        }
        return entries
            .OrderBy(static entry => entry.TaskId, StringComparer.Ordinal)
            .ThenBy(static entry => entry.AttachmentId, StringComparer.Ordinal)
            .ToArray();
    }

    public IReadOnlyList<string> ListTaskDirectories()
    {
        if (!_files.DirectoryExists(_root))
        {
            return [];
        }

        EnsureRootSafe();
        return EnumerateDirectoriesOrEmpty(_root, _files)
            .Where(path => !_files.IsDirectorySymbolicLink(path)
                           && AttachmentRules.IsSafeSegment(Path.GetFileName(path)))
            .Select(path => Path.GetFileName(path))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    public bool PruneEmptyTaskDirectory(string taskId) =>
        PruneEmptyDirectory(TaskDirectory(taskId), _files);

    /// <summary>
    /// Deletes <paramref name="directory"/> only when it is empty. A concurrent
    /// cleanup may remove the directory, and a concurrent add may populate it
    /// again, between the emptiness check and the delete; both races leave the
    /// directory alone instead of aborting the surrounding cleanup run.
    /// </summary>
    internal static bool PruneEmptyDirectory(string directory, Action? afterEmptyCheck = null) =>
        PruneEmptyDirectory(directory, new SystemAttachmentFileSystem(), afterEmptyCheck);

    internal static bool PruneEmptyDirectory(
        string directory,
        IAttachmentFileSystem files,
        Action? afterEmptyCheck = null)
    {
        try
        {
            if (!files.DirectoryExists(directory)
                || files.GetFileSystemEntries(directory).Count > 0)
            {
                return false;
            }

            afterEmptyCheck?.Invoke();
            files.DeleteDirectory(directory);
            return true;
        }
        catch (Exception exception) when (IsToleratedCleanupException(exception))
        {
            return false;
        }
    }

    public int RemoveStaleTemporaryFiles(DateTimeOffset olderThan)
    {
        if (!_files.DirectoryExists(_root))
        {
            return 0;
        }

        EnsureRootSafe();
        var removed = 0;
        foreach (var directoryPath in EnumerateDirectoriesOrEmpty(_root, _files))
        {
            if (_files.IsDirectorySymbolicLink(directoryPath)
                || !AttachmentRules.IsSafeSegment(Path.GetFileName(directoryPath)))
            {
                continue;
            }

            foreach (var filePath in EnumerateFilesOrEmpty(directoryPath, _files))
            {
                if (TryRemoveStaleTemporaryFile(filePath, olderThan.UtcDateTime, _files))
                {
                    removed++;
                }
            }
        }

        return removed;
    }

    /// <summary>
    /// Deletes one abandoned temporary file. A file that vanished, became
    /// unreadable, or is younger than the threshold is skipped and not counted,
    /// so a single concurrent change can never abort the cleanup run.
    /// </summary>
    internal static bool TryRemoveStaleTemporaryFile(
        string filePath,
        DateTime olderThanUtc,
        IAttachmentFileSystem files)
    {
        var name = Path.GetFileName(filePath);
        if (!name.StartsWith('.', StringComparison.Ordinal)
            || !name.EndsWith(".tmp", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            if (!files.FileExists(filePath) || files.GetLastWriteTimeUtc(filePath) >= olderThanUtc)
            {
                return false;
            }

            files.DeleteFile(filePath);
            return true;
        }
        catch (Exception exception) when (IsToleratedCleanupException(exception))
        {
            return false;
        }
    }

    /// <summary>
    /// Failures that a best-effort cleanup run tolerates: a path that vanished
    /// or became inaccessible between listing and the delete. DirectoryNotFound
    /// and FileNotFound derive from IOException and are covered by it.
    /// </summary>
    internal static bool IsToleratedCleanupException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException;

    /// <summary>
    /// Enumerates task directories without failing when the root or a directory
    /// disappears between the existence check and the enumeration. A concurrent
    /// cleanup may prune a directory at any point.
    /// </summary>
    internal static IReadOnlyList<string> EnumerateDirectoriesOrEmpty(string directory) =>
        EnumerateDirectoriesOrEmpty(directory, new SystemAttachmentFileSystem());

    internal static IReadOnlyList<string> EnumerateDirectoriesOrEmpty(
        string directory,
        IAttachmentFileSystem files)
    {
        try
        {
            return files.GetDirectories(directory);
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or FileNotFoundException)
        {
            return [];
        }
    }

    internal static IReadOnlyList<string> EnumerateFilesOrEmpty(string directory) =>
        EnumerateFilesOrEmpty(directory, new SystemAttachmentFileSystem());

    internal static IReadOnlyList<string> EnumerateFilesOrEmpty(
        string directory,
        IAttachmentFileSystem files)
    {
        try
        {
            return files.GetFiles(directory);
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or FileNotFoundException)
        {
            return [];
        }
    }

    private void EnsureRootSafe()
    {
        if (_files.DirectoryExists(_root) && _files.IsDirectorySymbolicLink(_root))
        {
            throw PathError("attachments root must not be a symbolic link");
        }
    }

    private void EnsureDirectory(string directory)
    {
        try
        {
            _files.CreateDirectory(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw IoError("create directory for", directory, exception);
        }
    }

    private string TaskDirectory(string taskId)
    {
        var segment = AttachmentRules.ValidateSegment(taskId, "task id");
        EnsureRootSafe();
        var path = Path.GetFullPath(Path.Combine(_root, segment));
        AttachmentRules.EnsureContained(_root, path);
        if (_files.DirectoryExists(path) && _files.IsDirectorySymbolicLink(path))
        {
            throw PathError("attachment task directory must not be a symbolic link");
        }

        return path;
    }

    private string FilePath(string taskId, string attachmentId)
    {
        var directory = TaskDirectory(taskId);
        var attachment = AttachmentRules.ValidateSegment(attachmentId, "attachment id");
        var path = Path.GetFullPath(Path.Combine(directory, attachment));
        AttachmentRules.EnsureContained(_root, path);
        if (_files.IsFileSymbolicLink(path))
        {
            throw PathError("attachment target must not be a symbolic link");
        }

        return path;
    }

    private static FleetException PathError(string message) => new(message, "invalid_attachment_path");

    private static FleetException IntegrityError(string relativePath) =>
        new($"attachment file is missing: {relativePath}", "attachment_integrity");

    private static FleetException IoError(string action, string path, Exception exception) =>
        new($"cannot {action} attachment {path}: {exception.Message}", "attachment_io");
}
