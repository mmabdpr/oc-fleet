using System.Text;
using Microsoft.Data.Sqlite;

namespace OcFleet.Core;

/// <summary>Opens the receipt files of one published VM run by its receipt identifier.</summary>
public interface IVmReceiptReader
{
    /// <summary>Opens the receipt files for <paramref name="receiptId"/>.</summary>
    /// <param name="receiptId">A 1-64 character identifier made of letters, digits, underscores, and hyphens.</param>
    /// <returns>The read-only receipt file view.</returns>
    IVmReceiptFiles Open(string receiptId);
}

/// <summary>Resolves symbolic links in every component so containment checks cannot be bypassed.</summary>
public static class CanonicalPath
{
    /// <summary>Resolves every symbolic link in <paramref name="path"/> and returns the full canonical path.</summary>
    public static string Resolve(string path)
    {
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full)!;
        foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            // Only a link can be resolved: asking for the target of a missing path throws.
            var info = new DirectoryInfo(current);
            if (info.LinkTarget is not null)
            {
                current = Resolve(info.ResolveLinkTarget(returnFinalTarget: true)!.FullName);
            }
        }

        return current;
    }

    /// <summary>Returns true when <paramref name="path"/> is the directory or lies beneath it after link resolution.</summary>
    public static bool IsWithin(string path, string directory)
    {
        var parent = Path.TrimEndingDirectorySeparator(Resolve(directory));
        var candidate = Resolve(path);
        // Case is ignored so a case-insensitive volume cannot smuggle a path past the check.
        return string.Equals(candidate, parent, StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Reads a bounded regular file by checking its length before opening it.</summary>
public static class BoundedFile
{
    /// <summary>Reads a file of 1 to <paramref name="maxBytes"/> bytes.</summary>
    public static byte[] Read(string path, int maxBytes)
    {
        var length = new FileInfo(path).Length;
        if (length <= 0 || length > maxBytes)
        {
            throw new FleetException($"'{path}' is empty or larger than {maxBytes} bytes", "vm_receipt_size");
        }

        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var content = new byte[length];
        stream.ReadExactly(content);
        return content;
    }
}

/// <summary>Reads one receipt directory without following symbolic links.</summary>
public sealed class DirectoryReceiptFiles(string directory) : IVmReceiptFiles
{
    private const int MaxEntries = VmReceiptContract.MaxFiles + 8;

    /// <inheritdoc />
    public IReadOnlyList<VmReceiptEntry> List() => Guarded(() =>
    {
        var root = new DirectoryInfo(directory);
        if (root.LinkTarget is not null)
        {
            throw new FleetException("the receipt directory is a symbolic link", "vm_receipt_unsafe_entry");
        }

        List<VmReceiptEntry> entries = Scan(root, string.Empty);
        if (entries.Exists(entry => entry is { Path: VmReceiptContract.FilesDirectoryName, Kind: VmReceiptEntryKind.Directory }))
        {
            entries.AddRange(Scan(
                new DirectoryInfo(Path.Combine(directory, VmReceiptContract.FilesDirectoryName)),
                VmReceiptContract.FilesDirectoryName + "/"));
        }

        return entries;
    });

    /// <inheritdoc />
    public byte[] Read(string path, int maxBytes) =>
        Guarded(() => BoundedFile.Read(Path.Combine(directory, path), maxBytes));

    private static List<VmReceiptEntry> Scan(DirectoryInfo source, string prefix)
    {
        List<VmReceiptEntry> entries = source.EnumerateFileSystemInfos()
            .Take(MaxEntries + 1)
            .Select(info => Describe(info, prefix + info.Name))
            .ToList();
        return entries.Count <= MaxEntries
            ? entries
            : throw new FleetException("the receipt directory has too many entries", "vm_receipt_unexpected");
    }

    private static VmReceiptEntry Describe(FileSystemInfo info, string path) => info switch
    {
        { LinkTarget: not null } => new VmReceiptEntry(path, VmReceiptEntryKind.Other, 0),
        FileInfo file => new VmReceiptEntry(path, VmReceiptEntryKind.File, file.Length),
        _ => new VmReceiptEntry(path, VmReceiptEntryKind.Directory, 0),
    };

    private static T Guarded<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new FleetException("the receipt directory or one of its files is missing", "vm_receipt_missing");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FleetException($"the receipt cannot be read: {exception.Message}", "vm_receipt_io");
        }
    }
}

