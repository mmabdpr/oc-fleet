using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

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

internal sealed record TartVmRow(string Name, string State);

internal readonly record struct TartStateReading(
    VmPowerState State,
    string? Status,
    bool Exists,
    bool Ambiguous,
    bool Malformed);

internal static class TartState
{
    private const int MaxStatusLength = 40;

    public static VmPowerState Parse(string output, string selected) => Read(output, selected).State;

    public static TartStateReading Read(string output, string selected)
    {
        if (!TryReadLocalRows(output, out IReadOnlyList<TartVmRow> rows, out _))
        {
            return new TartStateReading(VmPowerState.Unknown, null, false, false, true);
        }

        List<TartVmRow> matches = rows.Where(row => string.Equals(row.Name, selected, StringComparison.Ordinal)).ToList();
        if (matches.Count > 1)
        {
            return new TartStateReading(VmPowerState.Unknown, null, true, true, false);
        }

        if (matches.Count == 0)
        {
            return new TartStateReading(VmPowerState.Stopped, null, false, false, false);
        }

        var text = matches[0].State;
        return text.ToLowerInvariant() switch
        {
            "running" => new TartStateReading(VmPowerState.Running, text, true, false, false),
            "stopped" => new TartStateReading(VmPowerState.Stopped, text, true, false, false),
            "suspended" => new TartStateReading(VmPowerState.Suspended, text, true, false, false),
            "paused" => new TartStateReading(VmPowerState.Paused, text, true, false, false),
            _ => new TartStateReading(VmPowerState.Unknown, Sanitize(text), true, false, false),
        };
    }

    public static bool TryReadLocalRows(string output, out IReadOnlyList<TartVmRow> rows, out string? problem)
    {
        var parsed = new List<TartVmRow>();
        rows = parsed;
        problem = null;
        string[] lines = output.Split('\n');
        var headerSeen = false;
        foreach (string rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (!headerSeen)
            {
                string[] header = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (!header.Contains("Source", StringComparer.Ordinal)
                    || !header.Contains("Name", StringComparer.Ordinal)
                    || !header.Contains("State", StringComparer.Ordinal))
                {
                    problem = "the VM listing header is malformed";
                    return false;
                }

                headerSeen = true;
                continue;
            }

            string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3)
            {
                problem = "the VM listing contains a malformed row";
                return false;
            }

            if (!string.Equals(fields[0], "local", StringComparison.Ordinal))
            {
                continue;
            }

            parsed.Add(new TartVmRow(fields[1], fields[^1]));
        }

        if (!headerSeen)
        {
            problem = "the VM listing is empty";
            return false;
        }

        return true;
    }

    public static string Sanitize(string text)
    {
        var safe = new string([.. text.Select(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or ' ' or '.' ? character : '?')]);
        return safe.Length > MaxStatusLength ? safe[..MaxStatusLength] : safe;
    }
}

