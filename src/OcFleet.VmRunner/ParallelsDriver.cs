using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OcFleet.VmRunner;

internal static partial class ShellQuote
{
    [GeneratedRegex("^[A-Za-z0-9_@%+=:,./-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeToken();

    public static string Quote(string value)
    {
        if (value.Length > 0 && SafeToken().IsMatch(value))
        {
            return value;
        }

        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    public static string Join(IEnumerable<string> arguments) =>
        string.Join(' ', arguments.Select(Quote));
}

internal static class GuestCommandFormatter
{
    public static string Format(ExecCommand command)
    {
        if (command.Arguments.Count == 0)
        {
            throw new CommandPolicyException("guest command must include at least one argument");
        }

        IReadOnlyList<string> argv = command.Arguments;
        var hasEnvironment = command.Environment is { Count: > 0 };
        if (command.WorkingDirectory.Length > 0 || hasEnvironment)
        {
            var script = command.WorkingDirectory.Length > 0
                ? $"cd {ShellQuote.Quote(command.WorkingDirectory)} && exec \"$@\""
                : "exec \"$@\"";
            var wrapped = new List<string> { "sh", "-c", script, "oc-fleet-ui" };
            if (hasEnvironment)
            {
                wrapped.Add("env");
                foreach (KeyValuePair<string, string> pair in command.Environment!.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    wrapped.Add($"{pair.Key}={pair.Value}");
                }
            }

            wrapped.AddRange(command.Arguments);
            argv = wrapped;
        }

        if (command.AsRoot)
        {
            argv = ["sudo", "-n", .. argv];
        }

        return ShellQuote.Join(argv);
    }
}

internal static class ParallelsIsolation
{
    private const string Off = "off";

    public static IReadOnlyList<string> Problems(string json, string expectedName, string expectedId)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return ["the VM information is not valid JSON"];
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array
                || document.RootElement.GetArrayLength() == 0
                || document.RootElement[0].ValueKind != JsonValueKind.Object)
            {
                return ["the VM information is not a JSON object array"];
            }

            if (document.RootElement.GetArrayLength() != 1)
            {
                return ["the VM information lists more than one VM"];
            }

            JsonElement root = document.RootElement[0];
            var problems = new List<string>();
            RequireString(root, "Name", expectedName, "the VM identity does not match the selected VM", problems, StringComparison.Ordinal);
            RequireIdentityId(root, expectedId, problems);
            RequireString(GetSection(root, "Startup and Shutdown"), "Startup view", "headless", "the VM does not start headless", problems);
            RequireBool(GetSection(root, "Host Shared Folders"), "enabled", false, "host shared folders are enabled", problems);
            RequireString(root, "Host defined sharing", Off, "host-defined sharing is enabled", problems);
            CheckGuestSharedFolders(root, problems);
            RequireBool(GetSection(root, "Shared Profile"), "enabled", false, "shared profile is enabled", problems);
            RequireBool(GetSection(root, "SmartMount"), "enabled", false, "smart mount is enabled", problems);
            CheckSharedApplications(root, problems);
            CheckMiscellaneousSharing(root, problems);
            RequireString(GetSection(root, "Advanced"), "Share host location", Off, "host location sharing is enabled", problems);
            return problems;
        }
    }

    private static void RequireIdentityId(JsonElement root, string expectedId, List<string> problems)
    {
        if (!root.TryGetProperty("ID", out JsonElement value)
            || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString()))
        {
            problems.Add("the VM identity ID is missing");
            return;
        }

        if (!Guid.TryParse(value.GetString(), out Guid actualId)
            || !string.Equals(actualId.ToString("D"), expectedId, StringComparison.Ordinal))
        {
            problems.Add("the VM identity does not match the assigned VM UUID");
        }
    }

    private static void CheckGuestSharedFolders(JsonElement root, List<string> problems)
    {
        if (!root.TryGetProperty("Guest Shared Folders", out JsonElement section))
        {
            return;
        }

        if (section.ValueKind != JsonValueKind.Object)
        {
            problems.Add("guest shared folders are not verifiable");
            return;
        }

        RequireBool(section, "enabled", false, "guest shared folders are enabled", problems);
    }

    private static void CheckSharedApplications(JsonElement root, List<string> problems)
    {
        JsonElement section = GetSection(root, "Shared Applications");
        RequireString(section, "Host-to-guest apps sharing", Off, "host-to-guest application sharing is enabled", problems);
        RequireString(section, "Guest-to-host apps sharing", Off, "guest-to-host application sharing is enabled", problems);
    }

    private static void CheckMiscellaneousSharing(JsonElement root, List<string> problems)
    {
        JsonElement section = GetSection(root, "Miscellaneous Sharing");
        RequireString(section, "Shared clipboard mode", Off, "shared clipboard is enabled", problems);
        RequireString(section, "Shared cloud", Off, "shared cloud is enabled", problems);
    }

    private static JsonElement GetSection(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement section) && section.ValueKind == JsonValueKind.Object
            ? section
            : default;

    private static void RequireString(
        JsonElement parent,
        string name,
        string expected,
        string problem,
        List<string> problems,
        StringComparison comparison = StringComparison.OrdinalIgnoreCase)
    {
        var valid = parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.String
            && string.Equals(value.GetString(), expected, comparison);
        if (!valid)
        {
            problems.Add(problem);
        }
    }

    private static void RequireBool(
        JsonElement parent,
        string name,
        bool expected,
        string problem,
        List<string> problems)
    {
        var valid = parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty(name, out JsonElement value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            && value.GetBoolean() == expected;
        if (!valid)
        {
            problems.Add(problem);
        }
    }
}