/// <summary>Opens receipt files under a root directory, rejecting unsafe identifiers and escaping links.</summary>
public sealed class DirectoryVmReceiptReader(string root, IReadOnlyList<string> workspaceDirectories)
    : IVmReceiptReader
{
    /// <summary>Validates a receipt identifier before any receipt or board access.</summary>
    public static void ValidateIdentifier(string? receiptId)
    {
        if (!IsSafeIdentifier(receiptId))
        {
            throw new FleetException(
                "the receipt identifier must be 1-64 letters, digits, underscores, or hyphens",
                "vm_receipt_unsafe_entry");
        }
    }

    /// <inheritdoc />
    public IVmReceiptFiles Open(string receiptId)
    {
        ValidateIdentifier(receiptId);

        var fullRoot = Path.GetFullPath(root);
        if (workspaceDirectories.Any(directory => CanonicalPath.IsWithin(fullRoot, directory)))
        {
            throw new FleetException(
                "the receipt root must be outside the supplied workspace directories",
                "vm_receipt_unsafe_entry");
        }

        var directory = Path.Combine(fullRoot, receiptId, "receipt");
        if (!CanonicalPath.IsWithin(directory, fullRoot))
        {
            throw new FleetException(
                "the receipt directory escapes its root",
                "vm_receipt_unsafe_entry");
        }

        return new DirectoryReceiptFiles(directory);
    }

    private static bool IsSafeIdentifier(string? receiptId) =>
        receiptId is { Length: > 0 and <= 64 }
        && receiptId.All(static character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');
}

/// <summary>Loads the pinned public key from a file outside the supplied forbidden directories.</summary>
public sealed class FileVmReceiptPin(string path, IReadOnlyList<string> forbiddenDirectories) : IVmReceiptPin
{
    private const int MaxPinBytes = 16 * 1024;

    /// <inheritdoc />
    public string? ReadPublicPem()
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            if (forbiddenDirectories.Any(directory => CanonicalPath.IsWithin(fullPath, directory)))
            {
                throw new FleetException(
                    "the pin must be kept outside the forbidden directories",
                    "vm_receipt_pin");
            }

            return Encoding.UTF8.GetString(BoundedFile.Read(fullPath, MaxPinBytes));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FleetException($"the pin cannot be read: {exception.Message}", "vm_receipt_pin");
        }
    }
}

/// <summary>
/// Resolves the host-configured receipt directory and pin for an ingress request.
/// The root and pin are absolute paths supplied outside workspace and board directories;
/// an unset or relative configuration fails closed with <c>vm_receipt_pin</c>.
/// </summary>
public interface IVmReceiptIngressSource : IVmReceiptPin
{
    /// <summary>
    /// Validates <paramref name="taskId"/> and resolves its worktree before validating the configured
    /// pin location for <paramref name="boardRoot"/> and opening the receipt files for <paramref name="receiptId"/>.
    /// </summary>
    IVmReceiptFiles OpenForTask(
        string taskId,
        string boardRoot,
        Func<string, string> worktreePath,
        string receiptId);

    /// <summary>
    /// Validates the configured pin location for <paramref name="boardRoot"/> and
    /// <paramref name="worktreeDirectory"/>, then opens the receipt files for <paramref name="receiptId"/>.
    /// </summary>
    IVmReceiptFiles Open(string receiptId, string boardRoot, string worktreeDirectory);

    /// <summary>Returns a pin that also forbids the supplied directories, such as a board root.</summary>
    IVmReceiptPin PinFor(params string[] forbiddenDirectories);
}

/// <summary>
/// Host-configured receipt source and pin backed by the shared directory reader and file pin.
/// The configuration is supplied by the composition root, never discovered by Core.
/// </summary>
public sealed class VmReceiptIngressSource : IVmReceiptIngressSource
{
    /// <summary>The environment variable naming the absolute receipt root.</summary>
    public const string RootVariable = "OC_FLEET_VM_RECEIPT_ROOT";

