using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OcFleet.Cli;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// Contract, collaboration, and boundary coverage for acyclic task
/// dependencies across every board mutation path.
/// </summary>
public sealed class DependencyCycleTests
{
    // Test kind: contract test over the real SQLite board.
    [Fact]
    public void AddDependencyRejectsSelfCycleWithPathAndNoWrites()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetTask first = temp.Board.AddTask(new AddTaskRequest { Title = "first" });
        string before = SnapshotBoard(temp.Root);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => temp.Board.AddDependency(first.Id, first.Id));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Contains($"{first.Id} -> {first.Id}", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, SnapshotBoard(temp.Root));
    }

    // Test kind: contract test over the real SQLite board.
    [Fact]
    public void AddDependencyRejectsTransitiveCycleWithStablePathAndNoWrites()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetTask a = temp.Board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = temp.Board.AddTask(new AddTaskRequest { Title = "b" });
        FleetTask c = temp.Board.AddTask(new AddTaskRequest { Title = "c" });
        _ = temp.Board.AddDependency(a.Id, b.Id);
        _ = temp.Board.AddDependency(b.Id, c.Id);
        string before = SnapshotBoard(temp.Root);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => temp.Board.AddDependency(c.Id, a.Id));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Contains(
            $"{a.Id} -> {b.Id} -> {c.Id} -> {a.Id}",
            error.Message,
            StringComparison.Ordinal);
        Assert.Equal(before, SnapshotBoard(temp.Root));
    }

    // Test kind: contract test over the real SQLite board.
    [Fact]
    public void AddDependencyPersistsValidAcyclicEdge()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetTask a = temp.Board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = temp.Board.AddTask(new AddTaskRequest { Title = "b" });

        // Act
        FleetTask linked = temp.Board.AddDependency(a.Id, b.Id);

        // Assert
        Assert.Equal([b.Id], linked.Deps);
        Assert.Equal([(a.Id, b.Id)], ReadDependencies(temp.Root));
    }

    // Test kind: contract test over the real SQLite board.
    [Fact]
    public void AddDependencyDuplicateKeepsOneEdge()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetTask a = temp.Board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = temp.Board.AddTask(new AddTaskRequest { Title = "b" });
        InsertDependencies(temp.Root, (a.Id, b.Id));

        // Act
        FleetTask duplicate = temp.Board.AddDependency(a.Id, b.Id);

        // Assert
        Assert.Equal([b.Id], duplicate.Deps);
        Assert.Equal([(a.Id, b.Id)], ReadDependencies(temp.Root));
    }

    // Test kind: contract test over the real SQLite board.
    [Fact]
    public void AddTaskRejectsCycleAgainstExistingCyclicGraphWithoutWrites()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetTask a = temp.Board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = temp.Board.AddTask(new AddTaskRequest { Title = "b" });
        InsertDependencies(temp.Root, (a.Id, b.Id), (b.Id, a.Id));
        string before = SnapshotBoard(temp.Root);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => temp.Board.AddTask(
                new AddTaskRequest { Title = "new", DependsOn = [a.Id], Priority = 1 }));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Contains($"{a.Id} -> {b.Id} -> {a.Id}", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, SnapshotBoard(temp.Root));
    }

    // Test kind: contract test over the real SQLite board.
    [Fact]
    public void AddTaskRejectsCycleWithDanglingNextTaskIdWithoutWrites()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetTask existing = temp.Board.AddTask(new AddTaskRequest { Title = "existing" });
        InsertDependencies(temp.Root, (existing.Id, "T-0002"));
        string before = SnapshotBoard(temp.Root);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => temp.Board.AddTask(
                new AddTaskRequest { Title = "new", DependsOn = [existing.Id], Priority = 1 }));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Contains(
            $"{existing.Id} -> T-0002 -> {existing.Id}",
            error.Message,
            StringComparison.Ordinal);
        Assert.Equal(before, SnapshotBoard(temp.Root));
    }

    // Test kind: contract test over the real SQLite board.
    [Fact]
    public void AddTaskPersistsValidAcyclicDependency()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetTask existing = temp.Board.AddTask(new AddTaskRequest { Title = "existing" });

        // Act
        FleetTask added = temp.Board.AddTask(
            new AddTaskRequest { Title = "new", DependsOn = [existing.Id] });

        // Assert
        Assert.Equal("T-0002", added.Id);
        Assert.Equal([existing.Id], added.Deps);
        Assert.Equal([("T-0002", existing.Id)], ReadDependencies(temp.Root));
    }

    // Test kind: contract test for the staged backup board validator over real SQLite.
    [Fact]
    public void StagedBoardValidatorRejectsCyclicSnapshotWithoutChangingBytes()
    {
        // Arrange
        using var temp = new TempDirectory();
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(staging);
        byte[] snapshot = CreateCyclicBoardBytes();
        var boardPath = Path.Combine(staging, "board.sqlite3");
        File.WriteAllBytes(boardPath, snapshot);
        var validator = new SqliteBackupStagedBoardValidator(TestFiles.FileSystem);
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => validator.Validate(staging, plan));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Contains("T-0001 -> T-0002 -> T-0001", error.Message, StringComparison.Ordinal);
        Assert.Equal(snapshot, File.ReadAllBytes(boardPath));
    }

    // Test kind: collaboration test with real archive/staging adapters and a recording import target.
    [Fact]
    public void ImportRejectsCyclicArchiveBeforeTargetApply()
    {
        // Arrange
        using var temp = new TempDirectory();
        string archive = WriteCyclicArchive(temp.Root, CreateCyclicBoardBytes());
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        var sentinel = Path.Combine(targetRoot, "keep.txt");
        File.WriteAllText(sentinel, "untouched");
        var target = new RecordingImportTarget();
        var lockPort = new RecordingBackupLock();
        var handler = new ImportFleetHandler(
            new ZipBackupArchiveReader(TestFiles.FileSystem),
            new BackupArchiveValidator(),
            new SqliteBackupStagedBoardValidator(TestFiles.FileSystem),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute(archive, new ImportFleetQuery { Root = targetRoot }));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Contains("T-0001 -> T-0002 -> T-0001", error.Message, StringComparison.Ordinal);
        Assert.Empty(target.Applied);
        Assert.Equal("untouched", File.ReadAllText(sentinel));
        Assert.True(lockPort.Released);
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(targetRoot)));
    }

    // Test kind: collaboration test with real archive/staging adapters and a recording restore target.
    [Fact]
    public void RestoreReplaceRejectsCyclicArchiveBeforeTargetApplyReplace()
    {
        // Arrange
        using var temp = new TempDirectory();
        string archive = WriteCyclicArchive(temp.Root, CreateCyclicBoardBytes());
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        var sentinel = Path.Combine(targetRoot, "keep.txt");
        File.WriteAllText(sentinel, "untouched");
        var target = new RecordingReplaceTarget
        {
            State = new BackupImportTargetState
            {
                BoardExists = true,
                DurableStateExists = true,
            },
        };
        var lockPort = new RecordingBackupLock();
        var handler = new RestoreFleetHandler(
            new ZipBackupArchiveReader(TestFiles.FileSystem),
            new BackupArchiveValidator(),
            new SqliteBackupStagedBoardValidator(TestFiles.FileSystem),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute(
                archive,
                new RestoreFleetQuery { Root = targetRoot, Replace = true }));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Contains("T-0001 -> T-0002 -> T-0001", error.Message, StringComparison.Ordinal);
        Assert.Empty(target.Applied);
        Assert.Equal([targetRoot], target.Recovered);
        Assert.Equal("untouched", File.ReadAllText(sentinel));
        Assert.True(lockPort.Released);
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(targetRoot)));
    }

    // Test kind: true external-boundary integration test over concurrent SQLite writers.
    [Fact]
    public async Task ConcurrentCrossingEdgesLetExactlyOneWriteSucceedAndLeaveAcyclicGraph()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetTask a = temp.Board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = temp.Board.AddTask(new AddTaskRequest { Title = "b" });
        FleetBoard first = TestBoards.Open(temp.Root);
        FleetBoard second = TestBoards.Open(temp.Root);
        using var ready = new CountdownEvent(2);
        using var gate = new ManualResetEventSlim(false);
        Task<FleetException?> firstWrite = Task.Run(() =>
        {
            _ = ready.Signal();
            gate.Wait();
            return RecordAddDependency(first, a.Id, b.Id);
        });
        Task<FleetException?> secondWrite = Task.Run(() =>
        {
            _ = ready.Signal();
            gate.Wait();
            return RecordAddDependency(second, b.Id, a.Id);
        });
        Assert.True(ready.Wait(TimeSpan.FromSeconds(10)));

        // Act
        gate.Set();
        FleetException?[] errors = await Task.WhenAll(firstWrite, secondWrite);

        // Assert
        Assert.Equal(1, errors.Count(static error => error is null));
        FleetException rejection = Assert.Single(errors, static error => error is not null)!;
        Assert.Equal("dependency_cycle", rejection.Code);
        Assert.Contains(
            $"{a.Id} -> {b.Id} -> {a.Id}",
            rejection.Message,
            StringComparison.Ordinal);
        List<(string TaskId, string DependsOn)> edges = ReadDependencies(temp.Root);
        Assert.Single(edges);
        Assert.True(edges[0] == (a.Id, b.Id) || edges[0] == (b.Id, a.Id));
        Assert.True(IsAcyclic(edges));
    }

    // Test kind: contract test for the engine doctor dependency diagnostic.
    [Fact]
    public void DoctorNamesExistingCycleAndLeavesBoardRowsUnchanged()
    {
        // Arrange
        using var repo = new TempEngineRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask a = board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = board.AddTask(new AddTaskRequest { Title = "b" });
        InsertDependencies(repo.Root, (a.Id, b.Id), (b.Id, a.Id));
        string before = SnapshotBoard(repo.Root);
        IEngine engine = CreateEngine(repo.Root);

        // Act
        DoctorResult result = (DoctorResult)engine.Dispatch("doctor", default);

        // Assert
        DoctorCheck dependencies = Assert.Single(
            result.Checks,
            static check => check.Check == "dependencies");
        Assert.False(dependencies.Ok);
        Assert.Equal(FleetRoot.BoardPath(repo.Root), dependencies.Path);
        Assert.Contains(
            $"{a.Id} -> {b.Id} -> {a.Id}",
            dependencies.Detail,
            StringComparison.Ordinal);
        Assert.Contains("deps", dependencies.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("copy", dependencies.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("stop", dependencies.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(result.Ok);
        Assert.Equal(before, SnapshotBoard(repo.Root));
    }

    // Test kind: contract test for the engine doctor dependency diagnostic.
    [Fact]
    public void DoctorReportsUnreadableDependencyBoardWithoutChangingFile()
    {
        // Arrange
        using var repo = new TempEngineRepo();
        SqliteConnection.ClearAllPools();
        var boardPath = FleetRoot.BoardPath(repo.Root);
        byte[] corrupt = [1, 2, 3, 4];
        File.WriteAllBytes(boardPath, corrupt);
        IEngine engine = CreateEngine(repo.Root);

        // Act
        DoctorResult result = (DoctorResult)engine.Dispatch("doctor", default);

        // Assert
        DoctorCheck dependencies = Assert.Single(
            result.Checks,
            static check => check.Check == "dependencies");
        Assert.False(dependencies.Ok);
        Assert.Equal(boardPath, dependencies.Path);
        Assert.Contains("unreadable", dependencies.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(corrupt, File.ReadAllBytes(boardPath));
    }

    // Test kind: contract test for the engine doctor dependency diagnostic.
    [Fact]
    public void DoctorReportsHealthyAcyclicDependencies()
    {
        // Arrange
        using var repo = new TempEngineRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask a = board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = board.AddTask(new AddTaskRequest { Title = "b" });
        _ = board.AddDependency(a.Id, b.Id);
        IEngine engine = CreateEngine(repo.Root);

        // Act
        DoctorResult result = (DoctorResult)engine.Dispatch("doctor", default);

        // Assert
        DoctorCheck dependencies = Assert.Single(
            result.Checks,
            static check => check.Check == "dependencies");
        Assert.True(dependencies.Ok);
        Assert.Equal(FleetRoot.BoardPath(repo.Root), dependencies.Path);
        Assert.Equal("no dependency cycles", dependencies.Detail);
    }

    // Test kind: contract test for the engine doctor dependency diagnostic.
    [Fact]
    public void DoctorSkipsDependenciesCheckWhenBoardIsMissing()
    {
        // Arrange
        using var repo = new TempEngineRepo();
        SqliteConnection.ClearAllPools();
        File.Delete(FleetRoot.BoardPath(repo.Root));
        IEngine engine = CreateEngine(repo.Root);

        // Act
        DoctorResult result = (DoctorResult)engine.Dispatch("doctor", default);

        // Assert
        Assert.DoesNotContain(result.Checks, static check => check.Check == "dependencies");
    }

    private static FleetException? RecordAddDependency(FleetBoard board, string taskId, string dependsOn)
    {
        try
        {
            _ = board.AddDependency(taskId, dependsOn);
            return null;
        }
        catch (FleetException error)
        {
            return error;
        }
    }

    private static bool IsAcyclic(IReadOnlyList<(string TaskId, string DependsOn)> edges)
    {
        Dictionary<string, string[]> adjacency = edges
            .GroupBy(static edge => edge.TaskId, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.Select(static edge => edge.DependsOn).ToArray(),
                StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);
        return adjacency.Keys.All(Visit);

        bool Visit(string node)
        {
            if (done.Contains(node))
            {
                return true;
            }

            if (!visiting.Add(node))
            {
                return false;
            }

            if (adjacency.TryGetValue(node, out string[]? next))
            {
                foreach (var dependency in next)
                {
                    if (!Visit(dependency))
                    {
                        return false;
                    }
                }
            }

            _ = visiting.Remove(node);
            _ = done.Add(node);
            return true;
        }
    }

    private static byte[] CreateCyclicBoardBytes()
    {
        using var temp = new TempBoard();
        FleetTask a = temp.Board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = temp.Board.AddTask(new AddTaskRequest { Title = "b" });
        InsertDependencies(temp.Root, (a.Id, b.Id), (b.Id, a.Id));
        using (FleetDbContext database = temp.Factory.Create())
        {
            database.SetMeta("schema", "1");
            database.SaveChanges();
        }

        SqliteConnection.ClearAllPools();
        return File.ReadAllBytes(FleetRoot.BoardPath(temp.Root));
    }

    private static string WriteCyclicArchive(string directory, byte[] boardBytes)
    {
        BackupArchiveEntry[] entries =
        [
            new("board.sqlite3", boardBytes),
            new("rules.json", "{}"u8.ToArray()),
        ];
        ExportFleetPlan plan = BackupArchivePlan.Create(entries, includesConfig: false, warnings: []);
        var archive = Path.Combine(directory, "cyclic-" + Guid.NewGuid().ToString("N") + ".zip");
        new ZipBackupArchive().Write(archive, plan);
        return archive;
    }

    private static void InsertDependencies(string root, params (string TaskId, string DependsOn)[] edges)
    {
        using FleetDbContext database = new FleetDbContextFactory(root).Create();
        foreach ((string taskId, string dependsOn) in edges)
        {
            database.Dependencies.Add(new DependencyEntity { TaskId = taskId, DependsOn = dependsOn });
        }

        database.SaveChanges();
    }

    private static List<(string TaskId, string DependsOn)> ReadDependencies(string root)
    {
        using FleetDbContext database = new FleetDbContextFactory(root).Create();
        List<DependencyEntity> rows = database.Dependencies
            .AsNoTracking()
            .OrderBy(static dependency => dependency.TaskId)
            .ThenBy(static dependency => dependency.DependsOn)
            .ToList();
        return rows.Select(static dependency => (dependency.TaskId, dependency.DependsOn)).ToList();
    }

    private static string SnapshotBoard(string root)
    {
        var path = FleetRoot.BoardPath(root);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        string[] tables =
        [
            "tasks",
            "meta",
            "deps",
            "events",
            "reviews",
            "verifications",
            "assumptions",
            "attachments",
        ];
        var parts = new List<string>();
        foreach (var table in tables)
        {
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\" ORDER BY rowid";
            using SqliteDataReader reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
            {
                var values = new string[reader.FieldCount];
                for (var index = 0; index < reader.FieldCount; index++)
                {
                    values[index] = Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture) ?? "<null>";
                }

                rows.Add(string.Join("\u001f", values));
            }

            parts.Add($"{table}:{string.Join("\u001e", rows)}");
        }

        return string.Join("\u001d", parts);
    }

    private static IEngine CreateEngine(string root)
    {
        var git = new SystemGitProbe();
        IProcessRunner runner = TestProcesses.Runner();
        var clock = new SystemClock();
        var factory = new FleetEngineFactory(
            new FleetRootPaths(TestFiles.FileSystem),
            new FleetGitRunner(git),
            new SystemEngineProcesses(runner),
            new SystemEngineEnvironment(),
            new FleetCapacityProbe(git, TestFiles.FileSystem, clock),
            new FleetConfigLoader(TestFiles.FileSystem),
            clock,
            new SqliteBoardSource(
                git,
                runner,
                new SystemDeliveryProcess(runner, git),
                TestFiles.FileSystem,
                clock),
            new SqliteBoardStoreFactory(),
            new SqliteBoardProbe(TestFiles.FileSystem),
            git,
            git,
            runner,
            TestFiles.FileSystem);
        return factory.Create(root);
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-dependency-cycle-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(Root, recursive: true);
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

    private sealed class TempBoard : IDisposable
    {
        public TempBoard()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-dependency-board-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            var config = new FleetConfig { Wip = new WipConfig { Doing = 8 } };
            config.Save(Root, TestFiles.FileSystem);
            Factory = new FleetDbContextFactory(Root, create: true);
            Factory.EnsureCreated();
            using (FleetDbContext database = Factory.Create())
            {
                database.SetMeta("next_task", "1");
                database.SetMeta("current_iteration", "1");
                database.SaveChanges();
            }

            Board = TestBoards.Open(Root);
        }

        public string Root { get; }

        public FleetDbContextFactory Factory { get; }

        public FleetBoard Board { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(Root, recursive: true);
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

    private sealed class TempEngineRepo : IDisposable
    {
        public TempEngineRepo()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-dependency-engine-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(
                Root,
                TestClocks.Real(),
                new SystemGitProbe(),
                TestFiles.FileSystem,
                "main",
                4);
        }

        public string Root { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(Root, recursive: true);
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

    private sealed class RecordingImportTarget : IBoardImportTarget
    {
        public List<(string Root, string StagingRoot, BackupImportPlan Plan)> Applied { get; } = [];

        public BackupImportTargetState Inspect(string root)
        {
            _ = root;
            return new BackupImportTargetState();
        }

        public void Apply(string root, string stagingRoot, BackupImportPlan plan) =>
            Applied.Add((root, stagingRoot, plan));
    }

    private sealed class RecordingReplaceTarget : IBoardReplaceTarget
    {
        public List<(string Root, string StagingRoot, BackupImportPlan Plan)> Applied { get; } = [];

        public List<string> Recovered { get; } = [];

        public BackupImportTargetState State { get; init; } = new();

        public BackupImportTargetState Inspect(string root)
        {
            _ = root;
            return State;
        }

        public void RecoverInterruptedRestore(string root) => Recovered.Add(root);

        public void ApplyReplace(string root, string stagingRoot, BackupImportPlan plan) =>
            Applied.Add((root, stagingRoot, plan));
    }

    private sealed class RecordingBackupLock : IBackupLock
    {
        public bool Released { get; private set; }

        public IDisposable Acquire(string root)
        {
            _ = root;
            return new ReleaseHandle(this);
        }

        private sealed class ReleaseHandle(RecordingBackupLock owner) : IDisposable
        {
            public void Dispose() => owner.Released = true;
        }
    }
}