internal readonly record struct StateReading(VmPowerState State, string? Status);

internal static class ParallelsState
{
    private const int MaxStatusLength = 40;

    public static VmPowerState Parse(string json) => Read(json).State;

    /// <summary>
    /// Reads the power state. The sanitized status text is returned only when the output was
    /// well-formed but the status is not one the runner supports; malformed output has no status.
    /// </summary>
    public static StateReading Read(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array
                || root.GetArrayLength() != 1
                || root[0].ValueKind != JsonValueKind.Object
                || !TryReadStatus(root[0], out var text))
            {
                return new StateReading(VmPowerState.Unknown, null);
            }

            return text switch
            {
                "running" => new StateReading(VmPowerState.Running, text),
                "stopped" => new StateReading(VmPowerState.Stopped, text),
                "suspended" => new StateReading(VmPowerState.Suspended, text),
                "paused" => new StateReading(VmPowerState.Paused, text),
                _ => new StateReading(VmPowerState.Unknown, Sanitize(text)),
            };
        }
        catch (JsonException)
        {
            return new StateReading(VmPowerState.Unknown, null);
        }
    }

    /// <summary>
    /// Reads the power-state text from the VM description. Parallels Desktop names the field
    /// "State"; "Status" is accepted as a fallback. A present "State" that is not a string is
    /// rejected rather than falling back, so a malformed description never reads as valid.
    /// </summary>
    private static bool TryReadStatus(JsonElement vm, out string text)
    {
        text = string.Empty;
        foreach (var key in new[] { "State", "Status" })
        {
            if (!vm.TryGetProperty(key, out JsonElement value))
            {
                continue;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            text = value.ToString();
            return true;
        }

        return false;
    }

    private static string Sanitize(string text)
    {
        var safe = new string([.. text.Select(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or ' ' or '.' ? character : '?')]);
        return safe.Length > MaxStatusLength ? safe[..MaxStatusLength] : safe;
    }
}

