using OcFleet.Cli;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Tests in this suite are split by kind:
/// - collaboration tests inject recording query and command ports into the
///   real dispatch facade and prove each CLI command reaches exactly one port
///   method;
/// - contract tests open the production composition root over a real SQLite
///   board and assert the read/write behavior clients rely on;
/// - the read and write cases together prove read commands never touch a
///   write port and commands never touch a query port.
/// </summary>
public sealed class CliDispatchCoverageTests
{
    [Theory]
    [InlineData("list", "read", "ReadTasks")]
    [InlineData("show", "read", "ReadTask")]
    [InlineData("status", "read", "ReadStatus")]
    [InlineData("render", "read", "ReadStatus,ReadBoardCards")]
    [InlineData("assumptions", "metrics", "ReadAssumptions")]
    [InlineData("stats", "metrics", "ReadStats")]
    public void ReadCommandRoutesToQueryHandlersAndNeverReachesWritePorts(
        string command,
        string expected,
        string expectedCalls)
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        var read = new RecordingReadPort();
        var metrics = new RecordingMetricsReadPort();
        var writes = new RecordingWritePort();
        var taskWrites = new RecordingTaskCommandPort();
        var adapter = new OcFleet.Cli.FleetBoardAdapter(
            board,
            new BoardQueryHandler(read),
            new BoardCommandHandler(writes),
            new BoardTaskCommandHandler(taskWrites),
            new BoardMetricsQueryHandler(metrics));

        // Act
        RunRead(adapter, command);

        // Assert
        if (expected == "read")
        {
            Assert.Equal(expectedCalls.Split(','), read.Calls);
            Assert.Empty(metrics.Calls);
        }
        else
        {
            Assert.Equal(expectedCalls.Split(','), metrics.Calls);
            Assert.Empty(read.Calls);
        }

