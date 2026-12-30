using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using OcFleet.Core;

[assembly: InternalsVisibleTo("OcFleet.Tests")]

namespace OcFleet.Daemon;

internal static class Program
{
    internal static int Main(string[] args) => Composition.CreateHost().Run(args);
}

/// <summary>Parses arguments and dispatches the daemon commands.</summary>
internal sealed class DaemonHost(
    IDaemonConsole console,
    IDaemonEnvironment environment,
    IRootLocator roots,
    IDaemonFileSystem fileSystem,
    IProcessPort processes,
    IClock clock,
    StopRequestState stop,
    ISignalSource signals,
    IConfigLoader configs,
    IBoardStatusSource boards,
    ITickRunner ticks,
    DaemonStore store)
{
    private const int SigTerm = 15;
    private const int SigKill = 9;

    private static readonly HashSet<string> ValueOptions = [with(StringComparer.Ordinal), "root", "interval", "max-ticks", "agent", "opencode", "prompt", "timeout-minutes"];

    private static readonly HashSet<string> FlagOptions = [with(StringComparer.Ordinal), "json", "force", "dry-run", "help"];

    internal int Run(string[] args)
    {
        using IDisposable registration = signals.Register(stop.Request);
        try
        {
            Parsed parsed = Parse(args);
            if (parsed.GetFlag("help"))
            {
                PrintHelp();
                return 0;
            }

            return parsed.Command switch
            {
                "loop" => Loop(parsed),
                "start" => Start(parsed),
                "stop" => Stop(parsed),
                "status" => StatusCommand(parsed),
                "once" => Once(parsed),
                null => PrintHelpAndReturn(),
                _ => throw new FleetException($"unknown command {parsed.Command}", "usage"),
            };
        }
        catch (FleetException exception)
        {
            console.WriteErrorLine($"fleetd: {exception.Message}");
            return 1;
        }
    }

    private int PrintHelpAndReturn()
    {
        PrintHelp();
        return 2;
    }

    private int Loop(Parsed parsed)
    {
        var root = roots.Find(parsed.Get("root"));
        var loopDirectory = DaemonPaths.LoopDirectory(root);
        fileSystem.CreateDirectory(loopDirectory);
        Stream? lockHandle = null;
        try
        {
            lockHandle = fileSystem.TryOpenExclusiveLock(Path.Combine(loopDirectory, "daemon.lock"));
            if (lockHandle is null)
            {
                console.WriteErrorLine("fleetd is already running for this board");
                return 1;
            }

            DaemonState state = store.ReadState(root);
            store.WriteState(root, state);
            fileSystem.WriteAllText(
                DaemonPaths.PidPath(root),
                environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "\n");
            store.Log(root, $"fleetd started pid={environment.ProcessId} root={root}");
            FleetConfig config = configs.Load(root);
            var interval = Math.Max(5, parsed.GetInt("interval") ?? config.PollSeconds);
            var maxTicks = parsed.GetInt("max-ticks");
            var completed = 0;
            try
            {
                while (!stop.Requested && !RunTickAttempt(root, parsed, ref completed, maxTicks))
                {
                    SleepInterruptible(interval);
                }
            }
            finally
            {
                store.TryDelete(DaemonPaths.PidPath(root));
                store.Log(root, "fleetd stopped");
            }

            return 0;
        }
        finally
        {
            lockHandle?.Dispose();
        }
    }

    private bool RunTickAttempt(string root, Parsed parsed, ref int completed, int? maxTicks)
    {
        try
        {
            TickResult result = ticks.Run(root, TickOptions.From(parsed));
            if (result.Ran)
            {
                completed++;
                if (maxTicks is > 0 && completed >= maxTicks)
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception exception)
        {
            store.Log(root, $"tick crashed: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
    }

    private int Start(Parsed parsed)
    {
        var root = roots.Find(parsed.Get("root"));
        DaemonStatus status = DaemonStatusFor(root);
        if (status.Running)
        {
            console.WriteLine($"fleetd already running (pid {status.Pid})");
            return 0;
        }

        var executable = environment.ProcessPath
                         ?? throw new FleetException("cannot locate fleetd executable", "process_failed");
        var childArguments = new List<string>
        {
            "loop",
            "--root",
            root,
        };
        CopyIfPresent(parsed, childArguments, "interval");
        CopyIfPresent(parsed, childArguments, "agent");
        CopyIfPresent(parsed, childArguments, "opencode");
        CopyIfPresent(parsed, childArguments, "prompt");
        var log = DaemonPaths.LogPath(root);
        fileSystem.CreateDirectory(DaemonPaths.LoopDirectory(root));
        var request = new ProcessRequest(
            executable,
            root,
            childArguments,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["FLEET_ROOT"] = root },
            RedirectOutput: false,
            "cannot start fleetd");
        using IProcessHandle child = processes.Start(request);
        fileSystem.WriteAllText(
            DaemonPaths.PidPath(root),
            child.Id.ToString(CultureInfo.InvariantCulture) + "\n");
        console.WriteLine($"fleetd started (pid {child.Id}); log {log}");
        return 0;
    }

    private int Stop(Parsed parsed)
    {
        var root = roots.Find(parsed.Get("root"));
        DaemonStatus status = DaemonStatusFor(root);
        if (status.Pid is not { } pid || !status.Running)
        {
            console.WriteLine("fleetd is not running");
            store.TryDelete(DaemonPaths.PidPath(root));
            return 0;
        }

        _ = processes.Kill(pid, SigTerm);
        for (var attempt = 0; attempt < 100 && processes.IsAlive(pid); attempt++)
        {
            clock.Sleep(TimeSpan.FromMilliseconds(100));
        }

        if (processes.IsAlive(pid))
        {
            _ = processes.Kill(pid, SigKill);
        }

        store.TryDelete(DaemonPaths.PidPath(root));
        console.WriteLine($"fleetd stopped (pid {pid})");
        return 0;
    }

    private int StatusCommand(Parsed parsed)
    {
        var root = roots.Find(parsed.Get("root"));
        DaemonBoardStatus data = Status(root);
        if (parsed.GetFlag("json"))
        {
            console.WriteLine(JsonSerializer.Serialize(data, FleetJson.Options));
            return 0;
        }

        console.WriteLine(JsonSerializer.Serialize(data.Daemon, FleetJson.Options));
        console.WriteLine(
            $"needs_tick={data.NeedsTick} doing={data.Wip.Doing}/{data.Wip.Max} "
            + $"load={data.Wip.Load}/{data.Wip.MaxLoad} ({data.Wip.Mode}) "
            + $"ready={data.Counts.Ready} review={data.Counts.Review} blocked={data.Counts.Blocked}");
        if (data.Reasons.Count > 0)
        {
            console.WriteLine("reasons: " + string.Join("; ", data.Reasons));
        }

        return 0;
    }

    private int Once(Parsed parsed)
    {
        var root = roots.Find(parsed.Get("root"));
        TickResult result = ticks.Run(root, TickOptions.From(parsed));
        console.WriteLine(JsonSerializer.Serialize(result, FleetJson.Options));
        return 0;
    }

    private DaemonBoardStatus Status(string root)
    {
        BoardStatus board = boards.Status(root);
        return new DaemonBoardStatus
        {
            Root = board.Root,
            Counts = board.Counts,
            Wip = board.Wip,
            Capacity = board.Capacity,
            NeedsTick = board.NeedsTick,
            Reasons = board.Reasons,
            InFlight = board.InFlight,
            ReviewsPending = board.ReviewsPending,
            Ready = board.Ready,
            Blocked = board.Blocked,
            DoneUnintegrated = board.DoneUnintegrated,
            ExpiredLeases = board.ExpiredLeases,
            GeneratedAt = board.GeneratedAt,
            Daemon = DaemonStatusFor(root),
        };
    }

    private DaemonStatus DaemonStatusFor(string root)
    {
        fileSystem.CreateDirectory(DaemonPaths.LoopDirectory(root));
        int? pid = null;
        var pidPath = DaemonPaths.PidPath(root);
        if (fileSystem.FileExists(pidPath)
            && int.TryParse(
                fileSystem.ReadAllText(pidPath).Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var parsedPid))
        {
            pid = parsedPid;
        }

        var ticksDirectory = Path.Combine(DaemonPaths.LoopDirectory(root), "ticks");
        List<string> lastLogs = fileSystem.DirectoryExists(ticksDirectory)
            ? fileSystem.GetFiles(ticksDirectory, "*.log").Order(StringComparer.Ordinal).TakeLast(3).ToList()
            : [];
        return new DaemonStatus
        {
            Running = pid is not null && processes.IsAlive(pid.Value),
            Pid = pid,
            Session = store.ReadSession(root),
            State = store.ReadState(root),
            Log = DaemonPaths.LogPath(root),
            LastTickLogs = lastLogs,
        };
    }

    private void SleepInterruptible(int seconds)
    {
        DateTimeOffset deadline = clock.UtcNow.AddSeconds(seconds);
        while (!stop.Requested && clock.UtcNow < deadline)
        {
            clock.Sleep(TimeSpan.FromMilliseconds(250));
        }
    }

    private static void CopyIfPresent(Parsed parsed, List<string> arguments, string name)
    {
        if (parsed.Get(name) is { } value)
        {
            arguments.Add("--" + name);
            arguments.Add(value);
        }
    }

    private void PrintHelp() =>
        console.WriteLine(
            """
            fleetd — self-driving heartbeat for oc-fleet

            usage: fleetd [--root PATH] <loop|start|stop|status|once> [options]

            loop/start/once: --interval N --agent NAME --opencode BIN --prompt TEXT
                             --timeout-minutes N --force --dry-run
            """);

    internal static Parsed Parse(string[] args)
    {
        var options = new Dictionary<string, List<string?>>(StringComparer.Ordinal);
        var positionals = new List<string>();
        string? command = null;
        var index = 0;
        while (index < args.Length)
        {
            var arg = args[index];
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                index = ParseOption(args, index, options);
                continue;
            }

            if (command is null)
            {
                command = arg;
            }
            else
            {
                positionals.Add(arg);
            }

            index++;
        }

        return new Parsed(command, options);
    }

    private static int ParseOption(
        string[] args,
        int index,
        Dictionary<string, List<string?>> options)
    {
        var arg = args[index];
        var equal = arg.IndexOf('=', StringComparison.Ordinal);
        var name = equal >= 0 ? arg[2..equal] : arg[2..];
        string? value = null;
        if (equal >= 0)
        {
            value = arg[(equal + 1)..];
        }
        else if (ValueOptions.Contains(name)
                 && index + 1 < args.Length
                 && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            index++;
            value = args[index];
        }

        if (!ValueOptions.Contains(name) && !FlagOptions.Contains(name))
        {
            throw new FleetException($"unknown option --{name}", "usage");
        }

        AddOptionValue(options, name, value ?? "true");
        return index + 1;
    }

    private static void AddOptionValue(
        Dictionary<string, List<string?>> options,
        string name,
        string value)
    {
        if (!options.TryGetValue(name, out List<string?>? values))
        {
            values = [];
            options[name] = values;
        }

        values.Add(value);
    }
}

/// <summary>One heartbeat iteration against the opencode process boundary.</summary>
internal sealed partial class DaemonTickRunner(
    IDaemonFileSystem fileSystem,
    IProcessPort processes,
    IClock clock,
    IElapsedTimerFactory timers,
    StopRequestState stop,
    IBoardStatusSource boards,
    IConfigLoader configs,
    DaemonStore store,
    IDaemonDiagnostics diagnostics) : ITickRunner
{
    private const string AutomaticTickPrompt = "fleet tick";
    private const string ForcedTickPrompt = "fleet tick (forced)";
    private const int OutputDrainMilliseconds = 10_000;

    [GeneratedRegex(@"\bses_[A-Za-z0-9]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex SessionPatternValue();

    public TickResult Run(string root, TickOptions options)
    {
        BoardStatus status = boards.Status(root);
        TickResult? skipped = SkipResult(status, options);
        if (skipped is not null)
        {
            return skipped;
        }

        List<string> command = OpencodeCommand(root, options);
        if (options.DryRun)
        {
            return new TickResult
            {
                Ran = false,
                DryRun = true,
                Command = command,
                Status = status,
            };
        }

        var loopDirectory = DaemonPaths.LoopDirectory(root);
        fileSystem.CreateDirectory(loopDirectory);
        Stream? tickLock = null;
        try
        {
            tickLock = fileSystem.TryOpenExclusiveLock(Path.Combine(loopDirectory, "tick.lock"));
            if (tickLock is null)
            {
                return new TickResult { Ran = false, Reason = "another tick is already running" };
            }

            return RunLocked(root, loopDirectory, options, command);
        }
        finally
        {
            tickLock?.Dispose();
        }
    }

    private static TickResult? SkipResult(BoardStatus status, TickOptions options)
    {
        if (status.Paused && !options.Force)
        {
            return new TickResult
            {
                Ran = false,
                Reason = PausedReason(status.PausedReason),
                Status = status,
            };
        }

        if (!status.NeedsTick && !options.Force)
        {
            return new TickResult
            {
                Ran = false,
                Reason = "board does not need a tick",
                Status = status,
            };
        }

        return null;
    }

    private TickResult RunLocked(
        string root,
        string loopDirectory,
        TickOptions options,
        List<string> command)
    {
        FleetConfig config = configs.Load(root);
        var timeout = TimeSpan.FromMinutes(options.ResolveTimeoutMinutes() ?? config.MaxTickMinutes);
        IElapsedTimer started = timers.Start();
        var stdoutPath = Path.Combine(loopDirectory, "last_tick.stdout");
        var stderrPath = Path.Combine(loopDirectory, "last_tick.stderr");
        store.Log(root, "tick start: " + string.Join(' ', command.Take(7)) + " …");
        (int ExitCode, bool TimedOut) execution =
            ExecuteTick(root, command, timeout, started, stdoutPath, stderrPath);
        started.Stop();
        (string Output, string LogPath, DaemonState State) outcome =
            RecordOutcome(root, execution.ExitCode, execution.TimedOut, started, stdoutPath, stderrPath);
        RetireSessions(root, config, outcome.State, execution.ExitCode, outcome.Output);
        var currentSession = store.ReadSession(root);
        return new TickResult
        {
            Ran = true,
            ExitCode = execution.ExitCode,
            DurationSeconds = Math.Round(started.Elapsed.TotalSeconds, 1),
            Session = currentSession,
            Log = outcome.LogPath,
            TimedOut = execution.TimedOut,
        };
    }

    private (int ExitCode, bool TimedOut) ExecuteTick(
        string root,
        List<string> command,
        TimeSpan timeout,
        IElapsedTimer started,
        string stdoutPath,
        string stderrPath)
    {
        var exitCode = -1;
        var timedOut = false;

        // Cleared first so that a tick which fails part way can never record the
        // output of an earlier tick.
        fileSystem.WriteAllText(stdoutPath, string.Empty);
        fileSystem.WriteAllText(stderrPath, string.Empty);
        try
        {
            IProcessHandle running = StartTickProcess(root, command);
            using IProcessHandle process = running;
            while (true)
            {
                if (stop.Requested)
                {
                    Terminate(root, process);
                    exitCode = 130;
                    break;
                }

                if (process.WaitForExit(250))
                {
                    exitCode = process.ExitCode;
                    break;
                }

                if (started.Elapsed > timeout)
                {
                    timedOut = true;
                    Terminate(root, process);
                    exitCode = 124;
                    break;
                }
            }

            // Every wait is bounded: a tick ends at most about 30 seconds after
            // its timeout (termination, exit, then output).
            process.WaitForExit(10_000);
            if (!process.DrainOutput(OutputDrainMilliseconds))
            {
                TryEmitDiagnostic(root, DaemonDiagnostic.OutputHeldOpen(OutputDrainMilliseconds));
            }

            var tickStdout = process.Output.GetAwaiter().GetResult();
            var tickStderr = process.Error.GetAwaiter().GetResult();
            fileSystem.WriteAllText(stdoutPath, tickStdout);
            fileSystem.WriteAllText(stderrPath, tickStderr);
        }
        catch (Exception exception) when (exception is not FleetException)
        {
            fileSystem.WriteAllText(stderrPath, exception.Message);
            exitCode = 127;
        }

        return (exitCode, timedOut);
    }

    private (string Output, string LogPath, DaemonState State) RecordOutcome(
        string root,
        int exitCode,
        bool timedOut,
        IElapsedTimer started,
        string stdoutPath,
        string stderrPath)
    {
        var stdout = fileSystem.FileExists(stdoutPath) ? fileSystem.ReadAllText(stdoutPath) : string.Empty;
        var stderr = fileSystem.FileExists(stderrPath) ? fileSystem.ReadAllText(stderrPath) : string.Empty;
        var output = stdout + (string.IsNullOrWhiteSpace(stderr) ? string.Empty : "\n" + stderr);
        var logPath = store.WriteTickLog(root, output, exitCode, started.Elapsed.TotalSeconds);
        Match sessionMatch = SessionPatternValue().Match(output);
        if (sessionMatch.Success)
        {
            store.SaveSession(root, sessionMatch.Value);
        }

        DaemonState state = store.ReadState(root);
        if (exitCode == 0)
        {
            state = state with { Failures = 0, Ticks = state.Ticks + 1 };
        }
        else
        {
            state = state with { Failures = state.Failures + 1 };
        }

        state = state with
        {
            LastTickAt = FleetTime.Format(clock.UtcNow),
            LastExitCode = exitCode,
            LastDurationSeconds = Math.Round(started.Elapsed.TotalSeconds, 1),
            LastLog = logPath,
            TimedOut = timedOut,
        };
        store.WriteState(root, state);
        store.Log(root, $"tick end: exit={exitCode} duration={started.Elapsed.TotalSeconds:F1}s log={logPath}");
        return (output, logPath, state);
    }

    private void RetireSessions(
        string root,
        FleetConfig config,
        DaemonState state,
        int exitCode,
        string output)
    {
        var lowered = output.ToLowerInvariant();
        var contextMarkers = new[] { "context", "too long", "token limit", "compaction", "overflow" };
        var contextRelated = Array.Exists(contextMarkers, marker => lowered.Contains(marker, StringComparison.Ordinal));
        if (exitCode != 0 && (state.Failures >= 2 || contextRelated))
        {
            store.RetireSession(
                root,
                $"exit {exitCode}" + (contextRelated ? " (context-related)" : string.Empty));
            state = state with { Ticks = 0 };
            store.WriteState(root, state);
        }

        if (state.Ticks >= config.MaxSessionTicks)
        {
            store.RetireSession(root, $"session age {config.MaxSessionTicks} ticks");
            state = state with { Ticks = 0 };
            store.WriteState(root, state);
        }
    }

    private static string PausedReason(string? reason) =>
        string.IsNullOrWhiteSpace(reason)
            ? "fleet auto-ticks are paused"
            : $"fleet auto-ticks are paused: {reason}";

    private IProcessHandle StartTickProcess(string root, List<string> command)
    {
        var request = new ProcessRequest(
            command[0],
            root,
            command.Skip(1).ToArray(),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["FLEET_ROOT"] = root,
                ["FLEET_DAEMON"] = "1",
            },
            RedirectOutput: true,
            $"cannot start {command[0]}");
        return processes.Start(request);
    }

    private void Terminate(string root, IProcessHandle process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            return;
        }
        catch (Win32Exception)
        {
            TryEmitDiagnostic(root, DaemonDiagnostic.KillFailed(DaemonKillFailure.Win32));
        }
        catch (AggregateException)
        {
            TryEmitDiagnostic(root, DaemonDiagnostic.KillFailed(DaemonKillFailure.Aggregate));
        }

        try
        {
            process.WaitForExit(10_000);
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
    }

    private void TryEmitDiagnostic(string root, DaemonDiagnostic diagnostic)
    {
        try
        {
            diagnostics.Emit(root, diagnostic);
        }
        catch (Exception exception)
        {
            // Diagnostics are best effort and never change the tick outcome or capture.
            _ = exception;
        }
    }

    private List<string> OpencodeCommand(string root, TickOptions options)
    {
        FleetConfig config = configs.Load(root);
        var binary = options.Opencode ?? config.OpencodeBin;
        var command = new List<string>
        {
            binary,
            "run",
            "--agent",
            options.Agent ?? config.AgentName,
            "--auto",
            "--format",
            "json",
        };
        var session = store.ReadSession(root);
        if (!string.IsNullOrWhiteSpace(session))
        {
            command.Add("--session");
            command.Add(session);
        }
        else
        {
            command.Add("--title");
            command.Add("Fleet loop");
        }

        command.Add(options.Prompt
            ?? (options.Force ? ForcedTickPrompt : AutomaticTickPrompt));
        return command;
    }
}

/// <summary>Reads and writes the daemon state files through the filesystem port.</summary>
internal sealed class DaemonStore(IDaemonFileSystem fileSystem, IClock clock)
{
    public DaemonState ReadState(string root)
    {
        fileSystem.CreateDirectory(DaemonPaths.LoopDirectory(root));
        var path = DaemonPaths.StatePath(root);
        if (!fileSystem.FileExists(path))
        {
            return new DaemonState();
        }

        try
        {
            return JsonSerializer.Deserialize<DaemonState>(fileSystem.ReadAllText(path), FleetJson.Options)
                   ?? new DaemonState();
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return new DaemonState();
        }
    }

    public void WriteState(string root, DaemonState state)
    {
        fileSystem.CreateDirectory(DaemonPaths.LoopDirectory(root));
        fileSystem.WriteAllText(
            DaemonPaths.StatePath(root),
            JsonSerializer.Serialize(state, FleetJson.Options) + "\n");
    }

    public string? ReadSession(string root)
    {
        fileSystem.CreateDirectory(DaemonPaths.LoopDirectory(root));
        var path = DaemonPaths.SessionPath(root);
        return fileSystem.FileExists(path) ? fileSystem.ReadAllText(path).Trim() : null;
    }

    public void SaveSession(string root, string session)
    {
        fileSystem.CreateDirectory(DaemonPaths.LoopDirectory(root));
        fileSystem.WriteAllText(DaemonPaths.SessionPath(root), session.Trim() + "\n");
    }

    public void RetireSession(string root, string reason)
    {
        var session = ReadSession(root);
        if (!string.IsNullOrWhiteSpace(session))
        {
            fileSystem.CreateDirectory(DaemonPaths.LoopDirectory(root));
            fileSystem.AppendAllText(
                Path.Combine(DaemonPaths.LoopDirectory(root), "sessions.log"),
                JsonSerializer.Serialize(
                    new { session, retired_at = FleetTime.Format(clock.UtcNow), reason },
                    FleetJson.Options)
                + "\n");
            Log(root, $"retired session {session}: {reason}");
        }

        TryDelete(DaemonPaths.SessionPath(root));
    }

    public string WriteTickLog(string root, string output, int exitCode, double duration)
    {
        var ticks = Path.Combine(DaemonPaths.LoopDirectory(root), "ticks");
        fileSystem.CreateDirectory(ticks);
        var stamp = clock.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var path = Path.Combine(ticks, $"{stamp}.log");
        fileSystem.WriteAllText(
            path,
            JsonSerializer.Serialize(
                new
                {
                    finished_at = FleetTime.Format(clock.UtcNow),
                    duration_seconds = Math.Round(duration, 1),
                    exit_code = exitCode,
                    output = output.Length > 20_000 ? output[^20_000..] : output,
                },
                FleetJson.Options)
            + "\n");
        foreach (var old in fileSystem.GetFiles(ticks, "*.log").Order(StringComparer.Ordinal).SkipLast(50))
        {
            TryDelete(old);
        }

        return path;
    }

    public void Log(string root, string message)
    {
        try
        {
            AppendLine(root, $"[{FleetTime.Format(clock.UtcNow)}] {message}");
        }
        catch (IOException)
        {
            // Logging must never stop the heartbeat.
        }
    }

    public void AppendLine(string root, string line)
    {
        var path = DaemonPaths.LogPath(root);
        fileSystem.CreateDirectory(DaemonPaths.LoopDirectory(root));
        if (fileSystem.FileExists(path) && fileSystem.FileLength(path) > 5_000_000)
        {
            fileSystem.Move(path, path + ".1", overwrite: true);
        }

        fileSystem.AppendAllText(path, line + "\n");
    }

    public void TryDelete(string path)
    {
        try
        {
            fileSystem.Delete(path);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }
}

internal enum DaemonKillFailure
{
    Win32,
    Aggregate,
}

/// <summary>
/// One structured daemon diagnostic. Event and error codes are stable tokens,
/// and failure details are closed values instead of raw exception text.
/// </summary>
internal sealed record DaemonDiagnostic
{
    private DaemonDiagnostic(string @event, string level, string errorCode, int? waitMs, string? failure)
    {
        Event = @event;
        Level = level;
        ErrorCode = errorCode;
        WaitMs = waitMs;
        Failure = failure;
    }

    public string Event { get; }

    public string Level { get; }

    public string ErrorCode { get; }

    public int? WaitMs { get; }

    public string? Failure { get; }

    public static DaemonDiagnostic OutputHeldOpen(int waitMilliseconds) =>
        new("daemon.tick.output_held_open", "warn", "output_held_open", waitMilliseconds, null);

    public static DaemonDiagnostic KillFailed(DaemonKillFailure failure) =>
        new(
            "daemon.tick.kill_failed",
            "warn",
            "kill_failed",
            null,
            failure == DaemonKillFailure.Win32 ? "win32_exception" : "aggregate_exception");
}

internal interface IDaemonDiagnostics
{
    void Emit(string root, DaemonDiagnostic diagnostic);
}

/// <summary>
/// Bounded asynchronous daemon diagnostics adapter. Emission only enqueues a
/// structured, redacted record into a bounded channel; a background pump writes
/// to the daemon log and drops sink failures so tick outcomes never depend on
/// logging I/O.
/// </summary>
internal sealed class DaemonDiagnostics : IDaemonDiagnostics
{
    private const int QueueCapacity = 64;

    private readonly DaemonStore store;
    private readonly IClock clock;
    private readonly Lock gate = new();
    private readonly Channel<PendingDiagnostic> queue = Channel.CreateBounded<PendingDiagnostic>(
        new BoundedChannelOptions(QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
        });

    private Task? pump;

    public DaemonDiagnostics(DaemonStore store, IClock clock)
    {
        this.store = store;
        this.clock = clock;
    }

    public void Emit(string root, DaemonDiagnostic diagnostic)
    {
        var fields = new Dictionary<string, object>
        {
            ["timestamp"] = FleetTime.Format(clock.UtcNow),
            ["level"] = diagnostic.Level,
            ["subsystem"] = "daemon",
            ["event"] = diagnostic.Event,
            ["error_code"] = diagnostic.ErrorCode,
        };
        if (diagnostic.WaitMs is { } waitMs)
        {
            fields["wait_ms"] = waitMs;
        }

        if (diagnostic.Failure is { } failure)
        {
            fields["failure"] = failure;
        }

        var line = JsonSerializer.Serialize(fields);
        lock (gate)
        {
            pump ??= Task.Run(PumpAsync);
        }

        _ = queue.Writer.TryWrite(new PendingDiagnostic(root, line));
    }

    public Task DrainAsync()
    {
        _ = queue.Writer.TryComplete();
        lock (gate)
        {
            return pump ?? Task.CompletedTask;
        }
    }

    private async Task PumpAsync()
    {
        await foreach (PendingDiagnostic pending in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                store.AppendLine(pending.Root, pending.Line);
            }
            catch (Exception exception)
            {
                // A sink failure is dropped and never reaches the tick path.
                _ = exception;
            }
        }
    }

    private readonly record struct PendingDiagnostic(string Root, string Line);
}

internal static class DaemonPaths
{
    public static string LoopDirectory(string root) => Path.Combine(root, FleetRoot.FleetDir, "loop");

    public static string SessionPath(string root) => Path.Combine(LoopDirectory(root), "session");

    public static string StatePath(string root) => Path.Combine(LoopDirectory(root), "state.json");

    public static string PidPath(string root) => Path.Combine(LoopDirectory(root), "fleetd.pid");

    public static string LogPath(string root) => Path.Combine(LoopDirectory(root), "daemon.log");
}

internal interface ITickRunner
{
    TickResult Run(string root, TickOptions options);
}

internal sealed record TickOptions
{
    public bool Force { get; init; }
    public bool DryRun { get; init; }
    public int? TimeoutMinutes { get; init; }
    public string? TimeoutMinutesValue { get; init; }
    public string? Opencode { get; init; }
    public string? Agent { get; init; }
    public string? Prompt { get; init; }

    /// <summary>
    /// Parses the raw timeout option on demand so an invalid value only fails
    /// where the tick actually uses it, not on idle or dry-run boards.
    /// </summary>
    public int? ResolveTimeoutMinutes() =>
        TimeoutMinutes ?? Parsed.ParseInt("timeout-minutes", TimeoutMinutesValue);

    public static TickOptions From(Parsed parsed) => new()
    {
        Force = parsed.GetFlag("force"),
        DryRun = parsed.GetFlag("dry-run"),
        TimeoutMinutesValue = parsed.Get("timeout-minutes"),
        Opencode = parsed.Get("opencode"),
        Agent = parsed.Get("agent"),
        Prompt = parsed.Get("prompt"),
    };
}

internal sealed class Parsed(string? command, Dictionary<string, List<string?>> options)
{
    public string? Command { get; } = command;

    public string? Get(string name) =>
        options.TryGetValue(name, out List<string?>? values) ? values[^1] : null;

    public int? GetInt(string name) => ParseInt(name, Get(name));

    internal static int? ParseInt(string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new FleetException($"--{name} must be an integer", "usage");
    }

    public bool GetFlag(string name) => options.ContainsKey(name);
}

internal sealed class StopRequestState
{
    private volatile bool _requested;

    public bool Requested => _requested;

    public void Request() => _requested = true;
}

internal interface IDaemonConsole
{
    void WriteLine(string text);

    void WriteErrorLine(string text);
}

internal sealed class SystemConsole : IDaemonConsole
{
    public void WriteLine(string text) => Console.WriteLine(text);

    public void WriteErrorLine(string text) => Console.Error.WriteLine(text);
}

internal interface IDaemonEnvironment
{
    string? ProcessPath { get; }

    int ProcessId { get; }
}

internal sealed class SystemEnvironment : IDaemonEnvironment
{
    public string? ProcessPath => Environment.ProcessPath;

    public int ProcessId => Environment.ProcessId;
}

internal interface IRootLocator
{
    string Find(string? explicitRoot);
}

internal sealed class FleetRootLocator(IGitProbe git, IFleetFileSystem files) : IRootLocator
{
    public string Find(string? explicitRoot) => FleetRoot.Find(explicitRoot, git, files);
}

internal interface IDaemonFileSystem
{
    bool FileExists(string path);

    bool DirectoryExists(string path);

    string ReadAllText(string path);

    void WriteAllText(string path, string contents);

    void AppendAllText(string path, string contents);

    void Delete(string path);

    void Move(string source, string destination, bool overwrite);

    void CreateDirectory(string path);

    long FileLength(string path);

    IReadOnlyList<string> GetFiles(string path, string pattern);

    Stream? TryOpenExclusiveLock(string path);
}

internal sealed class SystemFileSystem : IDaemonFileSystem
{
    public bool FileExists(string path) => File.Exists(path);

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public string ReadAllText(string path) => File.ReadAllText(path);

    public void WriteAllText(string path, string contents) => File.WriteAllText(path, contents);

    public void AppendAllText(string path, string contents) => File.AppendAllText(path, contents);

    public void Delete(string path) => File.Delete(path);

    public void Move(string source, string destination, bool overwrite) =>
        File.Move(source, destination, overwrite);

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public long FileLength(string path) => new FileInfo(path).Length;

    public IReadOnlyList<string> GetFiles(string path, string pattern) => Directory.GetFiles(path, pattern);

    public Stream? TryOpenExclusiveLock(string path)
    {
        try
        {
            return new FileStream(
                path,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }
}

internal interface IConfigLoader
{
    FleetConfig Load(string root);
}

internal sealed class FleetConfigLoader(IFleetFileSystem files) : IConfigLoader
{
    public FleetConfig Load(string root) => FleetConfig.Load(root, files);
}

internal interface IBoardStatusSource
{
    BoardStatus Status(string root);
}

internal interface IBoardStatusReadPort
{
    BoardStatusReadModel ReadStatus(string root);
}

internal sealed class FleetBoardStatusReadPort(OcFleet.Core.IBoardSource boards) : IBoardStatusReadPort
{
    public BoardStatusReadModel ReadStatus(string root) =>
        new BoardQueryHandler(new FleetBoardReadAdapter(boards.Open(root))).Status();
}

internal sealed class FleetBoardStatusSource(
    OcFleet.Core.IBoardSource boards,
    IBoardStatusReadPort statusRead,
    IFleetFileSystem files,
    IClock clock) : IBoardStatusSource
{
    public BoardStatus Status(string root)
    {
        BoardStatus status = statusRead.ReadStatus(root).Status;
        LoopPauseState pause = new FleetLoop(root, clock, boards, new SqliteBoardProbe(files), files).PauseState();
        if (!pause.Paused)
        {
            // A bad peak-hour setting fails open (ticks keep running) but is
            // surfaced so the operator can see why scheduling is not applied.
            return pause.ConfigDiagnostic is { } diagnostic
                ? status with
                {
                    Reasons = status.Reasons.Append($"peak-hour config invalid: {diagnostic}").ToArray(),
                }
                : status;
        }

        return status with
        {
            Paused = true,
            PausedReason = pause.Reason,
            NeedsTick = false,
            Reasons = string.IsNullOrWhiteSpace(pause.Reason)
                ? ["paused"]
                : ["paused", $"pause reason: {pause.Reason}"],
        };
    }
}

internal interface IElapsedTimer
{
    TimeSpan Elapsed { get; }

    void Stop();
}

internal interface IElapsedTimerFactory
{
    IElapsedTimer Start();
}

internal sealed class SystemElapsedTimerFactory : IElapsedTimerFactory
{
    public IElapsedTimer Start() => new SystemElapsedTimer(Stopwatch.StartNew());
}

internal sealed class SystemElapsedTimer(Stopwatch stopwatch) : IElapsedTimer
{
    public TimeSpan Elapsed => stopwatch.Elapsed;

    public void Stop() => stopwatch.Stop();
}

internal interface ISignalSource
{
    IDisposable Register(Action onStop);
}

internal sealed class SystemSignalSource : ISignalSource
{
    public IDisposable Register(Action onStop)
    {
        var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => Handle(context, onStop));
        var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => Handle(context, onStop));
        return new Registration(term, interrupt);
    }

    internal static void Handle(PosixSignalContext context, Action onStop)
    {
        context.Cancel = true;
        onStop();
    }

    private sealed class Registration(PosixSignalRegistration term, PosixSignalRegistration interrupt) : IDisposable
    {
        public void Dispose()
        {
            term.Dispose();
            interrupt.Dispose();
        }
    }
}

internal sealed record ProcessRequest(
    string FileName,
    string WorkingDirectory,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    bool RedirectOutput,
    string FailureMessage);

internal interface IProcessHandle : IDisposable
{
    int Id { get; }

    Task<string> Output { get; }

    Task<string> Error { get; }

    /// <summary>
    /// Waits for both output streams to end. On return <see cref="Output"/> and
    /// <see cref="Error"/> are complete with all text read so far.
    /// </summary>
    /// <returns>False when a stream was still open after the wait.</returns>
    bool DrainOutput(int milliseconds);

    bool WaitForExit(int milliseconds);

    int ExitCode { get; }

    void Kill(bool entireProcessTree);
}

internal interface IProcessPort
{
    IProcessHandle Start(ProcessRequest request);

    bool IsAlive(int pid);

    int Kill(int pid, int signal);
}

internal sealed partial class SystemProcessPort : IProcessPort
{
    public IProcessHandle Start(ProcessRequest request)
    {
        var info = new ProcessStartInfo
        {
            FileName = request.FileName,
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = request.RedirectOutput,
            RedirectStandardError = request.RedirectOutput,
        };
        foreach (var argument in request.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        foreach (KeyValuePair<string, string> pair in request.Environment)
        {
            info.Environment[pair.Key] = pair.Value;
        }

        return Create(Process.Start(info), request.FailureMessage, request.RedirectOutput);
    }

    internal static IProcessHandle Create(Process? process, string failureMessage, bool redirectOutput) =>
        process is { } started
            ? new SystemProcessHandle(started, redirectOutput)
            : throw new FleetException(failureMessage, "process_failed");

    public bool IsAlive(int pid)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public int Kill(int pid, int signal) => KillGuarded(NativeKill, pid, signal);

    internal static int KillGuarded(Func<int, int, int> kill, int pid, int signal)
    {
        try
        {
            return kill(pid, signal);
        }
        catch (DllNotFoundException)
        {
            return -1;
        }
    }

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int NativeKill(int pid, int signal);
}

internal sealed class SystemProcessHandle : IProcessHandle
{
    private readonly Process _process;
    private readonly PipeCapture? _output;
    private readonly PipeCapture? _error;

    public SystemProcessHandle(Process process, bool redirectOutput)
    {
        _process = process;
        _output = redirectOutput ? new PipeCapture(process.StandardOutput) : null;
        _error = redirectOutput ? new PipeCapture(process.StandardError) : null;
        Output = _output?.Text ?? Task.FromResult(string.Empty);
        Error = _error?.Text ?? Task.FromResult(string.Empty);
    }

    public int Id => _process.Id;

    public Task<string> Output { get; }

    public Task<string> Error { get; }

    public bool DrainOutput(int milliseconds)
    {
        var ended = Task.WaitAll([Output, Error], milliseconds);
        CloseCaptures();
        return ended;
    }

    public bool WaitForExit(int milliseconds) => _process.WaitForExit(milliseconds);

    public int ExitCode => _process.ExitCode;

    public void Kill(bool entireProcessTree) => _process.Kill(entireProcessTree);

    public void Dispose()
    {
        CloseCaptures();
        _process.Dispose();
    }

    private void CloseCaptures()
    {
        _output?.Dispose();
        _error?.Dispose();
    }
}

/// <summary>
/// Reads a text stream as it arrives, so that the text read so far stays
/// available when the stream never ends or fails.
/// </summary>
internal sealed class PipeCapture : IDisposable
{
    private readonly TextReader _reader;
    private readonly StringBuilder _text = new();
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource<string> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly CancellationTokenSource _cancellation = new();
    private bool _disposed;

    public PipeCapture(TextReader reader)
    {
        _reader = reader;
        _ = PumpAsync(_cancellation.Token);
    }

    public Task<string> Text => _completion.Task;

    /// <summary>Completes <see cref="Text"/> with what was read, then stops reading and closes the stream.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Complete();
        _cancellation.Cancel();
        _cancellation.Dispose();
        _reader.Dispose();
    }

    private async Task PumpAsync(CancellationToken cancellation)
    {
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await _reader.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false)) > 0)
            {
                lock (_gate)
                {
                    _text.Append(buffer, 0, read);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The text read before the stream stopped is still the result.
        }
        finally
        {
            Complete();
        }
    }

    private void Complete()
    {
        lock (_gate)
        {
            _completion.TrySetResult(_text.ToString());
        }
    }
}

public sealed record DaemonBoardStatus
{
    public required string Root { get; init; }
    public required StatusCounts Counts { get; init; }
    public required WipStatus Wip { get; init; }
    public CapacityStatus? Capacity { get; init; }
    public bool NeedsTick { get; init; }
    public IReadOnlyList<string> Reasons { get; init; } = [];
    public IReadOnlyList<InFlightTask> InFlight { get; init; } = [];
    public IReadOnlyList<ReviewPendingTask> ReviewsPending { get; init; } = [];
    public IReadOnlyList<ReadyTask> Ready { get; init; } = [];
    public IReadOnlyList<BlockedTask> Blocked { get; init; } = [];
    public IReadOnlyList<DoneTask> DoneUnintegrated { get; init; } = [];
    public IReadOnlyList<string> ExpiredLeases { get; init; } = [];
    public required string GeneratedAt { get; init; }
    public required DaemonStatus Daemon { get; init; }
}
