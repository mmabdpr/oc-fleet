using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using OcFleet.Core;
using OcFleet.Daemon;

namespace OcFleet.Tests;

/// <summary>
/// Daemon tests are split by kind:
/// - state-based unit/microtests exercise command dispatch, parsing, and the
///   heartbeat loop against in-memory fakes of the narrow ports;
/// - collaboration tests assert the process/filesystem requests each command
///   hands to its ports;
/// - contract tests cover the thin real adapters at the process, filesystem,
///   signal, and SQLite boundaries.
/// </summary>
public sealed class DaemonTests
{
    private static readonly object ConsoleGate = new();

    private static readonly string[] LoopStartAllOptionsArguments =
        ["loop", "--root", "/root", "--interval", "10", "--agent", "helper", "--opencode", "/bin/oc", "--prompt", "go"];

    private static readonly string[] LoopStartRootOnlyArguments = ["loop", "--root", "/root"];

    private static readonly string[] SessionDryRunCommand =
        ["bin", "run", "--agent", "helper", "--auto", "--format", "json", "--session", "ses_x", "go"];

    private static readonly string[] ConfiguredDryRunCommand =
        ["oc", "run", "--agent", "fleet", "--auto", "--format", "json", "--title", "Fleet loop", "fleet tick"];

    private static readonly string[] ForcedDryRunCommand =
        ["oc", "run", "--agent", "fleet", "--auto", "--format", "json", "--title", "Fleet loop", "fleet tick (forced)"];

    private static readonly string[] TickRunArguments =
        ["run", "--agent", "fleet", "--auto", "--format", "json", "--title", "Fleet loop", "fleet tick"];

    private static readonly bool[] SingleTreeKill = [true];

    private static readonly int[] SingleTerminationWait = [10_000];

    private static readonly int[] TwoTerminationWaits = [10_000, 10_000];

    private static readonly int[] PolledThenDrainedWaits = [250, 250, 10_000];

    // ------------------------------------------------------------------
    // Composition root and command dispatch
    // ------------------------------------------------------------------

    [Fact]
    public void ProgramMainHelpWritesUsage()
    {
        (var code, var output, var _) = RunMain("--help");

        Assert.Equal(0, code);
        Assert.Contains("usage: fleetd", output, StringComparison.Ordinal);
    }

    [Fact]
    public void ProgramMainUnknownCommandWritesStandardError()
    {
        (var code, var _, var error) = RunMain("nope");

        Assert.Equal(1, code);
        Assert.Equal("fleetd: unknown command nope" + Environment.NewLine, error);
    }

    [Fact]
    public void RunNoCommandPrintsHelpAndReturnsTwo()
    {
        var harness = new Harness();

        Assert.Equal(2, harness.Run());

        Assert.Contains("usage: fleetd", harness.Console.Output, StringComparison.Ordinal);
        Assert.True(harness.Signals.Registration.Disposed);
    }

