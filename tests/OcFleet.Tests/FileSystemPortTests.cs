using System.Text;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Boundary tests for the filesystem port.
///
/// Contract tests exercise <see cref="SystemFleetFileSystem"/> against the real
/// local filesystem: the adapter's only job is to delegate File, Directory, and
/// FileStream semantics, so the real boundary is the behavior clients rely on.
/// Collaboration tests drive a store through <see cref="RecordingFileSystem"/>
/// and assert the port calls the store makes. The final guard pins the
/// file-backed stores that must not touch the filesystem directly.
/// </summary>
public sealed class FileSystemPortTests
{
    // Boundary kind (R-0003): contract test. The real local filesystem is the
    // third-party boundary this adapter wraps; the test asserts the existence
    // semantics every store relies on.
    [Fact]
    public void SystemFileSystemReportsExistingAndMissingPaths()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var file = Path.Combine(temp.Root, "present.txt");
        files.WriteAllText(file, "x");

        // Act
        var fileExists = files.FileExists(file);
        var missingFileExists = files.FileExists(Path.Combine(temp.Root, "absent.txt"));
        var directoryExists = files.DirectoryExists(temp.Root);
        var missingDirectoryExists = files.DirectoryExists(Path.Combine(temp.Root, "absent"));

        // Assert
        Assert.True(fileExists);
        Assert.False(missingFileExists);
        Assert.True(directoryExists);
        Assert.False(missingDirectoryExists);
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemReadsAndWritesUtf8Text()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var path = Path.Combine(temp.Root, "state.json");

        // Act
        files.WriteAllText(path, "{\"name\":\"alpha\"}");
        var plain = files.ReadAllText(path);
        files.WriteAllText(path, "{\"name\":\"βήτα\"}", Encoding.UTF8);
        var encoded = files.ReadAllText(path, Encoding.UTF8);

        // Assert
        Assert.Equal("{\"name\":\"alpha\"}", plain);
        Assert.Equal("{\"name\":\"βήτα\"}", encoded);
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemAppendsEncodedText()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var path = Path.Combine(temp.Root, "events.jsonl");

        // Act
        files.WriteAllText(path, "first\n");
        files.AppendAllText(path, "second\n", new UTF8Encoding(false));

        // Assert
        Assert.Equal("first\nsecond\n", File.ReadAllText(path));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    // Move must replace an existing destination because every store writes its
    // temporary file over the live state file.
    [Fact]
    public void SystemFileSystemMovesOverAnExistingDestination()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var source = Path.Combine(temp.Root, "state.tmp");
        var destination = Path.Combine(temp.Root, "state.json");
        files.WriteAllText(source, "new");
        files.WriteAllText(destination, "old");

        // Act
        files.Move(source, destination);

        // Assert
        Assert.Equal("new", files.ReadAllText(destination));
        Assert.False(files.FileExists(source));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemDeletesFilesAndDirectories()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var file = Path.Combine(temp.Root, "lease.json");
        files.WriteAllText(file, "x");
        var directory = Path.Combine(temp.Root, "worktree");
        Directory.CreateDirectory(directory);
        files.WriteAllText(Path.Combine(directory, "nested.txt"), "x");

        // Act
        files.DeleteFile(file);
        files.DeleteFile(Path.Combine(temp.Root, "absent.txt"));
        files.DeleteDirectory(directory, recursive: true);

        // Assert
        Assert.False(files.FileExists(file));
        Assert.False(files.DirectoryExists(directory));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemCreatesNestedDirectories()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var nested = Path.Combine(temp.Root, "a", "b", "c");

        // Act
        files.CreateDirectory(nested);

        // Assert
        Assert.True(files.DirectoryExists(nested));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemCreatesPrivateDirectories()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var privateDirectory = Path.Combine(temp.Root, "private");

        // Act
        files.CreatePrivateDirectory(privateDirectory);