        Assert.Empty(writes.Calls);
        Assert.Empty(taskWrites.Calls);
    }

    [Theory]
    [InlineData("add", "write", "AddTask")]
    [InlineData("refine", "write", "Refine")]
    [InlineData("claim-next", "write", "ClaimNext")]
    [InlineData("claim", "write", "Claim")]
    [InlineData("submit", "write", "Submit")]
    [InlineData("finish", "write", "Finish")]
    [InlineData("block", "write", "Block")]
    [InlineData("dep", "task", "AddDependency")]
    [InlineData("attach", "task", "AttachSession")]
    [InlineData("heartbeat", "task", "Heartbeat")]
    [InlineData("checkpoint", "task", "Checkpoint")]
    [InlineData("handoff", "task", "Handoff")]
    [InlineData("review", "task", "RecordReview")]
    [InlineData("verify", "task", "RecordVerification")]
    [InlineData("integrate", "task", "Integrate")]
    [InlineData("gc", "task", "GarbageCollect")]
    [InlineData("unblock", "task", "Unblock")]
    [InlineData("retry", "task", "Retry")]
    [InlineData("recover", "task", "Recover")]
    [InlineData("assume", "task", "AddAssumption")]
    public void CommandRoutesToCommandHandlersAndNeverReachesQueryHandlers(
        string command,
        string expected,
        string expectedCall)
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        var read = new RecordingReadPort();
        var metrics = new RecordingMetricsReadPort();
        var writes = new RecordingWritePort();
        var taskWrites = new RecordingTaskCommandPort();
        var adapter = new OcFleet.Cli.FleetBoardAdapter(
            board,
            new BoardQueryHandler(read),
            new BoardCommandHandler(writes),
            new BoardTaskCommandHandler(taskWrites),
            new BoardMetricsQueryHandler(metrics));

        // Act
        RunCommand(adapter, command);

        // Assert
        if (expected == "write")
        {
            Assert.Equal([expectedCall], writes.Calls);
            Assert.Empty(taskWrites.Calls);
        }
        else
        {
            Assert.Equal([expectedCall], taskWrites.Calls);
            Assert.Empty(writes.Calls);
        }

        Assert.Empty(read.Calls);
        Assert.Empty(metrics.Calls);
    }

    [Fact]
    public void CompositionRootRoutesCommandThroughCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var git = new SystemGitProbe();
        IBoard board = new OcFleet.Cli.FleetBoardSource(
            new FleetRootLocator(git, TestFiles.FileSystem),
            TestBoards.Source(git)).Open(repo.Root);

        // Act
        FleetTask created = board.AddTask(new AddTaskRequest
        {
            Title = "Contract task",
            Acceptance = "done",
            Ready = true,
        });

        // Assert
        Assert.Equal("Contract task", created.Title);
        Assert.Contains(created.Id, board.ListTasks(null, false, null).Select(task => task.Id));
    }

    [Fact]
    public void CompositionRootRoutesStatusQueryThroughQueryHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var git = new SystemGitProbe();
        IBoard board = new OcFleet.Cli.FleetBoardSource(
            new FleetRootLocator(git, TestFiles.FileSystem),
            TestBoards.Source(git)).Open(repo.Root);

        // Act
        BoardStatus status = board.StatusSummary();

        // Assert
        Assert.Equal(repo.Root, status.Root);
        Assert.Equal(0, status.Counts.Ready);
    }

    // Test kind: contract test pinning CLI verify dispatch and no writes.
    [Fact]
    public void CliVerifyOnlyPinsTheReadOnlyVerifyHandlerAndLeavesTheTargetUntouched()
    {
        // Arrange
        using var repo = new TempRepo();
        var archive = Path.Combine(repo.Root, "verify.zip");
        var snapshot = new SqliteBoardSnapshotPort().Capture(repo.Root);
        ExportFleetPlan plan = BackupArchivePlan.Create(
            [new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, snapshot)],
            includesConfig: false,
            warnings: []);
        new ZipBackupArchive().Write(archive, plan);
        var target = Path.Combine(repo.Root, "verify-target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "marker.txt"), "keep");
        var console = new RecordingCliConsole();
        var environment = new FixedCliEnvironment(target);
        var roots = new RecordingCliRoots();
        var queries = new VerifyOnlyQueryPort(
            new VerifyFleetHandler(new ZipBackupArchiveReader(), new BackupArchiveValidator()));
        var commands = new RecordingBackupCommandPort();
        var host = new CliHost(
            console,
            environment,
            roots,
            null!,
            null!,
            null!,
            null!,
            queries,
            commands);

        // Act
        var code = host.Run(["import", archive, "--verify-only", "--root", target]);

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(archive, Assert.Single(queries.Verified));
        Assert.Empty(commands.Calls);
        Assert.Empty(roots.Calls);
        Assert.Contains("manifest: valid  checksums: valid  attachments: none (0)", console.Output, StringComparison.Ordinal);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "marker.txt")));
        Assert.Equal(
            ["marker.txt"],
            Directory.GetFileSystemEntries(target).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // Test kind: contract test pinning CLI import to the command handler.
    [Fact]
    public void CliImportPinsTheCommandImportHandlerAndNeverCallsTheQueryPort()
    {
        // Arrange
        using var repo = new TempRepo();
        var archive = Path.Combine(repo.Root, "import.zip");
        var snapshot = new SqliteBoardSnapshotPort().Capture(repo.Root);
        ExportFleetPlan plan = BackupArchivePlan.Create(
            [new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, snapshot)],
            includesConfig: false,
            warnings: []);
        new ZipBackupArchive().Write(archive, plan);
        var target = Path.Combine(repo.Root, "imported-target");
        Directory.CreateDirectory(target);
        IFleetFileSystem files = TestFiles.FileSystem;
        var reader = new ZipBackupArchiveReader(files);
        var validator = new BackupArchiveValidator();
        var staged = new SqliteBackupStagedBoardValidator(files);
        var locks = new FileBackupLock(files);
        var journal = new FileBackupRestoreJournalStore(files);
        var replaceTarget = new SqliteBoardReplaceTarget(
            files,
            journal,
            staged,
            new SqliteBoardConnectionPool(),
            new SqliteBackupStagedBoardMigrator());
        var commands = new FleetBackupCommandAdapter(
            new ImportFleetHandler(
                reader,
                validator,
                staged,
                new SqliteBoardImportTarget(files, replaceTarget),
                locks),
            new RestoreFleetHandler(reader, validator, staged, replaceTarget, locks));
        var console = new RecordingCliConsole();
        var environment = new FixedCliEnvironment(target);
        var roots = new RecordingCliRoots();
        var queries = new RecordingBackupQueryPort();
        var host = new CliHost(
            console,
            environment,
            roots,
            null!,
            null!,
            null!,
            null!,
            queries,
            commands);

        // Act
        var code = host.Run(["import", archive]);

        // Assert
        Assert.Equal(0, code);
        Assert.Empty(queries.Calls);
        Assert.Empty(roots.Calls);
        Assert.Equal($"imported 1 entries: {archive}", console.Output);
        Assert.True(File.Exists(FleetRoot.BoardPath(target)));
    }

    private static void RunRead(OcFleet.Cli.FleetBoardAdapter board, string command)
    {
        switch (command)
        {
            case "list":
                _ = board.ListTasks(TaskStatus.Ready, ready: true, limit: 10);
                break;
            case "show":
                _ = board.GetTask("T-0001", includeReviews: true);
                break;
            case "status":
                _ = board.StatusSummary();
                break;
            case "render":
                _ = board.Render("text");
                break;
            case "assumptions":
                _ = board.ListAssumptions();
                break;
            case "stats":
                _ = board.Stats();
                break;
            default:
                throw new InvalidOperationException($"unknown read command {command}");
        }
    }

    private static void RunCommand(OcFleet.Cli.FleetBoardAdapter board, string command)
    {
        if (RunTaskCommand(board, command))
        {
            return;
        }

        if (RunWorkflowCommand(board, command))
        {
            return;
        }

        RunDeliveryCommand(board, command);
    }

    private static bool RunTaskCommand(OcFleet.Cli.FleetBoardAdapter board, string command)
    {
        switch (command)
        {
            case "add":
                _ = board.AddTask(new AddTaskRequest { Title = "Task" });
                return true;
            case "refine":
                _ = board.Refine("T-0001", ready: true, new UpdateTaskRequest());
                return true;
            case "claim-next":
                _ = board.ClaimNext("worker", "session", 10);
                return true;
            case "claim":
                _ = board.ClaimTask("T-0001", "worker", "session", 10);
                return true;
            case "submit":
                _ = board.Submit("T-0001", "summary", "head", "evidence", ["test => ok"]);
                return true;
            case "finish":
                _ = board.Finish("T-0001", "summary", degradedReview: null, force: false);
                return true;
            case "block":
                _ = board.BlockTask("T-0001", "reason");
                return true;
            default:
                return false;
        }
    }

    private static bool RunWorkflowCommand(OcFleet.Cli.FleetBoardAdapter board, string command)
    {
        switch (command)
        {
            case "dep":
                _ = board.AddDependency("T-0001", "T-0000");
                return true;
            case "attach":
                _ = board.AttachSession("T-0001", "session");
                return true;
            case "heartbeat":
                _ = board.Heartbeat("T-0001", 10);
                return true;
            case "checkpoint":
                _ = board.Checkpoint("T-0001", "note", "next", extendLease: true);
                return true;
            case "handoff":
                _ = board.Handoff("T-0001", "note", "next");
                return true;
            case "review":
                _ = board.RecordReview(
                    "T-0001",
                    "primary",
                    ReviewVerdict.Approve,
                    model: null,
                    "summary",
                    "findings",
                    "session");
                return true;
            case "verify":
                _ = board.RecordVerification("T-0001", VerificationStatus.Pass, "evidence", "session");
                return true;
            default:
                return false;
        }
    }

    private static void RunDeliveryCommand(OcFleet.Cli.FleetBoardAdapter board, string command)
    {
        switch (command)
        {
            case "integrate":
                _ = board.Integrate(["T-0001"], auto: false, test: null, promote: null, createConflictTasks: true);
                return;
            case "gc":
                _ = board.GarbageCollect(force: false, dryRun: true);
                return;
            case "unblock":
                _ = board.Unblock("T-0001");
                return;
            case "retry":
                _ = board.Retry("T-0001");
                return;
            case "recover":
                _ = board.Recover();
                return;
            case "assume":
                _ = board.AddAssumption("text", "why", "T-0001", reversible: true);
                return;
            default:
                throw new InvalidOperationException($"unknown command {command}");
        }
    }

    private static FleetTask MakeTask() => new()
    {
        Id = "T-0001",
        Title = "Task",
        Status = TaskStatus.Ready,
        Priority = 50,
        Size = TaskSize.S,
        Risk = TaskRisk.Standard,
        ReviewCount = 1,
        VerifyRequired = false,
        Iteration = 1,
        Acceptance = "done",
        Touches = [],
        CreatedAt = "2026-01-01T00:00:00Z",
        UpdatedAt = "2026-01-01T00:00:00Z",
    };

    private sealed class RecordingReadPort : IBoardReadPort
    {
        public List<string> Calls { get; } = [];

        public BoardStatus Status { get; } = new()
        {
            Root = "/repo",
            Counts = new StatusCounts(),
            Wip = new WipStatus(),
            GeneratedAt = "2026-01-01T00:00:00Z",
        };

        public IReadOnlyList<FleetTask> Tasks { get; } = [MakeTask()];
        public string? TagFilter { get; private set; }

        public FleetTask TaskValue { get; } = MakeTask();

        public IReadOnlyList<BoardTask> Cards { get; } = [];

        public BoardStatus ReadStatus()
        {
            Calls.Add(nameof(ReadStatus));
            return Status;
        }

        public IReadOnlyList<FleetTask> ReadTasks(
            TaskStatus? status,
            bool readyOnly,
            int? limit,
            bool includeArchived,
            int? offset,
            string? tag = null)
        {
            Calls.Add(nameof(ReadTasks));
            TagFilter = tag;
            return Tasks;
        }

        public FleetTask ReadTask(string taskId, bool includeReviews, bool includeAttachments)
        {
            Calls.Add(nameof(ReadTask));
            return TaskValue;
        }

        public IReadOnlyList<BoardTask> ReadBoardCards()
        {
            Calls.Add(nameof(ReadBoardCards));
            return Cards;
        }
    }

    private sealed class RecordingMetricsReadPort : IBoardMetricsReadPort
    {
        public List<string> Calls { get; } = [];

        public StatsResult StatsValue { get; } = new() { Counts = new StatusCounts() };

        public IReadOnlyList<AssumptionRecord> Assumptions { get; } =
            [new AssumptionRecord { At = "2026-01-01T00:00:00Z", Text = "assumption" }];

        public StatsResult ReadStats()
        {
            Calls.Add(nameof(ReadStats));
            return StatsValue;
        }

        public IReadOnlyList<AssumptionRecord> ReadAssumptions()
        {
            Calls.Add(nameof(ReadAssumptions));
            return Assumptions;
        }
    }

    private sealed class RecordingWritePort : IBoardWritePort
    {
        public List<string> Calls { get; } = [];

        public FleetTask TaskValue { get; } = MakeTask();

        public FleetTask AddTask(AddTaskRequest request)
        {
            Calls.Add(nameof(AddTask));
            return TaskValue;
        }

        public FleetTask UpdateTask(string taskId, UpdateTaskRequest request)
        {
            Calls.Add(nameof(UpdateTask));
            return TaskValue;
        }

        public FleetTask Refine(string taskId, bool ready, string actor, UpdateTaskRequest changes)
        {
            Calls.Add(nameof(Refine));
            return TaskValue;
        }

        public FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes)
        {
            Calls.Add(nameof(ClaimNext));
            return TaskValue;
        }

        public FleetTask Claim(string taskId, string owner, string? session, int? leaseMinutes)
        {
            Calls.Add(nameof(Claim));
            return TaskValue;
        }

        public FleetTask Submit(
            string taskId,
            string summary,
            string? head,
            string evidence,
            IReadOnlyList<string> tests)
        {
            Calls.Add(nameof(Submit));
            return TaskValue;
        }

        public FleetTask Finish(string taskId, string summary, string? degradedReview, bool force)
        {
            Calls.Add(nameof(Finish));
            return TaskValue;
        }

        public FleetTask Archive(string taskId, string reason, string actor)
        {
            Calls.Add(nameof(Archive));
            return TaskValue;
        }

        public FleetTask Block(string taskId, string reason, string actor)
        {
            Calls.Add(nameof(Block));
            return TaskValue;
        }
    }

    private sealed class RecordingTaskCommandPort : OcFleet.Cli.IBoardTaskCommandPort
    {
        public List<string> Calls { get; } = [];

        public FleetTask TaskValue { get; } = MakeTask();

        public IntegrationResult Integration { get; } = new();

        public GcResult Gc { get; } = new();

        public IReadOnlyList<RecoveredTask> Recovered { get; } = [];

        public AssumptionRecord Assumption { get; } =
            new() { At = "2026-01-01T00:00:00Z", Text = "assumption" };

        public FleetTask AddDependency(string id, string dependsOn)
        {
            Calls.Add(nameof(AddDependency));
            return TaskValue;
        }

        public FleetTask AttachSession(string id, string session)
        {
            Calls.Add(nameof(AttachSession));
            return TaskValue;
        }

        public FleetTask Heartbeat(string id, int? minutes)
        {
            Calls.Add(nameof(Heartbeat));
            return TaskValue;
        }

        public FleetTask Checkpoint(string id, string note, string next, bool extendLease)
        {
            Calls.Add(nameof(Checkpoint));
            return TaskValue;
        }

        public FleetTask Handoff(string id, string note, string next)
        {
            Calls.Add(nameof(Handoff));
            return TaskValue;
        }

        public FleetTask RecordReview(
            string id,
            string family,
            ReviewVerdict verdict,
            string? model,
            string summary,
            string findings,
            string? session)
        {
            Calls.Add(nameof(RecordReview));
            return TaskValue;
        }

        public FleetTask RecordVerification(
            string id,
            VerificationStatus status,
            string evidence,
            string? session)
        {
            Calls.Add(nameof(RecordVerification));
            return TaskValue;
        }

        public IntegrationResult Integrate(
            IReadOnlyList<string>? tasks,
            bool auto,
            string? test,
            bool? promote,
            bool createConflictTasks)
        {
            Calls.Add(nameof(Integrate));
            return Integration;
        }

        public GcResult GarbageCollect(bool force, bool dryRun)
        {
            Calls.Add(nameof(GarbageCollect));
            return Gc;
        }

        public FleetTask Unblock(string id)
        {
            Calls.Add(nameof(Unblock));
            return TaskValue;
        }

        public FleetTask Retry(string id)
        {
            Calls.Add(nameof(Retry));
            return TaskValue;
        }

        public IReadOnlyList<RecoveredTask> Recover()
        {
            Calls.Add(nameof(Recover));
            return Recovered;
        }

        public AssumptionRecord AddAssumption(string text, string why, string? taskId, bool reversible)
        {
            Calls.Add(nameof(AddAssumption));
            return Assumption;
        }
    }

    private sealed class RecordingCliConsole : OcFleet.Cli.ICliConsole
    {
        public List<string> Lines { get; } = [];

        public List<string> Errors { get; } = [];

        public string Output => string.Join(Environment.NewLine, Lines);

        public void WriteLine(string text) => Lines.Add(text);

        public void WriteErrorLine(string text) => Errors.Add(text);
    }

    private sealed class FixedCliEnvironment(string currentDirectory) : OcFleet.Cli.ICliEnvironment
    {
        public string CurrentDirectory => currentDirectory;

        public string HomeDirectory => "/home/test";

        public string? GetEnvironmentVariable(string name) => null;

        public bool DirectoryExists(string? path) => false;
    }

    private sealed class RecordingCliRoots : IRootLocator
    {
        public List<string?> Calls { get; } = [];

        public string Find(string? explicitRoot)
        {
            Calls.Add(explicitRoot);
            return "/unused";
        }
    }

    private sealed class VerifyOnlyQueryPort(VerifyFleetHandler verify) : IBackupQueryPort
    {
        public List<string> Verified { get; } = [];

        public ExportFleetResult Export(string root, string archive, bool includeConfig) =>
            throw new InvalidOperationException("export is not expected in a verify-only path");

        public VerifyFleetResult Verify(string archive)
        {
            Verified.Add(archive);
            return FleetBackupVerify.Execute(archive, verify);
        }
    }

    private sealed class RecordingBackupQueryPort : IBackupQueryPort
    {
        public List<string> Calls { get; } = [];

        public ExportFleetResult Export(string root, string archive, bool includeConfig)
        {
            Calls.Add($"export:{root}:{archive}:{includeConfig}");
            throw new InvalidOperationException("export is not expected in an import path");
        }

        public VerifyFleetResult Verify(string archive)
        {
            Calls.Add($"verify:{archive}");
            throw new InvalidOperationException("verify is not expected in an import path");
        }
    }

    private sealed class RecordingBackupCommandPort : IBackupCommandPort
    {
        public List<string> Calls { get; } = [];

        public ImportFleetResult Import(string root, string archive)
        {
            Calls.Add($"import:{root}:{archive}");
            throw new InvalidOperationException("import is not expected in a verify-only path");
        }

        public ImportFleetResult Replace(string root, string archive)
        {
            Calls.Add($"replace:{root}:{archive}");
            throw new InvalidOperationException("replace is not expected in a verify-only path");
        }
    }

    private sealed class TempRepo : IDisposable
    {
        public TempRepo()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-cli-dispatch-" + Guid.NewGuid().ToString("N"));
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
}
