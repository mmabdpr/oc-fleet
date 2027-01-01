using System.Text;
using System.Text.Json;
using BoardPrototype.Core;
using Microsoft.Data.Sqlite;
using OcFleet.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// Contract tests for the filesystem, SQLite, preferences, and import adapters
/// behind the owned open/import ports. Real files and archives are used where
/// possible; narrow owned-port doubles simulate crashes and failures so bytes
/// can be compared before and after each boundary.
/// </summary>
public sealed class FleetOpenContractTests
{
    private const string BoardPrototypePreferencesVariable = "BOARD_PROTOTYPE_PREFERENCES";

    // Test kind: contract test.
    [Fact]
    public void PreferencesLoadOfMissingFileReturnsEmptyWithoutCreatingDirectories()
    {
        // Arrange
        string directory = NewTempDirectory();
        string path = Path.Combine(directory, "missing", "board-prototype.json");
        var preferences = new JsonFleetPreferences(new SystemFleetFileSystem(), path);

        // Act
        FleetPreferencesLoad loaded = preferences.Load();

        // Assert
        Assert.Equal(FleetPreferences.Empty, loaded.Preferences);
        Assert.Null(loaded.Warning);
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }

    // Test kind: contract test.
    [Fact]
    public void PreferencesSaveWritesCamelCaseJsonAtomically()
    {
        // Arrange
        string directory = NewTempDirectory();
        string path = Path.Combine(directory, "settings", "board-prototype.json");
        var preferences = new JsonFleetPreferences(new SystemFleetFileSystem(), path);
        var expected = new FleetPreferences("/workspace/alder", ["/workspace/alder", "/workspace/older"]);

        // Act
        preferences.Save(expected);

        // Assert
        string json = File.ReadAllText(path);
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Equal("/workspace/alder", document.RootElement.GetProperty("lastOpenedRoot").GetString());
        Assert.Equal(2, document.RootElement.GetProperty("recentRoots").GetArrayLength());
        Assert.Equal(["board-prototype.json"], Directory.GetFiles(Path.GetDirectoryName(path)!).Select(Path.GetFileName));
    }

    // Test kind: contract test.
    [Fact]
    public void PreferencesSaveAndLoadRoundTrip()
    {
        // Arrange
        string directory = NewTempDirectory();
        string path = Path.Combine(directory, "settings", "board-prototype.json");
        var preferences = new JsonFleetPreferences(new SystemFleetFileSystem(), path);
        var expected = new FleetPreferences("/workspace/alder", ["/workspace/alder", "/workspace/older"]);
        preferences.Save(expected);

        // Act
        FleetPreferencesLoad loaded = preferences.Load();

        // Assert
        Assert.Equal(expected.LastOpenedRoot, loaded.Preferences.LastOpenedRoot);
        Assert.Equal(expected.RecentRoots, loaded.Preferences.RecentRoots);
        Assert.Null(loaded.Warning);
    }

    // Test kind: contract test.
    [Fact]
    public void PreferencesLoadOfCorruptJsonReturnsWarningAndEmptyPreferences()
    {
        // Arrange
        string directory = NewTempDirectory();
        string path = Path.Combine(directory, "board-prototype.json");
        File.WriteAllText(path, "{ not json");
        var preferences = new JsonFleetPreferences(new SystemFleetFileSystem(), path);

        // Act
        FleetPreferencesLoad loaded = preferences.Load();

        // Assert
        Assert.Equal(FleetPreferences.Empty, loaded.Preferences);
        Assert.NotNull(loaded.Warning);
        Assert.Contains("not valid JSON", loaded.Warning, StringComparison.Ordinal);
    }

    // Test kind: contract test.
    [Fact]
    public void PreferencesLoadOfNullJsonReturnsWarningAndEmptyPreferences()
    {
        // Arrange
        string directory = NewTempDirectory();
        string path = Path.Combine(directory, "board-prototype.json");
        File.WriteAllText(path, "null");
        var preferences = new JsonFleetPreferences(new SystemFleetFileSystem(), path);

        // Act
        FleetPreferencesLoad loaded = preferences.Load();

        // Assert
        Assert.Equal(FleetPreferences.Empty, loaded.Preferences);
        Assert.Contains("empty", loaded.Warning, StringComparison.Ordinal);
    }

    // Test kind: contract test.
    [Fact]
    public void PreferencesLoadOfDeniedFileReturnsWarningAndEmptyPreferences()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        string directory = NewTempDirectory();
        string path = Path.Combine(directory, "board-prototype.json");
        File.WriteAllText(path, "{}");
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            var preferences = new JsonFleetPreferences(new SystemFleetFileSystem(), path);

            // Act
            FleetPreferencesLoad loaded = preferences.Load();

