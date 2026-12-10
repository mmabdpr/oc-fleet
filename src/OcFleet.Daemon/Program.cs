using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using OcFleet.Core;

namespace OcFleet.Daemon;

internal static partial class Program
{
    private const int SigTerm = 15;
    private const int SigKill = 9;
    private static readonly object StopLock = new();
    private static volatile bool _stopRequested;

    private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
    {
        "root", "interval", "max-ticks", "agent", "opencode", "prompt", "timeout-minutes",
    };

    private static readonly HashSet<string> FlagOptions = new(StringComparer.Ordinal)
    {
        "json", "force", "dry-run", "help",
    };

    private static int Main(string[] args)
    {
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
        try
        {
            var parsed = Parse(args);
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
            Console.Error.WriteLine($"fleetd: {exception.Message}");
            return 1;
        }
    }

    private static int PrintHelpAndReturn()
    {
        PrintHelp();
        return 2;
    }

    private static void OnSignal(PosixSignalContext context)
    {
        context.Cancel = true;
        lock (StopLock)
        {
            _stopRequested = true;
        }
    }

    private static int Loop(Parsed parsed)
    {
        var root = FleetRoot.Find(parsed.Get("root"));
        var loopDirectory = LoopDirectory(root);
        FileStream? lockHandle = null;
        try
        {
            try
            {
                lockHandle = new FileStream(
                    Path.Combine(loopDirectory, "daemon.lock"),
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
            }
            catch (IOException)
            {
                Console.Error.WriteLine("fleetd is already running for this board");
                return 1;
            }

            var state = ReadState(root);
            WriteState(root, state);
            File.WriteAllText(PidPath(root), Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "\n");
            Log(root, $"fleetd started pid={Environment.ProcessId} root={root}");
            var config = FleetConfig.Load(root);
            var interval = Math.Max(5, parsed.GetInt("interval") ?? config.PollSeconds);
            var maxTicks = parsed.GetInt("max-ticks");
            var completed = 0;
            try
            {
                while (!_stopRequested)
                {
                    try
                    {
                        var result = RunTick(root, parsed);
                        if (result.Ran)
                        {
                            completed++;
                            if (maxTicks is > 0 && completed >= maxTicks)
                            {
                                break;
                            }
                        }
                    }
                    catch (Exception exception)
                    {
                        Log(root, $"tick crashed: {exception.GetType().Name}: {exception.Message}");
                    }

                    SleepInterruptible(interval);
                }
            }
            finally
            {
                TryDelete(PidPath(root));
                Log(root, "fleetd stopped");
            }

            return 0;
        }
        finally
        {
            lockHandle?.Dispose();
        }
    }

    private static int Start(Parsed parsed)
    {
        var root = FleetRoot.Find(parsed.Get("root"));
        var status = DaemonStatusFor(root);
        if (status.Running)
        {
            Console.WriteLine($"fleetd already running (pid {status.Pid})");
            return 0;
        }

        var executable = Environment.ProcessPath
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
        var log = LogPath(root);
        var info = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in childArguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment["FLEET_ROOT"] = root;
        using var child = Process.Start(info)
                          ?? throw new FleetException("cannot start fleetd", "process_failed");
        File.WriteAllText(PidPath(root), child.Id.ToString(CultureInfo.InvariantCulture) + "\n");
        Console.WriteLine($"fleetd started (pid {child.Id}); log {log}");
        return 0;
    }

    private static int Stop(Parsed parsed)
    {
        var root = FleetRoot.Find(parsed.Get("root"));
        var status = DaemonStatusFor(root);
        if (!status.Running || status.Pid is null)
        {
            Console.WriteLine("fleetd is not running");
            TryDelete(PidPath(root));
            return 0;
        }

        var pid = status.Pid.Value;
        _ = Kill(pid, SigTerm);
        for (var attempt = 0; attempt < 100 && IsAlive(pid); attempt++)
        {
            Thread.Sleep(100);
        }

        if (IsAlive(pid))
        {
            _ = Kill(pid, SigKill);
        }

        TryDelete(PidPath(root));
        Console.WriteLine($"fleetd stopped (pid {pid})");
        return 0;
    }

    private static int StatusCommand(Parsed parsed)
    {
        var root = FleetRoot.Find(parsed.Get("root"));
        var data = Status(root);
        if (parsed.GetFlag("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(data, FleetJson.Options));
            return 0;
        }

        Console.WriteLine(JsonSerializer.Serialize(data.Daemon, FleetJson.Options));
        Console.WriteLine(
            $"needs_tick={data.NeedsTick} doing={data.Wip.Doing}/{data.Wip.Max} "
            + $"load={data.Wip.Load}/{data.Wip.MaxLoad} ({data.Wip.Mode}) "
            + $"ready={data.Counts.Ready} review={data.Counts.Review} blocked={data.Counts.Blocked}");
        if (data.Reasons.Count > 0)
        {
            Console.WriteLine("reasons: " + string.Join("; ", data.Reasons));
        }

        return 0;
    }

    private static int Once(Parsed parsed)
    {
        var root = FleetRoot.Find(parsed.Get("root"));
        var result = RunTick(root, parsed);
        Console.WriteLine(JsonSerializer.Serialize(result, FleetJson.Options));
        return 0;
    }

    private static TickResult RunTick(string root, Parsed parsed)
    {
        var status = BoardStatusFor(root);
        if (!status.NeedsTick && !parsed.GetFlag("force"))
        {
            return new TickResult
            {
                Ran = false,
                Reason = "board does not need a tick",
                Status = status,
            };
        }

        var command = OpencodeCommand(root, parsed);
        if (parsed.GetFlag("dry-run"))
        {
            return new TickResult
            {
                Ran = false,
                DryRun = true,
                Command = command,
                Status = status,
            };
        }

        var loopDirectory = LoopDirectory(root);
        FileStream? tickLock = null;
        try
        {
            try
            {
                tickLock = new FileStream(
                    Path.Combine(loopDirectory, "tick.lock"),
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
            }
            catch (IOException)
            {
                return new TickResult { Ran = false, Reason = "another tick is already running" };
            }

            var config = FleetConfig.Load(root);
            var timeout = TimeSpan.FromMinutes(parsed.GetInt("timeout-minutes") ?? config.MaxTickMinutes);
            var started = Stopwatch.StartNew();
            var stdoutPath = Path.Combine(loopDirectory, "last_tick.stdout");
            var stderrPath = Path.Combine(loopDirectory, "last_tick.stderr");
            Log(root, "tick start: " + string.Join(' ', command.Take(7)) + " …");
            var exitCode = -1;
            var timedOut = false;
            try
            {
                var running = StartTickProcess(root, command);
                using var process = running.Process;
                while (true)
                {
                    if (_stopRequested)
                    {
                        Terminate(process);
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
                        Terminate(process);
                        exitCode = 124;
                        break;
                    }
                }

                process.WaitForExit(10_000);
                var tickStdout = running.Output.GetAwaiter().GetResult();
                var tickStderr = running.Error.GetAwaiter().GetResult();
                File.WriteAllText(stdoutPath, tickStdout);
                File.WriteAllText(stderrPath, tickStderr);
            }
            catch (Exception exception) when (exception is not FleetException)
            {
                File.WriteAllText(stderrPath, exception.Message);
                exitCode = 127;
            }

            started.Stop();
            var stdout = File.Exists(stdoutPath) ? File.ReadAllText(stdoutPath) : string.Empty;
            var stderr = File.Exists(stderrPath) ? File.ReadAllText(stderrPath) : string.Empty;
            var output = stdout + (string.IsNullOrWhiteSpace(stderr) ? string.Empty : "\n" + stderr);
            var logPath = WriteTickLog(root, output, exitCode, started.Elapsed.TotalSeconds);
            var sessionMatch = SessionPattern().Match(output);
            if (sessionMatch.Success)
            {
                SaveSession(root, sessionMatch.Value);
            }

            var state = ReadState(root);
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
                LastTickAt = FleetTime.UtcNow(),
                LastExitCode = exitCode,
                LastDurationSeconds = Math.Round(started.Elapsed.TotalSeconds, 1),
                LastLog = logPath,
                TimedOut = timedOut,
            };
            WriteState(root, state);
            Log(root, $"tick end: exit={exitCode} duration={started.Elapsed.TotalSeconds:F1}s log={logPath}");

            var lowered = output.ToLowerInvariant();
            var contextMarkers = new[] { "context", "too long", "token limit", "compaction", "overflow" };
            var contextRelated = contextMarkers.Any(marker => lowered.Contains(marker, StringComparison.Ordinal));
            if (exitCode != 0 && (state.Failures >= 2 || contextRelated))
            {
                RetireSession(
                    root,
                    $"exit {exitCode}" + (contextRelated ? " (context-related)" : string.Empty));
                state = state with { Ticks = 0 };
                WriteState(root, state);
            }

            if (state.Ticks >= config.MaxSessionTicks)
            {
                RetireSession(root, $"session age {config.MaxSessionTicks} ticks");
                state = state with { Ticks = 0 };
                WriteState(root, state);
            }

            var currentSession = ReadSession(root);
            return new TickResult
            {
                Ran = true,
                ExitCode = exitCode,
                DurationSeconds = Math.Round(started.Elapsed.TotalSeconds, 1),
                Session = currentSession,
                Log = logPath,
                TimedOut = timedOut,
            };
        }
        finally
        {
            tickLock?.Dispose();
        }
    }

    private static RunningTick StartTickProcess(string root, List<string> command)
    {
        var info = new ProcessStartInfo
        {
            FileName = command[0],
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in command.Skip(1))
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment["FLEET_ROOT"] = root;
        info.Environment["FLEET_DAEMON"] = "1";
        var process = Process.Start(info)
                      ?? throw new FleetException($"cannot start {command[0]}", "process_failed");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        return new RunningTick(process, stdout, stderr);
    }

    private sealed record RunningTick(Process Process, Task<string> Output, Task<string> Error);

    private static void Terminate(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            return;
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

    private static List<string> OpencodeCommand(string root, Parsed parsed)
    {
        var config = FleetConfig.Load(root);
        var binary = parsed.Get("opencode") ?? config.OpencodeBin;
        var command = new List<string>
        {
            binary,
            "run",
            "--agent",
            parsed.Get("agent") ?? config.AgentName,
            "--auto",
            "--format",
            "json",
        };
        var session = ReadSession(root);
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

        command.Add(parsed.Get("prompt") ?? "fleet tick");
        return command;
    }

    private static DaemonBoardStatus Status(string root)
    {
        var board = FleetBoard.Open(root);
        var status = board.StatusSummary();
        return new DaemonBoardStatus
        {
            Root = status.Root,
            Counts = status.Counts,
            Wip = status.Wip,
            Capacity = status.Capacity,
            NeedsTick = status.NeedsTick,
            Reasons = status.Reasons,
            InFlight = status.InFlight,
            ReviewsPending = status.ReviewsPending,
            Ready = status.Ready,
            Blocked = status.Blocked,
            DoneUnintegrated = status.DoneUnintegrated,
            ExpiredLeases = status.ExpiredLeases,
            GeneratedAt = status.GeneratedAt,
            Daemon = DaemonStatusFor(root),
        };
    }

    private static BoardStatus BoardStatusFor(string root) => FleetBoard.Open(root).StatusSummary();

    private static DaemonStatus DaemonStatusFor(string root)
    {
        int? pid = null;
        var pidPath = PidPath(root);
        if (File.Exists(pidPath)
            && int.TryParse(File.ReadAllText(pidPath).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPid))
        {
            pid = parsedPid;
        }

        var loopDirectory = LoopDirectory(root);
        var ticksDirectory = Path.Combine(loopDirectory, "ticks");
        var lastLogs = Directory.Exists(ticksDirectory)
            ? Directory.GetFiles(ticksDirectory, "*.log").Order(StringComparer.Ordinal).TakeLast(3).ToList()
            : [];
        return new DaemonStatus
        {
            Running = pid is not null && IsAlive(pid.Value),
            Pid = pid,
            Session = ReadSession(root),
            State = ReadState(root),
            Log = LogPath(root),
            LastTickLogs = lastLogs,
        };
    }

    private static DaemonState ReadState(string root)
    {
        var path = StatePath(root);
        if (!File.Exists(path))
        {
            return new DaemonState();
        }

        try
        {
            return JsonSerializer.Deserialize<DaemonState>(File.ReadAllText(path), FleetJson.Options)
                   ?? new DaemonState();
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return new DaemonState();
        }
    }

    private static void WriteState(string root, DaemonState state)
    {
        Directory.CreateDirectory(LoopDirectory(root));
        File.WriteAllText(StatePath(root), JsonSerializer.Serialize(state, FleetJson.Options) + "\n");
    }

    private static string? ReadSession(string root)
    {
        var path = SessionPath(root);
        return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    }

    private static void SaveSession(string root, string session)
    {
        Directory.CreateDirectory(LoopDirectory(root));
        File.WriteAllText(SessionPath(root), session.Trim() + "\n");
    }

    private static void RetireSession(string root, string reason)
    {
        var session = ReadSession(root);
        if (!string.IsNullOrWhiteSpace(session))
        {
            Directory.CreateDirectory(LoopDirectory(root));
            File.AppendAllText(
                Path.Combine(LoopDirectory(root), "sessions.log"),
                JsonSerializer.Serialize(
                    new { session, retired_at = FleetTime.UtcNow(), reason },
                    FleetJson.Options)
                + "\n");
            Log(root, $"retired session {session}: {reason}");
        }

        TryDelete(SessionPath(root));
    }

    private static string WriteTickLog(string root, string output, int exitCode, double duration)
    {
        var ticks = Path.Combine(LoopDirectory(root), "ticks");
        Directory.CreateDirectory(ticks);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var path = Path.Combine(ticks, $"{stamp}.log");
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(
                new
                {
                    finished_at = FleetTime.UtcNow(),
                    duration_seconds = Math.Round(duration, 1),
                    exit_code = exitCode,
                    output = output.Length > 20_000 ? output[^20_000..] : output,
                },
                FleetJson.Options)
            + "\n");
        foreach (var old in Directory.GetFiles(ticks, "*.log").Order(StringComparer.Ordinal).SkipLast(50))
        {
            TryDelete(old);
        }

        return path;
    }

    private static void Log(string root, string message)
    {
        try
        {
            var path = LogPath(root);
            Directory.CreateDirectory(LoopDirectory(root));
            if (File.Exists(path) && new FileInfo(path).Length > 5_000_000)
            {
                File.Move(path, path + ".1", overwrite: true);
            }

            File.AppendAllText(path, $"[{FleetTime.UtcNow()}] {message}\n");
        }
        catch (IOException)
        {
            // Logging must never stop the heartbeat.
        }
    }

    private static void SleepInterruptible(int seconds)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(seconds);
        while (!_stopRequested && DateTimeOffset.UtcNow < deadline)
        {
            Thread.Sleep(250);
        }
    }

    private static string LoopDirectory(string root)
    {
        var path = Path.Combine(root, FleetRoot.FleetDir, "loop");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string SessionPath(string root) => Path.Combine(LoopDirectory(root), "session");

    private static string StatePath(string root) => Path.Combine(LoopDirectory(root), "state.json");

    private static string PidPath(string root) => Path.Combine(LoopDirectory(root), "fleetd.pid");

    private static string LogPath(string root) => Path.Combine(LoopDirectory(root), "daemon.log");

    private static bool IsAlive(int pid)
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

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best effort.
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

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    private static int Kill(int pid, int signal)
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

    [GeneratedRegex(@"\bses_[A-Za-z0-9]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex SessionPattern();

    private static Parsed Parse(string[] args)
    {
        var options = new Dictionary<string, List<string?>>(StringComparer.Ordinal);
        var positionals = new List<string>();
        string? command = null;
        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (command is null)
                {
                    command = arg;
                }
                else
                {
                    positionals.Add(arg);
                }

                continue;
            }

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
                value = args[++index];
            }

            if (!ValueOptions.Contains(name) && !FlagOptions.Contains(name))
            {
                throw new FleetException($"unknown option --{name}", "usage");
            }

            if (!options.TryGetValue(name, out var values))
            {
                values = [];
                options[name] = values;
            }

            values.Add(value ?? "true");
        }

        return new Parsed(command, options);
    }

    private static void PrintHelp() =>
        Console.WriteLine(
            """
            fleetd — self-driving heartbeat for oc-fleet

            usage: fleetd [--root PATH] <loop|start|stop|status|once> [options]

            loop/start/once: --interval N --agent NAME --opencode BIN --prompt TEXT
                             --timeout-minutes N --force --dry-run
            """);

    private sealed class Parsed(string? command, Dictionary<string, List<string?>> options)
    {
        public string? Command { get; } = command;

        public string? Get(string name) =>
            options.TryGetValue(name, out var values) ? values[^1] : null;

        public int? GetInt(string name)
        {
            var value = Get(name);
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