internal sealed class ParallelsDriver(
    VmPolicy policy,
    IProcessPort process,
    string prlctl = "prlctl",
    string? vmUser = null,
    string workingDirectory = "",
    bool skipModes = false,
    Action<TimeSpan>? delay = null) : IVmDriver
{
    private const int MaxProbeAttempts = 3;
    private static readonly string[] TransientExecMessages =
    [
        "PrlJob_GetResult: Invalid argument",
        "PrlJob_GetRetCode: Invalid argument",
    ];
    private const int TransientExecExitCode = 255;
    private static readonly TimeSpan ProbeRetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly Action<TimeSpan> _delay = delay ?? Thread.Sleep;
    private string? _pinnedIdentity;

    public static string StopCommand(string identity)
    {
        return $"prlctl stop {identity}";
    }

    public void Check()
    {
        try
        {
            RunChecked("check", ["--version"], workingDirectory, ProcessTimeouts.ProbeMilliseconds);
        }
        catch (ProcessUnavailableException error)
        {
            throw new DriverUnavailableException($"prlctl is unavailable: {error.Message}");
        }
    }

    public void VerifyIsolation()
    {
        _pinnedIdentity = null;
        ProcessResult info = RunChecked(
            "isolation",
            ["list", "--info", "--json", policy.SelectedId],
            workingDirectory,
            ProcessTimeouts.ProbeMilliseconds);
        IReadOnlyList<string> problems = ParallelsIsolation.Problems(info.StdOut, policy.Selected, policy.SelectedId);
        if (problems.Count > 0)
        {
            throw new DriverUnavailableException(
                "refusing to boot the selected VM because isolation is unverified: " + string.Join("; ", problems));
        }

        _pinnedIdentity = policy.SelectedId;
    }

    public VmPowerState QueryState()
    {
        ProcessResult info = RunChecked(
            "state",
            ["list", "--info", "--json", Target()],
            workingDirectory,
            ProcessTimeouts.ProbeMilliseconds);
        StateReading reading = ParallelsState.Read(info.StdOut);
        if (reading.State != VmPowerState.Unknown)
        {
            return reading.State;
        }

        throw new DriverUnavailableException(reading.Status is null
            ? "the selected VM power state output is malformed"
            : $"the selected VM reports an unsupported status '{reading.Status}'");
    }

    public void Start()
    {
        RunChecked("start", ["start", Target()], workingDirectory);
    }

    public void Resume()
    {
        RunChecked("resume", ["resume", Target()], workingDirectory);
    }

    public void Stop()
    {
        RunChecked("stop", ["stop", Target()], workingDirectory);
    }

    public ProcessResult Execute(ExecCommand command)
    {
        var line = GuestCommandFormatter.Format(command);
        return RunGuest(command.AuditAction ?? "exec", line, standardInput: null, command.TimeoutMilliseconds, command.ReadOnlyProbe || command.RetryTransient);
    }

    public ProcessResult ExecuteAsRoot(ExecCommand command)
    {
        var line = GuestCommandFormatter.Format(command with { AsRoot = false });
        return RunWithProbeRetry(
            new ProcessRequest(
                prlctl,
                ["exec", Target(), "--user", "root", line],
                workingDirectory,
                command.TimeoutMilliseconds,
                AuditAction: "exec-root"),
            command.ReadOnlyProbe || command.RetryTransient);
    }

    public void CopyIn(string hostDirectory, string guestDirectory, IReadOnlyList<string> excludes)
    {
        var tar = new WorkspaceTar(excludes).Create(hostDirectory);
        var script = $"mkdir -p {ShellQuote.Quote(guestDirectory)} && tar -C {ShellQuote.Quote(guestDirectory)} -x -f -";
        ProcessResult result = RunGuest("copy-in", ShellQuote.Join(["sh", "-c", script, "oc-fleet-copy"]), tar);
        if (!result.Succeeded)
        {
            throw new CommandPolicyException($"copy into the selected VM failed with exit {result.ExitCode}");
        }
    }

    public void CopyOut(string guestDirectory, string hostDirectory, string approvedRoot)
    {
        var script = $"tar -C {ShellQuote.Quote(guestDirectory)} -c -f - .";
        ProcessResult result = RunGuest("copy-out", ShellQuote.Join(["sh", "-c", script, "oc-fleet-copy"]), standardInput: null);
        if (!result.Succeeded)
        {
            throw new CommandPolicyException($"copy from the selected VM failed with exit {result.ExitCode}");
        }

        WorkspaceTar.Extract(result.StandardOutput, approvedRoot, hostDirectory, skipModes);
    }

    public bool PathExists(string guestPath)
    {
        var line = GuestCommandFormatter.Format(new ExecCommand(["test", "-e", guestPath], string.Empty));
        ProcessResult result = RunGuest("path-exists", line, standardInput: null);
        if (result.ExitCode == 0)
        {
            return true;
        }

        if (result.ExitCode == 1)
        {
            return false;
        }

        throw new CommandPolicyException($"guest path probe failed with exit {result.ExitCode}");
    }

    private string Target() =>
        _pinnedIdentity
        ?? throw new DriverUnavailableException("the selected VM identity has not been verified");

    private ProcessResult RunChecked(
        string action,
        IReadOnlyList<string> arguments,
        string cwd,
        int timeoutMilliseconds = ProcessTimeouts.CommandMilliseconds)
    {
        ProcessResult result = process.Run(new ProcessRequest(
            prlctl,
            arguments,
            cwd,
            timeoutMilliseconds,
            AuditAction: action));
        if (!result.Succeeded)
        {
            var detail = result.StdErr.Trim();
            if (detail.Length == 0)
            {
                detail = $"exit {result.ExitCode}";
            }

            throw new DriverUnavailableException($"prlctl {string.Join(' ', arguments)} failed: {detail}");
        }

        return result;
    }

    private ProcessResult RunGuest(
        string action,
        string commandLine,
        byte[]? standardInput,
        int timeoutMilliseconds = ProcessTimeouts.CommandMilliseconds,
        bool retryable = false)
    {
        var arguments = new List<string>
        {
            "exec",
            Target(),
            vmUser is null ? "--current-user" : "--user",
        };
        if (vmUser is not null)
        {
            arguments.Add(vmUser);
        }

        arguments.Add(commandLine);
        return RunWithProbeRetry(
            new ProcessRequest(
                prlctl,
                arguments,
                workingDirectory,
                timeoutMilliseconds,
                StandardInput: standardInput,
                AuditAction: action),
            retryable);
    }

    // prlctl exec intermittently fails with exit 255 and a transient job-result
    // error. Only read-only probes and commands explicitly marked idempotent
    // (RetryTransient) are retried, with the identical request, so the suite run
    // can never execute twice.
    private ProcessResult RunWithProbeRetry(ProcessRequest request, bool retryable)
    {
        ProcessResult result = process.Run(request);
        for (var attempt = 1; retryable && attempt < MaxProbeAttempts && IsTransientExecFailure(result); attempt++)
        {
            _delay(ProbeRetryDelay);
            result = process.Run(request);
        }

        return result;
    }

    private static bool IsTransientExecFailure(ProcessResult result) =>
        result.ExitCode == TransientExecExitCode
        && !result.TimedOut
        && Array.Exists(TransientExecMessages, message => result.StdErr.Contains(message, StringComparison.Ordinal));
}
