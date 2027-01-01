using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>
/// Atomic JSON preferences adapter. Loads without a prior existence check so
/// missing or unreadable settings are explicit outcomes, and writes a sibling
/// temporary file before replacing the destination.
/// </summary>
public sealed class JsonFleetPreferences : IFleetPreferences
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        NewLine = "\n",
    };

    private readonly IFleetFileSystem _files;
    private readonly string _location;

    public JsonFleetPreferences(IFleetFileSystem files, string location)
    {
        _files = files;
        _location = Path.GetFullPath(location);
    }

    public string Location => _location;

    public FleetPreferencesLoad Load()
    {
        try
        {
            string json = _files.ReadAllText(_location);
            PreferencesDocument? document = JsonSerializer.Deserialize<PreferencesDocument>(json, JsonOptions);
            if (document is null)
            {
                return new FleetPreferencesLoad(
                    FleetPreferences.Empty,
                    "Preferences file was empty; using empty preferences.");
            }

            string? last = string.IsNullOrWhiteSpace(document.LastOpenedRoot)
                ? null
                : document.LastOpenedRoot;
            string[] recent = document.RecentRoots is null
                ? []
                : document.RecentRoots
                    .Where(root => !string.IsNullOrWhiteSpace(root))
                    .Select(root => root!)
                    .ToArray();
            return new FleetPreferencesLoad(
                new FleetPreferences(last, recent, ReadTimestamps(document.LastOpenedAt)),
                null);
        }
        catch (FileNotFoundException)
        {
            return new FleetPreferencesLoad(FleetPreferences.Empty, null);
        }
        catch (DirectoryNotFoundException)
        {
            return new FleetPreferencesLoad(FleetPreferences.Empty, null);
        }
        catch (JsonException exception)
        {
            return new FleetPreferencesLoad(
                FleetPreferences.Empty,
                "Preferences file is not valid JSON: " + exception.Message);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            return new FleetPreferencesLoad(
                FleetPreferences.Empty,
                "Preferences file could not be read: " + exception.Message);
        }
    }

    public void Save(FleetPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var document = new PreferencesDocument
        {
            LastOpenedRoot = preferences.LastOpenedRoot,
            RecentRoots = preferences.RecentRoots,
            LastOpenedAt = preferences.LastOpenedAt is { Count: > 0 } ? preferences.LastOpenedAt : null,
        };
        string json = JsonSerializer.Serialize(document, JsonOptions);
        string? directory = Path.GetDirectoryName(_location);
        if (!string.IsNullOrEmpty(directory))
        {
            _files.CreateDirectory(directory);
        }

        string temporary = _location + ".tmp-"
            + _files.ProcessId.ToString(CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N");
        try
        {
            _files.WriteAllText(temporary, json);
            _files.Move(temporary, _location);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            try
            {
                _files.DeleteFile(temporary);
            }
            catch (Exception cleanupException) when (cleanupException is not OutOfMemoryException)
            {
                // Cleanup is best effort and must not mask the original save failure.
            }

            throw;
        }
    }

    private static Dictionary<string, DateTimeOffset>? ReadTimestamps(
        IReadOnlyDictionary<string, DateTimeOffset>? source)
    {
        if (source is null)
        {
            return null;
        }

        Dictionary<string, DateTimeOffset> timestamps = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, DateTimeOffset> entry in source)
        {
            if (!string.IsNullOrWhiteSpace(entry.Key))
            {
                timestamps[entry.Key] = entry.Value;
            }
        }

        return timestamps.Count == 0 ? null : timestamps;
    }

    private sealed class PreferencesDocument
    {
        public string? LastOpenedRoot { get; init; }

        public IReadOnlyList<string?>? RecentRoots { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyDictionary<string, DateTimeOffset>? LastOpenedAt { get; init; }
    }
}

/// <summary>Resolves the app-owned preferences file outside every workspace repository.</summary>
public static class FleetPreferencesPath
{
    public const string EnvironmentVariable = "BOARD_PROTOTYPE_PREFERENCES";

    public static string Default => Resolve(Environment.GetEnvironmentVariable(EnvironmentVariable));