    /// <summary>The environment variable naming the absolute pinned public key file.</summary>
    public const string PinVariable = "OC_FLEET_VM_RECEIPT_PIN";

    private readonly string? _root;
    private readonly string? _pinPath;
    private readonly IReadOnlyList<string> _workspaceDirectories;
    private readonly IReadOnlyList<string> _pinForbiddenDirectories;

    /// <summary>Creates a source from host-supplied absolute root and pin paths.</summary>
    public VmReceiptIngressSource(
        string? root,
        string? pinPath,
        IReadOnlyList<string>? forbiddenDirectories = null)
        : this(root, pinPath, forbiddenDirectories ?? [], forbiddenDirectories ?? [])
    {
    }

    private VmReceiptIngressSource(
        string? root,
        string? pinPath,
        IReadOnlyList<string> workspaceDirectories,
        IReadOnlyList<string> pinForbiddenDirectories)
    {
        _root = root;
        _pinPath = pinPath;
        _workspaceDirectories = [.. workspaceDirectories];
        _pinForbiddenDirectories = [.. pinForbiddenDirectories];
    }

    /// <summary>Validates a task identifier before opening receipt files or a board.</summary>
    public static string ValidateTaskId(string? taskId) =>
        AttachmentRules.ValidateSegment(taskId, "task id");

    /// <summary>
    /// Reads the two receipt environment variables at the composition root.
    /// A supplied checkout directory is excluded from both the receipt root and the pin.
    /// </summary>
    public static VmReceiptIngressSource FromEnvironment(
        Func<string, string?> readVariable,
        string? checkoutDirectory)
    {
        string[] forbidden = string.IsNullOrWhiteSpace(checkoutDirectory) ? [] : [checkoutDirectory];
        return new(
            readVariable(RootVariable),
            readVariable(PinVariable),
            forbidden,
            forbidden);
    }

    /// <inheritdoc />
    public IVmReceiptPin PinFor(params string[] forbiddenDirectories)
    {
        List<string> workspaces = new(_workspaceDirectories);
        workspaces.AddRange(forbiddenDirectories);
        List<string> pins = new(_pinForbiddenDirectories);
        pins.AddRange(_workspaceDirectories);
        pins.AddRange(forbiddenDirectories);
        return new VmReceiptIngressSource(_root, _pinPath, workspaces, pins);
    }

    /// <inheritdoc />
    public IVmReceiptFiles OpenForTask(
        string taskId,
        string boardRoot,
        Func<string, string> worktreePath,
        string receiptId)
    {
        var safeTask = ValidateTaskId(taskId);
        return Open(receiptId, boardRoot, worktreePath(safeTask));
    }

    /// <inheritdoc />
    public IVmReceiptFiles Open(string receiptId, string boardRoot, string worktreeDirectory)
    {
        RequireConfigured();
        var resolvedWorktree = CanonicalPath.Resolve(worktreeDirectory);
        // Check the pin location before reading any receipt file or reaching the board.
        _ = new FileVmReceiptPin(_pinPath!, PinForbidden(boardRoot, resolvedWorktree)).ReadPublicPem();
        return new DirectoryVmReceiptReader(
            _root!,
            [.. _workspaceDirectories, boardRoot, resolvedWorktree]).Open(receiptId);
    }

    /// <inheritdoc />
    public string? ReadPublicPem()
    {
        RequireConfigured();
        return new FileVmReceiptPin(_pinPath!, PinForbidden()).ReadPublicPem();
    }

    private List<string> PinForbidden(params string[] directories)
    {
        List<string> forbidden = [.. _pinForbiddenDirectories, .. directories];
        if (!string.IsNullOrWhiteSpace(_root))
        {
            forbidden.Add(_root);
        }

        return forbidden;
    }

    private void RequireConfigured()
    {
        if (string.IsNullOrWhiteSpace(_root)
            || string.IsNullOrWhiteSpace(_pinPath)
            || !Path.IsPathFullyQualified(_root)
            || !Path.IsPathFullyQualified(_pinPath))
        {
            throw new FleetException(
                "OC_FLEET_VM_RECEIPT_ROOT and OC_FLEET_VM_RECEIPT_PIN must name absolute paths",
                "vm_receipt_pin");
        }
    }
}

