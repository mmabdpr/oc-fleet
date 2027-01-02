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
    // Test kind: state-based unit test for the pure dependency graph.
    [Fact]
    public void FindCycleReturnsNullForEmptyGraph()
    {
        // Arrange
        DependencyEdge[] edges = [];

        // Act
        IReadOnlyList<string>? cycle = DependencyGraph.FindCycle(edges);

        // Assert
        Assert.Null(cycle);
    }

    // Test kind: state-based unit test for the pure dependency graph.
    [Fact]
    public void FindCycleReturnsNullForDiamondDag()
    {
        // Arrange
        DependencyEdge[] edges =
        [
            new("A", "B"),
            new("A", "C"),
            new("B", "D"),
            new("C", "D"),
        ];

        // Act
        IReadOnlyList<string>? cycle = DependencyGraph.FindCycle(edges);

        // Assert
        Assert.Null(cycle);
    }

    // Test kind: state-based unit test for the pure dependency graph.
    [Fact]
    public void FindCycleReportsSelfCycleWithRepeatedNode()
    {
        // Arrange
        DependencyEdge[] edges = [new("A", "A")];

        // Act
        IReadOnlyList<string>? cycle = DependencyGraph.FindCycle(edges);

        // Assert
        Assert.Equal(["A", "A"], cycle);
    }

    // Test kind: state-based unit test for the pure dependency graph.
    [Fact]
    public void FindCycleReportsDirectCycle()
    {
        // Arrange
        DependencyEdge[] edges = [new("A", "B"), new("B", "A")];

        // Act
        IReadOnlyList<string>? cycle = DependencyGraph.FindCycle(edges);

        // Assert
        Assert.Equal(["A", "B", "A"], cycle);
    }

    // Test kind: state-based unit test for the pure dependency graph.
    [Fact]
    public void FindCycleReportsTransitiveCycle()
    {
        // Arrange
        DependencyEdge[] edges = [new("A", "B"), new("B", "C"), new("C", "A")];

        // Act
        IReadOnlyList<string>? cycle = DependencyGraph.FindCycle(edges);

        // Assert
        Assert.Equal(["A", "B", "C", "A"], cycle);
    }

    // Test kind: state-based unit test for the pure dependency graph.
    [Fact]
    public void FindCycleReportsStablePathIndependentOfEdgeOrder()
    {
        // Arrange
        DependencyEdge[] edges =
        [
            new("C", "A"),
            new("B", "C"),
            new("A", "B"),
            new("Z", "Y"),
        ];

        // Act
        IReadOnlyList<string>? cycle = DependencyGraph.FindCycle(edges);

        // Assert
        Assert.Equal(["A", "B", "C", "A"], cycle);
    }

    // Test kind: state-based unit test for the pure dependency graph.
    [Fact]
    public void FindCycleSkipsAcyclicComponentBeforeFindingCycle()
    {
        // Arrange
        DependencyEdge[] edges =
        [
            new("A", "B"),
            new("C", "D"),
            new("D", "C"),
        ];

        // Act
        IReadOnlyList<string>? cycle = DependencyGraph.FindCycle(edges);

        // Assert
        Assert.Equal(["C", "D", "C"], cycle);
    }

    // Test kind: state-based unit test for the pure dependency graph.
    [Fact]
    public void FindCycleHandlesLongChainIteratively()
    {
        // Arrange
        var edges = new List<DependencyEdge>();
        for (var index = 0; index < 1500; index++)
        {
            edges.Add(new DependencyEdge(
                $"T-{index:0000}",
                $"T-{index + 1:0000}"));
        }

        edges.Add(new DependencyEdge("T-1500", "T-0000"));

        // Act
        IReadOnlyList<string>? cycle = DependencyGraph.FindCycle(edges);

        // Assert
        IReadOnlyList<string> found = Assert.IsAssignableFrom<IReadOnlyList<string>>(cycle);
        Assert.Equal(1502, found.Count);
        Assert.Equal("T-0000", found[0]);
        Assert.Equal("T-0000", found[^1]);
        Assert.Equal("T-1500", found[^2]);
    }

    // Test kind: state-based unit test for the pure dependency graph.
    [Fact]
    public void FindCycleRejectsNullEdges()
    {
        // Act
        ArgumentNullException error = Assert.Throws<ArgumentNullException>(
            () => DependencyGraph.FindCycle(null!));

        // Assert
        Assert.Equal("edges", error.ParamName);
    }

    // Test kind: state-based unit test for the pure dependency graph.
    [Fact]
    public void EnsureAcyclicAllowsAcyclicGraph()
    {
        // Arrange
        DependencyEdge[] edges = [new("A", "B"), new("B", "C")];

        // Act
        Exception? error = Record.Exception(() => DependencyGraph.EnsureAcyclic(edges));

        // Assert
        Assert.Null(error);
    }

    // Test kind: state-based unit test for the pure dependency graph.
    [Fact]
    public void EnsureAcyclicRejectsCycleWithStableCodeAndPath()
    {
        // Arrange
        DependencyEdge[] edges = [new("A", "B"), new("B", "A")];

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => DependencyGraph.EnsureAcyclic(edges));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Equal("dependency cycle: A -> B -> A", error.Message);
    }

    // Test kind: state-based unit test for the pure dependency graph.
    [Fact]
    public void DiagnosticNamesPathAndManualRecoveryAction()
    {
        // Arrange
        IReadOnlyList<string> cycle = ["A", "B", "A"];

        // Act
        string detail = DependencyGraph.Diagnostic(cycle);

        // Assert
        Assert.Contains("A -> B -> A", detail, StringComparison.Ordinal);
        Assert.Contains("stop the fleet", detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("copy the board", detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("deps table", detail, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: contract test for the read-only SQLite dependency query adapter.
    [Fact]
    public void DependencyQueryReturnsNullWhenBoardIsMissing()
    {
        // Arrange
        using var temp = new TempDirectory();
        var path = FleetRoot.BoardPath(temp.Root);
        var files = new RecordingFileSystem();
        var query = new SqliteDependencyQuery(files);

        // Act
        IReadOnlyList<DependencyEdge>? edges = query.Read(temp.Root);

        // Assert
        Assert.Null(edges);
        Assert.Equal([$"length:{path}"], files.Calls);
    }

    // Test kind: contract test for the read-only SQLite dependency query adapter.
    [Fact]
    public void DependencyQueryTreatsMissingDirectoryAsAbsentWithoutProbingExistence()
    {
        // Arrange
        using var temp = new TempDirectory();
        var query = new SqliteDependencyQuery(
            new ScriptedLengthFileSystem(_ => throw new DirectoryNotFoundException("missing directory")));

        // Act
        IReadOnlyList<DependencyEdge>? edges = query.Read(temp.Root);

        // Assert
        Assert.Null(edges);
    }

    // Test kind: contract test for the read-only SQLite dependency query adapter.
    [Fact]
    public void DependencyQuerySurfacesFilesystemReadFailureAsBoardUnreadable()
    {
        // Arrange
        using var temp = new TempDirectory();
        var query = new SqliteDependencyQuery(
            new ScriptedLengthFileSystem(_ => throw new UnauthorizedAccessException("denied")));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => query.Read(temp.Root));

        // Assert
        Assert.Equal("board_unreadable", error.Code);
        Assert.Contains("cannot read board dependencies", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test over the real SQLite board.
    [Fact]
    public void DependencyQueryTreatsBoardRemovedAfterLengthCheckAsAbsent()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetTask a = temp.Board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = temp.Board.AddTask(new AddTaskRequest { Title = "b" });
        _ = temp.Board.AddDependency(a.Id, b.Id);
        SqliteConnection.ClearAllPools();
        var path = FleetRoot.BoardPath(temp.Root);
        IFleetFileSystem inner = TestFiles.FileSystem;
        var lengths = 0;
        var files = new ScriptedLengthFileSystem(filePath =>
        {
            lengths++;
            var length = inner.GetFileLength(filePath);
            if (lengths == 1)
            {
                File.Delete(filePath);
            }

            return length;
        });
        var query = new SqliteDependencyQuery(files);

        // Act
        IReadOnlyList<DependencyEdge>? edges = query.Read(temp.Root);

        // Assert
        Assert.Null(edges);
        Assert.Equal(2, files.LengthCalls);
        Assert.False(File.Exists(path));
    }

    // Test kind: contract test for the read-only SQLite dependency query adapter.
    [Fact]
    public void DependencyQueryPreservesOpenFailureWhenBoardStillExistsOnRecheck()
    {
        // Arrange
        using var temp = new TempDirectory();
        var files = new ScriptedLengthFileSystem(_ => 42);
        var query = new SqliteDependencyQuery(files);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => query.Read(temp.Root));

        // Assert
        Assert.Equal("board_unreadable", error.Code);
        Assert.Contains("cannot read board dependencies", error.Message, StringComparison.Ordinal);
        Assert.Contains("unable to open", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, files.LengthCalls);
    }

    // Test kind: contract test for the read-only SQLite dependency query adapter.
    [Fact]
    public void DependencyQuerySurfacesRecheckPermissionFailureAsBoardUnreadable()
    {
        // Arrange
        using var temp = new TempDirectory();
        var lengths = 0;
        var files = new ScriptedLengthFileSystem(_ =>
        {
            lengths++;
            return lengths == 1
                ? 42
                : throw new UnauthorizedAccessException("permission denied after open");
        });
        var query = new SqliteDependencyQuery(files);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => query.Read(temp.Root));

        // Assert
        Assert.Equal("board_unreadable", error.Code);
        Assert.Contains("permission denied after open", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, files.LengthCalls);
    }

    // Test kind: contract test for the read-only SQLite dependency query adapter.
    [Fact]
    public void DependencyQueryReturnsNullWhenBoardIsEmpty()
    {
        // Arrange
        using var temp = new TempDirectory();
        var path = FleetRoot.BoardPath(temp.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        var query = new SqliteDependencyQuery(TestFiles.FileSystem);

        // Act
        IReadOnlyList<DependencyEdge>? edges = query.Read(temp.Root);

        // Assert
        Assert.Null(edges);
    }

    // Test kind: contract test for the read-only SQLite dependency query adapter.
    [Fact]
    public void DependencyQueryReadsPersistedEdges()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetTask a = temp.Board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = temp.Board.AddTask(new AddTaskRequest { Title = "b" });
        _ = temp.Board.AddDependency(a.Id, b.Id);
        var query = new SqliteDependencyQuery(TestFiles.FileSystem);

        // Act
        IReadOnlyList<DependencyEdge>? edges = query.Read(temp.Root);

        // Assert
        Assert.Equal([new DependencyEdge(a.Id, b.Id)], edges);
    }

    // Test kind: contract test for the read-only SQLite dependency query adapter.
    [Fact]
    public void DependencyQueryReportsCorruptBoardWithoutChangingBytes()
    {
        // Arrange
        using var temp = new TempDirectory();
        var path = FleetRoot.BoardPath(temp.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] corrupt = [1, 2, 3, 4];
        File.WriteAllBytes(path, corrupt);
        var query = new SqliteDependencyQuery(TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => query.Read(temp.Root));

        // Assert
        Assert.Equal("board_unreadable", error.Code);
        Assert.Contains("cannot read board dependencies", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(corrupt, File.ReadAllBytes(path));
    }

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
    public void AddTaskWithoutDependenciesSucceedsOnExistingCyclicBoard()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetTask a = temp.Board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = temp.Board.AddTask(new AddTaskRequest { Title = "b" });
        InsertDependencies(temp.Root, (a.Id, b.Id), (b.Id, a.Id));
        List<(string TaskId, string DependsOn)> dependenciesBefore = ReadDependencies(temp.Root);

        // Act
        FleetTask added = temp.Board.AddTask(new AddTaskRequest { Title = "standalone" });

        // Assert
        Assert.Equal("T-0003", added.Id);
        Assert.Empty(added.Deps);
        Assert.Equal(dependenciesBefore, ReadDependencies(temp.Root));
    }

    // Test kind: contract test over the real SQLite board.
    [Fact]
    public void AddTaskRejectsSelfDependencyNamedBeforeCreationWithoutWrites()
    {
        // Arrange
        using var temp = new TempBoard();
        string before = SnapshotBoard(temp.Root);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => temp.Board.AddTask(new AddTaskRequest
            {
                Title = "self",
                DependsOn = ["T-0001"],
                Priority = 1,
            }));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Equal("dependency cycle: T-0001 -> T-0001", error.Message);
        Assert.Equal(before, SnapshotBoard(temp.Root));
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

    // Test kind: contract test for the direct import write port over real SQLite.
    [Fact]
    public void ImportTargetApplyRejectsCyclicStagedBoardWithPathAndUnchangedTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(targetRoot);
        Directory.CreateDirectory(staging);
        byte[] cyclic = CreateCyclicBoardBytes();
        var stagedBoard = Path.Combine(staging, FleetBackupFormat.BoardSnapshotPath);
        File.WriteAllBytes(stagedBoard, cyclic);
        File.WriteAllText(Path.Combine(targetRoot, "keep.txt"), "untouched");
        string targetBefore = SnapshotTree(targetRoot);
        BackupImportPlan plan = PlanFor(
            new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, cyclic));
        var target = new SqliteBoardImportTarget(TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => target.Apply(targetRoot, staging, plan));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Contains("T-0001 -> T-0002 -> T-0001", error.Message, StringComparison.Ordinal);
        Assert.Equal(cyclic, File.ReadAllBytes(stagedBoard));
        Assert.Equal(targetBefore, SnapshotTree(targetRoot));
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(targetRoot)));
    }

    // Test kind: contract test for the direct import write port over real SQLite.
    [Fact]
    public void ImportTargetApplyRejectsCycleIntroducedDuringMigrationAndLeavesStagingAndTargetUnchanged()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(targetRoot);
        Directory.CreateDirectory(staging);
        byte[] migratingCycle = CreateMigrationCycleBoardBytes();
        var stagedBoard = Path.Combine(staging, FleetBackupFormat.BoardSnapshotPath);
        File.WriteAllBytes(stagedBoard, migratingCycle);
        File.WriteAllText(Path.Combine(targetRoot, "keep.txt"), "untouched");
        string targetBefore = SnapshotTree(targetRoot);
        BackupImportPlan plan = PlanFor(
            new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, migratingCycle));
        var target = new SqliteBoardImportTarget(TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => target.Apply(targetRoot, staging, plan));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Contains("T-0001 -> T-0002 -> T-0001", error.Message, StringComparison.Ordinal);
        Assert.Equal(migratingCycle, File.ReadAllBytes(stagedBoard));
        Assert.Equal(targetBefore, SnapshotTree(targetRoot));
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(targetRoot)));
    }

    // Test kind: contract test for the direct replace write port over real SQLite.
    [Fact]
    public void ReplaceTargetApplyReplaceRejectsCyclicStagedBoardBeforeLiveSwap()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(FleetRoot.FleetDirPath(targetRoot));
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(FleetRoot.FleetDirPath(targetRoot), FleetBackupFormat.BoardSnapshotPath), "old board");
        File.WriteAllText(FleetRoot.RulesPath(targetRoot), "old rules");
        byte[] cyclic = CreateCyclicBoardBytes();
        var stagedBoard = Path.Combine(staging, FleetBackupFormat.BoardSnapshotPath);
        File.WriteAllBytes(stagedBoard, cyclic);
        string targetBefore = SnapshotTree(targetRoot);
        BackupImportPlan plan = PlanFor(
            new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, cyclic));
        var target = new SqliteBoardReplaceTarget(
            TestFiles.FileSystem,
            new SqliteBoardConnectionPool(),
            new SqliteBackupStagedBoardMigrator());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => target.ApplyReplace(targetRoot, staging, plan));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Contains("T-0001 -> T-0002 -> T-0001", error.Message, StringComparison.Ordinal);
        Assert.Equal(cyclic, File.ReadAllBytes(stagedBoard));
        Assert.Equal(targetBefore, SnapshotTree(targetRoot));
        Assert.False(Directory.Exists(FleetRoot.BackupRestoreDirectory(targetRoot)));
    }

    // Test kind: contract test for the direct replace write port with a pass-through migrator over real SQLite.
    [Fact]
    public void ReplaceTargetApplyReplaceRejectsCyclicStagedBoardWithPassThroughMigratorBeforeLiveSwap()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(FleetRoot.FleetDirPath(targetRoot));
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(FleetRoot.FleetDirPath(targetRoot), FleetBackupFormat.BoardSnapshotPath), "old board");
        File.WriteAllText(FleetRoot.RulesPath(targetRoot), "old rules");
        byte[] cyclic = CreateCyclicBoardBytes();
        var stagedBoard = Path.Combine(staging, FleetBackupFormat.BoardSnapshotPath);
        File.WriteAllBytes(stagedBoard, cyclic);
        string targetBefore = SnapshotTree(targetRoot);
        BackupImportPlan plan = PlanFor(
            new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, cyclic));
        var target = new SqliteBoardReplaceTarget(
            TestFiles.FileSystem,
            new SqliteBoardConnectionPool(),
            new PassThroughStagedBoardMigrator());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => target.ApplyReplace(targetRoot, staging, plan));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Contains("T-0001 -> T-0002 -> T-0001", error.Message, StringComparison.Ordinal);
        Assert.Equal(cyclic, File.ReadAllBytes(stagedBoard));
        Assert.Equal(targetBefore, SnapshotTree(targetRoot));
        Assert.False(Directory.Exists(FleetRoot.BackupRestoreDirectory(targetRoot)));
    }

    // Test kind: contract test for the direct replace write port with a pass-through migrator over real SQLite.
    [Fact]
    public void ReplaceTargetApplyReplaceWrapsUnreadableStagedBoardWithPassThroughMigrator()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(FleetRoot.FleetDirPath(targetRoot));
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(FleetRoot.FleetDirPath(targetRoot), FleetBackupFormat.BoardSnapshotPath), "old board");
        byte[] invalid = [1, 2, 3, 4];
        var stagedBoard = Path.Combine(staging, FleetBackupFormat.BoardSnapshotPath);
        File.WriteAllBytes(stagedBoard, invalid);
        string targetBefore = SnapshotTree(targetRoot);
        BackupImportPlan plan = PlanFor(
            new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, invalid));
        var target = new SqliteBoardReplaceTarget(
            TestFiles.FileSystem,
            new SqliteBoardConnectionPool(),
            new PassThroughStagedBoardMigrator());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => target.ApplyReplace(targetRoot, staging, plan));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Equal(invalid, File.ReadAllBytes(stagedBoard));
        Assert.Equal(targetBefore, SnapshotTree(targetRoot));
        Assert.False(Directory.Exists(FleetRoot.BackupRestoreDirectory(targetRoot)));
    }

    // Test kind: contract test for the direct replace write port with a pass-through migrator over real SQLite.
    [Fact]
    public void ReplaceTargetApplyReplaceWrapsMigratorFailureBeforeJournaling()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(FleetRoot.FleetDirPath(targetRoot));
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(FleetRoot.FleetDirPath(targetRoot), FleetBackupFormat.BoardSnapshotPath), "old board");
        File.WriteAllText(FleetRoot.RulesPath(targetRoot), "old rules");
        byte[] valid = CreateAcyclicBoardBytes();
        var stagedBoard = Path.Combine(staging, FleetBackupFormat.BoardSnapshotPath);
        File.WriteAllBytes(stagedBoard, valid);
        string targetBefore = SnapshotTree(targetRoot);
        BackupImportPlan plan = PlanFor(
            new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, valid));
        var target = new SqliteBoardReplaceTarget(
            TestFiles.FileSystem,
            new SqliteBoardConnectionPool(),
            new ThrowingStagedBoardMigrator());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => target.ApplyReplace(targetRoot, staging, plan));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Equal("cannot migrate staged board: migration failed", error.Message);
        Assert.Equal(valid, File.ReadAllBytes(stagedBoard));
        Assert.Equal(targetBefore, SnapshotTree(targetRoot));
        Assert.False(Directory.Exists(FleetRoot.BackupRestoreDirectory(targetRoot)));
    }

    // Test kind: contract test for the direct import write port over real SQLite.
    [Fact]
    public void ImportTargetApplyRejectsCyclicStagedBoardWhenMigrationWouldRemoveTheCycle()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(targetRoot);
        Directory.CreateDirectory(staging);
        byte[] cyclic = CreateCycleRemovedByMigrationBoardBytes();
        var stagedBoard = Path.Combine(staging, FleetBackupFormat.BoardSnapshotPath);
        File.WriteAllBytes(stagedBoard, cyclic);
        File.WriteAllText(Path.Combine(targetRoot, "keep.txt"), "untouched");
        string targetBefore = SnapshotTree(targetRoot);
        BackupImportPlan plan = PlanFor(
            new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, cyclic));
        var target = new SqliteBoardImportTarget(TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => target.Apply(targetRoot, staging, plan));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Contains("T-0001 -> T-0002 -> T-0001", error.Message, StringComparison.Ordinal);
        Assert.Equal(cyclic, File.ReadAllBytes(stagedBoard));
        Assert.Equal(targetBefore, SnapshotTree(targetRoot));
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(targetRoot)));
    }

    // Test kind: contract test for the direct replace write port with a cycle-introducing migrator over real SQLite.
    [Fact]
    public void ReplaceTargetApplyReplaceRejectsCycleCommittedByInjectedMigratorAndLeavesStagingAndTargetUnchanged()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(FleetRoot.FleetDirPath(targetRoot));
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(FleetRoot.FleetDirPath(targetRoot), FleetBackupFormat.BoardSnapshotPath), "old board");
        File.WriteAllText(FleetRoot.RulesPath(targetRoot), "old rules");
        byte[] acyclic = CreateAcyclicPairBoardBytes();
        var stagedBoard = Path.Combine(staging, FleetBackupFormat.BoardSnapshotPath);
        File.WriteAllBytes(stagedBoard, acyclic);
        string targetBefore = SnapshotTree(targetRoot);
        BackupImportPlan plan = PlanFor(
            new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, acyclic));
        var target = new SqliteBoardReplaceTarget(
            TestFiles.FileSystem,
            new SqliteBoardConnectionPool(),
            new CycleIntroducingStagedBoardMigrator());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => target.ApplyReplace(targetRoot, staging, plan));

        // Assert
        Assert.Equal("dependency_cycle", error.Code);
        Assert.Contains("T-0001 -> T-0002 -> T-0001", error.Message, StringComparison.Ordinal);
        Assert.Equal(acyclic, File.ReadAllBytes(stagedBoard));
        Assert.Equal(targetBefore, SnapshotTree(targetRoot));
        Assert.False(Directory.Exists(FleetRoot.BackupRestoreDirectory(targetRoot)));
    }

    // Test kind: collaboration failure-injection test for the disposable migration copy.
    [Fact]
    public void ReplaceTargetApplyReplaceSwallowsDisposableMigrationCopyCleanupFailure()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(targetRoot);
        Directory.CreateDirectory(staging);
        byte[] acyclic = CreateAcyclicBoardBytes();
        File.WriteAllBytes(Path.Combine(staging, FleetBackupFormat.BoardSnapshotPath), acyclic);
        BackupImportPlan plan = PlanFor(
            new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, acyclic));
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var files = new BackupTestFileSystem
        {
            BeforeDeleteDirectory = (path, recursive) =>
                recursive && path.Contains("oc-fleet-replace-staging-", StringComparison.Ordinal)
                    ? new IOException("injected migration copy cleanup failure")
                    : null,
        };
        var target = new SqliteBoardReplaceTarget(
            files,
            new FileBackupRestoreJournalStore(files, restoreDirectory, false),
            restoreDirectory,
            false,
            new SqliteBoardConnectionPool(),
            new SqliteBackupStagedBoardMigrator());

        // Act
        target.ApplyReplace(targetRoot, staging, plan);

        // Assert
        Assert.True(File.Exists(FleetRoot.BoardPath(targetRoot)));
    }

    // Test kind: collaboration failure-injection test for the disposable migration copy.
    [Fact]
    public void ReplaceTargetApplyReplaceWrapsUnexpectedDisposableMigrationFailure()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(FleetRoot.FleetDirPath(targetRoot));
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(FleetRoot.FleetDirPath(targetRoot), FleetBackupFormat.BoardSnapshotPath), "old board");
        byte[] acyclic = CreateAcyclicBoardBytes();
        var stagedBoard = Path.Combine(staging, FleetBackupFormat.BoardSnapshotPath);
        File.WriteAllBytes(stagedBoard, acyclic);
        string targetBefore = SnapshotTree(targetRoot);
        BackupImportPlan plan = PlanFor(
            new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, acyclic));
        var target = new SqliteBoardReplaceTarget(
            TestFiles.FileSystem,
            new SqliteBoardConnectionPool(),
            new UnexpectedFailureStagedBoardMigrator());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => target.ApplyReplace(targetRoot, staging, plan));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Equal("cannot migrate staged board: unexpected migration failure", error.Message);
        Assert.Equal(acyclic, File.ReadAllBytes(stagedBoard));
        Assert.Equal(targetBefore, SnapshotTree(targetRoot));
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
        try
        {
            if (!ready.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new InvalidOperationException("concurrent writers did not reach the readiness gate");
            }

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
        finally
        {
            gate.Set();
            try
            {
                await Task.WhenAll(firstWrite, secondWrite);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Join both writers even after an Arrange or Assert failure without masking it.
            }
        }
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

    private static byte[] CreateAcyclicBoardBytes()
    {
        using var temp = new TempBoard();
        _ = temp.Board.AddTask(new AddTaskRequest { Title = "valid" });
        SqliteConnection.ClearAllPools();
        return File.ReadAllBytes(FleetRoot.BoardPath(temp.Root));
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

    private static byte[] CreateAcyclicPairBoardBytes()
    {
        using var temp = new TempBoard();
        FleetTask a = temp.Board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = temp.Board.AddTask(new AddTaskRequest { Title = "b" });
        _ = temp.Board.AddDependency(a.Id, b.Id);
        SqliteConnection.ClearAllPools();
        return File.ReadAllBytes(FleetRoot.BoardPath(temp.Root));
    }

    private static byte[] CreateCycleRemovedByMigrationBoardBytes()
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
        var path = FleetRoot.BoardPath(temp.Root);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString();
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText =
                """
                DELETE FROM meta WHERE key = 'schema';
                CREATE TRIGGER remove_cycle AFTER INSERT ON meta
                WHEN NEW.key = 'schema'
                BEGIN
                    DELETE FROM deps WHERE task_id = 'T-0002' AND depends_on = 'T-0001';
                END
                """;
            _ = command.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        return File.ReadAllBytes(path);
    }

    private static byte[] CreateMigrationCycleBoardBytes()
    {
        using var temp = new TempBoard();
        FleetTask a = temp.Board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = temp.Board.AddTask(new AddTaskRequest { Title = "b" });
        _ = temp.Board.AddDependency(a.Id, b.Id);
        SqliteConnection.ClearAllPools();
        var path = FleetRoot.BoardPath(temp.Root);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString();
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText =
                """
                DELETE FROM meta WHERE key = 'schema';
                CREATE TRIGGER inject_cycle AFTER INSERT ON meta
                WHEN NEW.key = 'schema'
                BEGIN
                    INSERT INTO deps (task_id, depends_on) VALUES ('T-0002', 'T-0001');
                END
                """;
            _ = command.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        return File.ReadAllBytes(path);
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

    private static BackupImportPlan PlanFor(params BackupArchiveEntry[] entries) =>
        new()
        {
            Manifest = new BackupManifest
            {
                Entries = entries
                    .Select(static entry => new BackupManifestEntry
                    {
                        Path = entry.Path,
                        ByteSize = entry.Content.LongLength,
                        Sha256 = AttachmentRules.ComputeSha256(entry.Content),
                    })
                    .ToArray(),
            },
            Entries = entries,
        };

    private static string SnapshotTree(string root)
    {
        if (!Directory.Exists(root))
        {
            return string.Empty;
        }

        var directories = Directory
            .GetDirectories(root, "*", SearchOption.AllDirectories)
            .Select(path => $"dir:{Path.GetRelativePath(root, path)}");
        var files = Directory
            .GetFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => $"file:{Path.GetRelativePath(root, path)}:{Convert.ToHexString(File.ReadAllBytes(path))}");
        return string.Join("\n", directories.Concat(files).Order(StringComparer.Ordinal));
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

    private sealed class ScriptedLengthFileSystem(Func<string, long> getLength) : IFleetFileSystem
    {
        public int LengthCalls { get; private set; }

        public bool FileExists(string path) =>
            throw new InvalidOperationException("dependency reading must not probe existence first");

        public long GetFileLength(string path)
        {
            LengthCalls++;
            return getLength(path);
        }

        public bool DirectoryExists(string path) => throw new NotSupportedException();

        public string ReadAllText(string path) => throw new NotSupportedException();

        public string ReadAllText(string path, System.Text.Encoding encoding) => throw new NotSupportedException();

        public void WriteAllText(string path, string contents) => throw new NotSupportedException();

        public void WriteAllText(string path, string contents, System.Text.Encoding encoding) =>
            throw new NotSupportedException();

        public void AppendAllText(string path, string contents, System.Text.Encoding encoding) =>
            throw new NotSupportedException();

        public byte[] ReadAllBytes(string path) => throw new NotSupportedException();

        public byte[] ReadAllBytesShared(string path) => throw new NotSupportedException();

        public void WriteAllBytes(string path, byte[] content) => throw new NotSupportedException();

        public void Move(string source, string destination) => throw new NotSupportedException();

        public void MoveWithoutOverwrite(string source, string destination) => throw new NotSupportedException();

        public void MoveDirectory(string source, string destination) => throw new NotSupportedException();

        public void DeleteFile(string path) => throw new NotSupportedException();

        public void DeleteDirectory(string path, bool recursive) => throw new NotSupportedException();

        public void CreateDirectory(string path) => throw new NotSupportedException();

        public string NewTemporaryPath(string prefix, string extension) => throw new NotSupportedException();

        public IReadOnlyList<string> GetFileSystemEntries(string path) => throw new NotSupportedException();

        public void CreatePrivateDirectory(string path) => throw new NotSupportedException();

        public Stream OpenExclusive(string path) => throw new NotSupportedException();

        public int ProcessId => throw new NotSupportedException();

        public string NewLine => throw new NotSupportedException();

        public string HomeDirectory => throw new NotSupportedException();
    }

    private sealed class PassThroughStagedBoardMigrator : IBackupStagedBoardMigrator
    {
        public void Migrate(string stagingRoot) => _ = stagingRoot;
    }

    private sealed class CycleIntroducingStagedBoardMigrator : IBackupStagedBoardMigrator
    {
        public void Migrate(string stagingRoot)
        {
            var boardPath = Path.Combine(stagingRoot, FleetBackupFormat.BoardSnapshotPath);
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = boardPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString();
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO deps (task_id, depends_on) VALUES ('T-0002', 'T-0001')";
            _ = command.ExecuteNonQuery();
        }
    }

    private sealed class UnexpectedFailureStagedBoardMigrator : IBackupStagedBoardMigrator
    {
        public void Migrate(string stagingRoot)
        {
            _ = stagingRoot;
            throw new InvalidOperationException("unexpected migration failure");
        }
    }

    private sealed class ThrowingStagedBoardMigrator : IBackupStagedBoardMigrator
    {
        public void Migrate(string stagingRoot)
        {
            _ = stagingRoot;
            throw new FleetException("migration failed", "backup_import_failed");
        }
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