    public static string Resolve(string? environmentOverride)
    {
        if (!string.IsNullOrWhiteSpace(environmentOverride))
        {
            return Path.GetFullPath(environmentOverride);
        }

        string applicationData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(applicationData, "Fleet", "board-prototype.json");
    }
}

/// <summary>
/// Read-only workspace inspector. It opens SQLite in read-only mode first, checks
/// the schema without upgrading it, then loads the board through the read-only
/// BoardReadComposition port. Missing, corrupt, unreadable, outdated, empty, and
/// read-only workspaces remain explicit, non-writing outcomes.
/// </summary>
public sealed class SqliteFleetInspector(IFleetFileSystem files) : IFleetInspector
{
    public FleetInspection Inspect(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return Unreadable("Folder", "—", "The selected folder path is not valid.");
        }

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(root);
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            return Unreadable("Folder", root, "The selected folder path is not valid: " + exception.Message);
        }

        string name = NameFor(fullRoot);
        FleetInspection? databaseFailure = InspectDatabase(fullRoot, name);
        return databaseFailure ?? LoadSession(fullRoot, name);
    }

    private FleetInspection? InspectDatabase(string fullRoot, string name)
    {
        string boardPath = FleetRoot.BoardPath(fullRoot);
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = boardPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 5,
            }.ToString());
            connection.Open();
            return InspectSchema(connection, fullRoot, name);
        }
        catch (SqliteException exception) when (IsCorrupt(exception))
        {
            return new FleetInspection(
                FleetInspectionStatus.Corrupt,
                fullRoot,
                name,
                "The board database is not a valid SQLite file.",
                null);
        }
        catch (SqliteException exception) when (IsCannotOpen(exception))
        {
            return InspectCannotOpen(fullRoot, name, boardPath, exception);
        }
    }

    private FleetInspection InspectCannotOpen(
        string fullRoot,
        string name,
        string boardPath,
        SqliteException exception)
    {
        string message = "The board could not be opened: " + exception.Message;
        if (!files.DirectoryExists(fullRoot))
        {
            return MissingFolder(fullRoot, name);
        }

        if (files.FileExists(boardPath))
        {
            return Unreadable(name, fullRoot, message);
        }

        if (!DirectoryCanList(fullRoot))
        {
            return Unreadable(name, fullRoot, message);
        }

        string fleetDirectory = Path.GetDirectoryName(boardPath)!;
        if (!files.DirectoryExists(fleetDirectory))
        {
            return Missing(fullRoot, name);
        }

        if (!FleetDirectoryCanList(fleetDirectory))
        {
            return Unreadable(name, fullRoot, message);
        }

        return Missing(fullRoot, name);
    }

    private bool FleetDirectoryCanList(string fleetDirectory)
    {
        try
        {
            _ = files.GetFileSystemEntries(fleetDirectory);
            return true;
        }
        catch (Exception listing) when (listing is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private bool DirectoryCanList(string directory)
    {
        try
        {
            _ = files.GetFileSystemEntries(directory);
            return true;
        }
        catch (Exception listing) when (listing is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static FleetInspection? InspectSchema(SqliteConnection connection, string fullRoot, string name)
    {
        if (!HasTable(connection, "tasks"))
        {
            return Missing(fullRoot, name);
        }

        if (!HasTable(connection, "meta"))
        {
            return NeedsUpgrade(
                fullRoot,
                name,
                "The board schema marker is missing; open it with the Fleet CLI to upgrade.");
        }

        string? schemaRaw = ReadMeta(connection, "schema");
        if (!int.TryParse(schemaRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int schema)
            || schema < 0)
        {
            return NeedsUpgrade(
                fullRoot,
                name,
                "The board schema marker is invalid; open it with the Fleet CLI to upgrade.");
        }

        int comparison = schema.CompareTo(FleetInitializer.SchemaVersion);
        if (comparison > 0)
        {
            return Outdated(
                fullRoot,
                name,
                "Board schema " + schema.ToString(CultureInfo.InvariantCulture)
                + " is newer than this app (schema "
                + FleetInitializer.SchemaVersion.ToString(CultureInfo.InvariantCulture) + ").");
        }

        if (comparison < 0)
        {
            return NeedsUpgrade(
                fullRoot,
                name,
                "Board schema " + schema.ToString(CultureInfo.InvariantCulture)
                + " is older than this app (schema "
                + FleetInitializer.SchemaVersion.ToString(CultureInfo.InvariantCulture)
                + "); open it with the Fleet CLI to upgrade.");
        }

        bool hasAttachments = HasTable(connection, "attachments");
        bool hasTagsColumn = HasColumn(connection, "tasks", "tags_json");
        if (!hasAttachments || !hasTagsColumn)
        {
            return NeedsUpgrade(
                fullRoot,
                name,
                "The board uses an older schema that needs an upgrade; open it with the Fleet CLI.");
        }

        return null;
    }

    private static FleetInspection LoadSession(string fullRoot, string name)
    {
        string boardPath = FleetRoot.BoardPath(fullRoot);
        try
        {
            BoardReadComposition composition = BoardReadComposition.CreateReadOnly(fullRoot);
            BoardView view = composition.Client.LoadInitial();
            bool isEmpty = view.Columns.Sum(column => column.Count) == 0;
            bool isReadOnly = IsReadOnly(fullRoot, boardPath);
            var session = new FleetBoardSession(
                fullRoot,
                name,
                composition.Client,
                view,
                isEmpty,
                isReadOnly,
                composition.LoopPause);
            FleetInspectionStatus status = FleetInspectionStatus.Available;
            if (isReadOnly)
            {
                status = FleetInspectionStatus.ReadOnly;
            }
            else if (isEmpty)
            {
                status = FleetInspectionStatus.Empty;
            }

            return new FleetInspection(status, fullRoot, name, null, session);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Unreadable(name, fullRoot, "The board could not be read: " + exception.Message);
        }
    }

    private static bool HasTable(SqliteConnection connection, string name)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1";
        _ = command.Parameters.AddWithValue("$name", name);
        return command.ExecuteScalar() is not null;
    }

    private static bool HasColumn(SqliteConnection connection, string table, string column)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM pragma_table_info($table) WHERE name = $column LIMIT 1";
        _ = command.Parameters.AddWithValue("$table", table);
        _ = command.Parameters.AddWithValue("$column", column);
        return command.ExecuteScalar() is not null;
    }

    private static string? ReadMeta(SqliteConnection connection, string key)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM meta WHERE key = $key LIMIT 1";
        _ = command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    private static readonly HashSet<int> CorruptCodes = [11, 26];

    private static readonly HashSet<int> CannotOpenCodes = [14];

    private static bool IsCorrupt(SqliteException exception) =>
        CorruptCodes.Contains(exception.SqliteErrorCode);

    private static bool IsCannotOpen(SqliteException exception) =>
        CannotOpenCodes.Contains(exception.SqliteErrorCode);

    private static bool IsReadOnly(string root, string boardPath) =>
        (File.GetAttributes(root) & FileAttributes.ReadOnly) != 0
        || (File.GetAttributes(boardPath) & FileAttributes.ReadOnly) != 0;

    private static FleetInspection Missing(string root, string name) =>
        new(
            FleetInspectionStatus.Missing,
            root,
            name,
            "The folder doesn’t contain a Fleet board or rules.",
            null);

    private static FleetInspection MissingFolder(string root, string name) =>
        new(
            FleetInspectionStatus.Missing,
            root,
            name,
            "The folder is no longer at that location.",
            null,
            FolderMissing: true);

    private static FleetInspection NeedsUpgrade(string root, string name, string detail) =>
        new(FleetInspectionStatus.NeedsUpgrade, root, name, detail, null);

    private static FleetInspection Outdated(string root, string name, string detail) =>
        new(FleetInspectionStatus.Outdated, root, name, detail, null);

    private static FleetInspection Unreadable(string name, string root, string detail) =>
        new(FleetInspectionStatus.Unreadable, root, name, detail, null);

    private static string NameFor(string root)
    {
        string trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? root : name;
    }
}

/// <summary>
/// Open/import service over the existing backup verification, import handler,
/// and owned import target. Preview and destination inspection are read-only;
/// import is the only write path and runs through FleetBackupImport.
/// </summary>
public sealed class FleetImportService(
    IFleetFileSystem files,
    VerifyFleetHandler verify,
    ImportFleetHandler import,
    IBoardImportTarget target) : IFleetImport
{
    public FleetImportPreview Preview(string archive)
    {
        VerifyFleetResult verified = FleetBackupVerify.Execute(archive, verify);
        return new FleetImportPreview(
            verified.Archive,
            Path.GetFileName(verified.Archive),
            verified.Schema,
            verified.Format,
            verified.IncludesConfig,
            verified.Warnings,
            verified.Entries.Select(entry => entry.Path).ToArray(),
            verified.Attachments,
            verified.EntryCount);
    }

    public FleetDestinationCheck CheckDestination(string destinationRoot)
    {
        if (string.IsNullOrWhiteSpace(destinationRoot))
        {
            return new FleetDestinationCheck(
                FleetDestinationStatus.Invalid,
                "Destination path is required.",
                []);
        }

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(destinationRoot);
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            return new FleetDestinationCheck(
                FleetDestinationStatus.Invalid,
                "The destination path is not valid: " + exception.Message,
                []);
        }

        try
        {
            IReadOnlyList<string> existing = files.GetFileSystemEntries(fullRoot);
            if (existing.Count > 0)
            {
                return new FleetDestinationCheck(
                    FleetDestinationStatus.Blocked,
                    "folder is not empty",
                    existing.Select(path => Path.GetFileName(path)!).ToArray());
            }

            BackupImportTargetState state = target.Inspect(fullRoot);
            if (!state.IsEmpty)
            {
                return new FleetDestinationCheck(
                    FleetDestinationStatus.Blocked,
                    "target root is not empty",
                    []);
            }

            return new FleetDestinationCheck(FleetDestinationStatus.Empty, "Empty folder", []);
        }
        catch (DirectoryNotFoundException)
        {
            if (files.FileExists(fullRoot))
            {
                return new FleetDestinationCheck(
                    FleetDestinationStatus.Invalid,
                    "destination path is a file, not a folder",
                    []);
            }

            return new FleetDestinationCheck(FleetDestinationStatus.New, "New folder", []);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            return new FleetDestinationCheck(
                FleetDestinationStatus.Invalid,
                exception.Message,
                []);
        }
    }

    public ImportFleetResult Import(string archive, string destinationRoot)
    {
        if (string.IsNullOrWhiteSpace(destinationRoot))
        {
            throw new FleetException("root is required", "invalid_params");
        }

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(destinationRoot);
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            throw new FleetException(
                "destination is not a usable folder: " + exception.Message,
                "backup_import_failed");
        }

        FleetDestinationCheck destination = CheckDestination(fullRoot);
        if (destination.Status == FleetDestinationStatus.Blocked)
        {
            throw new FleetException(
                "target fleet root is not empty; replace mode is not supported",
                "target_not_empty");
        }

        if (destination.Status == FleetDestinationStatus.Invalid)
        {
            throw new FleetException(
                "destination is not a usable folder: " + destination.Detail,
                "backup_import_failed");
        }

        return FleetBackupImport.Execute(
            archive,
            new ImportFleetQuery { Root = fullRoot },
            import);
    }
}

/// <summary>Composition root for app-owned open/import services.</summary>
public static class FleetOpenComposition
{
    public static FleetOpenServices CreateServices()
    {
        var files = new SystemFleetFileSystem();
        var reader = new ZipBackupArchiveReader(files);
        var validator = new BackupArchiveValidator();
        var stagedBoards = new SqliteBackupStagedBoardValidator(files);
        var locks = new FileBackupLock(files);
        var journal = new FileBackupRestoreJournalStore(files);
        var connectionPool = new SqliteBoardConnectionPool();
        var replaceTarget = new SqliteBoardReplaceTarget(
            files,
            journal,
            stagedBoards,
            connectionPool,
            new SqliteBackupStagedBoardMigrator());
        var target = new SqliteBoardImportTarget(files, replaceTarget);
        var import = new ImportFleetHandler(reader, validator, stagedBoards, target, locks);
        var verify = new VerifyFleetHandler(reader, validator);
        return new FleetOpenServices(
            new JsonFleetPreferences(files, FleetPreferencesPath.Default),
            new SqliteFleetInspector(files),
            new FleetImportService(files, verify, import, target));
    }
}