        // Assert
        Assert.True(files.DirectoryExists(privateDirectory));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(privateDirectory));
        }
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemWritesBytes()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var path = Path.Combine(temp.Root, "payload.bin");
        var bytes = new byte[] { 0, 1, 2, 255 };

        // Act
        files.WriteAllBytes(path, bytes);

        // Assert
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemReadsBytes()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var path = Path.Combine(temp.Root, "payload.bin");
        var bytes = new byte[] { 0, 1, 2, 255 };
        File.WriteAllBytes(path, bytes);

        // Act
        var read = files.ReadAllBytes(path);

        // Assert
        Assert.Equal(bytes, read);
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemMovesWithoutOverwrite()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var source = Path.Combine(temp.Root, "source.tmp");
        var destination = Path.Combine(temp.Root, "destination.json");
        files.WriteAllText(source, "new");

        // Act
        files.MoveWithoutOverwrite(source, destination);

        // Assert
        Assert.Equal("new", files.ReadAllText(destination));
        Assert.False(files.FileExists(source));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemRefusesToMoveOverAnExistingDestination()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var source = Path.Combine(temp.Root, "source.tmp");
        var destination = Path.Combine(temp.Root, "destination.json");
        files.WriteAllText(source, "new");
        files.WriteAllText(destination, "existing");

        // Act
        var error = Assert.Throws<IOException>(() => files.MoveWithoutOverwrite(source, destination));

        // Assert
        Assert.NotNull(error.Message);
        Assert.Equal("new", files.ReadAllText(source));
        Assert.Equal("existing", files.ReadAllText(destination));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemMovesDirectoriesWithoutOverwriting()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var source = Path.Combine(temp.Root, "staged-attachments");
        var destination = Path.Combine(temp.Root, "attachments");
        Directory.CreateDirectory(Path.Combine(source, "T-0001"));
        File.WriteAllText(Path.Combine(source, "T-0001", "A-1"), "attachment");
        Directory.CreateDirectory(Path.Combine(destination, "existing"));

        // Act
        var error = Assert.Throws<IOException>(() => files.MoveDirectory(source, destination));

        // Assert
        Assert.NotNull(error.Message);
        Assert.True(Directory.Exists(source));
        Assert.True(Directory.Exists(Path.Combine(destination, "existing")));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemMoveDirectoryRenamesTheTree()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var source = Path.Combine(temp.Root, "staged-attachments");
        var destination = Path.Combine(temp.Root, "attachments");
        Directory.CreateDirectory(Path.Combine(source, "T-0001"));
        File.WriteAllText(Path.Combine(source, "T-0001", "A-1"), "attachment");

        // Act
        files.MoveDirectory(source, destination);

        // Assert
        Assert.False(files.DirectoryExists(source));
        Assert.Equal("attachment", File.ReadAllText(Path.Combine(destination, "T-0001", "A-1")));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    // A directory swap that cannot rename atomically must fall back to copying
    // when the OS reports EXDEV.
    [Fact]
    public void SystemFileSystemMoveDirectoryFallsBackToCopyWhenRenameFailsAcrossVolumes()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem(
            static (_, _) => throw new IOException("cross-device link"));
        var source = Path.Combine(temp.Root, "staged-attachments");
        var destination = Path.Combine(temp.Root, "attachments");
        Directory.CreateDirectory(Path.Combine(source, "T-0001"));
        Directory.CreateDirectory(Path.Combine(source, "empty"));
        File.WriteAllText(Path.Combine(source, "root.txt"), "root");
        File.WriteAllText(Path.Combine(source, "T-0001", "A-1"), "attachment");

        // Act
        files.MoveDirectory(source, destination);

        // Assert
        Assert.False(files.DirectoryExists(source));
        Assert.Equal("root", File.ReadAllText(Path.Combine(destination, "root.txt")));
        Assert.Equal("attachment", File.ReadAllText(Path.Combine(destination, "T-0001", "A-1")));
        Assert.True(files.DirectoryExists(Path.Combine(destination, "empty")));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemMoveDirectoryRefusesAnExistingDestinationFile()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem(
            static (_, _) => throw new IOException("cross-device link"));
        var source = Path.Combine(temp.Root, "staged-attachments");
        var destination = Path.Combine(temp.Root, "attachments");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "A-1"), "attachment");
        File.WriteAllText(destination, "existing");

        // Act
        var error = Assert.Throws<IOException>(() => files.MoveDirectory(source, destination));

        // Assert
        Assert.NotNull(error.Message);
        Assert.Equal("attachment", File.ReadAllText(Path.Combine(source, "A-1")));
        Assert.Equal("existing", File.ReadAllText(destination));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemMoveDirectoryFallbackPreservesSourceWhenDestinationCannotBeCreated()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem(
            static (_, _) => throw new IOException("cross-device link"));
        var source = Path.Combine(temp.Root, "staged-attachments");
        var blocker = Path.Combine(temp.Root, "blocker");
        var destination = Path.Combine(blocker, "attachments");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "A-1"), "attachment");
        File.WriteAllText(blocker, "not a directory");

        // Act
        var error = Assert.ThrowsAny<IOException>(() => files.MoveDirectory(source, destination));

        // Assert
        Assert.NotNull(error.Message);
        Assert.Equal("attachment", File.ReadAllText(Path.Combine(source, "A-1")));
        Assert.False(files.DirectoryExists(destination));
        Assert.Equal("not a directory", File.ReadAllText(blocker));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemMoveDirectoryFallbackCleansAPartialDestination()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem(
            static (_, _) => throw new IOException("cross-device link"),
            beforeCopyFile: static (_, _) => throw new IOException("injected copy failure"));
        var source = Path.Combine(temp.Root, "staged-attachments");
        var destination = Path.Combine(temp.Root, "attachments");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "A-1"), "attachment");

        // Act
        var error = Assert.Throws<IOException>(() => files.MoveDirectory(source, destination));

        // Assert
        Assert.Equal("injected copy failure", error.Message);
        Assert.Equal("attachment", File.ReadAllText(Path.Combine(source, "A-1")));
        Assert.False(files.DirectoryExists(destination));
        Assert.DoesNotContain(
            Directory.EnumerateFileSystemEntries(temp.Root),
            entry => Path.GetFileName(entry).StartsWith("attachments.partial-", StringComparison.Ordinal));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemMoveDirectoryFallbackCleanupFailurePreservesTheCopyError()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem(
            static (_, _) => throw new IOException("cross-device link"),
            static _ => throw new InvalidOperationException("injected cleanup failure"),
            static (_, _) => throw new IOException("injected copy failure"));
        var source = Path.Combine(temp.Root, "staged-attachments");
        var destination = Path.Combine(temp.Root, "attachments");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "A-1"), "attachment");

        // Act
        var error = Assert.Throws<IOException>(() => files.MoveDirectory(source, destination));

        // Assert
        Assert.Equal("injected copy failure", error.Message);
        Assert.Equal("attachment", File.ReadAllText(Path.Combine(source, "A-1")));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemBuildsUniqueTemporaryPaths()
    {
        // Arrange
        var files = new SystemFleetFileSystem();

        // Act
        var path = files.NewTemporaryPath("oc-fleet-test-", ".sqlite3");

        // Assert
        Assert.StartsWith("oc-fleet-test-", Path.GetFileName(path), StringComparison.Ordinal);
        Assert.EndsWith(".sqlite3", path, StringComparison.Ordinal);
        Assert.False(files.FileExists(path));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemListsDirectoryEntries()
    {
        // Arrange
        using var temp = new TempDirectory();
        var directory = Path.Combine(temp.Root, "entries");
        var file = Path.Combine(directory, "file.txt");
        var nested = Path.Combine(directory, "nested");
        Directory.CreateDirectory(nested);
        File.WriteAllText(file, "x");
        var files = new SystemFleetFileSystem();

        // Act
        var entries = files.GetFileSystemEntries(directory);

        // Assert
        Assert.Equal(2, entries.Count);
        Assert.Contains(file, entries);
        Assert.Contains(nested, entries);
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    // Every store's lock depends on a second open of the same file failing.
    [Fact]
    public void SystemFileSystemOpensAnExclusiveLockFile()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var path = Path.Combine(temp.Root, "state.lock");

        // Act
        using var first = files.OpenExclusive(path);
        _ = Assert.Throws<IOException>(() => files.OpenExclusive(path));

        // Assert
        Assert.True(files.FileExists(path));
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemReportsTheLengthOfAFile()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new SystemFleetFileSystem();
        var path = Path.Combine(temp.Root, "state.json");
        files.WriteAllText(path, "abcd");

        // Act
        var length = files.GetFileLength(path);

        // Assert
        Assert.Equal(4, length);
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemExposesTheUserProfileDirectory()
    {
        // Arrange
        var files = new SystemFleetFileSystem();

        // Act
        var home = files.HomeDirectory;

        // Assert
        Assert.Equal(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            home);
    }

    // Boundary kind (R-0003): contract test at the real filesystem boundary.
    [Fact]
    public void SystemFileSystemExposesProcessIdentityAndNewLine()
    {
        // Arrange
        var files = new SystemFleetFileSystem();

        // Act
        var processId = files.ProcessId;
        var newLine = files.NewLine;

        // Assert
        Assert.Equal(Environment.ProcessId, processId);
        Assert.Equal(Environment.NewLine, newLine);
    }

    // Boundary kind (R-0003): collaboration test. The ticker is the store; the
    // recording port is the collaborator whose calls define the contract.
    [Fact]
    public void TickerClaimWritesThroughTheInjectedFileSystem()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new RecordingFileSystem();
        var ticker = new FleetTicker(temp.Root, TestClocks.Real(), files);
        var path = FleetRoot.TickerPath(temp.Root);
        var lockPath = FleetRoot.TickerLockPath(temp.Root);
        var temporary = $"{path}.{Environment.ProcessId}.tmp";

        // Act
        var claimed = ticker.Claim("worker", 4242);

        // Assert
        Assert.True(claimed);
        Assert.Contains($"lock:{lockPath}", files.Calls);
        Assert.Contains($"create-directory:{Path.GetDirectoryName(lockPath)!}", files.Calls);
        Assert.Contains($"create-directory:{Path.GetDirectoryName(path)!}", files.Calls);
        Assert.Contains($"write:{temporary}", files.Calls);
        Assert.Contains($"move:{temporary}->{path}", files.Calls);
    }

    // Boundary kind (R-0003): collaboration test between the loop and its port.
    [Fact]
    public void LoopPauseAndResumeWriteAndDeleteThroughTheInjectedFileSystem()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new RecordingFileSystem();
        var loop = new FleetLoop(temp.Root, TestClocks.Real(), TestBoards.Source(new SystemGitProbe()), files);

        // Act
        var paused = loop.Pause("deploy window");
        var resumed = loop.Resume();

        // Assert
        Assert.True(paused);
        Assert.True(resumed);
        Assert.Contains($"write:{FleetRoot.PausePath(temp.Root)}", files.Calls);
        Assert.Contains($"delete:{FleetRoot.PausePath(temp.Root)}", files.Calls);
    }

    // Boundary kind (R-0003): collaboration test between a board command read
    // and the two sibling stores it constructs with the same port.
    [Fact]
    public void BoardGetTaskReadsArchivesAndSyncLinksThroughTheSharedFileSystem()
    {
        // Arrange
        using var temp = new TempRepo();
        var files = new RecordingFileSystem();
        var processes = TestProcesses.Runner();
        var git = new SystemGitProbe();
        var deliveries = new FleetDeliveries(temp.Root, TestClocks.Real(), TestFiles.FileSystem);
        var board = new FleetBoard(
            temp.Root,
            new SqliteBoardStore(temp.Root),
            TestClocks.Real(),
            FleetConfig.Load(temp.Root, TestFiles.FileSystem),
            new FileSystemAttachmentStore(temp.Root),
            new SystemDeliveryProcess(processes, git),
            processes,
            new DeliveryQueryHandler(deliveries),
            new DeliveryStateCommandHandler(deliveries),
            git,
            files);
        var task = board.AddTask(new AddTaskRequest { Title = "port wiring" });

        // Act
        _ = board.GetTask(task.Id);

        // Assert
        Assert.Contains($"exists:{FleetRoot.ArchivesPath(temp.Root)}", files.Calls);
        Assert.Contains($"exists:{FleetRoot.SyncLinksPath(temp.Root)}", files.Calls);
    }

    // Boundary kind (R-0003): collaboration test between the board integration
    // path and the filesystem port. The integration probe must be visible to the
    // injected port so a recording double can observe the worktree decision.
    [Fact]
    public void BoardIntegrationProbesTheWorktreeThroughTheInjectedFileSystem()
    {
        // Arrange
        using var temp = new TempRepo();
        var files = new RecordingFileSystem();
        var board = TestBoards.Open(temp.Root, files);
        var task = board.AddTask(new AddTaskRequest
        {
            Title = "integration port",
            Acceptance = "merged",
            Touches = ["README.md"],
            Ready = true,
        });
        var integration = Path.GetFullPath(
            Path.Combine(temp.Root, FleetConfig.Load(temp.Root, TestFiles.FileSystem).IntegrationDir));
        var gitDirectory = Path.Combine(integration, ".git");

        // Act
        _ = board.Integrate([task.Id], promote: false);

        // Assert
        Assert.Contains($"directory-exists:{gitDirectory}", files.Calls);
        Assert.Contains($"exists:{gitDirectory}", files.Calls);
        Assert.Contains($"directory-exists:{integration}", files.Calls);
        Assert.Contains($"exists:{integration}", files.Calls);
        Assert.Contains($"create-directory:{Path.GetDirectoryName(integration)!}", files.Calls);
    }

    // Boundary kind (R-0003): collaboration test between the config store and
    // the filesystem port. A save must create the directory and write through
    // the injected port instead of touching the disk directly.
    [Fact]
    public void ConfigSaveWritesThroughTheInjectedFileSystem()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new RecordingFileSystem();
        var config = new FleetConfig();
        var path = Path.Combine(temp.Root, FleetRoot.FleetDir, FleetRoot.ConfigName);

        // Act
        config.Save(temp.Root, files);

        // Assert
        Assert.Contains($"create-directory:{Path.GetDirectoryName(path)!}", files.Calls);
        Assert.Contains($"write:{path}", files.Calls);
        Assert.True(File.Exists(path));
    }

    // Boundary kind (R-0003): collaboration test between the config store and
    // the filesystem port for the read path.
    [Fact]
    public void ConfigLoadReadsThroughTheInjectedFileSystem()
    {
        // Arrange
        using var temp = new TempDirectory();
        new FleetConfig { ReviewModels = new ReviewModels { Primary = "primary" } }.Save(temp.Root, TestFiles.FileSystem);
        var files = new RecordingFileSystem();
        var path = Path.Combine(temp.Root, FleetRoot.FleetDir, FleetRoot.ConfigName);

        // Act
        var loaded = FleetConfig.Load(temp.Root, files);

        // Assert
        Assert.Equal("primary", loaded.ReviewModels.Primary);
        Assert.Contains($"exists:{path}", files.Calls);
        Assert.Contains($"read:{path}", files.Calls);
    }

    // Boundary kind (R-0003): collaboration test between the quota store and
    // the filesystem port. The cache write must flow through the injected port.
    [Fact]
    public void QuotaProbeReadsConfigAndWritesCacheThroughTheInjectedFileSystem()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new RecordingFileSystem();
        new FleetConfig
        {
            ReviewModels = new ReviewModels { Primary = "primary" },
            QuotaProbe = [],
        }.Save(temp.Root, TestFiles.FileSystem);
        var configPath = Path.Combine(temp.Root, FleetRoot.FleetDir, FleetRoot.ConfigName);
        var cachePath = Path.Combine(temp.Root, FleetRoot.FleetDir, "cache", "quota.json");

        // Act
        var plan = FleetQuota.Probe(
            temp.Root,
            TestClocks.Real(),
            TestProcesses.Runner(),
            files,
            refresh: true);

        // Assert
        Assert.Equal("no quota probe configured", plan.ProbeError);
        Assert.Contains($"exists:{configPath}", files.Calls);
        Assert.Contains($"create-directory:{Path.GetDirectoryName(cachePath)!}", files.Calls);
        Assert.Contains($"write:{cachePath}", files.Calls);
    }

    // Boundary kind (R-0003): collaboration test between the board probe and
    // the filesystem port. Existence and length must come from the port.
    [Fact]
    public void BoardProbeReadsThroughTheInjectedFileSystem()
    {
        // Arrange
        using var temp = new TempRepo();
        var files = new RecordingFileSystem();
        var path = FleetRoot.BoardPath(temp.Root);

        // Act
        var hasBoard = new SqliteBoardProbe(files).HasBoard(temp.Root);

        // Assert
        Assert.True(hasBoard);
        Assert.Contains($"exists:{path}", files.Calls);
        Assert.Contains($"length:{path}", files.Calls);
    }

    // Boundary kind (R-0003): collaboration test between the attachment store
    // and its narrow filesystem port for the atomic write path.
    [Fact]
    public void AttachmentWriteUsesTheInjectedFileSystem()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new RecordingAttachmentFileSystem();
        var store = new FileSystemAttachmentStore(temp.Root, files);
        var target = Path.Combine(store.Root, "T-0001", "A-one");

        // Act
        store.Write("T-0001", "A-one", "data"u8.ToArray());

        // Assert
        Assert.Contains(files.Calls, call => call.StartsWith("create-new:", StringComparison.Ordinal));
        Assert.Contains(
            files.Calls,
            call => call.StartsWith("move:", StringComparison.Ordinal)
                    && call.EndsWith($"->{target}", StringComparison.Ordinal));
    }

    // Boundary kind (R-0003): collaboration test between the attachment store
    // and its narrow filesystem port for the byte read path.
    [Fact]
    public void AttachmentReadUsesTheInjectedFileSystem()
    {
        // Arrange
        using var temp = new TempDirectory();
        var writer = new FileSystemAttachmentStore(temp.Root);
        writer.Write("T-0001", "A-one", "data"u8.ToArray());
        var files = new RecordingAttachmentFileSystem();
        var store = new FileSystemAttachmentStore(temp.Root, files);
        var target = Path.Combine(store.Root, "T-0001", "A-one");

        // Act
        var content = store.Read("T-0001", "A-one");

        // Assert
        Assert.Equal("data"u8.ToArray(), content);
        Assert.Contains($"length:{target}", files.Calls);
        Assert.Contains($"read-bytes:{target}", files.Calls);
    }

    // Boundary kind (R-0003): collaboration test between the delivery store and
    // its narrow filesystem port. The temporary file name must use the port's
    // process id rather than the ambient process.
    [Fact]
    public void DeliveryWriteUsesTheInjectedFileSystemProcessId()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new RecordingFileSystem();
        var store = new FleetDeliveries(temp.Root, TestClocks.Real(), files);

        // Act
        store.Save(new DeliveryRecord { TaskId = "T-0001", Branch = "fleet/T-0001" });

        // Assert
        Assert.Contains("process-id", files.Calls);
        Assert.Contains(
            files.Calls,
            call => call.EndsWith("->" + FleetRoot.DeliveriesPath(temp.Root), StringComparison.Ordinal));
    }

    // Boundary kind (R-0003): state-based unit test. It reads production source
    // as input and pins every board partial and file-backed store to the port.
    [Fact]
    public void FileBackedStoresDoNotTouchTheFileSystemDirectly()
    {
        // Arrange
        var stores = new[]
        {
            "BoardStore.cs",
            "FleetArchives.cs",
            "FleetAttachments.cs",
            "FleetCapacity.cs",
            "FleetConfig.cs",
            "FleetDeliveries.cs",
            "FleetInitializer.cs",
            "FleetLoop.cs",
            "FleetPostmortems.cs",
            "FleetQuota.cs",
            "FleetRuleReviews.cs",
            "FleetRules.cs",
            "FleetSyncStore.cs",
            "FleetTicker.cs",
        };
        var root = RepositoryRoot();
        var core = Path.Combine(root, "src", "OcFleet.Core");
        var files = Directory
            .GetFiles(core, "FleetBoard*.cs")
            .Concat(stores.Select(name => Path.Combine(core, name)))
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Act
        var violations = FileSystemViolations(
            files.Select(path => (Path.GetFileName(path), File.ReadLines(path))));

        // Assert
        Assert.All(files, path => Assert.True(File.Exists(path), path));
        Assert.Empty(violations);
    }

    // Boundary kind (R-0003): state-based unit test. It feeds fixture source
    // lines to the guard so a direct call is proven to fail, not only that the
    // current tree happens to be clean.
    [Fact]
    public void FileSystemGuardRejectsDirectFileAndDirectoryCallsInAFixture()
    {
        // Arrange
        (string FileName, IEnumerable<string> Lines)[] sources =
        [
            (
                FileName: "FleetQuota.cs",
                Lines: new[] { "var exists = File.Exists(path);", "Directory.CreateDirectory(path);" }),
        ];

        // Act
        var violations = FileSystemViolations(sources);

        // Assert
        Assert.Equal(["FleetQuota.cs:1", "FleetQuota.cs:2"], violations);
    }

    private static string[] FileSystemViolations(
        IEnumerable<(string FileName, IEnumerable<string> Lines)> sources) =>
        sources
            .SelectMany(source => source.Lines
                .Select((line, index) => (Line: line, Number: index + 1))
                .SelectMany(entry => FileSystemTokens
                    .SelectMany(token => Occurrences(entry.Line, token)
                        .Select(_ => $"{source.FileName}:{entry.Number}"))))
            .ToArray();

    private static readonly string[] FileSystemTokens =
    [
        "File.",
        "Directory.",
        "FileStream",
        "FileInfo",
        "DirectoryInfo",
        "Path.GetTempPath",
        "Environment.ProcessId",
        "Environment.NewLine",
        "Environment.GetFolderPath",
        "Environment.CurrentDirectory",
    ];

    private sealed class RecordingAttachmentFileSystem : IAttachmentFileSystem
    {
        private readonly SystemAttachmentFileSystem _inner = new();

        public List<string> Calls { get; } = [];

        public bool FileExists(string path)
        {
            Calls.Add($"exists:{path}");
            return _inner.FileExists(path);
        }

        public bool DirectoryExists(string path)
        {
            Calls.Add($"directory-exists:{path}");
            return _inner.DirectoryExists(path);
        }

        public long GetFileLength(string path)
        {
            Calls.Add($"length:{path}");
            return _inner.GetFileLength(path);
        }

        public byte[] ReadAllBytes(string path)
        {
            Calls.Add($"read-bytes:{path}");
            return _inner.ReadAllBytes(path);
        }

        public FileStream CreateNew(string path)
        {
            Calls.Add($"create-new:{path}");
            return _inner.CreateNew(path);
        }

        public void Move(string source, string destination)
        {
            Calls.Add($"move:{source}->{destination}");
            _inner.Move(source, destination);
        }

        public void DeleteFile(string path)
        {
            Calls.Add($"delete:{path}");
            _inner.DeleteFile(path);
        }

        public void CreateDirectory(string path)
        {
            Calls.Add($"create-directory:{path}");
            _inner.CreateDirectory(path);
        }

        public void DeleteDirectory(string path)
        {
            Calls.Add($"delete-directory:{path}");
            _inner.DeleteDirectory(path);
        }

        public IReadOnlyList<string> GetDirectories(string path)
        {
            Calls.Add($"directories:{path}");
            return _inner.GetDirectories(path);
        }

        public IReadOnlyList<string> GetFiles(string path)
        {
            Calls.Add($"files:{path}");
            return _inner.GetFiles(path);
        }

        public IReadOnlyList<string> GetFileSystemEntries(string path)
        {
            Calls.Add($"entries:{path}");
            return _inner.GetFileSystemEntries(path);
        }

        public bool IsFileSymbolicLink(string path)
        {
            Calls.Add($"file-link:{path}");
            return _inner.IsFileSymbolicLink(path);
        }

        public bool IsDirectorySymbolicLink(string path)
        {
            Calls.Add($"directory-link:{path}");
            return _inner.IsDirectorySymbolicLink(path);
        }

        public DateTime GetLastWriteTimeUtc(string path)
        {
            Calls.Add($"last-write:{path}");
            return _inner.GetLastWriteTimeUtc(path);
        }
    }


    private static IEnumerable<int> Occurrences(string line, string token)
    {
        for (var index = line.IndexOf(token, StringComparison.Ordinal);
             index >= 0;
             index = line.IndexOf(token, index + token.Length, StringComparison.Ordinal))
        {
            if (index == 0 || !IsIdentifierCharacter(line[index - 1]))
            {
                yield return index;
            }
        }
    }

    private static bool IsIdentifierCharacter(char value) =>
        char.IsLetterOrDigit(value) || value == '_';

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("cannot find the repository root");
    }

    private sealed class TempRepo : IDisposable
    {
        public TempRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-filesystem-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temporary repository is harmless.
            }
            catch (UnauthorizedAccessException)
            {
                // A leftover temporary repository is harmless.
            }
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-filesystem-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
            catch (UnauthorizedAccessException)
            {
                // Best effort cleanup.
            }
        }
    }
}