/// <summary>Reads the task head, attachment metadata, and receipt-table presence without writing.</summary>
public interface IReceiptPreflightQuery
{
    /// <summary>Preflights receipt ingress for <paramref name="taskId"/> through a read-only connection.</summary>
    ReceiptPreflightResult Query(string taskId);
}

/// <summary>Result of a read-only receipt ingress preflight.</summary>
public sealed record ReceiptPreflightResult
{
    /// <summary>The task's current submitted head commit, or null when none is recorded.</summary>
    public required string? HeadSha { get; init; }

    /// <summary>Metadata of the task's existing attachments.</summary>
    public required IReadOnlyList<FleetAttachment> Attachments { get; init; }

    /// <summary>Whether the canonical run-receipt table is present on the board.</summary>
    public required bool ReceiptTablePresent { get; init; }

    /// <summary>A stable error code such as <c>vm_receipt_upgrade_required</c>, or null when preflight passed.</summary>
    public string? ErrorCode { get; init; }
}

/// <summary>SQLite read-only preflight adapter for receipt ingress.</summary>
public sealed class SqliteReceiptPreflightQuery(string databasePath) : IReceiptPreflightQuery
{
    /// <inheritdoc />
    public ReceiptPreflightResult Query(string taskId)
    {
        var task = AttachmentRules.ValidateSegment(taskId, "task id");
        using var connection = new SqliteConnection(
            SqliteBoardSnapshotPort.ReadOnlyConnectionString(databasePath));
        connection.Open();
        string? head = ReadHead(connection, task);
        var hasReceiptTable = TableExists(connection, VmReceiptRows.Table);
        return new ReceiptPreflightResult
        {
            HeadSha = head,
            Attachments = TableExists(connection, "attachments")
                ? ReadAttachments(connection, task)
                : [],
            ReceiptTablePresent = hasReceiptTable,
            ErrorCode = hasReceiptTable ? null : "vm_receipt_upgrade_required",
        };
    }

    private static string? ReadHead(SqliteConnection connection, string taskId)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT head_sha FROM tasks WHERE id = $task LIMIT 1";
        command.Parameters.AddWithValue("$task", taskId);
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
        {
            throw new FleetException($"unknown task {taskId}", "unknown_task");
        }

        return reader.IsDBNull(0) ? null : reader.GetString(0);
    }

    private static bool TableExists(SqliteConnection connection, string table)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1";
        command.Parameters.AddWithValue("$name", table);
        return command.ExecuteScalar() is not null;
    }

    private static List<FleetAttachment> ReadAttachments(SqliteConnection connection, string taskId)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, task_id, original_file_name, display_name, media_type,
                   byte_size, sha256, created_at, storage_path
            FROM attachments
            WHERE task_id = $task
            ORDER BY created_at, id
            """;
        command.Parameters.AddWithValue("$task", taskId);
        using SqliteDataReader reader = command.ExecuteReader();
        var attachments = new List<FleetAttachment>();
        while (reader.Read())
        {
            attachments.Add(new FleetAttachment
            {
                Id = reader.GetString(0),
                TaskId = reader.GetString(1),
                OriginalFileName = reader.GetString(2),
                DisplayName = reader.GetString(3),
                MediaType = reader.GetString(4),
                ByteSize = reader.GetInt64(5),
                Sha256 = reader.GetString(6),
                CreatedAt = reader.GetString(7),
                StoragePath = reader.GetString(8),
            });
        }

        return attachments;
    }
}

/// <summary>Write port that ingests a verified receipt batch into a task.</summary>
public interface IReceiptAttachmentWritePort
{
    /// <summary>
    /// Snapshots and verifies the receipt files against the pin, task, and submitted head,
    /// then stores every listed PNG attachment and receipt row in one transaction.
    /// </summary>
    IReadOnlyList<FleetAttachment> AddReceiptAttachments(
        string taskId,
        IVmReceiptFiles files,
        string actor = "fleet");
}