            // Assert
            Assert.Equal(FleetPreferences.Empty, loaded.Preferences);
            Assert.NotNull(loaded.Warning);
            Assert.Contains("could not be read", loaded.Warning, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    // Test kind: contract test.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreferencesSaveCleansItsTemporaryFileWhenRenameOrCleanupFails(bool cleanupAlsoFails)
    {
        // Arrange
        string directory = NewTempDirectory();
        string path = Path.Combine(directory, "board-prototype.json");
        File.WriteAllText(path, "original");
        var files = new ForwardingFileSystem();
        files.BeforeMove = (_, _) => new IOException("rename failed");
        if (cleanupAlsoFails)
        {
            files.DeleteFailure = new IOException("cleanup failed");
        }

        var preferences = new JsonFleetPreferences(files, path);
        var expected = new FleetPreferences("/workspace/new", ["/workspace/new"]);

        // Act
        Exception? error = Record.Exception(() => preferences.Save(expected));

        // Assert
        IOException exception = Assert.IsType<IOException>(error);
        Assert.Equal("rename failed", exception.Message);
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Single(files.TempWrites);
        Assert.Equal([files.TempWrites[0]], files.Deleted);
    }

    // Test kind: contract test.
    [Fact]
    public void PreferencesPathUsesTheEnvironmentOverride()
    {
        // Arrange
        string overridePath = Path.Combine(Path.GetTempPath(), "fleet-custom-prefs.json");

        // Act
        string overridden = FleetPreferencesPath.Resolve(overridePath);

        // Assert
        Assert.Equal(Path.GetFullPath(overridePath), overridden);
        Assert.Equal(BoardPrototypePreferencesVariable, FleetPreferencesPath.EnvironmentVariable);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void PreferencesPathUsesApplicationDataWhenNoOverrideIsSet(string? overridePath)
    {
        // Arrange

        // Act
        string resolved = FleetPreferencesPath.Resolve(overridePath);

        // Assert
        Assert.EndsWith(Path.Combine("Fleet", "board-prototype.json"), resolved, StringComparison.Ordinal);
        Assert.Contains(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            resolved,
            StringComparison.Ordinal);
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsMissingForAnEmptyFolderWithoutWriting()
    {
        // Arrange
        string root = NewTempDirectory();
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());
        string before = SnapshotDirectory(root);

        // Act
        FleetInspection inspection = inspector.Inspect(root);

        // Assert
        Assert.Equal(FleetInspectionStatus.Missing, inspection.Status);
        Assert.Equal(Path.GetFileName(root), inspection.Name);
        Assert.Null(inspection.Session);
        Assert.Equal(before, SnapshotDirectory(root));
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsMissingForAValidSqliteFileWithoutAFleetBoard()
    {
        // Arrange
        string root = NewTempDirectory();
        string boardPath = FleetRoot.BoardPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(boardPath)!);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = boardPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString()))
        {
            connection.Open();
        }

        string before = SnapshotDirectory(root);
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect(root);

        // Assert
        Assert.Equal(FleetInspectionStatus.Missing, inspection.Status);
        Assert.Contains("doesn’t contain a Fleet board", inspection.Detail, StringComparison.Ordinal);
        Assert.Equal(before, SnapshotDirectory(root));
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReadsTheCurrentFixtureBoardWithTaskCountAndLeavesEveryByteUnchanged()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        string before = temp.DirectorySnapshot();
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect(temp.Root);

        // Assert
        Assert.Equal(FleetInspectionStatus.Available, inspection.Status);
        Assert.Equal(Path.GetFileName(temp.Root), inspection.Name);
        Assert.NotNull(inspection.Session);
        Assert.Equal(10, inspection.Session.TaskCount);
        Assert.False(inspection.Session.IsEmpty);
        Assert.False(inspection.Session.IsReadOnly);
        Assert.Equal(8, inspection.Session.InitialView.Columns.Count);
        Assert.Equal(before, temp.DirectorySnapshot());
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsEmptyForAValidZeroTaskBoardWithItsSession()
    {
        // Arrange
        string root = NewTempDirectory();
        var store = new SqliteBoardStore(root, create: true);
        store.EnsureCreated();
        ExecuteSql(root, "INSERT INTO meta (key, value) VALUES ('schema', '1')");
        string before = SnapshotDirectory(root);
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect(root);

        // Assert
        Assert.Equal(FleetInspectionStatus.Empty, inspection.Status);
        Assert.NotNull(inspection.Session);
        Assert.True(inspection.Session.IsEmpty);
        Assert.Equal(0, inspection.Session.TaskCount);
        Assert.Equal(before, SnapshotDirectory(root));
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsReadOnlyForAnEmptyBoardInANonWritableFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        string root = NewTempDirectory();
        var store = new SqliteBoardStore(root, create: true);
        store.EnsureCreated();
        ExecuteSql(root, "INSERT INTO meta (key, value) VALUES ('schema', '1')");
        string boardPath = FleetRoot.BoardPath(root);
        File.SetUnixFileMode(boardPath, UnixFileMode.UserRead);
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());
        try
        {
            // Act
            FleetInspection inspection = inspector.Inspect(root);

            // Assert
            Assert.Equal(FleetInspectionStatus.ReadOnly, inspection.Status);
            Assert.NotNull(inspection.Session);
            Assert.True(inspection.Session.IsEmpty);
            Assert.True(inspection.Session.IsReadOnly);
            Assert.Equal(0, inspection.Session.TaskCount);
        }
        finally
        {
            File.SetUnixFileMode(boardPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsMissingForANonexistentRootWithFolderMissingDetail()
    {
        // Arrange
        string root = Path.Combine(Path.GetTempPath(), "fleet-missing-" + Guid.NewGuid().ToString("N"));
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect(root);

        // Assert
        Assert.Equal(FleetInspectionStatus.Missing, inspection.Status);
        Assert.True(inspection.FolderMissing);
        Assert.Equal("The folder is no longer at that location.", inspection.Detail);
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsMissingForAnEmptyFolderWithoutBoardWithExistingFolderDetail()
    {
        // Arrange
        string root = NewTempDirectory();
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect(root);

        // Assert
        Assert.Equal(FleetInspectionStatus.Missing, inspection.Status);
        Assert.False(inspection.FolderMissing);
        Assert.Contains("doesn’t contain a Fleet board", inspection.Detail, StringComparison.Ordinal);
    }

    // Test kind: contract test.
    [Fact]
    public void PreferencesSaveWritesLastOpenedTimestamps()
    {
        // Arrange
        string directory = NewTempDirectory();
        string path = Path.Combine(directory, "board-prototype.json");
        var preferences = new JsonFleetPreferences(new SystemFleetFileSystem(), path);
        DateTimeOffset opened = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var expected = new FleetPreferences(
            "/workspace/alder",
            ["/workspace/alder", "/workspace/older"],
            new Dictionary<string, DateTimeOffset> { ["/workspace/alder"] = opened });

        // Act
        preferences.Save(expected);

        // Assert
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(
            opened,
            document.RootElement.GetProperty("lastOpenedAt").GetProperty("/workspace/alder").GetDateTimeOffset());
    }

    // Test kind: contract test.
    [Fact]
    public void PreferencesSaveRoundTripsLastOpenedTimestamps()
    {
        // Arrange
        string directory = NewTempDirectory();
        string path = Path.Combine(directory, "board-prototype.json");
        var preferences = new JsonFleetPreferences(new SystemFleetFileSystem(), path);
        DateTimeOffset opened = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var expected = new FleetPreferences(
            "/workspace/alder",
            ["/workspace/alder", "/workspace/older"],
            new Dictionary<string, DateTimeOffset> { ["/workspace/alder"] = opened });
        preferences.Save(expected);

        // Act
        FleetPreferencesLoad loaded = preferences.Load();

        // Assert
        Assert.Equal(opened, loaded.Preferences.LastOpenedAt!["/workspace/alder"]);
        Assert.Single(loaded.Preferences.LastOpenedAt!);
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsOutdatedForANewerSchemaAndLeavesTheBoardUnchanged()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        ExecuteSql(temp.Root, "UPDATE meta SET value = '2' WHERE key = 'schema'");
        string before = temp.DirectorySnapshot();
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect(temp.Root);

        // Assert
        Assert.Equal(FleetInspectionStatus.Outdated, inspection.Status);
        Assert.Contains("newer", inspection.Detail, StringComparison.Ordinal);
        Assert.Equal(before, temp.DirectorySnapshot());
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsNeedsUpgradeForOlderAttachmentsSchemaAndLeavesTheBoardUnchanged()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        ExecuteSql(temp.Root, "DROP TABLE attachments");
        string before = temp.DirectorySnapshot();
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect(temp.Root);

        // Assert
        Assert.Equal(FleetInspectionStatus.NeedsUpgrade, inspection.Status);
        Assert.Contains("upgrade", inspection.Detail, StringComparison.Ordinal);
        Assert.Equal(before, temp.DirectorySnapshot());
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsNeedsUpgradeForOlderSchemaVersionAndLeavesTheBoardUnchanged()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        ExecuteSql(temp.Root, "UPDATE meta SET value = '0' WHERE key = 'schema'");
        string before = temp.DirectorySnapshot();
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect(temp.Root);

        // Assert
        Assert.Equal(FleetInspectionStatus.NeedsUpgrade, inspection.Status);
        Assert.Contains("older", inspection.Detail, StringComparison.Ordinal);
        Assert.Contains("upgrade", inspection.Detail, StringComparison.Ordinal);
        Assert.Equal(before, temp.DirectorySnapshot());
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsNeedsUpgradeForMissingTaskTagsColumnAndLeavesTheBoardUnchanged()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        ExecuteSql(temp.Root, "ALTER TABLE tasks DROP COLUMN tags_json");
        string before = temp.DirectorySnapshot();
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect(temp.Root);

        // Assert
        Assert.Equal(FleetInspectionStatus.NeedsUpgrade, inspection.Status);
        Assert.Contains("upgrade", inspection.Detail, StringComparison.Ordinal);
        Assert.Equal(before, temp.DirectorySnapshot());
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsCorruptForANonSqliteBoardFileAndLeavesItUnchanged()
    {
        // Arrange
        string root = NewTempDirectory();
        string boardPath = FleetRoot.BoardPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(boardPath)!);
        File.WriteAllText(boardPath, "this is not sqlite");
        string before = SnapshotDirectory(root);
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect(root);

        // Assert
        Assert.Equal(FleetInspectionStatus.Corrupt, inspection.Status);
        Assert.Contains("SQLite", inspection.Detail, StringComparison.Ordinal);
        Assert.Equal(before, SnapshotDirectory(root));
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsUnreadableWhenTheBoardFileCannotBeOpened()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        string boardPath = FleetRoot.BoardPath(temp.Root);
        File.SetUnixFileMode(boardPath, UnixFileMode.None);
        try
        {
            var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

            // Act
            FleetInspection inspection = inspector.Inspect(temp.Root);

            // Assert
            Assert.Equal(FleetInspectionStatus.Unreadable, inspection.Status);
            Assert.Equal(temp.Root, inspection.Root);
            Assert.Equal(Path.GetFileName(temp.Root), inspection.Name);
            Assert.NotNull(inspection.Detail);
        }
        finally
        {
            File.SetUnixFileMode(boardPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsMissingForANonexistentRootWithoutCreatingIt()
    {
        // Arrange
        string root = Path.Combine(Path.GetTempPath(), "fleet-missing-" + Guid.NewGuid().ToString("N"));
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect(root);

        // Assert
        Assert.Equal(FleetInspectionStatus.Missing, inspection.Status);
        Assert.Equal(Path.GetFullPath(root), inspection.Root);
        Assert.Equal(Path.GetFileName(root), inspection.Name);
        Assert.False(Directory.Exists(root));
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsMissingForAnEmptyFleetDirectoryWithoutWriting()
    {
        // Arrange
        string root = NewTempDirectory();
        Directory.CreateDirectory(Path.Combine(root, ".fleet"));
        string before = SnapshotDirectory(root);
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect(root);

        // Assert
        Assert.Equal(FleetInspectionStatus.Missing, inspection.Status);
        Assert.Equal(Path.GetFileName(root), inspection.Name);
        Assert.Equal(before, SnapshotDirectory(root));
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsUnreadableWithRootAndNameWhenTheWorkspaceDirectoryDeniesAccess()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        File.SetUnixFileMode(temp.Root, UnixFileMode.None);
        try
        {
            var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

            // Act
            FleetInspection inspection = inspector.Inspect(temp.Root);

            // Assert
            Assert.Equal(FleetInspectionStatus.Unreadable, inspection.Status);
            Assert.Equal(temp.Root, inspection.Root);
            Assert.Equal(Path.GetFileName(temp.Root), inspection.Name);
            Assert.NotNull(inspection.Detail);
        }
        finally
        {
            File.SetUnixFileMode(
                temp.Root,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsUnreadableWithRootAndNameWhenTheFleetDirectoryDeniesAccess()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        string fleetDirectory = Path.Combine(temp.Root, ".fleet");
        File.SetUnixFileMode(fleetDirectory, UnixFileMode.None);
        try
        {
            var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

            // Act
            FleetInspection inspection = inspector.Inspect(temp.Root);

            // Assert
            Assert.Equal(FleetInspectionStatus.Unreadable, inspection.Status);
            Assert.Equal(temp.Root, inspection.Root);
            Assert.Equal(Path.GetFileName(temp.Root), inspection.Name);
            Assert.NotNull(inspection.Detail);
        }
        finally
        {
            File.SetUnixFileMode(
                fleetDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsUnreadableWhenTheBoardCannotBeReadAfterSchemaInspection()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        ExecuteSql(temp.Root, "DROP TABLE deps");
        string before = temp.DirectorySnapshot();
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect(temp.Root);

        // Assert
        Assert.Equal(FleetInspectionStatus.Unreadable, inspection.Status);
        Assert.Equal(temp.Root, inspection.Root);
        Assert.Equal(Path.GetFileName(temp.Root), inspection.Name);
        Assert.NotNull(inspection.Detail);
        Assert.Equal(before, temp.DirectorySnapshot());
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsUnreadableForAnInvalidPath()
    {
        // Arrange
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect("\0invalid");

        // Assert
        Assert.Equal(FleetInspectionStatus.Unreadable, inspection.Status);
        Assert.Equal("Folder", inspection.Name);
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorMarksAReadOnlyBoardFileAsReadOnlyWithoutWriting()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        string boardPath = FleetRoot.BoardPath(temp.Root);
        File.SetUnixFileMode(boardPath, UnixFileMode.UserRead);
        try
        {
            var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

            // Act
            FleetInspection inspection = inspector.Inspect(temp.Root);

            // Assert
            Assert.Equal(FleetInspectionStatus.ReadOnly, inspection.Status);
            Assert.True(inspection.Session!.IsReadOnly);
        }
        finally
        {
            File.SetUnixFileMode(boardPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorMarksAFolderWithoutWritePermissionAsReadOnly()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        File.SetUnixFileMode(temp.Root, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

            // Act
            FleetInspection inspection = inspector.Inspect(temp.Root);

            // Assert
            Assert.Equal(FleetInspectionStatus.ReadOnly, inspection.Status);
        }
        finally
        {
            File.SetUnixFileMode(temp.Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // Test kind: contract test.
    [Fact]
    public void ImportServicePreviewsARealArchiveThroughTheOwnedPort()
    {
        // Arrange
        using var source = new TestBoardRoot();
        string archive = ExportArchive(source);
        ImportComposition composition = CreateImportComposition(new SystemFleetFileSystem());

        // Act
        FleetImportPreview preview = composition.Service.Preview(archive);

        // Assert
        Assert.Equal(Path.GetFileName(archive), preview.ArchiveName);
        Assert.Equal(FleetBackupFormat.Schema, preview.Schema);
        Assert.Equal(FleetBackupFormat.Format, preview.Format);
        Assert.True(preview.IncludesConfig);
        Assert.Equal(preview.Entries.Count, preview.EntryCount);
        Assert.Contains(FleetBackupFormat.ConfigWarning, preview.Warnings);
    }

    // Test kind: contract test.
    [Fact]
    public void ImportServiceImportsIntoAnEmptyDestinationThroughTheOwnedPort()
    {
        // Arrange
        using var source = new TestBoardRoot();
        string archive = ExportArchive(source);
        string destination = NewTempDirectory();
        ImportComposition composition = CreateImportComposition(new SystemFleetFileSystem());

        // Act
        ImportFleetResult result = composition.Service.Import(archive, destination);

        // Assert
        Assert.Equal(archive, result.Archive);
        Assert.True(File.Exists(FleetRoot.BoardPath(destination)));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(destination)));
        Assert.Equal(10, new SqliteFleetInspector(new SystemFleetFileSystem()).Inspect(destination).Session!.TaskCount);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("new")]
    [InlineData("empty")]
    [InlineData("blocked")]
    [InlineData("invalid")]
    public void ImportServiceCheckDestinationReportsStatusWithoutWriting(string kind)
    {
        // Arrange
        string root = NewTempDirectory();
        string newRoot = Path.Combine(root, "new-folder");
        string emptyRoot = Path.Combine(root, "empty-folder");
        Directory.CreateDirectory(emptyRoot);
        string blockedRoot = Path.Combine(root, "blocked-folder");
        Directory.CreateDirectory(blockedRoot);
        File.WriteAllText(Path.Combine(blockedRoot, "existing.txt"), "keep");
        string filePath = Path.Combine(root, "not-a-folder");
        File.WriteAllText(filePath, "file");
        ImportComposition composition = CreateImportComposition(new SystemFleetFileSystem());
        string before = SnapshotDirectory(root);
        string target = kind switch
        {
            "new" => newRoot,
            "empty" => emptyRoot,
            "blocked" => blockedRoot,
            _ => filePath,
        };

        // Act
        FleetDestinationCheck check = composition.Service.CheckDestination(target);

        // Assert
        FleetDestinationStatus expected = kind switch
        {
            "new" => FleetDestinationStatus.New,
            "empty" => FleetDestinationStatus.Empty,
            "blocked" => FleetDestinationStatus.Blocked,
            _ => FleetDestinationStatus.Invalid,
        };
        Assert.Equal(expected, check.Status);
        Assert.False(Directory.Exists(newRoot));
        Assert.Equal(before, SnapshotDirectory(root));
    }

    // Test kind: contract test.
    [Fact]
    public void ImportServiceCheckDestinationBlocksWhenTheOwnedTargetIsAlreadyNonEmpty()
    {
        // Arrange
        string root = NewTempDirectory();
        var target = new RecordingImportTarget(new BackupImportTargetState { DurableStateExists = true });
        ImportComposition composition = CreateImportComposition(new SystemFleetFileSystem());
        var service = new FleetImportService(
            new SystemFleetFileSystem(),
            composition.Verify,
            composition.Import,
            target);

        // Act
        FleetDestinationCheck check = service.CheckDestination(root);

        // Assert
        Assert.Equal(FleetDestinationStatus.Blocked, check.Status);
        Assert.Contains("not empty", check.Detail, StringComparison.Ordinal);
        Assert.Equal(1, target.InspectCalls);
        Assert.Equal(0, target.ApplyCalls);
    }

    // Test kind: contract test.
    [Fact]
    public void ImportServiceRejectsNonEmptyDestinationWithoutTouchingItsFilesOrStaging()
    {
        // Arrange
        using var source = new TestBoardRoot();
        string archive = ExportArchive(source);
        string destination = NewTempDirectory();
        string marker = Path.Combine(destination, "keep.txt");
        File.WriteAllText(marker, "original");
        string before = SnapshotDirectory(destination);
        ImportComposition composition = CreateImportComposition(new SystemFleetFileSystem());

        // Act
        Exception? error = Record.Exception(() => composition.Service.Import(archive, destination));

        // Assert
        FleetException exception = Assert.IsType<FleetException>(error);
        Assert.Equal("target_not_empty", exception.Code);
        Assert.Equal(before, SnapshotDirectory(destination));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(destination)));
    }

    // Test kind: contract test.
    [Fact]
    public void ImportServicePreviewRejectsAnInvalidArchive()
    {
        // Arrange
        string archive = Path.Combine(NewTempDirectory(), "bad.zip");
        File.WriteAllText(archive, "not a zip archive");
        ImportComposition composition = CreateImportComposition(new SystemFleetFileSystem());

        // Act
        Exception? error = Record.Exception(() => composition.Service.Preview(archive));

        // Assert
        FleetException exception = Assert.IsType<FleetException>(error);
        Assert.Equal("backup_read_failed", exception.Code);
    }

    // Test kind: contract test.
    [Fact]
    public void ImportServiceRejectsAnInvalidArchiveAndLeavesAnEmptyDestinationUntouched()
    {
        // Arrange
        string archive = Path.Combine(NewTempDirectory(), "bad.zip");
        File.WriteAllText(archive, "not a zip archive");
        string destination = NewTempDirectory();
        string before = SnapshotDirectory(destination);
        ImportComposition composition = CreateImportComposition(new SystemFleetFileSystem());

        // Act
        Exception? error = Record.Exception(() => composition.Service.Import(archive, destination));

        // Assert
        FleetException exception = Assert.IsType<FleetException>(error);
        Assert.Equal("backup_read_failed", exception.Code);
        Assert.Equal(before, SnapshotDirectory(destination));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(destination)));
    }

    // Test kind: contract test.
    [Fact]
    public void ImportServiceLockContentionLeavesTheDestinationUntouched()
    {
        // Arrange
        using var source = new TestBoardRoot();
        string archive = ExportArchive(source);
        string destination = NewTempDirectory();
        string before = SnapshotDirectory(destination);
        var files = new SystemFleetFileSystem();
        ImportComposition composition = CreateImportComposition(files);
        using IDisposable held = composition.Locks.Acquire(destination);

        // Act
        Exception? error = Record.Exception(() => composition.Service.Import(archive, destination));

        // Assert
        FleetException exception = Assert.IsType<FleetException>(error);
        Assert.Equal("backup_locked", exception.Code);
        Assert.Equal(before, SnapshotDirectory(destination));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(destination)));
    }

    // Test kind: contract test.
    [Fact]
    public void ImportServiceMidApplyFailureRollsBackEveryCreatedFileAndCleansStaging()
    {
        // Arrange
        using var source = new TestBoardRoot();
        string archive = ExportArchive(source);
        string destination = NewTempDirectory();
        string before = SnapshotDirectory(destination);
        var files = new ForwardingFileSystem();
        int moveCalls = 0;
        files.BeforeMoveWithoutOverwrite = (_, _) =>
        {
            moveCalls++;
            return moveCalls == 2 ? new UnauthorizedAccessException("second move failed") : null;
        };
        ImportComposition composition = CreateImportComposition(files);

        // Act
        Exception? error = Record.Exception(() => composition.Service.Import(archive, destination));

        // Assert
        FleetException exception = Assert.IsType<FleetException>(error);
        Assert.Equal("backup_import_failed", exception.Code);
        Assert.Equal(before, SnapshotDirectory(destination));
        Assert.Empty(Directory.GetFileSystemEntries(destination));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(destination)));
    }

    // Test kind: contract test.
    [Fact]
    public void BackupImportRejectsAWhitespaceArchiveBeforeCallingTheHandler()
    {
        // Arrange
        ImportComposition composition = CreateImportComposition(new SystemFleetFileSystem());
        string destination = NewTempDirectory();
        string before = SnapshotDirectory(destination);

        // Act
        Exception? error = Record.Exception(() => composition.Service.Import("   ", destination));

        // Assert
        FleetException exception = Assert.IsType<FleetException>(error);
        Assert.Equal("invalid_params", exception.Code);
        Assert.Equal(before, SnapshotDirectory(destination));
    }

    // Test kind: contract test.
    [Fact]
    public void FleetOpenCompositionWiresTheOwnedServicesWithoutWritingAnywhere()
    {
        // Arrange
        // The composition root supplies the default application-owned adapters.

        // Act
        FleetOpenServices services = FleetOpenComposition.CreateServices();

        // Assert
        Assert.NotNull(services.Preferences);
        Assert.NotNull(services.Inspector);
        Assert.NotNull(services.Import);
        Assert.EndsWith(Path.Combine("Fleet", "board-prototype.json"), services.Preferences.Location, StringComparison.Ordinal);
    }

    // Test kind: contract test.
    [Fact]
    public void ReadOnlyCompositionOpensTheFixtureWithoutChangingBytesAndRejectsNull()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        string before = temp.DirectorySnapshot();

        // Act
        BoardReadComposition composition = BoardReadComposition.CreateReadOnly(temp.Root);

        // Assert
        Assert.NotNull(composition.Client);
        Assert.Equal(10, composition.Client.LoadInitial().Columns.Sum(column => column.Count));
        Assert.Equal(before, temp.DirectorySnapshot());
        Assert.Throws<ArgumentNullException>(() => BoardReadComposition.CreateReadOnly(null!));
        Assert.NotNull(BoardReadComposition.Create(temp.Root));
    }

    private static string ExportArchive(TestBoardRoot source)
    {
        source.SeedWithFixture();
        File.WriteAllText(
            Path.Combine(source.Root, FleetRoot.FleetDir, FleetRoot.ConfigName),
            "{}");
        string archive = source.Root + ".zip";
        if (File.Exists(archive))
        {
            File.Delete(archive);
        }

        _ = FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = source.Root, IncludeConfig = true },
            new ExportFleetHandler(
                new FleetBackupSource(),
                new SqliteBoardSnapshotPort(),
                new SqliteBackupAttachmentReader()),
            new ZipBackupArchive());
        return archive;
    }

    private static ImportComposition CreateImportComposition(IFleetFileSystem files)
    {
        var reader = new ZipBackupArchiveReader(files);
        var validator = new BackupArchiveValidator();
        var staged = new SqliteBackupStagedBoardValidator(files);
        var locks = new FileBackupLock(files);
        var journal = new FileBackupRestoreJournalStore(files);
        var pool = new SqliteBoardConnectionPool();
        var replace = new SqliteBoardReplaceTarget(
            files,
            journal,
            staged,
            pool,
            new SqliteBackupStagedBoardMigrator());
        var target = new SqliteBoardImportTarget(files, replace);
        var importHandler = new ImportFleetHandler(reader, validator, staged, target, locks);
        var verify = new VerifyFleetHandler(reader, validator);
        var service = new FleetImportService(files, verify, importHandler, target);
        return new ImportComposition(service, verify, importHandler, locks);
    }

    private static void ExecuteSql(string root, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = FleetRoot.BoardPath(root),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        _ = command.ExecuteNonQuery();
    }

    // Test kind: contract test.
    [Fact]
    public void PreferencesLoadSkipsBlankTimestampKeysWithoutWarning()
    {
        // Arrange
        string directory = NewTempDirectory();
        string path = Path.Combine(directory, "board-prototype.json");
        File.WriteAllText(
            path,
            "{\"lastOpenedRoot\": \"/workspace/alder\", \"recentRoots\": [\"/workspace/alder\"], \"lastOpenedAt\": {\"\": \"2026-12-31T10:00:00+00:00\", \" /workspace/alder \": \"2026-12-31T11:00:00+00:00\"}}");
        var preferences = new JsonFleetPreferences(new SystemFleetFileSystem(), path);

        // Act
        FleetPreferencesLoad loaded = preferences.Load();

        // Assert
        Assert.Null(loaded.Warning);
        Assert.Equal(
            new DateTimeOffset(2026, 12, 31, 11, 0, 0, TimeSpan.Zero),
            Assert.Single(loaded.Preferences.LastOpenedAt!).Value);
    }

    // Test kind: contract test.
    [Fact]
    public void PreferencesLoadWithEmptyTimestampMapReturnsNoTimestamps()
    {
        // Arrange
        string directory = NewTempDirectory();
        string path = Path.Combine(directory, "board-prototype.json");
        File.WriteAllText(
            path,
            "{\"lastOpenedRoot\": \"/workspace/alder\", \"recentRoots\": [\"/workspace/alder\"], \"lastOpenedAt\": {}}");
        var preferences = new JsonFleetPreferences(new SystemFleetFileSystem(), path);

        // Act
        FleetPreferencesLoad loaded = preferences.Load();

        // Assert
        Assert.Null(loaded.Warning);
        Assert.Null(loaded.Preferences.LastOpenedAt);
    }

    private static string NewTempDirectory()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "board-prototype-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string SnapshotDirectory(string root)
    {
        var builder = new StringBuilder();
        foreach (string path in Directory
                     .EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .Where(path => !path.EndsWith("-shm", StringComparison.Ordinal))
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            builder.Append(relative).Append(':')
                .Append(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))))
                .Append('\n');
        }

        return builder.ToString();
    }

    private sealed class UnusedPicker : IFleetPicker
    {
        public Task<FleetPickResult> PickFolderAsync(string? startingDirectory) =>
            throw new NotSupportedException();

        public Task<FleetPickResult> PickArchiveAsync(string? startingDirectory) =>
            throw new NotSupportedException();
    }

    private sealed class UnusedImport : IFleetImport
    {
        public FleetImportPreview Preview(string archive) =>
            throw new NotSupportedException();

        public FleetDestinationCheck CheckDestination(string destinationRoot) =>
            throw new NotSupportedException();

        public ImportFleetResult Import(string archive, string destinationRoot) =>
            throw new NotSupportedException();
    }

    private sealed record ImportComposition(
        FleetImportService Service,
        VerifyFleetHandler Verify,
        ImportFleetHandler Import,
        FileBackupLock Locks);

    private sealed class RecordingImportTarget(BackupImportTargetState state) : IBoardImportTarget
    {
        public int InspectCalls { get; private set; }

        public int ApplyCalls { get; private set; }

        public BackupImportTargetState Inspect(string root)
        {
            InspectCalls++;
            return state;
        }

        public void Apply(string root, string stagingRoot, BackupImportPlan plan) => ApplyCalls++;
    }

    private sealed class ForwardingFileSystem : IFleetFileSystem
    {
        private readonly SystemFleetFileSystem _inner = new();

        public Func<string, string, Exception?>? BeforeMove { get; set; }

        public Func<string, string, Exception?>? BeforeMoveWithoutOverwrite { get; set; }

        public Exception? DeleteFailure { get; set; }

        public Exception? EntriesFailure { get; set; }

        public List<string> TempWrites { get; } = [];

        public List<string> Deleted { get; } = [];

        public bool FileExists(string path) => _inner.FileExists(path);

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public string ReadAllText(string path) => _inner.ReadAllText(path);

        public string ReadAllText(string path, Encoding encoding) => _inner.ReadAllText(path, encoding);

        public long GetFileLength(string path) => _inner.GetFileLength(path);

        public void WriteAllText(string path, string contents)
        {
            if (path.Contains(".tmp-", StringComparison.Ordinal))
            {
                TempWrites.Add(path);
            }

            _inner.WriteAllText(path, contents);
        }

        public void WriteAllText(string path, string contents, Encoding encoding) =>
            _inner.WriteAllText(path, contents, encoding);

        public void AppendAllText(string path, string contents, Encoding encoding) =>
            _inner.AppendAllText(path, contents, encoding);

        public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(path);

        public void WriteAllBytes(string path, byte[] content)
        {
            TempWrites.Add(path);
            _inner.WriteAllBytes(path, content);
        }

        public void Move(string source, string destination)
        {
            Exception? failure = BeforeMove?.Invoke(source, destination);
            if (failure is not null)
            {
                throw failure;
            }

            _inner.Move(source, destination);
        }

        public void MoveWithoutOverwrite(string source, string destination)
        {
            Exception? failure = BeforeMoveWithoutOverwrite?.Invoke(source, destination);
            if (failure is not null)
            {
                throw failure;
            }

            _inner.MoveWithoutOverwrite(source, destination);
        }

        public void MoveDirectory(string source, string destination) =>
            _inner.MoveDirectory(source, destination);

        public void DeleteFile(string path)
        {
            Deleted.Add(path);
            if (DeleteFailure is not null)
            {
                throw DeleteFailure;
            }

            _inner.DeleteFile(path);
        }

        public void DeleteDirectory(string path, bool recursive) =>
            _inner.DeleteDirectory(path, recursive);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public string NewTemporaryPath(string prefix, string extension) =>
            _inner.NewTemporaryPath(prefix, extension);

        public IReadOnlyList<string> GetFileSystemEntries(string path)
        {
            if (EntriesFailure is not null)
            {
                throw EntriesFailure;
            }

            return _inner.GetFileSystemEntries(path);
        }

        public void CreatePrivateDirectory(string path) => _inner.CreatePrivateDirectory(path);

        public Stream OpenExclusive(string path) => _inner.OpenExclusive(path);

        public int ProcessId => _inner.ProcessId;

        public string NewLine => _inner.NewLine;

        public string HomeDirectory => _inner.HomeDirectory;
    }
    // Test kind: contract test.
    [Fact]
    public void PreferencesLoadOfMissingFileInExistingDirectoryReturnsEmptyWithoutWarning()
    {
        // Arrange
        string directory = NewTempDirectory();
        string path = Path.Combine(directory, "board-prototype.json");
        var preferences = new JsonFleetPreferences(new SystemFleetFileSystem(), path);

        // Act
        FleetPreferencesLoad loaded = preferences.Load();

        // Assert
        Assert.Equal(FleetPreferences.Empty, loaded.Preferences);
        Assert.Null(loaded.Warning);
    }

    // Test kind: contract test.
    [Fact]
    public void PreferencesLoadWithNullLastOpenedRootAndMissingRecentsReturnsEmpty()
    {
        // Arrange
        string directory = NewTempDirectory();
        string path = Path.Combine(directory, "board-prototype.json");
        File.WriteAllText(path, "{\"lastOpenedRoot\": null}");
        var preferences = new JsonFleetPreferences(new SystemFleetFileSystem(), path);

        // Act
        FleetPreferencesLoad loaded = preferences.Load();

        // Assert
        Assert.Null(loaded.Preferences.LastOpenedRoot);
        Assert.Empty(loaded.Preferences.RecentRoots);
        Assert.Null(loaded.Warning);
    }

    // Test kind: contract test.
    [Fact]
    public void PreferencesLoadSkipsNullRecentRootEntriesWithoutWarning()
    {
        // Arrange
        string directory = NewTempDirectory();
        string path = Path.Combine(directory, "board-prototype.json");
        File.WriteAllText(
            path,
            "{\"lastOpenedRoot\": null, \"recentRoots\": [\"/workspace/alder\", null, \"  \", \"/workspace/older\", null]}");
        var preferences = new JsonFleetPreferences(new SystemFleetFileSystem(), path);

        // Act
        FleetPreferencesLoad loaded = preferences.Load();

        // Assert
        Assert.Null(loaded.Preferences.LastOpenedRoot);
        Assert.Equal(["/workspace/alder", "/workspace/older"], loaded.Preferences.RecentRoots);
        Assert.Null(loaded.Warning);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData(
        "0",
        "needs a schema upgrade before it can open",
        "Board schema 0 is older than this app (schema 1); open it with the Fleet CLI to upgrade.",
        "Choose another folder. No schema upgrade was attempted.")]
    [InlineData(
        "2",
        "needs a newer Fleet version before it can open",
        "Board schema 2 is newer than this app (schema 1).",
        "Choose another folder or update Fleet. No schema upgrade was attempted.")]
    public void WorkflowFormatsRealInspectorSchemaOutputWithoutDuplication(
        string schema,
        string headline,
        string detail,
        string suffix)
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        ExecuteSql(temp.Root, "UPDATE meta SET value = '" + schema + "' WHERE key = 'schema'");
        string preferencesPath = Path.Combine(NewTempDirectory(), "board-prototype.json");
        File.WriteAllText(
            preferencesPath,
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["lastOpenedRoot"] = temp.Root }));
        var preferences = new JsonFleetPreferences(new SystemFleetFileSystem(), preferencesPath);
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());
        var workflow = new FleetOpenWorkflow(
            new UnusedPicker(),
            preferences,
            inspector,
            new UnusedImport());
        workflow.Start();
        FleetInspection inspection = inspector.Inspect(temp.Root);

        // Act
        FleetOpenView view = workflow.CompleteOpen(inspection);

        // Assert
        Assert.Equal(FleetOpenPage.FolderValidation, view.Page);
        string expectedNotice = "“" + inspection.Name + "” " + headline + ". " + detail + " " + suffix;
        string noticeText = view.Notices.Single().Text;
        Assert.Equal(expectedNotice, noticeText);
        Assert.Equal(detail + " No upgrade attempted.", view.Summary.Single(row => row.Label == "Schema").Value);
        Assert.DoesNotContain("uses Board schema", noticeText, StringComparison.Ordinal);
        Assert.DoesNotContain("..", noticeText, StringComparison.Ordinal);
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsNeedsUpgradeForMissingMetaTable()
    {
        // Arrange
        string root = NewTempDirectory();
        string boardPath = FleetRoot.BoardPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(boardPath)!);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = boardPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString()))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE tasks (id TEXT PRIMARY KEY)";
            command.ExecuteNonQuery();
        }

        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection missingMeta = inspector.Inspect(root);

        // Assert
        Assert.Equal(FleetInspectionStatus.NeedsUpgrade, missingMeta.Status);
        Assert.Contains("schema marker is missing", missingMeta.Detail, StringComparison.Ordinal);
    }

    // Test kind: contract test.
    [Fact]
    public void InspectorReportsNeedsUpgradeForInvalidSchemaMarker()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        ExecuteSql(temp.Root, "UPDATE meta SET value = 'not-a-number' WHERE key = 'schema'");
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection invalidSchema = inspector.Inspect(temp.Root);

        // Assert
        Assert.Equal(FleetInspectionStatus.NeedsUpgrade, invalidSchema.Status);
        Assert.Contains("schema marker is invalid", invalidSchema.Detail, StringComparison.Ordinal);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("   ", FleetInspectionStatus.Unreadable, "Folder")]
    [InlineData("/", FleetInspectionStatus.Missing, "/")]
    public void InspectorReportsUnreadableForWhitespaceAndRootPathKeepsRootName(
        string root,
        FleetInspectionStatus expectedStatus,
        string expectedName)
    {
        // Arrange
        var inspector = new SqliteFleetInspector(new SystemFleetFileSystem());

        // Act
        FleetInspection inspection = inspector.Inspect(root);

        // Assert
        Assert.Equal(expectedStatus, inspection.Status);
        Assert.Equal(expectedName, inspection.Name);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("   ")]
    [InlineData("\0bad")]
    public void ImportServiceCheckDestinationRejectsWhitespaceAndInvalidPaths(string destination)
    {
        // Arrange
        ImportComposition composition = CreateImportComposition(new SystemFleetFileSystem());

        // Act
        FleetDestinationCheck check = composition.Service.CheckDestination(destination);

        // Assert
        Assert.Equal(FleetDestinationStatus.Invalid, check.Status);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("   ", "invalid_params")]
    [InlineData("\0bad", "backup_import_failed")]
    public void ImportServiceImportRejectsWhitespaceAndInvalidDestinationPaths(string destination, string expectedCode)
    {
        // Arrange
        ImportComposition composition = CreateImportComposition(new SystemFleetFileSystem());

        // Act
        Exception? error = Record.Exception(() => composition.Service.Import("archive.zip", destination));

        // Assert
        FleetException exception = Assert.IsType<FleetException>(error);
        Assert.Equal(expectedCode, exception.Code);
    }

    // Test kind: contract test.
    [Fact]
    public void ImportServiceMapsDestinationInspectionIoFailureToInvalid()
    {
        // Arrange
        string destination = NewTempDirectory();
        var files = new ForwardingFileSystem { EntriesFailure = new IOException("directory listing denied") };
        ImportComposition composition = CreateImportComposition(files);

        // Act
        FleetDestinationCheck check = composition.Service.CheckDestination(destination);

        // Assert
        Assert.Equal(FleetDestinationStatus.Invalid, check.Status);
        Assert.Contains("directory listing denied", check.Detail, StringComparison.Ordinal);
    }

    // Test kind: contract test.
    [Fact]
    public void ImportServiceImportRejectsAFileDestinationAsUnusable()
    {
        // Arrange
        string root = NewTempDirectory();
        string filePath = Path.Combine(root, "not-a-folder");
        File.WriteAllText(filePath, "file");
        ImportComposition composition = CreateImportComposition(new SystemFleetFileSystem());

        // Act
        Exception? error = Record.Exception(() => composition.Service.Import("archive.zip", filePath));

        // Assert
        FleetException exception = Assert.IsType<FleetException>(error);
        Assert.Equal("backup_import_failed", exception.Code);
        Assert.Contains("not a usable folder", exception.Message, StringComparison.Ordinal);
    }


}