    [Fact]
    public void RunHelpFlagPrintsHelpWithoutTouchingTheBoard()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("status", "--help"));

        Assert.Contains("usage: fleetd", harness.Console.Output, StringComparison.Ordinal);
        Assert.Empty(harness.Boards.Calls);
        Assert.Empty(harness.Processes.Requests);
    }

    [Fact]
    public void RunUnknownCommandReportsUsageError()
    {
        var harness = new Harness();

        Assert.Equal(1, harness.Run("nope"));

        Assert.Equal("fleetd: unknown command nope", harness.Console.Errors.Single());
    }

    [Fact]
    public void RunUnknownOptionReportsUsageError()
    {
        var harness = new Harness();

        Assert.Equal(1, harness.Run("status", "--bogus"));

        Assert.Equal("fleetd: unknown option --bogus", harness.Console.Errors.Single());
    }

    [Fact]
    public void RunSignalCallbackRequestsStopAndRegistrationIsDisposed()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("--help"));

        Assert.True(harness.Signals.Registration.Disposed);
        harness.Signals.Callback!();
        Assert.True(harness.Stop.Requested);
    }

    // ------------------------------------------------------------------
    // Parser
    // ------------------------------------------------------------------

    [Fact]
    public void ParsePositionalsAfterTheCommandAreCollected()
    {
        Parsed parsed = DaemonHost.Parse(["status", "extra", "more"]);

        Assert.Equal("status", parsed.Command);
        Assert.Null(parsed.Get("extra"));
    }

    [Fact]
    public void ParseSeparateValueOption()
    {
        Parsed parsed = DaemonHost.Parse(["once", "--root", "/repo"]);

        Assert.Equal("/repo", parsed.Get("root"));
    }

    [Fact]
    public void ParseEqualsValueOption()
    {
        Parsed parsed = DaemonHost.Parse(["once", "--root=/repo"]);

        Assert.Equal("/repo", parsed.Get("root"));
    }

    [Fact]
    public void ParseEmptyEqualsValue()
    {
        Parsed parsed = DaemonHost.Parse(["once", "--root="]);

        Assert.Equal(string.Empty, parsed.Get("root"));
    }

    [Fact]
    public void ParseFlagOptionStoresTrue()
    {
        Parsed parsed = DaemonHost.Parse(["once", "--force"]);

        Assert.True(parsed.GetFlag("force"));
        Assert.Equal("true", parsed.Get("force"));
    }

    [Fact]
    public void ParseValueOptionWithoutValueStoresTrue()
    {
        Parsed parsed = DaemonHost.Parse(["once", "--root"]);

        Assert.Equal("true", parsed.Get("root"));
    }

    [Fact]
    public void ParseValueOptionFollowedByAnotherOptionStoresTrue()
    {
        Parsed parsed = DaemonHost.Parse(["once", "--root", "--force"]);

        Assert.Equal("true", parsed.Get("root"));
        Assert.True(parsed.GetFlag("force"));
    }

    [Fact]
    public void ParseRepeatedOptionKeepsTheLastValue()
    {
        Parsed parsed = DaemonHost.Parse(["once", "--root", "/a", "--root", "/b"]);

        Assert.Equal("/b", parsed.Get("root"));
    }

    [Fact]
    public void ParseUnknownOptionThrows()
    {
        FleetException exception = Assert.Throws<FleetException>(() => DaemonHost.Parse(["once", "--bogus"]));

        Assert.Equal("unknown option --bogus", exception.Message);
        Assert.Equal("usage", exception.Code);
    }

    [Fact]
    public void ParsedGetIntHandlesMissingBlankValidAndInvalidValues()
    {
        int? missing = DaemonHost.Parse(["once"]).GetInt("interval");
        int? blank = DaemonHost.Parse(["once", "--interval="]).GetInt("interval");
        int? valid = DaemonHost.Parse(["once", "--interval=7"]).GetInt("interval");
        FleetException exception = Assert.Throws<FleetException>(
            () => DaemonHost.Parse(["once", "--interval=x"]).GetInt("interval"));

        Assert.Null(missing);
        Assert.Null(blank);
        Assert.Equal(7, valid);
        Assert.Equal("--interval must be an integer", exception.Message);
        Assert.Equal("usage", exception.Code);
    }

    [Fact]
    public void ParsedGetMissingNameReturnsNullAndFlagIsFalse()
    {
        Parsed parsed = DaemonHost.Parse(["once"]);

        Assert.Null(parsed.Get("root"));
        Assert.False(parsed.GetFlag("force"));
    }

    // ------------------------------------------------------------------
    // Status and once
    // ------------------------------------------------------------------

    [Fact]
    public void RunStatusTextFormatReportsDaemonAndBoardSummary()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(
            needsTick: true,
            reasons: ["capacity", "leases"]);
        harness.FileSystem.Files[DaemonPaths.PidPath("/root")] = "4242\n";
        harness.Processes.AliveResults.Enqueue(true);
        harness.FileSystem.Files[DaemonPaths.SessionPath("/root")] = "ses_live\n";
        harness.FileSystem.Files[DaemonPaths.StatePath("/root")] =
            JsonSerializer.Serialize(new DaemonState { Ticks = 2 }, FleetJson.Options);
        var ticks = Path.Combine(DaemonPaths.LoopDirectory("/root"), "ticks");
        harness.FileSystem.Directories.Add(ticks);
        harness.FileSystem.Listings[ticks] =
        [
            Path.Combine(ticks, "a.log"),
            Path.Combine(ticks, "b.log"),
            Path.Combine(ticks, "c.log"),
            Path.Combine(ticks, "d.log"),
        ];

        Assert.Equal(0, harness.Run("status"));

        Assert.Contains("\"running\": true", harness.Console.Lines[0], StringComparison.Ordinal);
        Assert.Contains("\"ticks\": 2", harness.Console.Lines[0], StringComparison.Ordinal);
        Assert.Contains("\"session\": \"ses_live\"", harness.Console.Lines[0], StringComparison.Ordinal);
        Assert.Contains("d.log", harness.Console.Lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("a.log", harness.Console.Lines[0], StringComparison.Ordinal);
        Assert.Equal(
            "needs_tick=True doing=1/3 load=4/8 (auto) ready=2 review=1 blocked=1",
            harness.Console.Lines[1]);
        Assert.Equal("reasons: capacity; leases", harness.Console.Lines[2]);
    }

    [Fact]
    public void RunStatusTextFormatWithoutReasonsOmitsTheReasonsLine()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: false);

        Assert.Equal(0, harness.Run("status"));

        Assert.Equal(2, harness.Console.Lines.Count);
        Assert.Contains("needs_tick=False", harness.Console.Lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void RunStatusJsonFormatSerializesTheWholeDocument()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);

        Assert.Equal(0, harness.Run("status", "--json"));

        var line = harness.Console.Lines.Single();
        Assert.Contains("\"root\": \"/root\"", line, StringComparison.Ordinal);
        Assert.Contains("\"daemon\":", line, StringComparison.Ordinal);
        Assert.Contains("\"needs_tick\": true", line, StringComparison.Ordinal);
    }

    [Fact]
    public void RunOnceRunsTheTickAndSerializesTheResult()
    {
        var harness = new Harness();
        harness.Ticks.Handler = (_, _) => new TickResult
        {
            Ran = true,
            ExitCode = 0,
            DurationSeconds = 1.5,
            Session = "ses_done",
            Log = "/root/.fleet/loop/ticks/one.log",
            TimedOut = false,
        };

        int exitCode = harness.Run(
            "once",
            "--force",
            "--dry-run",
            "--timeout-minutes",
            "7",
            "--opencode",
            "bin",
            "--agent",
            "helper",
            "--prompt",
            "go");

        Assert.Equal(0, exitCode);
        var line = harness.Console.Lines.Single();
        Assert.Contains("\"ran\": true", line, StringComparison.Ordinal);
        Assert.Contains("\"session\": \"ses_done\"", line, StringComparison.Ordinal);
        (string Root, TickOptions Options) call = Assert.Single(harness.Ticks.Calls);
        Assert.Equal("/root", call.Root);
        Assert.True(call.Options.Force);
        Assert.True(call.Options.DryRun);
        Assert.Equal("7", call.Options.TimeoutMinutesValue);
        Assert.Equal(7, call.Options.ResolveTimeoutMinutes());
        Assert.Equal("bin", call.Options.Opencode);
        Assert.Equal("helper", call.Options.Agent);
        Assert.Equal("go", call.Options.Prompt);
    }

    [Fact]
    public void RunOnceInvalidTimeoutOnIdleBoardStillExitsZero()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: false);

        Assert.Equal(
            0,
            harness.HostWithRealRunner.Run(["once", "--timeout-minutes", "nope"]));

        Assert.Contains("\"ran\": false", harness.Console.Lines.Single(), StringComparison.Ordinal);
        Assert.Empty(harness.Console.Errors);
        Assert.Empty(harness.Processes.Requests);
    }

    [Fact]
    public void RunOnceInvalidTimeoutOnDryRunStillExitsZero()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);

        Assert.Equal(
            0,
            harness.HostWithRealRunner.Run(
                ["once", "--timeout-minutes", "nope", "--dry-run"]));

        Assert.Contains("\"dry_run\": true", harness.Console.Lines.Single(), StringComparison.Ordinal);
        Assert.Empty(harness.Console.Errors);
        Assert.Empty(harness.Processes.Requests);
    }

    [Fact]
    public void RunOnceInvalidTimeoutWhenTheTickUsesItReportsUsageError()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);

        Assert.Equal(
            1,
            harness.HostWithRealRunner.Run(["once", "--timeout-minutes", "nope"]));

        Assert.Equal("fleetd: --timeout-minutes must be an integer", harness.Console.Errors.Single());
        Assert.Empty(harness.Processes.Requests);
    }

    // ------------------------------------------------------------------
    // Start
    // ------------------------------------------------------------------

    [Fact]
    public void RunStartAlreadyRunningReportsThePid()
    {
        var harness = new Harness();
        harness.Environment.ProcessPath = "/usr/bin/fleetd";
        harness.FileSystem.Files[DaemonPaths.PidPath("/root")] = "4242\n";
        harness.Processes.AliveResults.Enqueue(true);

        Assert.Equal(0, harness.Run("start"));

        Assert.Equal("fleetd already running (pid 4242)", harness.Console.Lines.Single());
        Assert.Empty(harness.Processes.Requests);
    }

    [Fact]
    public void RunStartStartsChildWithForwardedOptions()
    {
        var harness = new Harness();
        harness.Environment.ProcessPath = "/usr/bin/fleetd";
        using var child = new FakeProcessHandle { Id = 777 };
        harness.Processes.StartHandler = _ => child;

        int exitCode = harness.Run(
            "start",
            "--interval",
            "10",
            "--agent",
            "helper",
            "--opencode",
            "/bin/oc",
            "--prompt",
            "go");

        Assert.Equal(0, exitCode);
        ProcessRequest request = Assert.Single(harness.Processes.Requests);
        Assert.Equal("/usr/bin/fleetd", request.FileName);
        Assert.Equal("/root", request.WorkingDirectory);
        Assert.Equal(
            LoopStartAllOptionsArguments,
            request.Arguments);
        Assert.Equal("/root", request.Environment["FLEET_ROOT"]);
        Assert.False(request.RedirectOutput);
        Assert.Equal("cannot start fleetd", request.FailureMessage);
        Assert.Equal("777\n", harness.FileSystem.Files[DaemonPaths.PidPath("/root")]);
        Assert.Equal(
            "fleetd started (pid 777); log /root/.fleet/loop/daemon.log",
            harness.Console.Lines.Single());
        Assert.True(child.Disposed);
    }

    [Fact]
    public void RunStartWithoutOptionalArgumentsPassesOnlyRoot()
    {
        var harness = new Harness();
        harness.Environment.ProcessPath = "/usr/bin/fleetd";
        harness.Processes.StartHandler = _ => new FakeProcessHandle { Id = 9 };

        int exitCode = harness.Run("start");

        Assert.Equal(0, exitCode);
        ProcessRequest request = Assert.Single(harness.Processes.Requests);
        Assert.Equal(LoopStartRootOnlyArguments, request.Arguments);
    }

    [Fact]
    public void RunStartMissingExecutableReportsProcessFailure()
    {
        var harness = new Harness();
        harness.Environment.ProcessPath = null;

        Assert.Equal(1, harness.Run("start"));

        Assert.Equal("fleetd: cannot locate fleetd executable", harness.Console.Errors.Single());
    }

    [Fact]
    public void RunStartInvalidPidFileIsTreatedAsNotRunning()
    {
        var harness = new Harness();
        harness.Environment.ProcessPath = "/usr/bin/fleetd";
        harness.FileSystem.Files[DaemonPaths.PidPath("/root")] = "not-a-pid\n";
        harness.Processes.StartHandler = _ => new FakeProcessHandle { Id = 12 };

        Assert.Equal(0, harness.Run("start"));

        Assert.Single(harness.Processes.Requests);
        Assert.Equal("12\n", harness.FileSystem.Files[DaemonPaths.PidPath("/root")]);
    }

    [Fact]
    public void RunStartChildStartFailureReportsError()
    {
        var harness = new Harness();
        harness.Environment.ProcessPath = "/usr/bin/fleetd";
        harness.Processes.StartHandler = _ =>
            throw new FleetException("cannot start fleetd", "process_failed");

        Assert.Equal(1, harness.Run("start"));

        Assert.Equal("fleetd: cannot start fleetd", harness.Console.Errors.Single());
    }

    // ------------------------------------------------------------------
    // Stop
    // ------------------------------------------------------------------

    [Fact]
    public void RunStopWithoutPidFileReportsNotRunningAndDeletesStalePid()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("stop"));

        Assert.Equal("fleetd is not running", harness.Console.Lines.Single());
        Assert.Contains(DaemonPaths.PidPath("/root"), harness.FileSystem.DeletedPaths);
        Assert.Empty(harness.Processes.Kills);
    }

    [Fact]
    public void RunStopDeadPidReportsNotRunning()
    {
        var harness = new Harness();
        harness.FileSystem.Files[DaemonPaths.PidPath("/root")] = "4242\n";
        harness.Processes.AliveResults.Enqueue(false);

        Assert.Equal(0, harness.Run("stop"));

        Assert.Equal("fleetd is not running", harness.Console.Lines.Single());
        Assert.Empty(harness.Processes.Kills);
    }

    [Fact]
    public void RunStopRunningProcessSendsSigTermAndWaits()
    {
        var harness = new Harness();
        harness.FileSystem.Files[DaemonPaths.PidPath("/root")] = "4242\n";
        harness.Processes.AliveResults.Enqueue(true);
        harness.Processes.AliveResults.Enqueue(false);
        harness.Processes.AliveResults.Enqueue(false);

        Assert.Equal(0, harness.Run("stop"));

        Assert.Equal(new[] { (4242, 15) }, harness.Processes.Kills);
        Assert.Equal("fleetd stopped (pid 4242)", harness.Console.Lines.Single());
        Assert.Empty(harness.Clock.Sleeps);
        Assert.Contains(DaemonPaths.PidPath("/root"), harness.FileSystem.DeletedPaths);
    }

    [Fact]
    public void RunStopStubbornProcessIsKilledAfterTheWaitLoop()
    {
        var harness = new Harness();
        harness.FileSystem.Files[DaemonPaths.PidPath("/root")] = "4242\n";
        harness.Processes.AliveResults.Enqueue(true);
        harness.Processes.AliveResults.Enqueue(false);
        harness.Processes.AliveResults.Enqueue(true);

        Assert.Equal(0, harness.Run("stop"));

        Assert.Equal(new[] { (4242, 15), (4242, 9) }, harness.Processes.Kills);
    }

    [Fact]
    public void RunStopExhaustedWaitLoopStillSendsSigKill()
    {
        var harness = new Harness();
        harness.FileSystem.Files[DaemonPaths.PidPath("/root")] = "4242\n";
        harness.Processes.AliveResults.Enqueue(true);
        harness.Processes.DefaultAlive = true;

        Assert.Equal(0, harness.Run("stop"));

        Assert.Equal(100, harness.Clock.Sleeps.Count);
        Assert.All(harness.Clock.Sleeps, sleep => Assert.Equal(TimeSpan.FromMilliseconds(100), sleep));
        Assert.Equal(new[] { (4242, 15), (4242, 9) }, harness.Processes.Kills);
    }

    // ------------------------------------------------------------------
    // Loop
    // ------------------------------------------------------------------

    [Fact]
    public void RunLoopLockConflictReportsAlreadyRunning()
    {
        var harness = new Harness();
        harness.FileSystem.LockBusy = true;

        Assert.Equal(1, harness.Run("loop"));

        Assert.Equal("fleetd is already running for this board", harness.Console.Errors.Single());
        Assert.Empty(harness.Ticks.Calls);
    }

    [Fact]
    public void RunLoopStopsAfterMaxTicks()
    {
        var harness = new Harness();
        harness.Configs.Config = new FleetConfig { PollSeconds = 30 };
        harness.Ticks.Handler = (_, _) => new TickResult { Ran = true };

        Assert.Equal(0, harness.Run("loop", "--max-ticks", "2"));

        Assert.Equal(2, harness.Ticks.Calls.Count);
        Assert.Equal(120, harness.Clock.Sleeps.Count);
        Assert.Contains(DaemonPaths.PidPath("/root"), harness.FileSystem.DeletedPaths);
        Assert.True(harness.FileSystem.LastLock!.Disposed);
        var log = harness.FileSystem.Files[DaemonPaths.LogPath("/root")];
        Assert.Contains("fleetd started pid=4321 root=/root", log, StringComparison.Ordinal);
        Assert.Contains("fleetd stopped", log, StringComparison.Ordinal);
    }

    [Fact]
    public void RunLoopIntervalOptionOverridesConfig()
    {
        var harness = new Harness();
        harness.Configs.Config = new FleetConfig { PollSeconds = 30 };
        var calls = 0;
        harness.Ticks.Handler = (_, _) =>
        {
            if (++calls == 2)
            {
                harness.Stop.Request();
            }

            return new TickResult { Ran = false };
        };

        Assert.Equal(0, harness.Run("loop", "--interval", "10"));

        Assert.Equal(2, calls);
        Assert.Equal(40, harness.Clock.Sleeps.Count);
    }

    [Fact]
    public void RunLoopIntervalIsAtLeastFiveAndDefaultsToConfig()
    {
        var harness = new Harness();
        harness.Configs.Config = new FleetConfig { PollSeconds = 2 };
        var calls = 0;
        harness.Ticks.Handler = (_, _) =>
        {
            if (++calls == 2)
            {
                harness.Stop.Request();
            }

            return new TickResult { Ran = false };
        };

        Assert.Equal(0, harness.Run("loop"));

        Assert.Equal(20, harness.Clock.Sleeps.Count);
    }

    [Fact]
    public void RunLoopTickCrashIsLoggedAndTheLoopContinuesUntilStopped()
    {
        var harness = new Harness();
        harness.Ticks.Handler = (_, _) =>
        {
            harness.Stop.Request();
            throw new InvalidOperationException("boom");
        };

        Assert.Equal(0, harness.Run("loop"));

        var log = harness.FileSystem.Files[DaemonPaths.LogPath("/root")];
        Assert.Contains("tick crashed: InvalidOperationException: boom", log, StringComparison.Ordinal);
        Assert.Empty(harness.Clock.Sleeps);
    }

    [Fact]
    public void RunLoopInvalidTimeoutOnIdleBoardDoesNotReportATickCrash()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: false);
        var sleeps = 0;
        harness.Clock.OnSleep = () =>
        {
            if (++sleeps == 2)
            {
                harness.Stop.Request();
            }
        };

        Assert.Equal(
            0,
            harness.HostWithRealRunner.Run(["loop", "--timeout-minutes", "nope"]));

        Assert.Single(harness.Boards.Calls);
        Assert.DoesNotContain(
            "tick crashed",
            harness.FileSystem.Files[DaemonPaths.LogPath("/root")], StringComparison.Ordinal);
        Assert.Empty(harness.Console.Errors);
    }

    [Fact]
    public void RunLoopStopRequestedBeforeTheFirstTickSkipsTheLoop()
    {
        var harness = new Harness();
        harness.Stop.Request();

        Assert.Equal(0, harness.Run("loop"));

        Assert.Empty(harness.Ticks.Calls);
        Assert.Empty(harness.Clock.Sleeps);
        Assert.Contains(DaemonPaths.PidPath("/root"), harness.FileSystem.DeletedPaths);
    }

    [Fact]
    public void RunLoopSleepInterruptibleExitsWhenTheDeadlineHasPassed()
    {
        var harness = new Harness();
        harness.Clock.AdvanceOnRead = true;
        var calls = 0;
        harness.Ticks.Handler = (_, _) =>
        {
            if (++calls == 2)
            {
                harness.Stop.Request();
            }

            return new TickResult { Ran = false };
        };

        Assert.Equal(0, harness.Run("loop"));

        Assert.Equal(2, calls);
        Assert.Empty(harness.Clock.Sleeps);
    }

    [Fact]
    public void RunLoopSleepInterruptibleStopsDuringSleep()
    {
        var harness = new Harness();
        var sleeps = 0;
        harness.Clock.OnSleep = () =>
        {
            if (++sleeps == 2)
            {
                harness.Stop.Request();
            }
        };
        harness.Ticks.Handler = (_, _) => new TickResult { Ran = false };

        Assert.Equal(0, harness.Run("loop"));

        Assert.Equal(2, harness.Clock.Sleeps.Count);
        Assert.Single(harness.Ticks.Calls);
    }

    // ------------------------------------------------------------------
    // Heartbeat iteration
    // ------------------------------------------------------------------

    [Fact]
    public void TickNoTickNeededReturnsTheBoardStatus()
    {
        var harness = new Harness();
        BoardStatus status = MakeBoardStatus(needsTick: false);
        harness.Boards.StatusValue = status;

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.False(result.Ran);
        Assert.Equal("board does not need a tick", result.Reason);
        Assert.Same(status, result.Status);
        Assert.Empty(harness.Processes.Requests);
        Assert.Empty(harness.FileSystem.Files);
    }

    [Fact]
    public void TickForceAndDryRunReturnsTheCommandWithSession()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: false);
        harness.FileSystem.Files[DaemonPaths.SessionPath("/root")] = "ses_x\n";

        TickResult result = harness.Runner.Run("/root", new TickOptions
        {
            Force = true,
            DryRun = true,
            Opencode = "bin",
            Agent = "helper",
            Prompt = "go",
        });

        Assert.False(result.Ran);
        Assert.True(result.DryRun);
        Assert.Equal(
            SessionDryRunCommand,
            result.Command);
        Assert.Empty(harness.Processes.Requests);
    }

    [Fact]
    public void TickDryRunUsesConfigDefaultsAndTitle()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Configs.Config = new FleetConfig { OpencodeBin = "oc", AgentName = "fleet" };

        TickResult result = harness.Runner.Run("/root", new TickOptions { DryRun = true });

        Assert.Equal(
            ConfiguredDryRunCommand,
            result.Command);
    }

    [Fact]
    public void TickForcedDryRunUsesTheForcedPrompt()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: false, paused: true);
        harness.Configs.Config = new FleetConfig { OpencodeBin = "oc", AgentName = "fleet" };

        TickResult result = harness.Runner.Run("/root", new TickOptions { Force = true, DryRun = true });

        Assert.Equal(
            ForcedDryRunCommand,
            result.Command);
        Assert.Empty(harness.Processes.Requests);
    }

    [Fact]
    public void TickExplicitPromptOverridesTheForcedPrompt()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: false, paused: true);

        TickResult result = harness.Runner.Run(
            "/root",
            new TickOptions { Force = true, DryRun = true, Prompt = "go" });

        Assert.Equal("go", result.Command![^1]);
    }

    [Fact]
    public void TickPausedNonForcedReturnsThePauseReason()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(
            needsTick: false,
            paused: true,
            pausedReason: "maintenance");

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.False(result.Ran);
        Assert.Equal("fleet auto-ticks are paused: maintenance", result.Reason);
        Assert.Empty(harness.Processes.Requests);
    }

    [Fact]
    public void TickPausedWithoutReasonReportsTheGenericPause()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: false, paused: true);

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.False(result.Ran);
        Assert.Equal("fleet auto-ticks are paused", result.Reason);
        Assert.Empty(harness.Processes.Requests);
    }

    [Fact]
    public void TickPausedForcedTickSpawnsTheForcedPromptAndRuns()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(
            needsTick: false,
            paused: true,
            pausedReason: "maintenance");
        harness.Processes.StartHandler = _ => ExitedProcess(0);

        TickResult result = harness.Runner.Run("/root", new TickOptions { Force = true });

        Assert.True(result.Ran);
        Assert.Equal(0, result.ExitCode);
        ProcessRequest request = Assert.Single(harness.Processes.Requests);
        Assert.Equal("fleet tick (forced)", request.Arguments[^1]);
    }

    [Fact]
    public void TickInvalidTimeoutIsIgnoredWhenNoTickIsNeeded()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: false);

        TickResult result = harness.Runner.Run(
            "/root",
            new TickOptions { TimeoutMinutesValue = "nope" });

        Assert.False(result.Ran);
        Assert.Equal("board does not need a tick", result.Reason);
    }

    [Fact]
    public void TickInvalidTimeoutIsIgnoredOnDryRun()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);

        TickResult result = harness.Runner.Run(
            "/root",
            new TickOptions { DryRun = true, TimeoutMinutesValue = "nope" });

        Assert.True(result.DryRun);
        Assert.Empty(harness.Processes.Requests);
    }

    [Fact]
    public void TickInvalidTimeoutWhenUsedThrowsUsageError()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);

        FleetException exception = Assert.Throws<FleetException>(
            () => harness.Runner.Run(
                "/root",
                new TickOptions { TimeoutMinutesValue = "nope" }));

        Assert.Equal("--timeout-minutes must be an integer", exception.Message);
        Assert.Equal("usage", exception.Code);
        Assert.Empty(harness.Processes.Requests);
        Assert.True(harness.FileSystem.LastLock!.Disposed);
    }

    [Fact]
    public void TickExplicitTimeoutTakesPrecedenceOverTheRawOption()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Processes.StartHandler = _ => ExitedProcess(0);

        TickResult result = harness.Runner.Run(
            "/root",
            new TickOptions { TimeoutMinutes = 5, TimeoutMinutesValue = "nope" });

        Assert.True(result.Ran);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void TickTickLockConflictReturnsWithoutStarting()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.FileSystem.LockBusy = true;

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.False(result.Ran);
        Assert.Equal("another tick is already running", result.Reason);
        Assert.Empty(harness.Processes.Requests);
    }

    [Fact]
    public void TickExitedZeroUpdatesStateSavesSessionAndDisposesTheHandle()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Configs.Config = new FleetConfig { MaxSessionTicks = 50, MaxTickMinutes = 30 };
        using FakeProcessHandle handle = ExitedProcess(0, "ses_abc123\n");
        harness.Processes.StartHandler = _ => handle;

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.True(result.Ran);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("ses_abc123", result.Session);
        Assert.False(result.TimedOut);
        Assert.Equal(1, result.DurationSeconds);
        Assert.Equal("ses_abc123\n", harness.FileSystem.Files[DaemonPaths.SessionPath("/root")]);
        Assert.True(handle.Disposed);
        Assert.True(harness.FileSystem.LastLock!.Disposed);

        DaemonState state = harness.ReadState();
        Assert.Equal(1, state.Ticks);
        Assert.Equal(0, state.Failures);
        Assert.Equal(0, state.LastExitCode);
        Assert.Equal(1, state.LastDurationSeconds);
        Assert.Equal("2026-01-01T00:00:00Z", state.LastTickAt);
        Assert.False(state.TimedOut!.Value);

        var logPath = Path.Combine(
            DaemonPaths.LoopDirectory("/root"),
            "ticks",
            "20260101T000000Z.log");
        Assert.Equal(logPath, result.Log);
        Assert.True(harness.FileSystem.Files.ContainsKey(logPath));
        var daemonLog = harness.FileSystem.Files[DaemonPaths.LogPath("/root")];
        Assert.Contains("tick start: opencode run --agent fleet --auto --format json", daemonLog, StringComparison.Ordinal);
        Assert.Contains("tick end: exit=0", daemonLog, StringComparison.Ordinal);

        ProcessRequest request = Assert.Single(harness.Processes.Requests);
        Assert.Equal("opencode", request.FileName);
        Assert.Equal(
            TickRunArguments,
            request.Arguments);
        Assert.Equal("/root", request.WorkingDirectory);
        Assert.Equal("/root", request.Environment["FLEET_ROOT"]);
        Assert.Equal("1", request.Environment["FLEET_DAEMON"]);
        Assert.True(request.RedirectOutput);
        Assert.Equal("cannot start opencode", request.FailureMessage);
    }

    [Fact]
    public void TickRepeatedFailureRetiresTheSession()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Configs.Config = new FleetConfig { MaxSessionTicks = 50 };
        harness.FileSystem.Files[DaemonPaths.StatePath("/root")] =
            JsonSerializer.Serialize(new DaemonState { Failures = 1 }, FleetJson.Options);
        harness.FileSystem.Files[DaemonPaths.SessionPath("/root")] = "ses_old\n";
        harness.Processes.StartHandler = _ => ExitedProcess(2);

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.Equal(2, result.ExitCode);
        Assert.Null(result.Session);
        Assert.False(harness.FileSystem.Files.ContainsKey(DaemonPaths.SessionPath("/root")));
        DaemonState state = harness.ReadState();
        Assert.Equal(2, state.Failures);
        Assert.Equal(0, state.Ticks);
        var sessionsLog = harness.FileSystem.Files[
            Path.Combine(DaemonPaths.LoopDirectory("/root"), "sessions.log")];
        Assert.Contains("\"session\": \"ses_old\"", sessionsLog, StringComparison.Ordinal);
        Assert.Contains("\"reason\": \"exit 2\"", sessionsLog, StringComparison.Ordinal);
        Assert.Contains(
            "retired session ses_old: exit 2",
            harness.FileSystem.Files[DaemonPaths.LogPath("/root")], StringComparison.Ordinal);
    }

    [Fact]
    public void TickContextOutputRetiresTheSession()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Configs.Config = new FleetConfig { MaxSessionTicks = 50 };
        harness.FileSystem.Files[DaemonPaths.SessionPath("/root")] = "ses_ctx\n";
        harness.Processes.StartHandler = _ => ExitedProcess(1, "the context window is too long");

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.Equal(1, result.ExitCode);
        var sessionsLog = harness.FileSystem.Files[
            Path.Combine(DaemonPaths.LoopDirectory("/root"), "sessions.log")];
        Assert.Contains("\"reason\": \"exit 1 (context-related)\"", sessionsLog, StringComparison.Ordinal);
        Assert.Equal(1, harness.ReadState().Failures);
    }

    [Fact]
    public void TickSessionAgeRetiresTheSession()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Configs.Config = new FleetConfig { MaxSessionTicks = 50 };
        harness.FileSystem.Files[DaemonPaths.StatePath("/root")] =
            JsonSerializer.Serialize(new DaemonState { Ticks = 49 }, FleetJson.Options);
        harness.FileSystem.Files[DaemonPaths.SessionPath("/root")] = "ses_age\n";
        harness.Processes.StartHandler = _ => ExitedProcess(0);

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.Session);
        var sessionsLog = harness.FileSystem.Files[
            Path.Combine(DaemonPaths.LoopDirectory("/root"), "sessions.log")];
        Assert.Contains("\"reason\": \"session age 50 ticks\"", sessionsLog, StringComparison.Ordinal);
        DaemonState state = harness.ReadState();
        Assert.Equal(0, state.Ticks);
        Assert.Equal(0, state.Failures);
    }

    [Fact]
    public void TickRetireWithoutSessionOnlyDeletesTheSessionFile()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Configs.Config = new FleetConfig { MaxSessionTicks = 50 };
        harness.FileSystem.Files[DaemonPaths.StatePath("/root")] =
            JsonSerializer.Serialize(new DaemonState { Failures = 1 }, FleetJson.Options);
        harness.Processes.StartHandler = _ => ExitedProcess(1);

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(2, harness.ReadState().Failures);
        Assert.False(harness.FileSystem.Files.ContainsKey(
            Path.Combine(DaemonPaths.LoopDirectory("/root"), "sessions.log")));
    }

    [Fact]
    public void TickStopRequestedTerminatesTheChildWithExit130()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        using var handle = new FakeProcessHandle();
        harness.Processes.StartHandler = _ => handle;
        harness.Stop.Request();

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.Equal(130, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Equal(SingleTreeKill, handle.KillCalls);
        Assert.Equal(TwoTerminationWaits, handle.WaitCalls);
        Assert.Equal(1, harness.ReadState().Failures);
    }

    [Fact]
    public void TickTerminateSwallowsAKillFailure()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        using var handle = new FakeProcessHandle { KillThrows = true };
        harness.Processes.StartHandler = _ => handle;
        harness.Stop.Request();

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.Equal(130, result.ExitCode);
        Assert.Equal(SingleTerminationWait, handle.WaitCalls);
    }

    [Fact]
    public void TickTerminateWaitFailureFallsBackToTheErrorPath()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        using var handle = new FakeProcessHandle { WaitThrows = true };
        harness.Processes.StartHandler = _ => handle;
        harness.Stop.Request();

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.Equal(127, result.ExitCode);
        Assert.Equal(
            "wait",
            harness.FileSystem.Files[
                Path.Combine(DaemonPaths.LoopDirectory("/root"), "last_tick.stderr")]);
    }

    // Test kind: collaboration test with a crash double for a refused kill.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TickFailedKillRecordsOnlyThisTicksOutput(bool aggregate)
    {
        // Arrange
        var harness = new Harness();
        SeedEarlierTickOutput(harness);
        using var handle = new FakeProcessHandle
        {
            KillFailure = aggregate
                ? new AggregateException("kill refused")
                : new Win32Exception("kill refused"),
            Output = Task.FromResult("fresh output"),
        };
        harness.Processes.StartHandler = _ => handle;
        harness.Stop.Request();

        // Act
        TickResult result = harness.Runner.Run("/root", new TickOptions());

        // Assert
        var loop = DaemonPaths.LoopDirectory("/root");
        Assert.Equal(130, result.ExitCode);
        Assert.Null(result.Session);
        Assert.DoesNotContain(
            "ses_stale",
            harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
        Assert.Contains(
            "\"output\": \"fresh output\"",
            harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
        Assert.Equal(
            "fresh output",
            harness.FileSystem.Files[Path.Combine(loop, "last_tick.stdout")]);
        Assert.False(harness.FileSystem.Files.ContainsKey(DaemonPaths.SessionPath("/root")));
        DaemonDiagnostic diagnostic = Assert.Single(harness.Diagnostics.Records);
        Assert.Equal("/root", harness.Diagnostics.Roots.Single());
        Assert.Equal("daemon.tick.kill_failed", diagnostic.Event);
        Assert.Equal("warn", diagnostic.Level);
        Assert.Equal("kill_failed", diagnostic.ErrorCode);
        Assert.Equal(aggregate ? "aggregate_exception" : "win32_exception", diagnostic.Failure);
        Assert.Null(diagnostic.WaitMs);
        Assert.DoesNotContain(
            "kill refused",
            JsonSerializer.Serialize(diagnostic),
            StringComparison.Ordinal);
    }

    // Test kind: collaboration test. The fake output completes only when drained,
    // as a pipe held open by a surviving descendant would.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TickWithAPipeLeftOpenRecordsThePartialOutput(bool timedOut)
    {
        // Arrange
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        using var handle = new FakeProcessHandle();
        handle.SetPartialOutput("partial output");
        handle.WaitResults.Enqueue(!timedOut);
        harness.Processes.StartHandler = _ => handle;
        harness.Clock.Timer.Elapsed = TimeSpan.FromMinutes(1);

        // Act
        TickResult result = await Task
            .Run(() => harness.Runner.Run("/root", new TickOptions { TimeoutMinutes = 0 }))
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(timedOut ? 124 : 0, result.ExitCode);
        Assert.Contains(
            "\"output\": \"partial output\"",
            harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
        DaemonDiagnostic diagnostic = Assert.Single(harness.Diagnostics.Records);
        Assert.Equal("daemon.tick.output_held_open", diagnostic.Event);
        Assert.Equal("warn", diagnostic.Level);
        Assert.Equal("output_held_open", diagnostic.ErrorCode);
        Assert.Equal(10_000, diagnostic.WaitMs);
        Assert.Null(diagnostic.Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TickDiagnosticPortFailureNeverChangesStopOrCapture(bool aggregate)
    {
        // Arrange
        var harness = new Harness();
        SeedEarlierTickOutput(harness);
        harness.Diagnostics.Failure = new UnauthorizedAccessException("denied");
        using var handle = new FakeProcessHandle
        {
            KillFailure = aggregate
                ? new AggregateException("kill refused")
                : new Win32Exception("kill refused"),
            Output = Task.FromResult("fresh output"),
        };
        harness.Processes.StartHandler = _ => handle;
        harness.Stop.Request();

        // Act
        TickResult result = harness.Runner.Run("/root", new TickOptions());

        // Assert
        var loop = DaemonPaths.LoopDirectory("/root");
        Assert.Equal(130, result.ExitCode);
        Assert.Equal(1, harness.Diagnostics.Attempts);
        Assert.Equal(
            "fresh output",
            harness.FileSystem.Files[Path.Combine(loop, "last_tick.stdout")]);
        Assert.Contains(
            "\"output\": \"fresh output\"",
            harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ses_stale",
            harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
    }

    [Fact]
    public async Task TickDiagnosticPortFailureNeverChangesTimeoutOrCapture()
    {
        // Arrange
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Diagnostics.Failure = new UnauthorizedAccessException("denied");
        using var handle = new FakeProcessHandle();
        handle.SetPartialOutput("partial output");
        handle.WaitResults.Enqueue(false);
        harness.Processes.StartHandler = _ => handle;
        harness.Clock.Timer.Elapsed = TimeSpan.FromMinutes(1);

        // Act
        TickResult result = await Task
            .Run(() => harness.Runner.Run("/root", new TickOptions { TimeoutMinutes = 0 }))
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(124, result.ExitCode);
        Assert.True(result.TimedOut);
        Assert.Equal(1, harness.Diagnostics.Attempts);
        Assert.Equal(
            "partial output",
            harness.FileSystem.Files[Path.Combine(DaemonPaths.LoopDirectory("/root"), "last_tick.stdout")]);
        Assert.Contains(
            "\"output\": \"partial output\"",
            harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
    }

    [Fact]
    public async Task TickKillDiagnosticSinkFailureKeepsStopExitAndCapture()
    {
        // Arrange
        var harness = new Harness();
        SeedEarlierTickOutput(harness);
        harness.FileSystem.AppendFailure = (_, contents) =>
            contents.Contains("kill_failed", StringComparison.Ordinal)
            || contents.Contains("tick kill failed", StringComparison.Ordinal)
                ? new UnauthorizedAccessException("denied")
                : null;
        var diagnostics = new DaemonDiagnostics(harness.Store, harness.Clock);
        var runner = harness.CreateRunner(diagnostics);
        using var handle = new FakeProcessHandle
        {
            KillFailure = new Win32Exception("kill refused"),
            Output = Task.FromResult("fresh output"),
        };
        harness.Processes.StartHandler = _ => handle;
        harness.Stop.Request();

        // Act
        TickResult result = runner.Run("/root", new TickOptions());
        await diagnostics.DrainAsync();

        // Assert
        var loop = DaemonPaths.LoopDirectory("/root");
        Assert.Equal(130, result.ExitCode);
        Assert.Equal(
            "fresh output",
            harness.FileSystem.Files[Path.Combine(loop, "last_tick.stdout")]);
        Assert.Contains(
            "\"output\": \"fresh output\"",
            harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ses_stale",
            harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
    }

    [Fact]
    public async Task TickOpenPipeDiagnosticSinkFailureKeepsTimeoutAndCapture()
    {
        // Arrange
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.FileSystem.AppendFailure = (_, contents) =>
            contents.Contains("output_held_open", StringComparison.Ordinal)
            || contents.Contains("still held open", StringComparison.Ordinal)
                ? new UnauthorizedAccessException("denied")
                : null;
        var diagnostics = new DaemonDiagnostics(harness.Store, harness.Clock);
        var runner = harness.CreateRunner(diagnostics);
        using var handle = new FakeProcessHandle();
        handle.SetPartialOutput("partial output");
        handle.WaitResults.Enqueue(false);
        harness.Processes.StartHandler = _ => handle;
        harness.Clock.Timer.Elapsed = TimeSpan.FromMinutes(1);

        // Act
        TickResult result = await Task
            .Run(() => runner.Run("/root", new TickOptions { TimeoutMinutes = 0 }))
            .WaitAsync(TimeSpan.FromSeconds(5));
        await diagnostics.DrainAsync();

        // Assert
        Assert.Equal(124, result.ExitCode);
        Assert.True(result.TimedOut);
        Assert.Equal(
            "partial output",
            harness.FileSystem.Files[Path.Combine(DaemonPaths.LoopDirectory("/root"), "last_tick.stdout")]);
        Assert.Contains(
            "\"output\": \"partial output\"",
            harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void TickStartFailureNeverRecordsAnEarlierTicksOutput()
    {
        // Arrange
        var harness = new Harness();
        SeedEarlierTickOutput(harness);
        harness.Processes.StartHandler = _ => throw new IOException("boom");

        // Act
        TickResult result = harness.Runner.Run("/root", new TickOptions());

        // Assert
        var loop = DaemonPaths.LoopDirectory("/root");
        Assert.Null(result.Session);
        Assert.DoesNotContain(
            "ses_stale",
            harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
        Assert.Contains(
            "\"output\": \"\\nboom\"",
            harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
        Assert.Equal(
            string.Empty,
            harness.FileSystem.Files[Path.Combine(loop, "last_tick.stdout")]);
        Assert.Equal("boom", harness.FileSystem.Files[Path.Combine(loop, "last_tick.stderr")]);
        Assert.False(harness.FileSystem.Files.ContainsKey(DaemonPaths.SessionPath("/root")));
    }

    private static void SeedEarlierTickOutput(Harness harness)
    {
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.FileSystem.Files[
            Path.Combine(DaemonPaths.LoopDirectory("/root"), "last_tick.stdout")] = "ses_stale";
    }

    [Fact]
    public void TickTimeoutTerminatesTheChildWithExit124()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        using var handle = new FakeProcessHandle();
        handle.WaitResults.Enqueue(false);
        harness.Processes.StartHandler = _ => handle;
        harness.Clock.Timer.Elapsed = TimeSpan.FromMinutes(1);

        TickResult result = harness.Runner.Run("/root", new TickOptions { TimeoutMinutes = 0 });

        Assert.Equal(124, result.ExitCode);
        Assert.True(result.TimedOut);
        Assert.Equal(SingleTreeKill, handle.KillCalls);
        Assert.True(harness.ReadState().TimedOut);
    }

    [Fact]
    public void TickTimeoutFallsBackToTheConfiguredMaximum()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Configs.Config = new FleetConfig { MaxTickMinutes = 1 };
        using var handle = new FakeProcessHandle();
        handle.WaitResults.Enqueue(false);
        harness.Processes.StartHandler = _ => handle;
        harness.Clock.Timer.Elapsed = TimeSpan.FromMinutes(2);

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.Equal(124, result.ExitCode);
        Assert.True(result.TimedOut);
    }

    [Fact]
    public void TickWaitLoopChecksTheTimeoutBeforeTheNextPoll()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Configs.Config = new FleetConfig { MaxTickMinutes = 1 };
        using FakeProcessHandle handle = ExitedProcess(0);
        handle.WaitResults.Clear();
        handle.WaitResults.Enqueue(false);
        handle.WaitResults.Enqueue(true);
        harness.Processes.StartHandler = _ => handle;
        harness.Clock.Timer.Elapsed = TimeSpan.Zero;

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(PolledThenDrainedWaits, handle.WaitCalls);
    }

    [Fact]
    public void TickStartFailureWritesStderrAndExit127()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Processes.StartHandler = _ => throw new IOException("boom");

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.Equal(127, result.ExitCode);
        Assert.False(result.TimedOut);
        var loop = DaemonPaths.LoopDirectory("/root");
        Assert.Equal("boom", harness.FileSystem.Files[Path.Combine(loop, "last_tick.stderr")]);
        Assert.Equal(string.Empty, harness.FileSystem.Files[Path.Combine(loop, "last_tick.stdout")]);
        Assert.True(harness.FileSystem.Files.ContainsKey(result.Log!));
        DaemonState state = harness.ReadState();
        Assert.Equal(1, state.Failures);
        Assert.Equal(127, state.LastExitCode);
        Assert.Contains(
            "\"output\": \"\\nboom\"",
            harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
    }

    [Fact]
    public void TickStartFleetExceptionPropagatesAndDisposesTheLock()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Processes.StartHandler = _ =>
            throw new FleetException("cannot start opencode", "process_failed");

        FleetException exception = Assert.Throws<FleetException>(
            () => harness.Runner.Run("/root", new TickOptions()));

        Assert.Equal("cannot start opencode", exception.Message);
        Assert.True(harness.FileSystem.LastLock!.Disposed);
    }

    [Fact]
    public void TickTruncatesLargeOutputAndPrunesOldLogs()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        var output = new string('a', 20_005) + "TAIL";
        harness.Processes.StartHandler = _ => ExitedProcess(0, output);
        var ticks = Path.Combine(DaemonPaths.LoopDirectory("/root"), "ticks");
        harness.FileSystem.Listings[ticks] = Enumerable
            .Range(0, 51)
            .Select(index => Path.Combine(ticks, $"{index:D2}.log"))
            .ToArray();

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        var content = harness.FileSystem.Files[result.Log!];
        Assert.Contains("TAIL", content, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('a', 20_001), content, StringComparison.Ordinal);
        Assert.Equal(Path.Combine(ticks, "00.log"), harness.FileSystem.DeletedPaths.Single());
    }

    [Fact]
    public void TickAppendsStderrToTheCapturedOutput()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Processes.StartHandler = _ => ExitedProcess(0, "out", "err");

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.Contains("out\\nerr", harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
    }

    [Fact]
    public void TickMissingStderrFileFallsBackToEmpty()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Processes.StartHandler = _ => ExitedProcess(0, "out", "err");
        harness.FileSystem.SkipWrites.Add(
            Path.Combine(DaemonPaths.LoopDirectory("/root"), "last_tick.stderr"));

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("\"output\": \"out\"", harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void TickMissingStdoutFileFallsBackToEmpty()
    {
        // Arrange
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.Processes.StartHandler = _ => ExitedProcess(0, "out", "err");
        harness.FileSystem.SkipWrites.Add(
            Path.Combine(DaemonPaths.LoopDirectory("/root"), "last_tick.stdout"));

        // Act
        TickResult result = harness.Runner.Run("/root", new TickOptions());

        // Assert
        Assert.Contains("\"output\": \"\\nerr\"", harness.FileSystem.Files[result.Log!], StringComparison.Ordinal);
    }

    [Fact]
    public void TickCorruptStateFallsBackToDefaults()
    {
        var harness = new Harness();
        harness.Boards.StatusValue = MakeBoardStatus(needsTick: true);
        harness.FileSystem.Files[DaemonPaths.StatePath("/root")] = "{not-json";
        harness.Processes.StartHandler = _ => ExitedProcess(0);

        TickResult result = harness.Runner.Run("/root", new TickOptions());

        Assert.Equal(0, result.ExitCode);
        DaemonState state = harness.ReadState();
        Assert.Equal(1, state.Ticks);
        Assert.Equal(0, state.Failures);
    }

    // ------------------------------------------------------------------
    // State store
    // ------------------------------------------------------------------

    [Fact]
    public void StoreReadStateMissingFileReturnsDefaults()
    {
        var harness = new Harness();

        DaemonState state = harness.Store.ReadState("/root");

        Assert.Equal(0, state.Ticks);
        Assert.Equal(0, state.Failures);
        Assert.Contains(DaemonPaths.LoopDirectory("/root"), harness.FileSystem.CreatedDirectories);
    }

    [Fact]
    public void StoreReadStateReadsPersistedState()
    {
        var harness = new Harness();
        harness.FileSystem.Files[DaemonPaths.StatePath("/root")] =
            JsonSerializer.Serialize(
                new DaemonState { Ticks = 3, Failures = 1, LastTickAt = "then" },
                FleetJson.Options);

        DaemonState state = harness.Store.ReadState("/root");

        Assert.Equal(3, state.Ticks);
        Assert.Equal(1, state.Failures);
        Assert.Equal("then", state.LastTickAt);
    }

    [Fact]
    public void StoreReadStateNullJsonReturnsDefaults()
    {
        var harness = new Harness();
        harness.FileSystem.Files[DaemonPaths.StatePath("/root")] = "null";

        Assert.Equal(0, harness.Store.ReadState("/root").Ticks);
    }

    [Fact]
    public void StoreReadStateInvalidJsonReturnsDefaults()
    {
        var harness = new Harness();
        harness.FileSystem.Files[DaemonPaths.StatePath("/root")] = "{not-json";

        Assert.Equal(0, harness.Store.ReadState("/root").Ticks);
    }

    [Fact]
    public void StoreReadStateIoFailureReturnsDefaults()
    {
        var harness = new Harness();
        harness.FileSystem.Files[DaemonPaths.StatePath("/root")] = "{}";
        harness.FileSystem.ReadException = new IOException("boom");

        Assert.Equal(0, harness.Store.ReadState("/root").Ticks);
    }

    [Fact]
    public void StoreReadStateUnexpectedFailurePropagates()
    {
        var harness = new Harness();
        harness.FileSystem.Files[DaemonPaths.StatePath("/root")] = "{}";
        harness.FileSystem.ReadException = new InvalidOperationException("boom");

        Assert.Throws<InvalidOperationException>(() => harness.Store.ReadState("/root"));
    }

    [Fact]
    public void StoreWriteStateWritesJsonWithTrailingNewline()
    {
        var harness = new Harness();

        harness.Store.WriteState("/root", new DaemonState { Ticks = 4, Failures = 2 });

        var content = harness.FileSystem.Files[DaemonPaths.StatePath("/root")];
        Assert.EndsWith("\n", content, StringComparison.Ordinal);
        DaemonState? state = JsonSerializer.Deserialize<DaemonState>(content, FleetJson.Options);
        Assert.Equal(4, state!.Ticks);
        Assert.Equal(2, state.Failures);
    }

    [Fact]
    public void StoreReadSessionReturnsNullWhenMissing()
    {
        var harness = new Harness();

        Assert.Null(harness.Store.ReadSession("/root"));
    }

    [Fact]
    public void StoreReadSessionTrimsTheStoredValue()
    {
        var harness = new Harness();
        harness.FileSystem.Files[DaemonPaths.SessionPath("/root")] = " ses_x \n";

        Assert.Equal("ses_x", harness.Store.ReadSession("/root"));
    }

    [Fact]
    public void StoreSaveSessionTrimsAndWritesNewline()
    {
        var harness = new Harness();

        harness.Store.SaveSession("/root", " ses_x ");

        Assert.Equal("ses_x\n", harness.FileSystem.Files[DaemonPaths.SessionPath("/root")]);
    }

    [Fact]
    public void StoreRetireSessionWithoutSessionDeletesOnly()
    {
        var harness = new Harness();

        harness.Store.RetireSession("/root", "why");

        Assert.Contains(DaemonPaths.SessionPath("/root"), harness.FileSystem.DeletedPaths);
        Assert.False(harness.FileSystem.Files.ContainsKey(
            Path.Combine(DaemonPaths.LoopDirectory("/root"), "sessions.log")));
    }

    [Fact]
    public void StoreRetireSessionWithSessionAppendsHistoryAndLogs()
    {
        var harness = new Harness();
        harness.FileSystem.Files[DaemonPaths.SessionPath("/root")] = " ses_x \n";

        harness.Store.RetireSession("/root", "why");

        var sessionsLog = harness.FileSystem.Files[
            Path.Combine(DaemonPaths.LoopDirectory("/root"), "sessions.log")];
        Assert.Contains("\"session\": \"ses_x\"", sessionsLog, StringComparison.Ordinal);
        Assert.Contains("\"retired_at\": \"2026-01-01T00:00:00Z\"", sessionsLog, StringComparison.Ordinal);
        Assert.Contains("\"reason\": \"why\"", sessionsLog, StringComparison.Ordinal);
        Assert.Contains(
            "retired session ses_x: why",
            harness.FileSystem.Files[DaemonPaths.LogPath("/root")], StringComparison.Ordinal);
        Assert.False(harness.FileSystem.Files.ContainsKey(DaemonPaths.SessionPath("/root")));
    }

    [Fact]
    public void StoreWriteTickLogTruncatesOutputAndKeepsFiftyLogs()
    {
        var harness = new Harness();
        var ticks = Path.Combine(DaemonPaths.LoopDirectory("/root"), "ticks");
        harness.FileSystem.Listings[ticks] = Enumerable
            .Range(0, 51)
            .Select(index => Path.Combine(ticks, $"{index:D2}.log"))
            .ToArray();

        var path = harness.Store.WriteTickLog("/root", new string('b', 20_005), 3, 1.26);

        Assert.Equal(Path.Combine(ticks, "20260101T000000Z.log"), path);
        var content = harness.FileSystem.Files[path];
        Assert.Contains("\"exit_code\": 3", content, StringComparison.Ordinal);
        Assert.Contains("\"duration_seconds\": 1.3", content, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('b', 20_001), content, StringComparison.Ordinal);
        Assert.Equal(Path.Combine(ticks, "00.log"), harness.FileSystem.DeletedPaths.Single());
    }

    [Fact]
    public void StoreWriteTickLogKeepsShortOutputWithoutPruning()
    {
        var harness = new Harness();

        var path = harness.Store.WriteTickLog("/root", "short", 0, 0.04);

        Assert.Contains("\"output\": \"short\"", harness.FileSystem.Files[path], StringComparison.Ordinal);
        Assert.Empty(harness.FileSystem.DeletedPaths);
    }

    [Fact]
    public void StoreLogAppendsAndRotatesLargeFiles()
    {
        var harness = new Harness();
        var path = DaemonPaths.LogPath("/root");

        harness.Store.Log("/root", "one");
        harness.Store.Log("/root", "two");
        Assert.Equal(2, harness.FileSystem.AppendedPaths.Count(entry => entry == path));

        harness.FileSystem.FileLengths[path] = 5_000_001;
        harness.Store.Log("/root", "three");

        Assert.Equal((path, path + ".1", true), harness.FileSystem.Moves.Single());
        Assert.Contains("three", harness.FileSystem.Files[path], StringComparison.Ordinal);
    }

    [Fact]
    public void StoreLogSwallowsIoFailures()
    {
        var harness = new Harness();
        harness.FileSystem.AppendException = new IOException("boom");

        harness.Store.Log("/root", "message");

        Assert.Empty(harness.FileSystem.Files);
    }

    [Fact]
    public async Task DaemonDiagnosticsWritesStructuredRecordsToTheLog()
    {
        // Arrange
        var fileSystem = new FakeFileSystem();
        var clock = new FakeClock();
        var diagnostics = new DaemonDiagnostics(new DaemonStore(fileSystem, clock), clock);

        // Act
        diagnostics.Emit("/root", DaemonDiagnostic.OutputHeldOpen(10_000));
        diagnostics.Emit("/root", DaemonDiagnostic.KillFailed(DaemonKillFailure.Win32));
        diagnostics.Emit("/root", DaemonDiagnostic.KillFailed(DaemonKillFailure.Aggregate));
        await diagnostics.DrainAsync();

        // Assert
        var lines = fileSystem.Files[DaemonPaths.LogPath("/root")]
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        using (JsonDocument held = JsonDocument.Parse(lines[0]))
        {
            Assert.Equal("2026-01-01T00:00:00Z", held.RootElement.GetProperty("timestamp").GetString());
            Assert.Equal("warn", held.RootElement.GetProperty("level").GetString());
            Assert.Equal("daemon", held.RootElement.GetProperty("subsystem").GetString());
            Assert.Equal("daemon.tick.output_held_open", held.RootElement.GetProperty("event").GetString());
            Assert.Equal("output_held_open", held.RootElement.GetProperty("error_code").GetString());
            Assert.Equal(10_000, held.RootElement.GetProperty("wait_ms").GetInt32());
            Assert.False(held.RootElement.TryGetProperty("failure", out _));
        }

        using (JsonDocument win32 = JsonDocument.Parse(lines[1]))
        {
            Assert.Equal("daemon.tick.kill_failed", win32.RootElement.GetProperty("event").GetString());
            Assert.Equal("kill_failed", win32.RootElement.GetProperty("error_code").GetString());
            Assert.Equal("win32_exception", win32.RootElement.GetProperty("failure").GetString());
            Assert.False(win32.RootElement.TryGetProperty("wait_ms", out _));
        }

        using (JsonDocument aggregate = JsonDocument.Parse(lines[2]))
        {
            Assert.Equal("aggregate_exception", aggregate.RootElement.GetProperty("failure").GetString());
        }

        Assert.DoesNotContain("kill refused", fileSystem.Files[DaemonPaths.LogPath("/root")], StringComparison.Ordinal);
    }

    [Fact]
    public async Task DaemonDiagnosticsSinkFailureIsDropped()
    {
        // Arrange
        var fileSystem = new FakeFileSystem { AppendException = new UnauthorizedAccessException("denied") };
        var clock = new FakeClock();
        var diagnostics = new DaemonDiagnostics(new DaemonStore(fileSystem, clock), clock);
        diagnostics.Emit("/root", DaemonDiagnostic.KillFailed(DaemonKillFailure.Aggregate));

        // Act
        Exception? failure = await Record.ExceptionAsync(diagnostics.DrainAsync);

        // Assert
        Assert.Null(failure);
        Assert.Empty(fileSystem.Files);
    }

    [Fact]
    public async Task DaemonDiagnosticsDrainWithoutEventsCompletes()
    {
        // Arrange
        var fileSystem = new FakeFileSystem();
        var clock = new FakeClock();
        var diagnostics = new DaemonDiagnostics(new DaemonStore(fileSystem, clock), clock);

        // Act
        await diagnostics.DrainAsync();

        // Assert
        Assert.Empty(fileSystem.Files);
    }

    // Test kind: state-based unit test. A blocked sink must not let the
    // bounded queue grow past its capacity or block producers.
    [Fact]
    public async Task DaemonDiagnosticsBoundsQueuedRecordsWhenTheSinkIsBlocked()
    {
        // Arrange
        using var sinkEntered = new ManualResetEventSlim();
        using var releaseSink = new ManualResetEventSlim();
        var fileSystem = new FakeFileSystem
        {
            AppendFailure = (_, _) =>
            {
                sinkEntered.Set();
                return releaseSink.Wait(TimeSpan.FromSeconds(10))
                    ? null
                    : new TimeoutException("the blocked sink was not released");
            },
        };
        var clock = new FakeClock();
        var diagnostics = new DaemonDiagnostics(new DaemonStore(fileSystem, clock), clock);
        const int Capacity = 64;
        const int Overflow = 100;

        // Act
        diagnostics.Emit("/root", DaemonDiagnostic.KillFailed(DaemonKillFailure.Win32));
        try
        {
            if (!sinkEntered.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new InvalidOperationException("the diagnostics pump did not start");
            }

            for (var index = 0; index < Overflow; index++)
            {
                diagnostics.Emit("/root", DaemonDiagnostic.KillFailed(DaemonKillFailure.Aggregate));
            }
        }
        finally
        {
            releaseSink.Set();
        }

        await diagnostics.DrainAsync();

        // Assert
        var lines = fileSystem.Files[DaemonPaths.LogPath("/root")]
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(Capacity + 1, lines.Length);
    }

    [Fact]
    public void StoreTryDeleteDeletesAndSwallowsIoFailures()
    {
        var harness = new Harness();
        harness.FileSystem.Files["/root/file"] = "x";

        harness.Store.TryDelete("/root/file");
        Assert.False(harness.FileSystem.Files.ContainsKey("/root/file"));

        harness.FileSystem.DeleteException = new IOException("boom");
        harness.Store.TryDelete("/root/file");
    }

    // ------------------------------------------------------------------
    // Real adapter boundaries
    // ------------------------------------------------------------------

    [Fact]
    public void SystemEnvironmentReportsProcessValues()
    {
        var environment = new SystemEnvironment();

        Assert.Equal(Environment.ProcessPath, environment.ProcessPath);
        Assert.Equal(Environment.ProcessId, environment.ProcessId);
    }

    [Fact]
    public void SystemClockReportsUtcNowInRange()
    {
        var clock = new OcFleet.Core.SystemClock();
        DateTimeOffset before = DateTimeOffset.UtcNow.AddMinutes(-1);

        DateTimeOffset now = clock.UtcNow;
        DateTimeOffset after = DateTimeOffset.UtcNow.AddMinutes(1);

        Assert.InRange(now, before, after);
    }

    [Fact]
    public void SystemClockSleepZeroCompletes()
    {
        var clock = new OcFleet.Core.SystemClock();

        Exception? result = Record.Exception(() => clock.Sleep(TimeSpan.Zero));

        Assert.Null(result);
    }

    [Fact]
    public void SystemElapsedTimerReportsNonNegativeElapsed()
    {
        IElapsedTimer timer = new SystemElapsedTimerFactory().Start();
        try
        {
            TimeSpan elapsed = timer.Elapsed;

            Assert.True(elapsed >= TimeSpan.Zero);
        }
        finally
        {
            timer.Stop();
        }
    }

    [Fact]
    public void SystemFileSystemForwardsEveryOperation()
    {
        var fileSystem = new SystemFileSystem();
        var directory = NewTempDirectory();
        try
        {
            var file = Path.Combine(directory, "file.txt");
            var moved = Path.Combine(directory, "moved.txt");
            var overwritten = Path.Combine(directory, "overwritten.txt");

            bool existsBeforeWrite = fileSystem.FileExists(file);
            fileSystem.WriteAllText(file, "one");
            bool existsAfterWrite = fileSystem.FileExists(file);
            string written = fileSystem.ReadAllText(file);
            fileSystem.AppendAllText(file, "two");
            string appended = fileSystem.ReadAllText(file);
            long length = fileSystem.FileLength(file);

            fileSystem.Move(file, moved, overwrite: false);
            bool sourceGone = fileSystem.FileExists(file);
            bool movedExists = fileSystem.FileExists(moved);

            fileSystem.WriteAllText(overwritten, "new");
            fileSystem.Move(overwritten, moved, overwrite: true);
            string overwrittenContent = fileSystem.ReadAllText(moved);
            fileSystem.Delete(moved);
            bool deletedGone = fileSystem.FileExists(moved);

            Assert.False(existsBeforeWrite);
            Assert.True(existsAfterWrite);
            Assert.Equal("one", written);
            Assert.Equal("onetwo", appended);
            Assert.Equal(6, length);
            Assert.False(sourceGone);
            Assert.True(movedExists);
            Assert.Equal("new", overwrittenContent);
            Assert.False(deletedGone);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void SystemFileSystemCreatesDirectoryAndFiltersFilesByGlob()
    {
        var fileSystem = new SystemFileSystem();
        var directory = NewTempDirectory();
        try
        {
            var subdirectory = Path.Combine(directory, "sub");

            fileSystem.CreateDirectory(subdirectory);
            bool subdirectoryExists = fileSystem.DirectoryExists(subdirectory);
            bool missingExists = fileSystem.DirectoryExists(Path.Combine(directory, "missing"));

            fileSystem.WriteAllText(Path.Combine(subdirectory, "a.log"), string.Empty);
            fileSystem.WriteAllText(Path.Combine(subdirectory, "b.txt"), string.Empty);
            IReadOnlyList<string> logs = fileSystem.GetFiles(subdirectory, "*.log");

            Assert.True(subdirectoryExists);
            Assert.False(missingExists);
            Assert.Single(logs);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void SystemFileSystemRejectsExclusiveLockWhileHeldAndReopensAfterRelease()
    {
        var fileSystem = new SystemFileSystem();
        var directory = NewTempDirectory();
        try
        {
            var lockPath = Path.Combine(directory, "daemon.lock");

            Stream? first = fileSystem.TryOpenExclusiveLock(lockPath);
            Stream? blockedWhileLocked = fileSystem.TryOpenExclusiveLock(lockPath);
            first?.Dispose();
            using Stream? second = fileSystem.TryOpenExclusiveLock(lockPath);

            Assert.NotNull(first);
            Assert.Null(blockedWhileLocked);
            Assert.NotNull(second);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void SystemSignalSourceHandlesSignalContexts()
    {
        var context = new PosixSignalContext(PosixSignal.SIGTERM);
        var called = false;

        SystemSignalSource.Handle(context, () => called = true);

        Assert.True(context.Cancel);
        Assert.True(called);
    }

    [Fact]
    public void SystemSignalSourceRegistersAndDisposesHandlers()
    {
        using IDisposable registration = new SystemSignalSource().Register(() => { });

        Assert.NotNull(registration);
    }

    [Fact]
    public void FleetRootLocatorFindsAnInitializedRoot()
    {
        using var repo = new TempRepo();
        _ = FleetInitializer.Initialize(repo.Root, new SystemClock(), new SystemGitProbe(), TestFiles.FileSystem, "main", null, false);

        Assert.Equal(repo.Root, new FleetRootLocator(new SystemGitProbe(), TestFiles.FileSystem).Find(repo.Root));
    }

    [Fact]
    public void FleetConfigLoaderLoadsDefaultConfig()
    {
        var directory = NewTempDirectory();
        try
        {
            Assert.Equal(30, new FleetConfigLoader(TestFiles.FileSystem).Load(directory).PollSeconds);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void FleetBoardStatusSourceReadsAnInitializedBoard()
    {
        using var repo = new TempRepo();
        _ = FleetInitializer.Initialize(
            repo.Root,
            new SystemClock(),
            new SystemGitProbe(),
            TestFiles.FileSystem,
            "main",
            null,
            false);

        BoardStatus status = new FleetBoardStatusSource(
            TestBoards.Source(new SystemGitProbe()),
            new FleetBoardStatusReadPort(TestBoards.Source(new SystemGitProbe())),
            TestFiles.FileSystem,
            new SystemClock()).Status(repo.Root);

        Assert.Equal(repo.Root, status.Root);
        Assert.Empty(status.Reasons);
        Assert.Equal(0, status.Counts.Ready);
    }

    [Fact]
    public void SystemProcessPortReportsLivenessAndSignals()
    {
        var port = new SystemProcessPort();

        Assert.True(port.IsAlive(Environment.ProcessId));
        Assert.False(port.IsAlive(int.MaxValue));
        Assert.Equal(0, port.Kill(Environment.ProcessId, 0));
        Assert.Equal(-1, port.Kill(int.MaxValue, 0));
        Assert.Equal(
            -1,
            SystemProcessPort.KillGuarded((_, _) => throw new DllNotFoundException("libc"), 1, 15));
    }

    [Fact]
    public async Task SystemProcessPortRunsRedirectedProcesses()
    {
        var port = new SystemProcessPort();
        var request = new ProcessRequest(
            "/bin/sh",
            Path.GetTempPath(),
            ["-c", "printf hello; printf oops 1>&2; exit 3"],
            new Dictionary<string, string>(StringComparer.Ordinal),
            RedirectOutput: true,
            "cannot start");

        using IProcessHandle handle = port.Start(request);

        Assert.True(handle.Id > 0);
        Assert.True(handle.WaitForExit(5_000));
        Assert.Equal(3, handle.ExitCode);
        Assert.Equal("hello", await handle.Output);
        Assert.Equal("oops", await handle.Error);
    }

    [Fact]
    public async Task SystemProcessPortStartsUnredirectedProcesses()
    {
        var port = new SystemProcessPort();
        var request = new ProcessRequest(
            "/bin/sh",
            Path.GetTempPath(),
            ["-c", "exit 0"],
            new Dictionary<string, string>(StringComparer.Ordinal),
            RedirectOutput: false,
            "cannot start");

        using IProcessHandle handle = port.Start(request);

        Assert.True(handle.WaitForExit(5_000));
        Assert.Equal(0, handle.ExitCode);
        Assert.Equal(string.Empty, await handle.Output);
        Assert.Equal(string.Empty, await handle.Error);
    }

    [Fact]
    public async Task SystemProcessPortPassesEnvironmentToTheChild()
    {
        var port = new SystemProcessPort();
        var request = new ProcessRequest(
            "/bin/sh",
            Path.GetTempPath(),
            ["-c", "printf \"$FLEET_ROOT\""],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["FLEET_ROOT"] = "/some/root" },
            RedirectOutput: true,
            "cannot start");

        using IProcessHandle handle = port.Start(request);

        Assert.True(handle.WaitForExit(5_000));
        Assert.Equal("/some/root", await handle.Output);
    }

    [Fact]
    public void SystemProcessPortStartFailureThrows()
    {
        var port = new SystemProcessPort();
        var request = new ProcessRequest(
            "oc-fleet-missing-" + Guid.NewGuid().ToString("N"),
            Path.GetTempPath(),
            [],
            new Dictionary<string, string>(StringComparer.Ordinal),
            RedirectOutput: false,
            "cannot start missing");

        Assert.Throws<Win32Exception>(() => port.Start(request));
    }

    [Fact]
    public void SystemProcessPortNullProcessThrowsFleetException()
    {
        FleetException exception = Assert.Throws<FleetException>(
            () => SystemProcessPort.Create(null, "cannot start fleetd", redirectOutput: false));

        Assert.Equal("cannot start fleetd", exception.Message);
        Assert.Equal("process_failed", exception.Code);
    }

    [Fact]
    public void SystemProcessHandleKillsARunningProcess()
    {
        var port = new SystemProcessPort();
        var request = new ProcessRequest(
            "/bin/sh",
            Path.GetTempPath(),
            ["-c", "exec /bin/sleep 30"],
            new Dictionary<string, string>(StringComparer.Ordinal),
            RedirectOutput: false,
            "cannot start");

        using IProcessHandle handle = port.Start(request);
        handle.Kill(entireProcessTree: true);
        bool exited = handle.WaitForExit(5_000);

        Assert.True(exited);
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task PipeCaptureCompletesWithAllTextAtEndOfStream()
    {
        // Arrange
        var text = new string('a', 10_000);
        using var reader = new StringReader(text);

        // Act
        using var capture = new PipeCapture(reader);

        // Assert
        Assert.Equal(text, await capture.Text);
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task PipeCaptureDisposedDuringAReadKeepsTheTextReadSoFar()
    {
        // Arrange
        using var reader = new ScriptedReader("partial", failure: null);
        var capture = new PipeCapture(reader);

        // Act
        capture.Dispose();

        // Assert
        Assert.Equal("partial", await capture.Text);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PipeCaptureReadFailureKeepsTheTextReadSoFar(bool disposed)
    {
        // Arrange
        Exception failure = disposed ? new ObjectDisposedException("pipe") : new IOException("broken pipe");
        using var reader = new ScriptedReader("partial", failure);

        // Act
        using var capture = new PipeCapture(reader);

        // Assert
        Assert.Equal("partial", await capture.Text);
    }

    // Test kind: true external-boundary integration test over real process pipes.
    [Fact]
    public async Task SystemProcessHandleDrainGivesUpOnAPipeHeldByADescendant()
    {
        // Arrange
        // The fixture uses a POSIX shell.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var request = new ProcessRequest(
            "/bin/sh",
            Path.GetTempPath(),
            ["-c", "sleep 5 & printf kept"],
            new Dictionary<string, string>(StringComparer.Ordinal),
            RedirectOutput: true,
            "cannot start");
        using IProcessHandle handle = new SystemProcessPort().Start(request);
        handle.WaitForExit(5_000);

        // Act
        var ended = handle.DrainOutput(1_000);

        // Assert
        Assert.False(ended);
        Assert.Equal("kept", await handle.Output);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static (int Code, string Output, string Error) RunMain(params string[] args)
    {
        lock (ConsoleGate)
        {
            TextWriter originalOutput = Console.Out;
            TextWriter originalError = Console.Error;
            using var output = new StringWriter();
            using var error = new StringWriter();
            try
            {
                Console.SetOut(output);
                Console.SetError(error);
                var code = Program.Main(args);
                return (code, output.ToString(), error.ToString());
            }
            finally
            {
                Console.SetOut(originalOutput);
                Console.SetError(originalError);
            }
        }
    }

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "oc-fleet-daemon-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static BoardStatus MakeBoardStatus(
        bool needsTick,
        IReadOnlyList<string>? reasons = null,
        bool paused = false,
        string? pausedReason = null) => new()
        {
            Root = "/root",
            Counts = new StatusCounts { Ready = 2, Review = 1, Blocked = 1 },
            Wip = new WipStatus { Doing = 1, Max = 3, Load = 4, MaxLoad = 8, Mode = "auto" },
            Capacity = null,
            Paused = paused,
            PausedReason = pausedReason,
            NeedsTick = needsTick,
            Reasons = reasons ?? [],
            GeneratedAt = "2026-01-01T00:00:00Z",
        };

    private static FakeProcessHandle ExitedProcess(int exitCode, string stdout = "", string stderr = "")
    {
        var handle = new FakeProcessHandle
        {
            ExitCode = exitCode,
            Output = Task.FromResult(stdout),
            Error = Task.FromResult(stderr),
        };
        handle.WaitResults.Enqueue(true);
        return handle;
    }

    private sealed class TempRepo : IDisposable
    {
        public TempRepo()
        {
            Root = NewTempDirectory();
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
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

    private sealed class Harness
    {
        public Harness()
        {
            Store = new DaemonStore(FileSystem, Clock);
            Diagnostics = new RecordingDiagnostics();
            Runner = CreateRunner(Diagnostics);
            Host = new DaemonHost(
                Console,
                Environment,
                Roots,
                FileSystem,
                Processes,
                Clock,
                Stop,
                Signals,
                Configs,
                Boards,
                Ticks,
                Store);
            HostWithRealRunner = new DaemonHost(
                Console,
                Environment,
                Roots,
                FileSystem,
                Processes,
                Clock,
                Stop,
                Signals,
                Configs,
                Boards,
                Runner,
                Store);
        }

        public FakeConsole Console { get; } = new();

        public FakeEnvironment Environment { get; } = new();

        public FakeRoots Roots { get; } = new();

        public FakeFileSystem FileSystem { get; } = new();

        public FakeProcessPort Processes { get; } = new();

        public FakeClock Clock { get; } = new();

        public StopRequestState Stop { get; } = new();

        public FakeSignals Signals { get; } = new();

        public FakeConfigLoader Configs { get; } = new();

        public FakeBoardStatusSource Boards { get; } = new();

        public FakeTickRunner Ticks { get; } = new();

        public DaemonStore Store { get; }

        public RecordingDiagnostics Diagnostics { get; }

        public DaemonHost Host { get; }

        public DaemonHost HostWithRealRunner { get; }

        public DaemonTickRunner Runner { get; }

        public DaemonTickRunner CreateRunner(IDaemonDiagnostics diagnostics) =>
            new(
                FileSystem,
                Processes,
                Clock,
                new FakeElapsedTimerFactory(Clock.Timer),
                Stop,
                Boards,
                Configs,
                Store,
                diagnostics);

        public int Run(params string[] args) => Host.Run(args);

        public DaemonState ReadState() =>
            JsonSerializer.Deserialize<DaemonState>(
                FileSystem.Files[DaemonPaths.StatePath(Roots.Root)],
                FleetJson.Options)!;
    }

    private sealed class FakeConsole : IDaemonConsole
    {
        public List<string> Lines { get; } = [];

        public List<string> Errors { get; } = [];

        public string Output => string.Join(Environment.NewLine, Lines);

        public void WriteLine(string text) => Lines.Add(text);

        public void WriteErrorLine(string text) => Errors.Add(text);
    }

    private sealed class FakeEnvironment : IDaemonEnvironment
    {
        public string? ProcessPath { get; set; }

        public int ProcessId { get; set; } = 4321;
    }

    private sealed class FakeRoots : IRootLocator
    {
        public string Root { get; set; } = "/root";

        public List<string?> Requests { get; } = [];

        public string Find(string? explicitRoot)
        {
            Requests.Add(explicitRoot);
            return Root;
        }
    }

    private sealed class FakeFileSystem : IDaemonFileSystem
    {
        public Dictionary<string, string> Files { get; } = [with(StringComparer.Ordinal)];

        public HashSet<string> Directories { get; } = [with(StringComparer.Ordinal)];

        public Dictionary<string, long> FileLengths { get; } = [with(StringComparer.Ordinal)];

        public Dictionary<string, string[]> Listings { get; } = [with(StringComparer.Ordinal)];

        public List<string> CreatedDirectories { get; } = [];

        public List<string> DeletedPaths { get; } = [];

        public List<(string Source, string Destination, bool Overwrite)> Moves { get; } = [];

        public List<string> AppendedPaths { get; } = [];

        public HashSet<string> SkipWrites { get; } = [with(StringComparer.Ordinal)];

        public bool LockBusy { get; set; }

        public Exception? ReadException { get; set; }

        public Exception? AppendException { get; set; }

        public Func<string, string, Exception?>? AppendFailure { get; set; }

        public Exception? DeleteException { get; set; }

        public TrackingStream? LastLock { get; private set; }

        public bool FileExists(string path) => Files.ContainsKey(path);

        public bool DirectoryExists(string path) => Directories.Contains(path);

        public string ReadAllText(string path) =>
            ReadException is { } exception ? throw exception : Files[path];

        public void WriteAllText(string path, string contents)
        {
            if (SkipWrites.Contains(path))
            {
                return;
            }

            Files[path] = contents;
        }

        public void AppendAllText(string path, string contents)
        {
            if (AppendException is { } exception)
            {
                throw exception;
            }

            if (AppendFailure?.Invoke(path, contents) is { } failure)
            {
                throw failure;
            }

            AppendedPaths.Add(path);
            Files[path] = Files.TryGetValue(path, out var existing) ? existing + contents : contents;
        }

        public void Delete(string path)
        {
            if (DeleteException is { } exception)
            {
                throw exception;
            }

            DeletedPaths.Add(path);
            Files.Remove(path);
        }

        public void Move(string source, string destination, bool overwrite)
        {
            Moves.Add((source, destination, overwrite));
            if (Files.Remove(source, out var contents))
            {
                Files[destination] = contents;
            }
        }

        public void CreateDirectory(string path) => CreatedDirectories.Add(path);

        public long FileLength(string path)
        {
            if (FileLengths.TryGetValue(path, out var length))
            {
                return length;
            }

            return Files.TryGetValue(path, out var contents) ? contents.Length : 0;
        }

        public IReadOnlyList<string> GetFiles(string path, string pattern) =>
            Listings.TryGetValue(path, out var files) ? files : [];

        public Stream? TryOpenExclusiveLock(string path)
        {
            if (LockBusy)
            {
                return null;
            }

            LastLock = new TrackingStream();
            return LastLock;
        }
    }

    private sealed class RecordingDiagnostics : IDaemonDiagnostics
    {
        public List<string> Roots { get; } = [];

        public List<DaemonDiagnostic> Records { get; } = [];

        public Exception? Failure { get; set; }

        public int Attempts { get; private set; }

        public void Emit(string root, DaemonDiagnostic diagnostic)
        {
            Attempts++;
            if (Failure is { } failure)
            {
                throw failure;
            }

            Roots.Add(root);
            Records.Add(diagnostic);
        }
    }

    private sealed class FakeProcessPort : IProcessPort
    {
        public Func<ProcessRequest, IProcessHandle>? StartHandler { get; set; }

        public List<ProcessRequest> Requests { get; } = [];

        public Queue<bool> AliveResults { get; } = new();

        public bool DefaultAlive { get; set; }

        public List<(int Pid, int Signal)> Kills { get; } = [];

        public IProcessHandle Start(ProcessRequest request)
        {
            Requests.Add(request);
            return StartHandler is { } handler
                ? handler(request)
                : throw new InvalidOperationException("no start handler");
        }

        public bool IsAlive(int pid) =>
            AliveResults.Count > 0 ? AliveResults.Dequeue() : DefaultAlive;

        public int Kill(int pid, int signal)
        {
            Kills.Add((pid, signal));
            return 0;
        }
    }

    private sealed class FakeProcessHandle : IProcessHandle
    {
        public int Id { get; set; } = 4242;

        public Task<string> Output { get; set; } = Task.FromResult(string.Empty);

        public Task<string> Error { get; set; } = Task.FromResult(string.Empty);

        public Queue<bool> WaitResults { get; } = new();

        public List<int> WaitCalls { get; } = [];

        public List<bool> KillCalls { get; } = [];

        public int ExitCode { get; set; }

        public bool KillThrows { get; set; }

        public bool WaitThrows { get; set; }

        public bool Disposed { get; private set; }

        public Exception? KillFailure { get; set; }

        private TaskCompletionSource<string>? _openPipe;
        private string _partial = string.Empty;

        public void SetPartialOutput(string value)
        {
            _partial = value;
            _openPipe = new TaskCompletionSource<string>();
            Output = _openPipe.Task;
        }

        public bool DrainOutput(int milliseconds) => _openPipe?.TrySetResult(_partial) != true;

        public bool WaitForExit(int milliseconds)
        {
            WaitCalls.Add(milliseconds);
            if (WaitThrows)
            {
                throw new InvalidOperationException("wait");
            }

            return WaitResults.Count > 0 && WaitResults.Dequeue();
        }

        public void Kill(bool entireProcessTree)
        {
            KillCalls.Add(entireProcessTree);
            if (KillFailure is not null)
            {
                throw KillFailure;
            }

            if (KillThrows)
            {
                throw new InvalidOperationException("kill");
            }
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeClock : IClock
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public DateTimeOffset UtcNow
        {
            get
            {
                DateTimeOffset value = _now;
                if (AdvanceOnRead)
                {
                    _now += ReadStep;
                }

                return value;
            }

            set => _now = value;
        }

        public bool AdvanceOnRead { get; set; }

        public TimeSpan ReadStep { get; set; } = TimeSpan.FromHours(1);

        public TimeSpan SleepStep { get; set; } = TimeSpan.FromMilliseconds(250);

        public List<TimeSpan> Sleeps { get; } = [];

        public Action? OnSleep { get; set; }

        public FakeTimer Timer { get; } = new();

        public void Sleep(TimeSpan duration)
        {
            Sleeps.Add(duration);
            _now += SleepStep;
            OnSleep?.Invoke();
        }
    }

    private sealed class FakeElapsedTimerFactory(IElapsedTimer timer) : IElapsedTimerFactory
    {
        public IElapsedTimer Start() => timer;
    }

    private sealed class FakeTimer : IElapsedTimer
    {
        public TimeSpan Elapsed { get; set; } = TimeSpan.FromSeconds(1);

        public bool Stopped { get; private set; }

        public void Stop() => Stopped = true;
    }

    private sealed class FakeSignals : ISignalSource
    {
        public Action? Callback { get; private set; }

        public FakeRegistration Registration { get; private set; } = new();

        public IDisposable Register(Action onStop)
        {
            Callback = onStop;
            Registration = new FakeRegistration();
            return Registration;
        }
    }

    private sealed class FakeRegistration : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeConfigLoader : IConfigLoader
    {
        public FleetConfig Config { get; set; } = new();

        public FleetConfig Load(string root) => Config;
    }

    private sealed class FakeBoardStatusSource : IBoardStatusSource
    {
        public BoardStatus StatusValue { get; set; } = MakeBoardStatus(needsTick: true);

        public List<string> Calls { get; } = [];

        public BoardStatus Status(string root)
        {
            Calls.Add(root);
            return StatusValue;
        }
    }

    private sealed class FakeTickRunner : ITickRunner
    {
        public Func<string, TickOptions, TickResult> Handler { get; set; } = (_, _) => new TickResult();

        public List<(string Root, TickOptions Options)> Calls { get; } = [];

        public TickResult Run(string root, TickOptions options)
        {
            Calls.Add((root, options));
            return Handler(root, options);
        }
    }

    /// <summary>Yields one chunk, then fails or waits until the read is cancelled.</summary>
    private sealed class ScriptedReader(string chunk, Exception? failure) : TextReader
    {
        private bool _read;

        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (!_read)
            {
                _read = true;
                chunk.CopyTo(buffer.Span);
                return chunk.Length;
            }

            if (failure is not null)
            {
                throw failure;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class TrackingStream : MemoryStream
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
