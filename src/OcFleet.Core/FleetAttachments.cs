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
    public const string DirectoryName = "attachments";

    private static readonly char[] WindowsReservedCharacters = [':', '*', '?', '"', '<', '>', '|'];

    private static readonly HashSet<string> AllowedMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/gif",
        "image/webp",
        "application/pdf",
        "application/json",
        "text/plain",
        "text/markdown",
        "text/csv",
    };

    public static IReadOnlyCollection<string> AllowedMediaTypeNames => AllowedMediaTypes;

    public static string ValidateFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new FleetException("attachment filename is required", "invalid_attachment_name");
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

        if (fileName.IndexOfAny(['/', '\\']) >= 0 || fileName.Contains('\0', StringComparison.Ordinal))
        {
            throw new FleetException(
                "attachment filename must not contain path separators",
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
            if (char.IsControl(character)
                || Array.IndexOf(Path.GetInvalidFileNameChars(), character) >= 0
                || Array.IndexOf(WindowsReservedCharacters, character) >= 0)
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
        if (string.IsNullOrWhiteSpace(value)
            || value is "." or ".."
            || Path.IsPathRooted(value)
            || value.IndexOfAny(['/', '\\']) >= 0
            || value.Contains('\0', StringComparison.Ordinal))
        {
            throw new FleetException(
                $"attachment {label} must be a single safe path segment",
                "invalid_attachment_path");
        }

        return value;
    }

    internal static bool IsSafeSegment(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && value is not ("." or "..")
        && !Path.IsPathRooted(value)
        && value.IndexOfAny(['/', '\\']) < 0
        && !value.Contains('\0', StringComparison.Ordinal);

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

    public FileSystemAttachmentStore(string root)
    {
        _root = Path.GetFullPath(Path.Combine(root, FleetRoot.FleetDir, AttachmentRules.DirectoryName));
    }

    public string Root => _root;

    public void Write(string taskId, string attachmentId, byte[] content)
    {
        var directory = TaskDirectory(taskId);
        var target = FilePath(taskId, attachmentId);
        EnsureRootSafe();
        if (IsSymbolicLink(target))
        {
            throw PathError("attachment target must not be a symbolic link");
        }

        EnsureDirectory(directory);
        var temporary = Path.Combine(directory, $".{attachmentId}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(
                       temporary,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 81920,
                       FileOptions.WriteThrough))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, target, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            File.Delete(temporary);
            throw IoError("write", AttachmentRules.StoragePath(taskId, attachmentId), exception);
        }
    }

    public byte[] Read(string taskId, string attachmentId)
    {
        var target = FilePath(taskId, attachmentId);
        if (IsSymbolicLink(target))
        {
            throw PathError("attachment target must not be a symbolic link");
        }

        try
        {
            return File.ReadAllBytes(target);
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

    public bool Exists(string taskId, string attachmentId)
    {
        var target = FilePath(taskId, attachmentId);
        return !IsSymbolicLink(target) && File.Exists(target);
    }

    public void Remove(string taskId, string attachmentId)
    {
        var target = FilePath(taskId, attachmentId);
        if (IsSymbolicLink(target))
        {
            throw PathError("attachment target must not be a symbolic link");
        }

        if (!File.Exists(target) && !Directory.Exists(target))
        {
            throw IntegrityError(AttachmentRules.StoragePath(taskId, attachmentId));
        }

        try
        {
            File.Delete(target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw IoError("remove", AttachmentRules.StoragePath(taskId, attachmentId), exception);
        }

        _ = PruneEmptyTaskDirectory(taskId);
    }

    public IReadOnlyList<AttachmentFileEntry> ListFiles()
    {
        if (!Directory.Exists(_root))
        {
            return [];
        }

        EnsureRootSafe();
        var entries = new List<AttachmentFileEntry>();
        foreach (var directoryPath in Directory.EnumerateDirectories(_root))
        {
            var directory = new DirectoryInfo(directoryPath);
            if (directory.LinkTarget is not null || !AttachmentRules.IsSafeSegment(directory.Name))
            {
                continue;
            }

            foreach (var filePath in Directory.EnumerateFiles(directoryPath))
            {
                var file = new FileInfo(filePath);
                if (file.LinkTarget is not null || !AttachmentRules.IsAttachmentId(file.Name))
                {
                    continue;
                }

                entries.Add(new AttachmentFileEntry(directory.Name, file.Name));
            }
        }

        return entries;
    }

    public IReadOnlyList<string> ListTaskDirectories()
    {
        if (!Directory.Exists(_root))
        {
            return [];
        }

        EnsureRootSafe();
        return Directory.EnumerateDirectories(_root)
            .Select(static path => new DirectoryInfo(path))
            .Where(static directory => directory.LinkTarget is null && AttachmentRules.IsSafeSegment(directory.Name))
            .Select(static directory => directory.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    public bool PruneEmptyTaskDirectory(string taskId)
    {
        var directory = TaskDirectory(taskId);
        if (!Directory.Exists(directory))
        {
            return false;
        }

        if (new DirectoryInfo(directory).LinkTarget is not null)
        {
            return false;
        }

        if (Directory.EnumerateFileSystemEntries(directory).Any())
        {
            return false;
        }

        Directory.Delete(directory);
        return true;
    }

    private void EnsureRootSafe()
    {
        if (Directory.Exists(_root) && new DirectoryInfo(_root).LinkTarget is not null)
        {
            throw PathError("attachments root must not be a symbolic link");
        }
    }

    private static void EnsureDirectory(string directory)
    {
        var info = new DirectoryInfo(directory);
        if (info.LinkTarget is not null)
        {
            throw PathError("attachment task directory must not be a symbolic link");
        }

        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw IoError("create directory for", directory, exception);
        }
    }

    private string TaskDirectory(string taskId)
    {
        var segment = AttachmentRules.ValidateSegment(taskId, "task id");
        var path = Path.GetFullPath(Path.Combine(_root, segment));
        AttachmentRules.EnsureContained(_root, path);
        return path;
    }

    private string FilePath(string taskId, string attachmentId)
    {
        var task = AttachmentRules.ValidateSegment(taskId, "task id");
        var attachment = AttachmentRules.ValidateSegment(attachmentId, "attachment id");
        var path = Path.GetFullPath(Path.Combine(_root, task, attachment));
        AttachmentRules.EnsureContained(_root, path);
        return path;
    }

    private static bool IsSymbolicLink(string path) => new FileInfo(path).LinkTarget is not null;

    private static FleetException PathError(string message) => new(message, "invalid_attachment_path");

    private static FleetException IntegrityError(string relativePath) =>
        new($"attachment file is missing: {relativePath}", "attachment_integrity");

    private static FleetException IoError(string action, string path, Exception exception) =>
        new($"cannot {action} attachment {path}: {exception.Message}", "attachment_io");
}
