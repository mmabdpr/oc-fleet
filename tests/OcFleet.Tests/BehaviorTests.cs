using System.Runtime.Versioning;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

public sealed class BehaviorTests
{
    // Test kind: thin true-boundary smoke. It keeps one real git
    // worktree recovery path; the recovery decision table and injected-port
    // collaboration tests cover the branch variants and failure outcomes.
    [Fact]
    public void ClaimNextReclaimsAStaleRealGitWorktree()
    {
        // Arrange
        using var repo = new TestRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "stale worktree", "src/stale.cs");
        var partial = board.WorktreePath(task.Id);
        Directory.CreateDirectory(partial);
        var leftover = Path.Combine(partial, "leftover.txt");
        File.WriteAllText(leftover, "partial\n");

        // Act
        FleetTask? claimed = board.ClaimNext();

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(task.Id, claimed.Id);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.True(File.Exists(Path.Combine(claimed.Worktree!, ".git")));
        Assert.False(File.Exists(leftover));
    }

    [Fact]
    public void QuotaFallsBackToTheFallbackRoleAndNeverThrows()
    {
        // The probe fixture is a POSIX shell script.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var repo = new TestRepo();
        var script = WriteProbeScript(
            repo.Root,
            "printf '%s' '{\"models\":{\"primary\":{\"status\":\"exhausted\"},\"secondary\":{\"status\":\"ok\"}}}'");

        var config = FleetConfig.Load(repo.Root, TestFiles.FileSystem);
        config.QuotaProbe = ["/bin/sh", script];
        config.ReviewModels = new ReviewModels
        {
            Primary = "primary-model",
            Secondary = "secondary-model",
            Fallback = "fallback-model",
        };
        config.Save(repo.Root, TestFiles.FileSystem);

        // Act
        QuotaPlan plan = FleetQuota.Probe(repo.Root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        IReadOnlyList<ReviewerChoice> selected = FleetQuota.PickReviewers(plan, 2);
        var cacheWritten = File.Exists(Path.Combine(repo.Root, FleetRoot.FleetDir, "cache", "quota.json"));

        // Assert
        Assert.True(plan.ProbeOk, plan.ProbeError);
        Assert.False(plan.Degraded);
        Assert.Contains(selected, item => item.Family == "secondary");
        Assert.Contains(selected, item => item.Family == "fallback");
        Assert.True(cacheWritten);
    }

    [Fact]
    public void CachedQuotaReadsDiskWithoutRunningTheProbe()
    {
        // The probe fixture is a POSIX shell script.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var repo = new TestRepo();
        var marker = Path.Combine(repo.Root, "probe-ran");
        var script = WriteProbeScript(
            repo.Root,
            $"touch \"{marker}\"\nprintf '%s' '{{\"models\":{{\"primary\":{{\"status\":\"ok\"}}}}}}'");

        var config = FleetConfig.Load(repo.Root, TestFiles.FileSystem);
        config.QuotaProbe = ["/bin/sh", script];
        config.ReviewModels = new ReviewModels
        {
            Primary = "primary-model",
            Secondary = "secondary-model",
            Fallback = "fallback-model",
        };
        config.Save(repo.Root, TestFiles.FileSystem);

        TestClock clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var cache = new QuotaPlanFileCache(TestFiles.FileSystem);
        cache.Write(
            repo.Root,
            new QuotaPlan
            {
                GeneratedAt = "2026-12-08T00:00:00Z",
                ProbeOk = true,
                Healthy =
                [
                    new ReviewerChoice
                    {
                        Family = "primary",
                        Model = "seeded-model",
                        Status = "ok",
                        Rank = 0,
                    },
                ],
            },
            QuotaSettings.KeyOf(config));

        // Act
        QuotaPlan cached = FleetQuota.Cached(repo.Root, clock, TestFiles.FileSystem);

        // Assert
        Assert.Equal(["seeded-model"], cached.Healthy.Select(item => item.Model));
        Assert.True(cached.Cached);
        Assert.True(cached.ProbeOk);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void QuotaProbeRunsANonExecutableScriptThroughItsInterpreter()
    {
        // The probe fixture is a POSIX shell script.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = new TestRepo();
        var script = WriteProbeScript(repo.Root, "printf '%s' '{\"models\":{\"primary\":{\"status\":\"ok\"}}}'");

        var config = FleetConfig.Load(repo.Root, TestFiles.FileSystem);
        config.QuotaProbe = ["/bin/sh", script];
        config.ReviewModels = new ReviewModels
        {
            Primary = "primary-model",
            Fallback = "fallback-model",
        };
        config.Save(repo.Root, TestFiles.FileSystem);

        QuotaPlan plan = FleetQuota.Probe(repo.Root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);

        Assert.True(plan.ProbeOk, plan.ProbeError);
        Assert.Equal(["primary"], plan.Healthy.Select(item => item.Family));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(script));
    }

    [Fact]
    public void RenderedBoardIsSelfContained()
    {
        using var repo = new TestRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = AddReady(board, "render me", "src/render.cs");
        var html = FleetBoardRenderer.Render(board, "html");
        Assert.Contains("render me", html, StringComparison.Ordinal);
        Assert.Contains("http-equiv=\"refresh\"", html, StringComparison.Ordinal);
        Assert.Contains("Fleet board", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ClaimedTasksExposeStartedAtInListAndDetail()
    {
        using var repo = new TestRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "start clock", "src/start.cs");

        FleetTask claimed = board.ClaimTask(task.Id);

        FleetTask listed = board.ListTasks().Single(item => item.Id == task.Id);
        FleetTask detail = board.GetTask(task.Id);
        Assert.NotNull(claimed.StartedAt);
        Assert.Equal(claimed.StartedAt, listed.StartedAt);
        Assert.Equal(listed.StartedAt, detail.StartedAt);
    }

    [Fact]
    public void UnclaimedTasksHaveNoStartedAt()
    {
        using var repo = new TestRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "waiting", "src/wait.cs");

        FleetTask listed = board.ListTasks().Single(item => item.Id == task.Id);
        FleetTask detail = board.GetTask(task.Id);

        Assert.Null(listed.StartedAt);
        Assert.Null(detail.StartedAt);
    }

    private static FleetTask AddReady(FleetBoard board, string title, string touch, int priority = 50) =>
        board.AddTask(new AddTaskRequest
        {
            Title = title,
            Acceptance = "done",
            Touches = [touch],
            Priority = priority,
            Ready = true,
        });

    // The quota probe is invoked through an interpreter and the script is left
    // non-executable on purpose: executing a script directly depends on the
    // executable bit and on the temp mount allowing execution, neither of which
    // is portable across CI hosts.
    [UnsupportedOSPlatform("windows")]
    private static string WriteProbeScript(string root, string body)
    {
        var script = Path.Combine(root, "probe.sh");
        File.WriteAllText(script, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return script;
    }

    private sealed class TestRepo : IDisposable
    {
        public TestRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-behavior-" + Guid.NewGuid().ToString("N"));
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
                // Best effort.
            }
        }
    }
}
