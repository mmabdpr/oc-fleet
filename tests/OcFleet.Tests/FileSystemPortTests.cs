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
        var deliveries = new FleetDeliveries(temp.Root, TestClocks.Real());
        var board = new FleetBoard(
            temp.Root,
            new SqliteBoardStore(temp.Root),
            TestClocks.Real(),
            FleetConfig.Load(temp.Root),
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
            Path.Combine(temp.Root, FleetConfig.Load(temp.Root).IntegrationDir));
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

    // Boundary kind (R-0003): state-based unit test. It reads production source
    // as input and pins every board partial and file-backed store to the port.
    [Fact]
    public void FileBackedStoresDoNotTouchTheFileSystemDirectly()
    {
        // Arrange
        var stores = new[]
        {
            "FleetArchives.cs",
            "FleetCapacity.cs",
            "FleetInitializer.cs",
            "FleetLoop.cs",
            "FleetPostmortems.cs",
            "FleetRuleReviews.cs",
            "FleetRules.cs",
            "FleetSyncStore.cs",
            "FleetTicker.cs",
        };
        var tokens = new[]
        {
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
        };
        var root = RepositoryRoot();
        var core = Path.Combine(root, "src", "OcFleet.Core");
        var files = Directory
            .GetFiles(core, "FleetBoard*.cs")
            .Concat(stores.Select(name => Path.Combine(core, name)))
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Act
        var violations = files
            .SelectMany(path => File.ReadLines(path)
                .Select((line, index) => (Line: line, Number: index + 1))
                .SelectMany(entry => tokens
                    .SelectMany(token => Occurrences(entry.Line, token)
                        .Select(_ => $"{Path.GetFileName(path)}:{entry.Number}"))))
            .ToArray();

        // Assert
        Assert.All(files, path => Assert.True(File.Exists(path), path));
        Assert.Empty(violations);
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
