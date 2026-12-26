using System.Text.Json;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for the pure record validation and phase derivation.
/// </summary>
// Test kind: state-based unit tests of the pure record rules (validation,
// event kind names and phase read model); no collaborators are involved.
public sealed class TddRulesTests
{
    [Theory]
    [InlineData(TddKind.Red, "dotnet test", new[] { "A.B" }, "", null)]
    [InlineData(TddKind.Green, "dotnet test", new string[0], "", null)]
    [InlineData(TddKind.Skip, "", new string[0], "docs only", null)]
    [InlineData(TddKind.Red, " ", new[] { "A.B" }, "", "command")]
    [InlineData(TddKind.Green, "", new string[0], "", "command")]
    [InlineData(TddKind.Red, "dotnet test", new string[0], "", "failing tests")]
    [InlineData(TddKind.Red, "dotnet test", new[] { " " }, "", "failing tests")]
    [InlineData(TddKind.Skip, "", new string[0], "  ", "reason")]
    [InlineData(TddKind.Map, "", new[] { "A.B" }, "done", null)]
    [InlineData(TddKind.Map, "", new[] { "A.B" }, " ", "criterion")]
    [InlineData(TddKind.Map, "", new string[0], "done", "tests that prove")]
    [InlineData(TddKind.Map, "", new[] { " " }, "done", "tests that prove")]
    [InlineData(TddKind.Revert, "dotnet test", new[] { "A.B" }, "", null)]
    [InlineData(TddKind.Revert, " ", new[] { "A.B" }, "", "command")]
    [InlineData(TddKind.Revert, "dotnet test", new string[0], "", "fail without the change")]
    public void ValidateReportsTheFirstMissingField(TddKind kind, string command, string[] tests, string reason, string? missing)
    {
        // Arrange
        var request = new TddRecordRequest { Kind = kind, Command = command, Tests = tests, Reason = reason };

        // Act
        var problem = TddRules.Validate(request);

        // Assert
        Assert.Equal(missing is null, problem is null);
        if (missing is not null)
        {
            Assert.Contains(missing, problem);
        }
    }

    [Theory]
    [InlineData("tdd_red", "red")]
    [InlineData("tdd_green", "green")]
    [InlineData("tdd_skip", "skipped")]
    [InlineData("tdd_map", "mapped")]
    [InlineData("tdd_revert", "reverted")]
    [InlineData("checkpoint", "none")]
    public void PhaseOfEventKindMapsRecordKinds(string kind, string phase) =>
        Assert.Equal(phase, TddRules.PhaseOf(kind));

    [Theory]
    [InlineData(TddKind.Red, "tdd_red")]
    [InlineData(TddKind.Green, "tdd_green")]
    [InlineData(TddKind.Skip, "tdd_skip")]
    [InlineData(TddKind.Map, "tdd_map")]
    [InlineData(TddKind.Revert, "tdd_revert")]
    public void EventKindNamesTheRecord(TddKind kind, string name) =>
        Assert.Equal(name, TddRules.EventKind(kind));

    [Fact]
    public void EventKindRejectsAnUndefinedKind() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => TddRules.EventKind((TddKind)99));
}

