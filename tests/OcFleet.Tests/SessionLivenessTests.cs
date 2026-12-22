using System.Text.Json;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for the owner liveness readings, the map parser, and
/// the status projection. No collaborator or external boundary is involved.
/// </summary>
public sealed class SessionLivenessReadingTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);

    [Fact]
    public void MissingIsDeadAndAliveAndUnknownNeverAre()
    {
        Assert.True(SessionLiveness.Missing.IsDead(Now, Grace));
        Assert.False(SessionLiveness.Alive.IsDead(Now, Grace));
        Assert.False(SessionLiveness.Unknown.IsDead(Now, Grace));
    }

    [Theory]
    [InlineData(11, true)]
    [InlineData(10, false)]
    [InlineData(1, false)]
    public void IdleIsDeadOnlyPastGrace(int idleMinutes, bool dead)
    {
        var reading = SessionLiveness.IdleFor(Now.AddMinutes(-idleMinutes));

        Assert.Equal(dead, reading.IsDead(Now, Grace));
    }

    [Fact]
    public void IdleWithoutATimestampIsNeverDead()
    {
        Assert.False(new SessionLiveness(SessionLivenessState.Idle).IsDead(Now, Grace));
    }

    [Theory]
    [InlineData(SessionLivenessState.Alive, "alive")]
    [InlineData(SessionLivenessState.Missing, "missing")]
    [InlineData(SessionLivenessState.Idle, "idle")]
    [InlineData(SessionLivenessState.Unknown, "unknown")]
    public void WordNamesTheState(SessionLivenessState state, string word)
    {
        Assert.Equal(word, new SessionLiveness(state).Word);
    }

    [Fact]
    public void ParseReadsEveryStateAndTreatsMalformedReadingsAsUnknown()
    {
        using var document = JsonDocument.Parse("""
            {
              "a": { "state": "alive" },
              "m": { "state": "missing" },
              "i": { "state": "idle", "idle_since": "2026-01-01T11:00:00Z" },
              "ib": { "state": "idle" },
              "ibad": { "state": "idle", "idle_since": 5 },
              "x": { "state": "weird" },
              "n": { "state": 3 },
              "s": "alive"
            }
            """);

        var map = SessionLivenessMap.Parse(document.RootElement);

        Assert.Equal(SessionLivenessState.Alive, map.Read("a").State);
        Assert.Equal(SessionLivenessState.Missing, map.Read("m").State);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 11, 0, 0, TimeSpan.Zero), map.Read("i").IdleSince);
        Assert.Equal(SessionLivenessState.Unknown, map.Read("ib").State);
        Assert.Equal(SessionLivenessState.Unknown, map.Read("ibad").State);
        Assert.Equal(SessionLivenessState.Unknown, map.Read("x").State);
        Assert.Equal(SessionLivenessState.Unknown, map.Read("n").State);
        Assert.Equal(SessionLivenessState.Unknown, map.Read("s").State);
        Assert.Equal(SessionLivenessState.Unknown, map.Read("absent").State);
    }

    [Fact]
    public void ParseOfANonObjectIsEmpty()
    {
        using var document = JsonDocument.Parse("[]");

        var map = SessionLivenessMap.Parse(document.RootElement);

        Assert.Equal(SessionLivenessState.Unknown, map.Read("T-1").State);
        Assert.Equal(SessionLivenessState.Unknown, SessionLivenessMap.Empty.Read("T-1").State);
    }

    [Fact]
    public void AnnotateStampsLivenessOntoInFlightTasks()
    {
        var since = Now.AddMinutes(-3);
        var status = new BoardStatus
        {
            Root = "r",
            Counts = new StatusCounts(),
            Wip = new WipStatus(),
            GeneratedAt = "2026-01-01T00:00:00Z",
            InFlight =
            [
                new InFlightTask { Id = "T-1", Title = "a", Size = TaskSize.Xs },
                new InFlightTask { Id = "T-2", Title = "b", Size = TaskSize.Xs },
            ],
        };
        var map = new SessionLivenessMap(new Dictionary<string, SessionLiveness>
        {
            ["T-1"] = SessionLiveness.IdleFor(since),
        });

        var annotated = OwnerLivenessReport.Annotate(status, map);

        Assert.Equal("idle", annotated.InFlight[0].OwnerLiveness);
        Assert.Equal(FleetTime.Format(since), annotated.InFlight[0].OwnerIdleSince);
        Assert.Equal("unknown", annotated.InFlight[1].OwnerLiveness);
        Assert.Null(annotated.InFlight[1].OwnerIdleSince);
    }
}

/// <summary>
/// Collaboration tests for requeueing in-progress tasks with dead owners over a
/// real SQLite board. Liveness arrives through the owned read port as a fake.
/// </summary>
public sealed class DeadOwnerRecoveryTests
{
    [Fact]
    public void MissingOwnerIsRequeuedWithCheckpointAndWorktreePreserved()
    {
        // Arrange
        using var repo = new BoardRepo();
        var task = repo.AddDoing("missing owner");
        var liveness = new FakeLiveness { [task] = SessionLiveness.Missing };

        // Act
        var recovered = repo.Board.RecoverDeadOwners(liveness);

        // Assert
        var entry = Assert.Single(recovered);
        Assert.Equal(task, entry.Id);
        Assert.Equal(TaskStatus.Ready, entry.Status);
        Assert.Equal("dead_owner_requeued", entry.Cause);
        var state = repo.Board.GetTask(task, includeReviews: true);
        Assert.Equal(TaskStatus.Ready, state.Status);
        Assert.Null(state.Owner);
        Assert.Null(state.OwnerSession);
        Assert.Null(state.LeaseUntil);
        Assert.Equal("worktree-path", state.Worktree);
        Assert.Contains("earlier note", state.Checkpoint, StringComparison.Ordinal);
        Assert.Contains("DEAD OWNER after 1 attempt(s)", state.Checkpoint, StringComparison.Ordinal);
        Assert.Contains(state.Events!, item => item.Kind == "dead_owner_requeued");
    }