internal sealed partial class TartDriver(
    VmPolicy policy,
    IProcessPort process,
    string receiptDirectory,
    string tartUi = "tart-ui",
    string workingDirectory = "",
    bool skipModes = false,
    Action<TimeSpan>? delay = null,
    string? tartHome = null,
    Func<GuestProbePayload>? loadProbePayload = null) : IVmDriver
{
    private const int MaxProbeAttempts = 3;
    private const int CopyInChunkBytes = 4_194_304;
    private const string CleanupProbeAction = "run-cleanup-probe";
    private const string ProbeStagingPrefix = "/var/run/oc-fleet-ui-reap-";
    private const string ReceiptPending = "pending";
    private const string ReceiptStarted = "started";
    private const string ReceiptStopped = "stopped";
    private static readonly TimeSpan ProbeRetryDelay = TimeSpan.FromMilliseconds(500);

    private static readonly int[] TransientExecExitCodes = [1, 255];

    private static readonly string[] TransientExecMessages =
    [
        "failed to connect to the vm using its control socket",
        "is the tart guest agent running?",
        "connection to the guest agent failed",
        "guest agent is not running",
    ];

    private readonly Action<TimeSpan> _delay = delay ?? Thread.Sleep;
    private readonly string _tartHome = ResolveTartHome(
        tartHome,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        workingDirectory);
    private readonly Func<GuestProbePayload> _loadProbePayload = loadProbePayload ?? GuestProbePayload.Load;
    private bool _verified;

    private sealed record Receipt(string State, string Identity);

    public static string StopCommand(string identity)
    {
        return ShellQuote.Join(["tart-ui", "stop", identity]);
    }

    public static bool IsTransientFailure(ProcessResult result) =>
        !result.TimedOut
        && Array.IndexOf(TransientExecExitCodes, result.ExitCode) >= 0
        && Array.Exists(TransientExecMessages, message => result.StdErr.Contains(message, StringComparison.OrdinalIgnoreCase));

    public void Check()
    {
        try
        {
            RunChecked("check", ["--help"], ProcessTimeouts.ProbeMilliseconds);
        }
        catch (ProcessUnavailableException error)
        {
            throw new DriverUnavailableException($"tart-ui is unavailable: {error.Message}");
        }
    }

    public void VerifyIsolation()
    {
        _verified = false;
        var policyProblems = new List<string>();
        if (!string.Equals(policy.SelectedId, VmPolicyParser.MacBaseVm, StringComparison.Ordinal)
            && !string.Equals(policy.SelectedId, VmPolicyParser.UbuntuBaseVm, StringComparison.Ordinal))
        {
            policyProblems.Add($"the selectedId '{policy.SelectedId}' is not a reserved base VM");
        }

        if (VmPolicyParser.IsReservedBase(policy.Selected))
        {
            policyProblems.Add($"the selected clone '{policy.Selected}' is a reserved base VM");
        }

        if (policyProblems.Count > 0)
        {
            throw new DriverUnavailableException(
                "refusing to boot the selected clone because isolation is unverified: "
                + string.Join("; ", policyProblems));
        }

        ProcessResult status = RunChecked("isolation", ["status"], ProcessTimeouts.ProbeMilliseconds);
        if (!TartState.TryReadLocalRows(status.StdOut, out IReadOnlyList<TartVmRow> rows, out string? problem))
        {
            throw new DriverUnavailableException(
                $"refusing to boot the selected clone because isolation is unverified: {problem}");
        }

        var problems = new List<string>();
        BaseProblems(rows, problems);
        SelectedProblems(rows, status.StdOut, problems);
        if (!policy.Allowed.Contains(policy.Selected, StringComparer.Ordinal))
        {
            problems.Add("the selected clone is not an allowlisted non-base clone");
        }

        if (problems.Count > 0)
        {
            throw new DriverUnavailableException(
                "refusing to boot the selected clone because isolation is unverified: " + string.Join("; ", problems));
        }

        _verified = true;
    }

    private void BaseProblems(IReadOnlyList<TartVmRow> rows, List<string> problems)
    {
        List<TartVmRow> bases = rows.Where(row => string.Equals(row.Name, policy.SelectedId, StringComparison.Ordinal)).ToList();
        if (bases.Count == 0)
        {
            problems.Add($"the reserved base VM '{policy.SelectedId}' is missing");
        }
        else if (bases.Count > 1)
        {
            problems.Add($"the reserved base VM '{policy.SelectedId}' is ambiguous");
        }
        else if (!string.Equals(bases[0].State, "stopped", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"the reserved base VM '{policy.SelectedId}' must remain stopped");
        }
    }

    private void SelectedProblems(IReadOnlyList<TartVmRow> rows, string output, List<string> problems)
    {
        List<TartVmRow> selectedRows = rows.Where(row => string.Equals(row.Name, policy.Selected, StringComparison.Ordinal)).ToList();
        if (selectedRows.Count > 1)
        {
            problems.Add($"the selected clone '{policy.Selected}' is ambiguous");
        }
        else if (selectedRows.Count == 1 && TartState.Parse(output, policy.Selected) == VmPowerState.Unknown)
        {
            problems.Add($"the selected clone '{policy.Selected}' reports an unsupported status");
        }
    }

    public VmPowerState QueryState() => QueryState("state");

    private VmPowerState QueryState(string action)
    {
        RequireVerified();
        ProcessResult status = RunChecked(action, ["status"], ProcessTimeouts.ProbeMilliseconds);
        TartStateReading reading = TartState.Read(status.StdOut, Target());
        if (reading.Malformed)
        {
            throw new DriverUnavailableException("the selected clone power state output is malformed");
        }

        if (reading.Ambiguous)
        {
            throw new DriverUnavailableException($"the selected clone '{policy.Selected}' appears more than once in the VM listing");
        }

        if (reading.State == VmPowerState.Unknown)
        {
            throw new DriverUnavailableException($"the selected clone reports an unsupported status '{reading.Status}'");
        }

        if (reading.Exists && reading.State == VmPowerState.Stopped)
        {
            DemoteStartedReceipt();
        }

        return reading.State;
    }

    public bool CloneExists()
    {
        RequireVerified();
        ProcessResult status = RunChecked("state", ["status"], ProcessTimeouts.ProbeMilliseconds);
        if (!TartState.TryReadLocalRows(status.StdOut, out IReadOnlyList<TartVmRow> rows, out string? problem))
        {
            throw new DriverUnavailableException($"the selected clone state output is malformed: {problem}");
        }

        var matches = rows.Count(row => string.Equals(row.Name, Target(), StringComparison.Ordinal));
        if (matches > 1)
        {
            throw new DriverUnavailableException($"the selected clone '{policy.Selected}' appears more than once in the VM listing");
        }

        return matches == 1;
    }

    public bool HasOwnedClone()
    {
        RequireVerified();
        Receipt? receipt = ReadReceipt();
        return receipt is not null
            && string.Equals(receipt.State, ReceiptStarted, StringComparison.Ordinal)
            && IdentityMatches(receipt.Identity);
    }

    public bool HasCloneReceipt()
    {
        RequireVerified();
        Receipt? receipt = ReadReceipt();
        return receipt is not null && IsCleanupOwned(receipt);
    }

    public void Start()
    {
        RequireVerified();
        _ = ReadReceipt(out bool foreignHome);
        if (foreignHome)
        {
            throw new DriverUnavailableException(
                $"refusing to start the selected clone '{policy.Selected}' because its local ownership receipt belongs to another Tart home");
        }

        if (CloneExists())
        {
            DeleteReceipt();
            throw new DriverUnavailableException(
                $"refusing to start the selected clone '{policy.Selected}' because a local VM with that name already exists");
        }

        WriteReceipt(ReceiptPending, string.Empty);
        ProcessResult result;
        try
        {
            result = process.Run(Request(
                "start",
                ["new", policy.Selected],
                ProcessTimeouts.CommandMilliseconds,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["TART_UI_BASE"] = policy.SelectedId,
                }));
        }
        catch (ProcessUnavailableException)
        {
            DeleteReceipt();
            throw;
        }
        catch (AuditFailedException exception) when (!exception.Dispatched)
        {
            DeleteReceipt();
            throw;
        }
        catch (AuditFailedException exception) when (exception.Result is { TimedOut: false, Succeeded: false } failedResult
            && IsNameExistsRefusal(failedResult))
        {
            DeleteReceipt();
            throw;
        }

        if (!result.Succeeded)
        {
            if (!result.TimedOut && (IsNameExistsRefusal(result) || CloneAbsentAfterFailedStart()))
            {
                DeleteReceipt();
            }

            throw new DriverUnavailableException(FailureMessage(["new", policy.Selected], result));
        }

        var identity = ReadCloneIdentity(policy.Selected);
        if (identity is null)
        {
            throw new DriverUnavailableException("cannot verify the selected clone identity after start");
        }

        WriteReceipt(ReceiptStarted, identity);
    }

    private bool IsNameExistsRefusal(ProcessResult result) =>
        result.StdErr.Contains($"local VM '{policy.Selected}' already exists", StringComparison.Ordinal)
        || result.StdErr.Contains($"VM \"{policy.Selected}\" already exists", StringComparison.Ordinal)
        || result.StdErr.Contains($"VM '{policy.Selected}' already exists", StringComparison.Ordinal);

    private bool CloneAbsentAfterFailedStart()
    {
        try
        {
            return !CloneExists();
        }
        catch (Exception error) when (error is DriverUnavailableException or AuditFailedException)
        {
            return false;
        }
    }

    private void DemoteStartedReceipt()
    {
        Receipt? receipt = ReadReceipt();
        if (receipt is not null && string.Equals(receipt.State, ReceiptStarted, StringComparison.Ordinal))
        {
            WriteReceipt(ReceiptStopped, receipt.Identity);
        }
    }

    public void Stop()
    {
        RequireVerified();
        Receipt? receipt = ReadReceipt();
        if (receipt is null || !IsCleanupOwned(receipt))
        {
            throw new DriverUnavailableException("refusing to stop a clone without a local ownership receipt");
        }

        RunChecked("stop", ["stop", policy.Selected]);
        VmPowerState state = QueryState(RecoveryActions.StopVerify);
        if (state != VmPowerState.Stopped)
        {
            throw new DriverUnavailableException(
                $"refusing to mark the selected clone '{policy.Selected}' stopped because its power state after stop is {state}");
        }
    }

    public void Delete()
    {
        if (VmPolicyParser.IsReservedBase(policy.Selected))
        {
            throw new DriverUnavailableException("refusing to delete the reserved base VM");
        }

        RequireVerified();
        Receipt? receipt = ReadReceipt();
        if (receipt is null || !IsCleanupOwned(receipt))
        {
            throw new DriverUnavailableException("refusing to delete a clone without a local ownership receipt");
        }

        RunChecked("delete", ["delete", policy.Selected]);
        DeleteReceipt();
    }

    public ProcessResult Execute(ExecCommand command)
    {
        RequireVerified();
        if (command.Cleanup)
        {
            return ExecuteCleanup(command, command.AuditAction ?? "exec");
        }

        var line = GuestCommandFormatter.Format(command);
        return RunGuest(command.AuditAction ?? "exec", line, standardInput: null, command.TimeoutMilliseconds, command.ReadOnlyProbe || command.RetryTransient);
    }

    public ProcessResult ExecuteAsRoot(ExecCommand command)
    {
        RequireVerified();
        var rooted = command with { AsRoot = true };
        if (rooted.Cleanup)
        {
            return ExecuteCleanup(rooted, rooted.AuditAction ?? "exec-root");
        }

        var line = GuestCommandFormatter.Format(rooted);
        return RunGuest("exec-root", line, standardInput: null, rooted.TimeoutMilliseconds, rooted.ReadOnlyProbe || rooted.RetryTransient);
    }

    private ProcessResult ExecuteCleanup(ExecCommand command, string action)
    {
        if (!command.AsRoot)
        {
            return FailedResult("cleanup command must run as root");
        }

        GuestProbePayload payload;
        try
        {
            payload = _loadProbePayload();
        }
        catch (DriverUnavailableException error)
        {
            return FailedResult(error.Message);
        }

        var staging = $"{ProbeStagingPrefix}{Guid.NewGuid():N}";
        ProcessResult result;
        try
        {
            result = StageAndRunCleanup(command, action, staging, payload);
        }
        catch (Exception error) when (error is VmRunnerException or IOException or UnauthorizedAccessException)
        {
            TryRemoveProbeStaging(staging, command.TimeoutMilliseconds);
            throw;
        }

        ProcessResult removal = RemoveProbeStaging(staging, command.TimeoutMilliseconds);
        return result.Succeeded && !removal.Succeeded ? removal : result;
    }

    private ProcessResult StageAndRunCleanup(
        ExecCommand command,
        string action,
        string staging,
        GuestProbePayload payload)
    {
        ProcessResult directory = RunCleanupProbeStep(
            $"umask 077; mkdir -p {ShellQuote.Quote(staging)} && chmod 700 {ShellQuote.Quote(staging)}",
            standardInput: null,
            command);
        if (!directory.Succeeded)
        {
            return directory;
        }

        foreach (GuestProbeFile file in payload.Files)
        {
            ProcessResult upload = RunCleanupProbeStep(
                $"umask 077; cat > {ShellQuote.Quote($"{staging}/{file.Name}")}",
                file.Content,
                command);
            if (!upload.Succeeded)
            {
                return upload;
            }
        }

        ProcessResult validation = RunCleanupProbeStep(
            BuildProbeValidationScript(staging, payload),
            standardInput: null,
            command);
        if (!validation.Succeeded)
        {
            return validation;
        }

        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (command.Environment is not null)
        {
            foreach (KeyValuePair<string, string> pair in command.Environment)
            {
                environment[pair.Key] = pair.Value;
            }
        }

        environment["OC_FLEET_REAP_PROBE"] = $"{staging}/{GuestProbePayload.DllFileName}";
        var line = GuestCommandFormatter.Format(command with { Environment = environment });
        return RunGuest(action, line, standardInput: null, command.TimeoutMilliseconds, command.ReadOnlyProbe || command.RetryTransient);
    }

    private ProcessResult RunCleanupProbeStep(string script, byte[]? standardInput, ExecCommand command)
    {
        var step = new ExecCommand(["sh", "-c", script], "/", AsRoot: true);
        var line = GuestCommandFormatter.Format(step);
        return RunGuest(CleanupProbeAction, line, standardInput, command.TimeoutMilliseconds, command.RetryTransient);
    }

    private ProcessResult RemoveProbeStaging(string staging, int timeoutMilliseconds)
    {
        var step = new ExecCommand(["sh", "-c", $"rm -rf {ShellQuote.Quote(staging)}"], "/", AsRoot: true);
        var line = GuestCommandFormatter.Format(step);
        return RunGuest(CleanupProbeAction, line, standardInput: null, timeoutMilliseconds, retryable: false);
    }

    private void TryRemoveProbeStaging(string staging, int timeoutMilliseconds)
    {
        try
        {
            _ = RemoveProbeStaging(staging, timeoutMilliseconds);
        }
        catch (VmRunnerException)
        {
            // Staging cleanup is best effort when a cleanup command is already failing.
        }
        catch (IOException)
        {
            // Staging cleanup is best effort when a cleanup command is already failing.
        }
    }

    private static ProcessResult FailedResult(string message) =>
        new(1, [], Encoding.UTF8.GetBytes(message + "\n"));

    private static string BuildProbeValidationScript(string staging, GuestProbePayload payload)
    {
        var builder = new StringBuilder();
        builder.Append("set -eu\n");
        builder.Append("check_probe_file() {\n");
        builder.Append("  _probe_file=\"$1\"\n");
        builder.Append("  _probe_size=\"$2\"\n");
        builder.Append("  _probe_hash=\"$3\"\n");
        builder.Append("  test \"$(wc -c < \"$_probe_file\" | tr -d '[:space:]')\" = \"$_probe_size\"\n");
        builder.Append("  if command -v shasum >/dev/null 2>&1; then\n");
        builder.Append("    _probe_actual=\"$(shasum -a 256 \"$_probe_file\" | cut -d ' ' -f 1)\"\n");
        builder.Append("  elif command -v sha256sum >/dev/null 2>&1; then\n");
        builder.Append("    _probe_actual=\"$(sha256sum \"$_probe_file\" | cut -d ' ' -f 1)\"\n");
        builder.Append("  else\n");
        builder.Append("    exit 1\n");
        builder.Append("  fi\n");
        builder.Append("  test \"$_probe_actual\" = \"$_probe_hash\"\n");
        builder.Append("}\n");
        foreach (GuestProbeFile file in payload.Files)
        {
            builder.Append("check_probe_file ");
            builder.Append(ShellQuote.Quote($"{staging}/{file.Name}"));
            builder.Append(' ');
            builder.Append(file.Content.Length.ToString(CultureInfo.InvariantCulture));
            builder.Append(' ');
            builder.Append(file.Sha256);
            builder.Append('\n');
        }

        return builder.ToString();
    }

    public void CopyIn(string hostDirectory, string guestDirectory, IReadOnlyList<string> excludes)
    {
        RequireVerified();
        var tar = new WorkspaceTar(excludes).Create(hostDirectory);
        var payload = Encoding.UTF8.GetBytes(Convert.ToBase64String(tar) + "\n");
        var stagingDirectory = $"/tmp/oc-fleet-copy-{Guid.NewGuid():N}";
        var cleanupRequired = true;
        try
        {
            try
            {
                RunCopyInStep(
                    $"umask 077; mkdir {ShellQuote.Quote(stagingDirectory)}",
                    standardInput: null);
            }
            catch (AuditFailedException exception) when (exception.IntentRejected)
            {
                cleanupRequired = false;
                throw;
            }

            UploadCopyInParts(stagingDirectory, payload);
            RunCopyInStep(
                BuildCopyInExtractScript(stagingDirectory, guestDirectory, payload.Length),
                standardInput: null);
            cleanupRequired = false;
        }
        finally
        {
            if (cleanupRequired)
            {
                TryRemoveCopyInStaging(stagingDirectory);
            }
        }
    }

    private void UploadCopyInParts(string stagingDirectory, byte[] payload)
    {
        var partIndex = 0;
        for (var offset = 0; offset < payload.Length; offset += CopyInChunkBytes)
        {
            var length = Math.Min(CopyInChunkBytes, payload.Length - offset);
            var partPath = $"{stagingDirectory}/part-{partIndex.ToString("D5", CultureInfo.InvariantCulture)}";
            RunCopyInStep(
                $"umask 077; cat > {ShellQuote.Quote(partPath)}",
                payload.AsSpan(offset, length).ToArray());
            partIndex++;
        }
    }

    private static string BuildCopyInExtractScript(string stagingDirectory, string guestDirectory, int payloadLength)
    {
        var quotedStaging = ShellQuote.Quote(stagingDirectory);
        return $"set -o pipefail; trap {ShellQuote.Quote($"rm -rf {quotedStaging}")} EXIT; "
            + $"test \"$(cat {quotedStaging}/part-* | wc -c)\" -eq {payloadLength.ToString(CultureInfo.InvariantCulture)}"
            + $" && mkdir -p {ShellQuote.Quote(guestDirectory)}"
            + $" && cat {quotedStaging}/part-* | base64 -d | tar -C {ShellQuote.Quote(guestDirectory)} -x -f -";
    }

    private void RunCopyInStep(string script, byte[]? standardInput)
    {
        ProcessResult result = RunGuest(
            "copy-in",
            ShellQuote.Join(["bash", "-c", script, "oc-fleet-copy"]),
            standardInput);
        if (!result.Succeeded)
        {
            throw new CommandPolicyException($"copy into the selected VM failed with exit {result.ExitCode}");
        }
    }

    private void TryRemoveCopyInStaging(string stagingDirectory)
    {
        try
        {
            _ = RunGuest(
                "copy-in",
                ShellQuote.Join(["bash", "-c", $"rm -rf {ShellQuote.Quote(stagingDirectory)}", "oc-fleet-copy"]),
                standardInput: null);
        }
        catch (VmRunnerException)
        {
            // Cleanup is best effort; the primary transfer failure must survive.
        }
        catch (IOException)
        {
            // Cleanup is best effort; the primary transfer failure must survive.
        }
    }

    public void CopyOut(string guestDirectory, string hostDirectory, string approvedRoot)
    {
        RequireVerified();
        var script = $"set -o pipefail; tar -C {ShellQuote.Quote(guestDirectory)} -c -f - . | base64";
        ProcessResult result = RunGuest(
            "copy-out",
            ShellQuote.Join(["bash", "-c", script, "oc-fleet-copy"]),
            standardInput: null);
        if (!result.Succeeded)
        {
            throw new CommandPolicyException($"copy from the selected VM failed with exit {result.ExitCode}");
        }

        byte[] tar;
        try
        {
            tar = Convert.FromBase64String(Encoding.ASCII.GetString(result.StandardOutput));
        }
        catch (FormatException)
        {
            throw new CommandPolicyException("copy from the selected VM returned invalid base64");
        }

        WorkspaceTar.Extract(tar, approvedRoot, hostDirectory, skipModes);
    }

    public bool PathExists(string guestPath)
    {
        RequireVerified();
        var line = GuestCommandFormatter.Format(new ExecCommand(["test", "-e", guestPath], string.Empty));
        ProcessResult result = RunGuest("path-exists", line, standardInput: null);
        if (result.ExitCode == 0)
        {
            return true;
        }

        if (result.ExitCode == 1 && !result.TimedOut && result.StdErr.Trim().Length == 0)
        {
            return false;
        }

        var detail = result.StdErr.Trim();
        throw new CommandPolicyException(detail.Length == 0
            ? $"guest path probe failed with exit {result.ExitCode}"
            : $"guest path probe failed with exit {result.ExitCode}: {detail}");
    }

    private string ReceiptPath()
    {
        var safe = new string([.. policy.Selected.Select(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '_')]);
        return Path.Combine(receiptDirectory, "clone-" + safe + ".receipt");
    }

    private Receipt? ReadReceipt() => ReadReceipt(out _);

    private Receipt? ReadReceipt(out bool foreignHome)
    {
        foreignHome = false;
        var path = ReceiptPath();
        string content;
        try
        {
            content = File.ReadAllText(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (IOException error)
        {
            throw new DriverUnavailableException($"cannot read the local clone ownership receipt: {error.Message}");
        }
        catch (UnauthorizedAccessException error)
        {
            throw new DriverUnavailableException($"cannot read the local clone ownership receipt: {error.Message}");
        }

        Receipt? receipt = ParseReceipt(content);
        if (receipt is null)
        {
            foreignHome = true;
        }

        return receipt;
    }

    private Receipt? ParseReceipt(string content)
    {
        string[] lines = content.Split('\n');
        RequireReceiptHeader(lines);
        var home = ReceiptValue(lines[2], "home=");
        var state = ReceiptValue(lines[3], "state=");
        var identity = ReceiptValue(lines[4], "identity=");
        var valid = state switch
        {
            ReceiptPending => identity.Length == 0,
            ReceiptStarted or ReceiptStopped => identity.Length > 0,
            _ => false,
        };
        if (!valid || home.Length == 0)
        {
            throw MalformedReceipt();
        }

        return string.Equals(home, _tartHome, StringComparison.Ordinal)
            ? new Receipt(state, identity)
            : null;
    }

    private void RequireReceiptHeader(string[] lines)
    {
        if (lines.Length != 6
            || lines[5].Length != 0
            || !string.Equals(lines[0], $"clone={policy.Selected}", StringComparison.Ordinal)
            || !string.Equals(lines[1], $"base={policy.SelectedId}", StringComparison.Ordinal))
        {
            throw MalformedReceipt();
        }
    }

    private static string ReceiptValue(string line, string prefix)
    {
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw MalformedReceipt();
        }

        return line[prefix.Length..];
    }

    private static DriverUnavailableException MalformedReceipt() =>
        new("the local clone ownership receipt is malformed");

    private bool IsCleanupOwned(Receipt receipt) =>
        string.Equals(receipt.State, ReceiptPending, StringComparison.Ordinal)
        || IdentityMatches(receipt.Identity);

    private bool IdentityMatches(string identity)
    {
        var current = ReadCloneIdentity(policy.Selected);
        return current is not null && string.Equals(current, identity, StringComparison.Ordinal);
    }

    internal static string ResolveTartHome(string? tartHome, string userProfile, string invocationDirectory = "")
    {
        if (string.IsNullOrWhiteSpace(tartHome))
        {
            return Path.GetFullPath(Path.Combine(userProfile, ".tart"));
        }

        return Path.IsPathRooted(tartHome)
            ? tartHome
            : Path.GetFullPath(Path.Combine(invocationDirectory, tartHome));
    }

    private string? ReadCloneIdentity(string clone)
    {
        var path = Path.Combine(_tartHome, "vms", clone, "config.json");
        string content;
        try
        {
            content = ReadCloneIdentityConfig(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (IOException error)
        {
            throw new DriverUnavailableException($"cannot read the selected clone identity: {error.Message}");
        }
        catch (UnauthorizedAccessException error)
        {
            throw new DriverUnavailableException($"cannot read the selected clone identity: {error.Message}");
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("macAddress", out JsonElement mac)
                || mac.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var value = mac.GetString();
            return string.IsNullOrWhiteSpace(value) || value.AsSpan().IndexOfAny('\r', '\n') >= 0 ? null : value;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    // A running Tart clone may hold config.json open, so .NET's sharing check
    // fails; fall back to a read-only open(2) that ignores advisory file locks.
    // Parsing and ownership checks still fail closed on missing or malformed data.
    private static string ReadCloneIdentityConfig(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (IOException error) when (error is not FileNotFoundException and not DirectoryNotFoundException)
        {
            return ReadFileWithNativeOpen(path);
        }
    }

    private static string ReadFileWithNativeOpen(string path)
    {
        var descriptor = NativeOpen(path, 0);
        if (descriptor < 0)
        {
            throw new IOException($"open failed with errno {Marshal.GetLastPInvokeError()}");
        }

        using var handle = new SafeFileHandle((nint)descriptor, ownsHandle: true);
        using FileStream stream = new(handle, FileAccess.Read);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int NativeOpen(string path, int flags);

    private void WriteReceipt(string state, string identity)
    {
        var path = ReceiptPath();
        try
        {
            Directory.CreateDirectory(receiptDirectory);
            using var stream = File.Open(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write($"clone={policy.Selected}\nbase={policy.SelectedId}\nhome={_tartHome}\nstate={state}\nidentity={identity}\n");
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new DriverUnavailableException($"cannot record the local clone ownership receipt: {error.Message}");
        }
    }

    private void DeleteReceipt()
    {
        try
        {
            File.Delete(ReceiptPath());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new DriverUnavailableException($"cannot remove the local clone ownership receipt: {error.Message}");
        }
    }

    private string Target()
    {
        RequireVerified();
        return policy.Selected;
    }

    private void RequireVerified()
    {
        if (!_verified)
        {
            throw new DriverUnavailableException("the selected clone has not been isolation-verified");
        }
    }

    private ProcessRequest Request(
        string action,
        IReadOnlyList<string> arguments,
        int timeoutMilliseconds = ProcessTimeouts.CommandMilliseconds,
        IReadOnlyDictionary<string, string>? environment = null,
        byte[]? standardInput = null)
    {
        var requestEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TART_HOME"] = _tartHome,
        };
        if (environment is not null)
        {
            foreach (KeyValuePair<string, string> pair in environment)
            {
                requestEnvironment[pair.Key] = pair.Value;
            }
        }

        return new ProcessRequest(
            tartUi,
            arguments,
            workingDirectory,
            timeoutMilliseconds,
            StandardInput: standardInput,
            Environment: requestEnvironment,
            AuditAction: action);
    }

    private ProcessResult RunChecked(
        string action,
        IReadOnlyList<string> arguments,
        int timeoutMilliseconds = ProcessTimeouts.CommandMilliseconds)
    {
        ProcessResult result = process.Run(Request(action, arguments, timeoutMilliseconds));
        if (!result.Succeeded)
        {
            throw new DriverUnavailableException(FailureMessage(arguments, result));
        }

        return result;
    }

    private string FailureMessage(IReadOnlyList<string> arguments, ProcessResult result)
    {
        var detail = result.StdErr.Trim();
        if (detail.Length == 0)
        {
            detail = $"exit {result.ExitCode.ToString(CultureInfo.InvariantCulture)}";
        }

        return $"{tartUi} {string.Join(' ', arguments)} failed: {detail}";
    }

    private ProcessResult RunGuest(
        string action,
        string commandLine,
        byte[]? standardInput,
        int timeoutMilliseconds = ProcessTimeouts.CommandMilliseconds,
        bool retryable = false)
    {
        var arguments = new List<string> { "exec" };
        if (standardInput is not null)
        {
            arguments.Add("-i");
        }

        arguments.Add(Target());
        arguments.AddRange(["zsh", "-lc", commandLine]);
        return RunWithProbeRetry(
            Request(action, arguments, timeoutMilliseconds, standardInput: standardInput),
            retryable);
    }

    private ProcessResult RunWithProbeRetry(ProcessRequest request, bool retryable)
    {
        ProcessResult result = process.Run(request);
        for (var attempt = 1; retryable && attempt < MaxProbeAttempts && IsTransientFailure(result); attempt++)
        {
            _delay(ProbeRetryDelay);
            result = process.Run(request);
        }

        return result;
    }
}