/// <summary>
/// Collaboration tests over a real board and a real git worktree: records are
/// stored as task events, the phase is derived from them, and submit is
/// unchanged by their absence.
/// </summary>
public sealed class TddRecordsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "oc-fleet-tdd-" + Guid.NewGuid().ToString("N"));

    public TddRecordsTests()
    {
        Directory.CreateDirectory(_root);
        GitRunner.Ensure(_root, "init", "-q", "--initial-branch=main");
        GitRunner.Ensure(_root, "config", "user.email", "fleet@example.test");
        GitRunner.Ensure(_root, "config", "user.name", "Fleet Test");
        GitRunner.Ensure(_root, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(_root, "README.md"), "test\n");
        GitRunner.Ensure(_root, "add", "README.md");
        GitRunner.Ensure(_root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
        _ = FleetInitializer.Initialize(_root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temporary repository is harmless.
        }
    }

    [Fact]
    public void ConfigDefaultsTddOnAndInitSeedsIt()
    {
        // Arrange
        var path = Path.Combine(_root, ".fleet", "config.json");

        // Act
        var json = File.ReadAllText(path);

        // Assert
        Assert.True(new FleetConfig().TddEnabled);
        Assert.True(JsonElement.Parse(json).GetProperty("tdd_enabled").GetBoolean());
    }

    [Fact]
    public void ConfigSwitchCanBeRelaxed()
    {
        // Arrange
        var config = FleetConfig.Parse("""{"tdd_enabled":false}""", "config.json", TestFiles.FileSystem);

        // Act
        var enabled = config.TddEnabled;

        // Assert
        Assert.False(enabled);
    }

    [Fact]
    public void NewTaskHasNoPhase()
    {
        // Arrange
        FleetBoard board = TestBoards.Open(_root);

        // Act
        FleetTask task = Claimed(board);

        // Assert
        Assert.Equal("none", task.TddPhase);
    }

    [Fact]
    public void RedThenGreenAdvancesThePhaseAndRecordsTheHead()
    {
        // Arrange
        FleetBoard board = TestBoards.Open(_root);
        FleetTask task = Claimed(board);
        var head = GitRunner.Ensure(task.Worktree!, "rev-parse", "HEAD").StdOut;

        // Act
        FleetTask red = board.RecordTdd(task.Id, new TddRecordRequest
        {
            Kind = TddKind.Red,
            Command = "dotnet test",
            Tests = ["A.B", " C.D "],
            Reason = "assertion failed",
        });
        FleetTask green = board.RecordTdd(task.Id, new TddRecordRequest { Kind = TddKind.Green, Command = "dotnet test" });

        // Assert
        Assert.Equal("red", red.TddPhase);
        Assert.Equal("green", green.TddPhase);
        TaskEventRecord[] events = board.GetTask(task.Id, includeReviews: true).Events!.Where(e => e.Kind.StartsWith("tdd_", StringComparison.Ordinal)).ToArray();
        Assert.Equal(["tdd_green", "tdd_red"], events.Select(e => e.Kind));
        using var data = JsonDocument.Parse(events[1].Data.GetRawText());
        Assert.Equal(head, data.RootElement.GetProperty("head_sha").GetString());
        Assert.Equal("dotnet test", data.RootElement.GetProperty("command").GetString());
        Assert.Equal(["A.B", "C.D"], data.RootElement.GetProperty("tests").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("assertion failed", data.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public void SkipRecordsAReasonAndDerivesSkipped()
    {
        // Arrange
        FleetBoard board = TestBoards.Open(_root);
        FleetTask task = Claimed(board);

        // Act
        FleetTask skipped = board.RecordTdd(task.Id, new TddRecordRequest { Kind = TddKind.Skip, Reason = "docs only" });

        // Assert
        Assert.Equal("skipped", skipped.TddPhase);
        Assert.Equal("skipped", board.ListTasks().Single(t => t.Id == task.Id).TddPhase);
    }

    [Fact]
    public void InvalidRecordIsRejectedAndNothingIsStored()
    {
        // Arrange
        FleetBoard board = TestBoards.Open(_root);
        FleetTask task = Claimed(board);

        // Act
        FleetException error = Assert.Throws<FleetException>(() =>
            board.RecordTdd(task.Id, new TddRecordRequest { Kind = TddKind.Red, Command = "x" }));

        // Assert
        Assert.Equal("invalid_tdd_record", error.Code);
        Assert.Equal("none", board.GetTask(task.Id).TddPhase);
    }

    [Fact]
    public void RecordingOnAnUnknownTaskFails()
    {
        // Arrange
        FleetBoard board = TestBoards.Open(_root);

        // Act
        FleetException error = Assert.Throws<FleetException>(() =>
            board.RecordTdd("T-9999", new TddRecordRequest { Kind = TddKind.Skip, Reason = "r" }));

        // Assert
        Assert.Equal("unknown_task", error.Code);
    }

    [Fact]
    public void RecordingOnATaskThatIsNotInProgressFails()
    {
        // Arrange
        FleetBoard board = TestBoards.Open(_root);
        FleetTask ready = board.AddTask(new AddTaskRequest { Title = "idle", Acceptance = "done", Ready = true });

        // Act
        FleetException error = Assert.Throws<FleetException>(() =>
            board.RecordTdd(ready.Id, new TddRecordRequest { Kind = TddKind.Skip, Reason = "r" }));

        // Assert
        Assert.Equal("invalid_state", error.Code);
    }

    [Fact]
    public void RecordIsRejectedWhenTheTaskLeavesProgressAfterTheHeadRead()
    {
        // Arrange
        var hook = new HeadReadHook();
        FleetBoard board = TestBoards.Open(_root, hook);
        FleetTask task = Claimed(board);
        hook.OnHeadRead = () => _ = TestBoards.Open(_root).Handoff(task.Id, "paused", "resume");

        // Act
        FleetException error = Assert.Throws<FleetException>(() =>
            board.RecordTdd(task.Id, new TddRecordRequest { Kind = TddKind.Skip, Reason = "docs" }));

        // Assert
        Assert.Equal("invalid_state", error.Code);
        IReadOnlyList<TaskEventRecord> events = board.GetTask(task.Id, includeReviews: true).Events!;
        Assert.DoesNotContain(events, e => e.Kind.StartsWith("tdd_", StringComparison.Ordinal));
    }

    [Fact]
    public void StatusInFlightEntriesCarryTheTddPhaseOfEachTask()
    {
        // Arrange
        // Pin a fixed WIP cap so the four claims never depend on host-derived capacity.
        File.WriteAllText(Path.Combine(_root, ".fleet", "config.json"), """{"wip":{"doing":4}}""");
        FleetBoard board = TestBoards.Open(_root);
        FleetTask red = Claimed(board);
        FleetTask green = Claimed(board);
        FleetTask skipped = Claimed(board);
        FleetTask untouched = Claimed(board);
        _ = board.RecordTdd(red.Id, new TddRecordRequest { Kind = TddKind.Red, Command = "t", Tests = ["A.B"], Reason = "fails" });
        _ = board.RecordTdd(green.Id, new TddRecordRequest { Kind = TddKind.Red, Command = "t", Tests = ["A.B"], Reason = "fails" });
        _ = board.RecordTdd(green.Id, new TddRecordRequest { Kind = TddKind.Green, Command = "t" });
        _ = board.RecordTdd(skipped.Id, new TddRecordRequest { Kind = TddKind.Skip, Reason = "docs" });

        // Act
        var phases = board.StatusSummary().InFlight.ToDictionary(static entry => entry.Id, static entry => entry.TddPhase);

        // Assert
        Assert.Equal("red", phases[red.Id]);
        Assert.Equal("green", phases[green.Id]);
        Assert.Equal("skipped", phases[skipped.Id]);
        Assert.Equal("none", phases[untouched.Id]);
    }

    [Fact]
    public void StatusSerializesTheInFlightTddPhase()
    {
        // Arrange
        FleetBoard board = TestBoards.Open(_root);
        FleetTask task = Claimed(board);
        _ = board.RecordTdd(task.Id, new TddRecordRequest { Kind = TddKind.Skip, Reason = "docs" });

        // Act
        var json = JsonSerializer.Serialize(board.StatusSummary().InFlight.Single(), FleetJson.Options);

        // Assert
        Assert.Equal("skipped", JsonElement.Parse(json).GetProperty("tdd_phase").GetString());
    }

    [Fact]
    public void RecordOnATaskWithoutAWorktreeStoresNoHead()
    {
        // Arrange
        FleetBoard board = TestBoards.Open(_root);
        FleetTask task = Claimed(board);
        Directory.Delete(task.Worktree!, recursive: true);

        // Act
        _ = board.RecordTdd(task.Id, new TddRecordRequest { Kind = TddKind.Skip, Reason = "docs" });

        // Assert
        IReadOnlyList<TaskEventRecord> events = board.GetTask(task.Id, includeReviews: true).Events!;
        using var data = JsonDocument.Parse(events.Last(e => e.Kind == "tdd_skip").Data.GetRawText());
        Assert.Equal(JsonValueKind.Null, data.RootElement.GetProperty("head_sha").ValueKind);
    }

    [Fact]
    public void SubmitIsUnchangedWhenNoRecordExistsAndTheSwitchIsOff()
    {
        // Arrange
        TddGateSwitch.Off(_root);
        FleetBoard board = TestBoards.Open(_root);
        FleetTask task = Claimed(board);

        // Act
        FleetTask submitted = board.Submit(task.Id, "done", evidence: "e");

        // Assert
        Assert.Equal(TaskStatus.Review, submitted.Status);
    }

    /// <summary>Real git whose head read can run a hook, to model a concurrent change before the write.</summary>
    private sealed class HeadReadHook : IGit
    {
        private readonly SystemGitProbe _inner = new();

        public Action? OnHeadRead { get; set; }

        public GitResult Run(string root, params string[] arguments) => _inner.Run(root, arguments);

        public string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null)
        {
            var head = _inner.Out(root, arguments, fallback);
            if (arguments.Count > 0 && arguments[0] == "rev-parse")
            {
                OnHeadRead?.Invoke();
            }

            return head;
        }

        public bool BranchExists(string root, string branch) => _inner.BranchExists(root, branch);

        public bool RefExists(string root, string reference) => _inner.RefExists(root, reference);

        public string? CurrentBranch(string root) => _inner.CurrentBranch(root);

        public bool IsInsideWorkTree(string root) => _inner.IsInsideWorkTree(root);

        public PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000) =>
            _inner.ListPaths(root, sampleLimit, timeoutMilliseconds);
    }

    private static FleetTask Claimed(FleetBoard board)
    {
        FleetTask added = board.AddTask(new AddTaskRequest { Title = "work", Acceptance = "done", Ready = true });
        return board.ClaimTask(added.Id);
    }
}