    [Fact]
    public void IdleOwnerPastGraceIsRequeued()
    {
        using var repo = new BoardRepo();
        var task = repo.AddDoing("idle owner");
        var liveness = new FakeLiveness
        {
            [task] = SessionLiveness.IdleFor(DateTimeOffset.UtcNow.AddMinutes(-30)),
        };

        var recovered = repo.Board.RecoverDeadOwners(liveness);

        Assert.Equal(task, Assert.Single(recovered).Id);
    }

    [Fact]
    public void IdleOwnerWithinGraceAliveAndUnknownOwnersAreLeftAlone()
    {
        using var repo = new BoardRepo();
        var idle = repo.AddDoing("idle within grace");
        var alive = repo.AddDoing("alive");
        var unknown = repo.AddDoing("unknown");
        var absent = repo.AddDoing("absent");
        var liveness = new FakeLiveness
        {
            [idle] = SessionLiveness.IdleFor(DateTimeOffset.UtcNow.AddMinutes(-2)),
            [alive] = SessionLiveness.Alive,
            [unknown] = SessionLiveness.Unknown,
        };

        var recovered = repo.Board.RecoverDeadOwners(liveness);

        Assert.Empty(recovered);
        Assert.All([idle, alive, unknown, absent], id => Assert.Equal(TaskStatus.Doing, repo.Board.GetTask(id).Status));
    }

    [Fact]
    public void ConfiguredGraceControlsWhenIdleOwnersDie()
    {
        using var repo = new BoardRepo(config => config.OwnerIdleGraceMinutes = 1);
        var task = repo.AddDoing("short grace");
        var liveness = new FakeLiveness
        {
            [task] = SessionLiveness.IdleFor(DateTimeOffset.UtcNow.AddMinutes(-5)),
        };

        var recovered = repo.Board.RecoverDeadOwners(liveness);

        Assert.Single(recovered);
    }

    [Fact]
    public void ExhaustedAttemptsBlockInsteadOfRequeue()
    {
        using var repo = new BoardRepo(config => config.MaxAttempts = 1);
        var task = repo.AddDoing("exhausted");
        var liveness = new FakeLiveness { [task] = SessionLiveness.Missing };

        var recovered = repo.Board.RecoverDeadOwners(liveness);

        var entry = Assert.Single(recovered);
        Assert.Equal(TaskStatus.Blocked, entry.Status);
        Assert.Equal("owner session ended after 1 attempts", entry.Reason);
        Assert.Equal("owner session ended after 1 attempts", repo.Board.GetTask(task).BlockedReason);
    }

    [Fact]
    public void TaskThatLeftProgressBeforeTheWriteIsNotReported()
    {
        using var repo = new BoardRepo();
        var task = repo.AddDoing("raced");
        var liveness = new FakeLiveness { [task] = SessionLiveness.Missing };
        liveness.OnRead = () => repo.SetStatus(task, TaskStatus.Review);

        var recovered = repo.Board.RecoverDeadOwners(liveness);

        Assert.Empty(recovered);
        Assert.Equal(TaskStatus.Review, repo.Board.GetTask(task).Status);
    }

    private sealed class FakeLiveness : ISessionLiveness
    {
        private readonly Dictionary<string, SessionLiveness> _readings = [];

        public Action? OnRead { get; set; }

        public SessionLiveness this[string id]
        {
            set => _readings[id] = value;
        }

        public SessionLiveness Read(string taskId)
        {
            OnRead?.Invoke();
            return _readings.GetValueOrDefault(taskId, SessionLiveness.Unknown);
        }
    }

    private sealed class BoardRepo : IDisposable
    {
        public BoardRepo(Action<FleetConfig>? configure = null)
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-owners-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "owners\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
            var config = FleetConfig.Load(Root, TestFiles.FileSystem);
            config.Wip.Doing = 8;
            configure?.Invoke(config);
            config.Save(Root, TestFiles.FileSystem);
            Board = TestBoards.Open(Root);
        }

        public string Root { get; }

        public FleetBoard Board { get; }

        public string AddDoing(string title)
        {
            var created = Board.AddTask(new AddTaskRequest { Title = title, Acceptance = "done", Size = TaskSize.Xs });
            Mutate(created.Id, entity =>
            {
                entity.Status = TaskStatus.Doing;
                entity.Owner = "worker";
                entity.OwnerSession = "session-" + created.Id;
                entity.LeaseUntil = FleetTime.Format(DateTimeOffset.UtcNow.AddMinutes(60));
                entity.Attempts = 1;
                entity.Worktree = "worktree-path";
                entity.Checkpoint = "earlier note";
            });
            return created.Id;
        }

        public void SetStatus(string id, TaskStatus status) => Mutate(id, entity => entity.Status = status);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }

        private void Mutate(string id, Action<TaskEntity> change)
        {
            using var database = new FleetDbContextFactory(Root).Create();
            var entity = database.Tasks.Single(task => task.Id == id);
            change(entity);
            database.SaveChanges();
        }
    }
}
