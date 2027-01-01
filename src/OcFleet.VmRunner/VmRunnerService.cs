using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OcFleet.VmRunner;

internal sealed class ThreadWaiter : IWaiter
{
    public void Sleep(TimeSpan duration) => Thread.Sleep(duration);
}

internal sealed class MainRootLocator(IProcessPort process)
{
    public string Find(string startDirectory)
    {
        ProcessResult result = process.Run(new ProcessRequest(
            "git",
            ["worktree", "list", "--porcelain"],
            startDirectory,
            ProcessTimeouts.ProbeMilliseconds));
        if (!result.Succeeded)
        {
            throw new PolicyDeniedException("cannot determine the main project root for the VM policy");
        }

        var root = result.StdOut.Split('\n')
            .Where(line => line.StartsWith("worktree ", StringComparison.Ordinal))
            .Select(line => line["worktree ".Length..].Trim())
            .FirstOrDefault(candidate => candidate.Length > 0);
        if (root is not null)
        {
            return Path.GetFullPath(root);
        }

        throw new PolicyDeniedException("cannot determine the main project root for the VM policy");
    }
}

internal sealed partial class VmRunnerService(
    PolicyGuard policyGuard,
    Func<VmPolicy, string, string, IAuditLog, IVmDriver> driverFactory,
    Func<string, IAuditLog> auditFactory,
    IRunLock runLock,
    IRunIdSource runIds,
    IWaiter waiter,
    TextWriter output,
    TextWriter error,
    int readyAttempts = 300,
    int channelAttempts = 60,
    string installedPanelBuildStamp = "",
    VmReceiptCapture? receipts = null,
    IGitCandidateSource? candidateSource = null)
{
    private const int ErrorTailCharacters = 600;
    private const string InstallDependenciesLabel = "install dependencies";
    private const int MaxLaunchAttempts = 3;
    private const int MaxRootProbeAttempts = 3;
    private const int MaxPathProbeAttempts = 3;
    internal const string CleanupHoldFileName = ".oc-fleet-cleanup-hold";
    internal const string HoldArmAction = "cleanup-hold-arm";
    internal const string HoldReleaseAction = "cleanup-hold-release";
    internal const string CleanupHoldArmed = "armed";
    internal const string CleanupHoldReleased = "released";
    internal const string TrustedChannelOwnerUid = "0";
    private const int CleanupHoldPresentExitCode = 75;
    private const int CleanupHoldStagingExitCode = 76;
    private const int CleanupHoldChannelExitCode = 77;

    private const string AgentRelativePath = "plugin/test/e2e/harness/isolation-agent.ts";
    private const string BaselinesRelativePath = "plugin/test/e2e/visual/baselines";

    [GeneratedRegex("^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex RunIdPattern();

    [GeneratedRegex("[^a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex EvidenceSlugSeparator();

    private static readonly string[] CopyExcludes =
    [
        ".git",
        ".fleet",
        ".DS_Store",
        "node_modules",
        "plugin/node_modules",
        "coverage",
        "plugin/coverage",
        "artifacts",
        "plugin/artifacts",
        "plugin/test/e2e/visual/artifacts",
    ];

    private static readonly string[] PluginArtifacts =
    [
        "artifacts/e2e",
        "plugin/coverage",
        "plugin/test/e2e/visual/artifacts",
    ];

    private static readonly string[] BoardArtifacts =
    [
        "artifacts/board-prototype",
    ];

    private static readonly string[] InstalledPanelArtifacts =
    [
        "artifacts/installed-panel",
    ];

    public int Check(string root)
    {
        VmPolicy policy = policyGuard.Require(root);
        IVmDriver driver = Prepare(root, policy);
        driver.Check();
        driver.VerifyIsolation();
        foreach (RunCandidate candidate in runLock.Inspect(policy.Selected))
        {
            if (candidate.Active)
            {
                output.WriteLine($"ui-vm: active run {candidate.RunId} owns a record for the selected VM; it is left untouched.");
                continue;
            }

            if (!IsValidRunId(candidate.RunId))
            {
                output.WriteLine(
                    "ui-vm: a stale run record has an unusable run identity; it is kept until an operator inspects the guest and removes the record manually.");
                continue;
            }

            VmPowerState state = driver.QueryState();
            if (state != VmPowerState.Running)
            {
                output.WriteLine($"ui-vm: stale run {candidate.RunId} cannot be verified while the VM power state is {state}.");
                continue;
            }

            RequireOwnedClone(driver, policy, "check");
            GuestPaths paths = PathsFor(candidate);
            ProcessResult result = driver.Execute(new ExecCommand(
                ["sh", "-c", VerifyStaleRunScript(paths.PidPath, candidate.RunId, AgentScripts.ChannelDirectory(candidate.RunId))],
                "/",
                AsRoot: true,
                TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
                AuditAction: RecoveryActions.AgentVerify,
                ReadOnlyProbe: true));
            if (TryDescribeCleanupPending(result, candidate.RunId, out var pending))
            {
                output.WriteLine($"ui-vm: stale run {candidate.RunId} is cleanup-pending: {pending}.");
                continue;
            }

            output.WriteLine(result.Succeeded
                ? $"ui-vm: stale run {candidate.RunId} has no live agent; run recover to remove its guest state and clear the record when its recorded guest root is valid."
                : $"ui-vm: stale run {candidate.RunId} may still have a live agent; run recover to verify and stop it.");
        }

        output.WriteLine("VM policy is valid; the selected allowlisted VM is available and isolated.");
        return 0;
    }

    public int Exec(VmExecRequest request)
    {
        VmPolicy policy = policyGuard.Require(request.Root);
        IVmDriver driver = Prepare(request.Root, policy);
        driver.Check();
        driver.VerifyIsolation();
        RequireOwnedClone(driver, policy, "execute commands in");
        // Arbitrary exec is not proven idempotent and stays fail-closed with no transient retry.
        ProcessResult result = driver.Execute(new ExecCommand(
            request.Arguments,
            request.WorkingDirectory,
            Environment: null,
            request.AsRoot));
        output.Write(result.StdOut);
        error.Write(result.StdErr);
        return result.ExitCode;
    }

    /// <summary>
    /// Clears stale run ownership records for the selected VM, one run at a time. Records whose
    /// exclusive handle is held by a live run are reported and left untouched. Each stale record
    /// is exclusively acquired before inspection, the guest marker is verified (or the agent is
    /// stopped when it is still owned by that run), per-run guest state is removed, the verdict is
    /// written to the audit log, and only then is the record cleared. Any failure keeps that
    /// record. There is no PID override.
    /// </summary>
    public int Recover(string root)
    {
        VmPolicy policy = policyGuard.Require(root);
        IReadOnlyList<RunCandidate> candidates = runLock.Inspect(policy.Selected);
        if (candidates.Count == 0)
        {
            output.WriteLine("ui-vm: no run ownership records exist for the selected VM; nothing to recover");
            return 0;
        }

        var auditRunId = runIds.Next();
        IAuditLog audit = auditFactory(Path.Combine(root, ".fleet", "vm-audit", auditRunId + ".jsonl"));
        IVmDriver driver = driverFactory(policy, root, auditRunId, audit);
        driver.Check();
        driver.VerifyIsolation();
        var failed = false;
        foreach (RunCandidate candidate in candidates)
        {
            if (candidate.Active)
            {
                SkipActiveRun(candidate.RunId, policy, audit, auditRunId, output);
                continue;
            }

            if (!IsValidRunId(candidate.RunId))
            {
                error.WriteLine(
                    $"ui-vm: the stale run record does not name a valid run identity, so it is kept: '{SecretRedactor.Redact(candidate.RunId)}'");
                failed = true;
                continue;
            }

            using IPowerGateLease gate = runLock.AcquirePowerGate(policy.Selected);
            using IRunLease? lease = runLock.AcquireStale(policy.Selected, candidate);
            if (lease is null)
            {
                SkipActiveRun(candidate.RunId, policy, audit, auditRunId, output);
                continue;
            }

            if (RecoverStaleRun(driver, policy, audit, auditRunId, candidate, lease, output, error)
                == StaleRecoveryOutcome.Failed)
            {
                failed = true;
            }
        }

        return failed ? 1 : 0;
    }

    private static void SkipActiveRun(string runId, VmPolicy policy, IAuditLog audit, string auditRunId, TextWriter output)
    {
        audit.Append(new AuditRecord(
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            auditRunId,
            policy.Selected,
            "recovery",
            RecoveryActions.ActiveSkip,
            $"leave active run {runId} untouched",
            0,
            null,
            $"active run {runId} is owned by a live run and was left untouched",
            null));
        output.WriteLine($"ui-vm: active run {runId} is still running; its record and agent are left untouched");
    }

    private enum StaleRecoveryOutcome
    {
        Cleared,
        Pending,
        Failed,
    }

    private static StaleRecoveryOutcome RecoverStaleRun(
        IVmDriver driver,
        VmPolicy policy,
        IAuditLog audit,
        string auditRunId,
        RunCandidate candidate,
        IRunLease lease,
        TextWriter output,
        TextWriter error)
    {
        var runId = candidate.RunId;
        GuestPaths paths = PathsFor(candidate);
        VmPowerState state = driver.QueryState();
        string verdict;
        var clearRecord = true;
        switch (state)
        {
            case VmPowerState.Stopped:
                verdict = $"pending: the VM is stopped, so guest state for run {runId} remains cleanup-pending until the VM is running";
                clearRecord = false;
                break;
            case VmPowerState.Running:
                RequireOwnedClone(driver, policy, "recover");
                StaleRecoveryOutcome? early = VerifyRunningStaleRun(
                    driver,
                    paths,
                    runId,
                    lease,
                    error,
                    out var runningVerdict,
                    out var runningClearRecord);
                if (early is not null)
                {
                    return early.Value;
                }

                verdict = runningVerdict;
                clearRecord = runningClearRecord;
                break;
            default:
                return KeepRecord(error, $"the VM power state is {state}, so the guest for run {runId} cannot be verified");
        }

        audit.Append(new AuditRecord(
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            auditRunId,
            policy.Selected,
            "recovery",
            RecoveryActions.AgentVerify,
            $"clear ownership record for run {runId}",
            0,
            null,
            verdict,
            null));
        if (!clearRecord)
        {
            output.WriteLine($"ui-vm: {verdict}; the ownership record is kept cleanup-pending");
            return StaleRecoveryOutcome.Pending;
        }

        lease.Clear();
        output.WriteLine($"ui-vm: {verdict}; the ownership record was cleared");
        return StaleRecoveryOutcome.Cleared;
    }

    private static StaleRecoveryOutcome? VerifyRunningStaleRun(
        IVmDriver driver,
        GuestPaths paths,
        string runId,
        IRunLease lease,
        TextWriter error,
        out string verdict,
        out bool clearRecord)
    {
        verdict = string.Empty;
        clearRecord = true;
        var guestRoot = RecordedGuestRoot(lease);
        if (guestRoot is null)
        {
            return KeepRecord(
                error,
                $"the ownership record for run {runId} does not name a valid guest root; inspect the guest before removing the record manually");
        }

        ProcessResult verify = driver.Execute(new ExecCommand(
            ["sh", "-c", VerifyStaleRunScript(paths.PidPath, runId, AgentScripts.ChannelDirectory(runId))],
            "/",
            AsRoot: true,
            TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
            AuditAction: RecoveryActions.AgentVerify,
            ReadOnlyProbe: true));
        if (TryDescribeCleanupPending(verify, runId, out var pending))
        {
            verdict = $"pending: {pending}";
            clearRecord = false;
            return null;
        }

        if (verify.Succeeded)
        {
            if (!RemoveStaleGuestState(driver, guestRoot, runId, out var cleanupFailure))
            {
                return KeepRecord(error, cleanupFailure);
            }

            verdict = $"verified: no agent for run {runId} is alive";
            return null;
        }

        if (!verify.TimedOut && verify.ExitCode == 1)
        {
            ProcessResult stop = driver.Execute(new ExecCommand(
                ["sh", "-c", AgentScripts.Stop(paths.SocketPath, paths.ReadyPath, paths.PidPath, runId)],
                "/",
                AsRoot: true,
                AuditAction: RecoveryActions.AgentStop,
                RetryTransient: true));
            if (!stop.Succeeded)
            {
                return KeepRecord(
                    error,
                    $"the guest agent for run {runId} could not be stopped (exit {stop.ExitCode}); the ownership record is kept");
            }

            if (!RemoveStaleGuestState(driver, guestRoot, runId, out var cleanupFailure))
            {
                return KeepRecord(error, cleanupFailure);
            }

            verdict = $"verified: the guest agent for run {runId} was stopped and its guest state was removed";
            return null;
        }

        var detail = verify.TimedOut
            ? $"exit {verify.ExitCode}, timed out"
            : $"exit {verify.ExitCode}";
        return KeepRecord(
            error,
            $"the guest agent state for run {runId} could not be verified ({detail})");
    }

    private static void CleanStaleRuns(
        IVmDriver driver,
        VmPolicy policy,
        IRunLock runLock,
        IAuditLog audit,
        string ownRunId,
        List<string> logLines,
        TextWriter output,
        TextWriter error)
    {
        RequireOwnedClone(driver, policy, "clean stale runs");
        foreach (RunCandidate candidate in runLock.Inspect(policy.Selected))
        {
            if (candidate.Active
                || string.Equals(candidate.RunId, ownRunId, StringComparison.Ordinal)
                || !IsValidRunId(candidate.RunId))
            {
                continue;
            }

            using IRunLease? staleLease = runLock.AcquireStale(policy.Selected, candidate);
            if (staleLease is null)
            {
                continue;
            }

            StaleRecoveryOutcome outcome = RecoverStaleRun(driver, policy, audit, ownRunId, candidate, staleLease, output, error);
            logLines.Add(outcome == StaleRecoveryOutcome.Cleared
                ? $"stale_cleanup=cleared:{candidate.RunId}"
                : $"stale_cleanup=pending:{candidate.RunId}");
        }
    }

    private static string? RecordedGuestRoot(IRunLease lease)
    {
        var recorded = lease.ReadGuestRoot();
        return recorded is not null && AgentScripts.IsValidGuestRoot(recorded) ? recorded : null;
    }

    private static bool RemoveStaleGuestState(IVmDriver driver, string guestRoot, string runId, out string failure)
    {
        ProcessResult result = driver.Execute(new ExecCommand(
            ["sh", "-c", AgentScripts.RemoveStaleRun(guestRoot, AgentScripts.ChannelRoot, "/tmp", runId)],
            "/",
            AsRoot: true,
            AuditAction: RecoveryActions.RunCleanup,
            RetryTransient: true,
            Cleanup: true));
        if (!result.Succeeded)
        {
            failure = $"cannot remove the guest state for run {runId} (exit {result.ExitCode}); the ownership record is kept";
            return false;
        }

        failure = string.Empty;
        return true;
    }

    private static string TrustedChannelFunctions(string expectedOwnerUid)
    {
        var owner = ShellQuote.Quote(expectedOwnerUid);
        return "trusted_dir() { "
            + "trusted_path=\"$1\"; "
            + "if [ ! -e \"$trusted_path\" ] && [ ! -L \"$trusted_path\" ]; then echo \"the cleanup channel directory is missing: $trusted_path\" >&2; return 1; fi; "
            + "trusted_listing=\"$(ls -ldn \"$trusted_path\" 2>/dev/null)\" || { echo \"cannot inspect the cleanup channel directory: $trusted_path\" >&2; return 1; }; "
            + "set -f; set -- $trusted_listing; set +f; "
            + "trusted_mode=\"${1-}\"; trusted_user=\"${3-}\"; "
            + "case \"$trusted_mode\" in d*) ;; *) echo \"the cleanup channel directory is not a real directory: $trusted_path\" >&2; return 1;; esac; "
            + "case \"$trusted_mode\" in d????w*|d???????w*) echo \"the cleanup channel directory is guest-writable: $trusted_path\" >&2; return 1;; esac; "
            + $"if [ \"$trusted_user\" != {owner} ]; then echo \"the cleanup channel directory is not owned by the expected user: $trusted_path\" >&2; return 1; fi; "
            + "return 0; }; "
            + "trusted_channel() { "
            + "trusted_channel_path=\"$1\"; "
            + "trusted_dir \"$trusted_channel_path\" || return 1; "
            + "trusted_parent=\"${trusted_channel_path%/*}\"; "
            + "if [ -z \"$trusted_parent\" ]; then trusted_parent=/; fi; "
            + "if [ \"$trusted_parent\" != \"$trusted_channel_path\" ]; then trusted_dir \"$trusted_parent\" || return 1; fi; "
            + "return 0; }; ";
    }

    internal static string ArmCleanupHoldScript(
        string channelDirectory,
        string runId,
        string expectedOwnerUid = TrustedChannelOwnerUid)
    {
        var channel = ShellQuote.Quote(channelDirectory);
        var hold = ShellQuote.Quote($"{channelDirectory}/{CleanupHoldFileName}");
        var staging = ShellQuote.Quote($"{channelDirectory}/{CleanupHoldFileName}.tmp");
        var expected = ShellQuote.Quote(runId);
        return "set -eu; "
            + TrustedChannelFunctions(expectedOwnerUid)
            + $"trusted_channel {channel} || exit 1; "
            + $"rm -f {staging}; "
            + $"printf '%s\\n' {expected} > {staging}; "
            + $"mv -f {staging} {hold}; "
            + $"content=\"$(cat {hold})\" || {{ echo \"cannot read the installed-panel cleanup hold\" >&2; exit 1; }}; "
            + $"test \"$content\" = {expected} || {{ echo \"the installed-panel cleanup hold does not match the run\" >&2; exit 1; }}; "
            + $"printf '%s\\n' {CleanupHoldArmed}";
    }

    internal static string ReleaseCleanupHoldScript(
        string channelDirectory,
        string expectedOwnerUid = TrustedChannelOwnerUid)
    {
        var channel = ShellQuote.Quote(channelDirectory);
        var hold = ShellQuote.Quote($"{channelDirectory}/{CleanupHoldFileName}");
        var staging = ShellQuote.Quote($"{channelDirectory}/{CleanupHoldFileName}.tmp");
        return "set -eu; "
            + TrustedChannelFunctions(expectedOwnerUid)
            + $"trusted_channel {channel} || exit 1; "
            + $"rm -f {hold} {staging}; "
            + $"if [ -e {hold} ] || [ -L {hold} ] || [ -e {staging} ] || [ -L {staging} ]; then echo \"cannot remove the installed-panel cleanup hold\" >&2; exit 1; fi; "
            + $"printf '%s\\n' {CleanupHoldReleased}";
    }

    internal static string VerifyStaleRunScript(
        string pidPath,
        string runId,
        string channelDirectory,
        string expectedOwnerUid = TrustedChannelOwnerUid)
    {
        var channel = ShellQuote.Quote(channelDirectory);
        var channelExit = CleanupHoldChannelExitCode.ToString(CultureInfo.InvariantCulture);
        return TrustedChannelFunctions(expectedOwnerUid)
            + $"verify_channel={channel}; "
            + "verify_parent=\"${verify_channel%/*}\"; if [ -z \"$verify_parent\" ]; then verify_parent=/; fi; "
            + $"if [ -e {channel} ] || [ -L {channel} ]; then "
            + $"if ! trusted_channel {channel}; then exit {channelExit}; fi; "
            + "trusted_entries=\"$(ls -A " + channel + " 2>/dev/null)\" || { echo \"cannot inspect the cleanup channel directory entries\" >&2; exit " + channelExit + "; }; "
            + "case \"\n$trusted_entries\n\" in *\"\n" + CleanupHoldFileName + "\n\"*) "
            + "echo \"an installed-panel cleanup hold marker is present for this run\" >&2; exit "
            + CleanupHoldPresentExitCode.ToString(CultureInfo.InvariantCulture)
            + "; esac; "
            + "case \"\n$trusted_entries\n\" in *\"\n" + CleanupHoldFileName + ".tmp\n\"*) "
            + "echo \"an installed-panel cleanup hold staging file is present for this run\" >&2; exit "
            + CleanupHoldStagingExitCode.ToString(CultureInfo.InvariantCulture)
            + "; esac; "
            + "else "
            + $"trusted_dir \"$verify_parent\" || exit {channelExit}; "
            + "verify_parent_entries=\"$(ls -A \"$verify_parent\" 2>/dev/null)\" || { echo \"cannot inspect the cleanup channel parent directory entries\" >&2; exit " + channelExit + "; }; "
            + "verify_name=\"${verify_channel##*/}\"; "
            + "case \"\n$verify_parent_entries\n\" in *\"\n$verify_name\n\"*) echo \"the cleanup channel directory is listed in its parent but could not be inspected: $verify_channel\" >&2; exit " + channelExit + "; esac; "
            + $"if [ -e {channel} ] || [ -L {channel} ]; then echo \"the cleanup channel directory changed while being inspected: $verify_channel\" >&2; exit {channelExit}; fi; "
            + "fi; "
            + AgentScripts.Verify(pidPath, runId);
    }

    private static string NormalizeGuestRoot(string guestRoot)
    {
        var normalized = (guestRoot.Length == 0 ? AgentScripts.DefaultGuestRoot : guestRoot).TrimEnd('/');
        if (!AgentScripts.IsValidGuestRoot(normalized))
        {
            throw new PolicyDeniedException(
                "the guest root must be an absolute path other than the filesystem root, without empty, '.' or '..' segments, control characters, or U+FFFD");
        }

        return normalized;
    }

    private static StaleRecoveryOutcome KeepRecord(TextWriter error, string problem)
    {
        error.WriteLine($"ui-vm: {problem}; the ownership record is kept");
        return StaleRecoveryOutcome.Failed;
    }

    private static bool IsValidRunId(string runId) =>
        runId.Length > 0 && RunIdPattern().IsMatch(runId);

    private static GuestPaths PathsFor(RunCandidate candidate) =>
        new(
            AgentScripts.SocketPath(candidate.RunId),
            AgentScripts.ReadyPath(candidate.RunId),
            AgentScripts.RunPidPath(candidate.RunId));

    private static bool TryDescribeCleanupPending(ProcessResult verify, string runId, out string pending)
    {
        pending = string.Empty;
        if (verify.TimedOut)
        {
            return false;
        }

        switch (verify.ExitCode)
        {
            case CleanupHoldPresentExitCode:
                pending = $"{runId} has an installed-panel cleanup hold marker in its trusted channel directory";
                return true;
            case CleanupHoldStagingExitCode:
                pending = $"{runId} has an installed-panel cleanup hold staging file in its trusted channel directory";
                return true;
            case CleanupHoldChannelExitCode:
                pending = $"the cleanup channel directory for run {runId} is missing, untrusted, or could not be inspected";
                return true;
            default:
                return false;
        }
    }

    private static bool ShouldRetainGuestState(VmRunRequest request, SuiteExecutionState suiteState) =>
        request.Suite == "installed-panel" && suiteState.Dispatched && !suiteState.TeardownVerified;

    private static bool ArmInstalledPanelHold(
        IVmDriver driver,
        VmRunRequest request,
        string runId,
        List<string> logLines)
    {
        if (request.Suite != "installed-panel")
        {
            return false;
        }

        ArmCleanupHold(driver, runId);
        logLines.Add("cleanup_hold=armed");
        return true;
    }

    private sealed record GuestPaths(string SocketPath, string ReadyPath, string PidPath);

    public int Provision(VmProvisionRequest request)
    {
        VmPolicy policy = policyGuard.Require(request.Root);
        var runId = runIds.Next();
        IAuditLog audit = auditFactory(Path.Combine(request.Root, ".fleet", "vm-audit", runId + ".jsonl"));
        IVmDriver driver = driverFactory(policy, request.Root, runId, audit);
        driver.Check();
        driver.VerifyIsolation();
        if (driver.QueryState() != VmPowerState.Running)
        {
            throw new DriverUnavailableException(
                "provision requires the selected clone to be running; start it with 'run --keep' first so teardown leaves it running");
        }

        RequireOwnedClone(driver, policy, "provision");
        return new GuestProvisioner(driver, audit, policy.Selected, runId, output, error).Run();
    }

    public int Run(VmRunRequest request)
    {
        VmPolicy policy = policyGuard.Require(request.Root);
        var guestRoot = NormalizeGuestRoot(request.GuestRoot);
        var runId = runIds.Next();
        var runDirectory = Path.Combine(request.ArtifactsRoot, runId);
        if (Directory.Exists(runDirectory))
        {
            throw new EvidenceException($"evidence directory already exists: {runDirectory}");
        }

        var workspace = Path.GetFullPath(request.Workspace);
        using GitCandidate? candidate = ExportCandidate(workspace, request.Commit);
        using IRunLease lease = runLock.Acquire(policy.Selected, runId, guestRoot);
        IAuditLog primaryAudit = auditFactory(Path.Combine(request.Root, ".fleet", "vm-audit", runId + ".jsonl"));
        IAuditLog recoveryAudit = auditFactory(Path.Combine(runDirectory, "recovery-audit.jsonl"));
        var runAudit = new RecoveryAuditLog(primaryAudit, recoveryAudit);
        IVmDriver driver = driverFactory(policy, request.Root, runId, runAudit);

        var repo = $"{guestRoot}/{runId}/repo";
        Dictionary<string, string> guestEnvironment = GuestEnvironment(runId);
        if (request.Suite == "installed-panel")
        {
            // The guest's /tmp is a small quota-limited tmpfs shared with other runs; keep the
            // .NET build and harness scratch on the guest root filesystem instead.
            guestEnvironment["TMPDIR"] = "/var/tmp";
            guestEnvironment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            guestEnvironment["DOTNET_NOLOGO"] = "1";
        }

        var commandsDirectory = Path.Combine(runDirectory, "commands");
        Directory.CreateDirectory(commandsDirectory);

        string? primaryError = null;
        string? teardownError = null;
        string? collectError = null;
        var verified = false;
        var startDispatched = false;
        var ownCleared = false;
        var started = false;
        var guestTouched = false;
        var agentLaunched = false;
        var launchOutcomeKnown = false;
        var holdArmed = false;
        var suiteState = new SuiteExecutionState();
        var receipt = new ReceiptStep(receipts, runDirectory, runId, request.Suite, policy);
        var logLines = new List<string>
        {
            $"run_id={runId}",
            $"suite={request.Suite}",
        };

        try
        {
            driver.Check();
            driver.VerifyIsolation();
            verified = true;
            recoveryAudit.Append(new AuditRecord(
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                runId,
                policy.Selected,
                "recovery",
                "reserve",
                TartDriver.StopCommand(policy.Selected),
                null,
                null,
                null,
                null));
            logLines.Add("recovery=reserved");
            using (runLock.AcquirePowerGate(policy.Selected))
            {
                PrepareClonePower(driver, policy, runLock, runId, logLines, ref startDispatched);
            }

            started = true;
            WaitForReady(driver);
            guestTouched = true;
            CleanStaleRuns(driver, policy, runLock, runAudit, runId, logLines, output, error);
            StageWorkspace(driver, workspace, repo, candidate, logLines);
            StartChannel(
                driver,
                repo,
                runId,
                guestEnvironment,
                () => agentLaunched = true,
                () => launchOutcomeKnown = true,
                logLines);
            if (request.Suite == "installed-panel")
            {
                // The trusted hold must guard cleanup from the moment arming is attempted, so a
                // failed or uncertain arming is treated as an unverified installed-panel dispatch.
                suiteState.Dispatched = true;
            }

            holdArmed = ArmInstalledPanelHold(driver, request, runId, logLines);

            primaryError = RunSuites(
                driver,
                request,
                repo,
                guestEnvironment,
                commandsDirectory,
                logLines,
                suiteState);
            if (primaryError is null && request.UpdateBaselines)
            {
                driver.CopyOut($"{repo}/{BaselinesRelativePath}", Path.Combine(workspace, BaselinesRelativePath), workspace);
                logLines.Add("baselines=updated");
            }

            receipt.Capture(primaryError);
        }
        catch (VmRunnerException exception)
        {
            primaryError = exception.Message;
            logLines.Add($"failure={exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            primaryError = exception.Message;
            logLines.Add($"failure={exception.Message}");
        }
        finally
        {
            var retainGuestState = ShouldRetainGuestState(request, suiteState);
            FinishRun(
                driver,
                policy,
                runLock,
                lease,
                request,
                repo,
                runDirectory,
                guestRoot,
                runId,
                verified,
                started,
                guestTouched,
                agentLaunched,
                launchOutcomeKnown,
                startDispatched,
                holdArmed,
                retainGuestState,
                ref ownCleared,
                ref collectError,
                ref teardownError,
                receipt,
                logLines);
        }

        return CompleteRun(
            runId,
            runDirectory,
            logLines,
            primaryError,
            teardownError,
            collectError,
            receipt.Error,
            output,
            error);
    }

    private GitCandidate? ExportCandidate(string workspace, string? commit)
    {
        if (commit is null)
        {
            return null;
        }

        return candidateSource is null
            ? throw new GitStagingException("vm_git_commit", "this runner cannot stage a pinned commit")
            : candidateSource.Export(workspace, commit);
    }

    private static void StageWorkspace(
        IVmDriver driver,
        string workspace,
        string repo,
        GitCandidate? candidate,
        List<string> logLines)
    {
        if (candidate is null)
        {
            driver.CopyIn(workspace, repo, CopyExcludes);
            return;
        }

        GitGuestStaging.Stage(driver, candidate, repo);
        logLines.Add($"commit={candidate.Commit}");
        logLines.Add($"tree={candidate.Tree}");
    }

    private static int CompleteRun(
        string runId,
        string runDirectory,
        List<string> logLines,
        string? primaryError,
        string? teardownError,
        string? collectError,
        string? receiptError,
        TextWriter output,
        TextWriter error)
    {
        logLines.Add($"primary_error={primaryError ?? "none"}");
        if (teardownError is not null)
        {
            logLines.Add($"teardown_error={teardownError}");
        }

        if (collectError is not null)
        {
            logLines.Add($"collect_error={collectError}");
        }

        if (receiptError is not null)
        {
            logLines.Add($"receipt_error={receiptError}");
        }

        var finalError = primaryError ?? teardownError ?? collectError ?? receiptError;
        try
        {
            WriteEvidence(logLines, runDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"ui-vm: cannot publish run evidence: {exception.Message}");
            return 1;
        }

        if (finalError is not null)
        {
            error.WriteLine($"ui-vm: {finalError}");
            return 1;
        }

        output.WriteLine($"ui-vm: run {runId} completed; evidence is in {runDirectory}");
        return 0;
    }

    private static void FinishRun(
        IVmDriver driver,
        VmPolicy policy,
        IRunLock runLock,
        IRunLease lease,
        VmRunRequest request,
        string repo,
        string runDirectory,
        string guestRoot,
        string runId,
        bool verified,
        bool started,
        bool guestTouched,
        bool agentLaunched,
        bool launchOutcomeKnown,
        bool startDispatched,
        bool holdArmed,
        bool retainGuestState,
        ref bool ownCleared,
        ref string? collectError,
        ref string? teardownError,
        ReceiptStep receipt,
        List<string> logLines)
    {
        try
        {
            collectError = CollectRunArtifacts(
                driver,
                repo,
                runDirectory,
                request.Suite,
                verified,
                started,
                logLines);
            receipt.Collected = collectError is null;
        }
        finally
        {
            FinishTeardown(
                driver,
                policy,
                runLock,
                lease,
                request,
                guestRoot,
                runId,
                verified,
                guestTouched,
                agentLaunched,
                launchOutcomeKnown,
                startDispatched,
                holdArmed,
                retainGuestState,
                ref ownCleared,
                ref teardownError,
                receipt,
                logLines);
        }
    }

    private static string? CollectRunArtifacts(
        IVmDriver driver,
        string repo,
        string runDirectory,
        string suite,
        bool verified,
        bool started,
        List<string> logLines)
    {
        if (!verified || !started)
        {
            return null;
        }

        try
        {
            CollectArtifacts(driver, repo, runDirectory, suite, logLines);
            return null;
        }
        catch (VmRunnerException exception)
        {
            return exception.Message;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return exception.Message;
        }
    }

    private static void FinishTeardown(
        IVmDriver driver,
        VmPolicy policy,
        IRunLock runLock,
        IRunLease lease,
        VmRunRequest request,
        string guestRoot,
        string runId,
        bool verified,
        bool guestTouched,
        bool agentLaunched,
        bool launchOutcomeKnown,
        bool startDispatched,
        bool holdArmed,
        bool retainGuestState,
        ref bool ownCleared,
        ref string? teardownError,
        ReceiptStep receipt,
        List<string> logLines)
    {
        try
        {
            TeardownOwnedRun(
                driver,
                lease,
                guestRoot,
                runId,
                verified,
                guestTouched,
                agentLaunched,
                launchOutcomeKnown,
                holdArmed,
                retainGuestState,
                ref ownCleared,
                ref teardownError,
                logLines);
            receipt.Publish(verified && ownCleared && teardownError is null, logLines);
        }
        finally
        {
            StopRunVm(
                driver,
                policy,
                runLock,
                request,
                runId,
                startDispatched,
                ownCleared,
                ref teardownError,
                logLines);
        }
    }

    private static void TeardownOwnedRun(
        IVmDriver driver,
        IRunLease lease,
        string guestRoot,
        string runId,
        bool verified,
        bool guestTouched,
        bool agentLaunched,
        bool launchOutcomeKnown,
        bool holdArmed,
        bool retainGuestState,
        ref bool ownCleared,
        ref string? teardownError,
        List<string> logLines)
    {
        try
        {
            if (agentLaunched)
            {
                // The ownership record stays in place unless the agent exit is verified and
                // this run's guest state is removed, so any failure here keeps the record.
                StopChannelAgent(driver, runId, launchOutcomeKnown);
            }

            if (retainGuestState)
            {
                logLines.Add("cleanup=retained_unverified_teardown");
                throw new DriverUnavailableException(
                    "installed-panel teardown was not verified; the guest run directory and ownership record are retained");
            }

            if (verified && guestTouched)
            {
                if (holdArmed)
                {
                    ReleaseCleanupHold(driver, runId, logLines);
                }

                RemoveOwnGuestState(driver, guestRoot, runId);
            }

            lease.Clear();
            ownCleared = true;
        }
        catch (VmRunnerException exception)
        {
            teardownError = exception.Message;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            teardownError = exception.Message;
        }
    }

    private static void StopRunVm(
        IVmDriver driver,
        VmPolicy policy,
        IRunLock runLock,
        VmRunRequest request,
        string runId,
        bool startDispatched,
        bool ownCleared,
        ref string? teardownError,
        List<string> logLines)
    {
        if (!startDispatched || request.Keep)
        {
            return;
        }

        if (!ownCleared)
        {
            logLines.Add("cleanup=stop_skipped_uncleared_record");
            return;
        }

        try
        {
            using IPowerGateLease gate = runLock.AcquirePowerGate(policy.Selected);
            if (runLock.HasOtherActiveRuns(policy.Selected, runId))
            {
                logLines.Add("cleanup=stop_skipped_other_active_run");
            }
            else if (HasUnresolvedRunRecords(runLock, policy.Selected, runId))
            {
                logLines.Add("cleanup=stop_skipped_pending_cleanup");
            }
            else if (!driver.HasCloneReceipt())
            {
                logLines.Add("cleanup=stop_skipped_unowned_clone");
            }
            else
            {
                logLines.Add("cleanup=stop");
                driver.Stop();
            }
        }
        catch (VmRunnerException exception)
        {
            teardownError = exception.Message;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            teardownError = exception.Message;
        }
    }

    private static void PrepareClonePower(
        IVmDriver driver,
        VmPolicy policy,
        IRunLock runLock,
        string runId,
        List<string> logLines,
        ref bool startDispatched)
    {
        VmPowerState state = driver.QueryState();
        logLines.Add($"vm_state={state}");
        switch (state)
        {
            case VmPowerState.Running:
                RequireOwnedClone(driver, policy, "reuse");
                return;
            case VmPowerState.Stopped:
                ReplaceStoppedClone(driver, policy, runLock, runId, logLines);
                Dispatch(driver.Start, logLines, ref startDispatched);
                return;
            default:
                throw new DriverUnavailableException($"the selected clone is in an unsupported power state: {state}");
        }
    }

    private static void ReplaceStoppedClone(
        IVmDriver driver,
        VmPolicy policy,
        IRunLock runLock,
        string runId,
        List<string> logLines)
    {
        if (!driver.CloneExists())
        {
            return;
        }

        RequireCloneReceipt(driver, policy, "replace the existing");
        if (HasUnresolvedRunRecords(runLock, policy.Selected, runId))
        {
            throw new DriverUnavailableException(
                "refusing to replace the selected clone while run ownership records are pending cleanup; inspect the guest and remove stale records manually before retrying");
        }

        logLines.Add("cleanup=delete_stale_clone");
        driver.Delete();
    }

    private static void RequireOwnedClone(IVmDriver driver, VmPolicy policy, string verb)
    {
        if (!driver.HasOwnedClone())
        {
            throw new DriverUnavailableException(
                $"refusing to {verb} the selected clone '{policy.Selected}' because this runner has no local ownership receipt");
        }
    }

    private static void RequireCloneReceipt(IVmDriver driver, VmPolicy policy, string verb)
    {
        if (!driver.HasCloneReceipt())
        {
            throw new DriverUnavailableException(
                $"refusing to {verb} the selected clone '{policy.Selected}' because this runner has no local ownership receipt");
        }
    }

    private static bool HasUnresolvedRunRecords(IRunLock runLock, string vmId, string runId) =>
        runLock.Inspect(vmId).Any(candidate =>
            !candidate.Active
            && !string.Equals(candidate.RunId, runId, StringComparison.Ordinal));

    /// <summary>
    /// Runs one power command. A start failure after dispatch keeps the dispatched marker so teardown
    /// can stop the pending clone; a pre-dispatch audit failure stays undispatched. No recovery
    /// re-query or reuse is attempted.
    /// </summary>
    private static void Dispatch(Action power, List<string> logLines, ref bool dispatched)
    {
        try
        {
            power();
        }
        catch (AuditFailedException exception) when (!exception.Dispatched)
        {
            throw;
        }
        catch (VmRunnerException)
        {
            dispatched = true;
            logLines.Add("start_dispatched=true");
            throw;
        }

        dispatched = true;
        logLines.Add("start_dispatched=true");
    }

    private IVmDriver Prepare(string root, VmPolicy policy, string? runId = null)
    {
        var actualRunId = runId ?? runIds.Next();
        var auditPath = Path.Combine(root, ".fleet", "vm-audit", actualRunId + ".jsonl");
        return driverFactory(policy, root, actualRunId, auditFactory(auditPath));
    }

    private void WaitForReady(IVmDriver driver)
    {
        ProcessResult? last = null;
        for (var attempt = 0; attempt < readyAttempts; attempt++)
        {
            ProcessResult result = driver.Execute(new ExecCommand(
                ["true"],
                "/",
                TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds));
            if (result.Succeeded)
            {
                return;
            }

            last = result;
            waiter.Sleep(TimeSpan.FromSeconds(1));
        }

        if (last is null)
        {
            throw new DriverUnavailableException("the selected VM did not become ready; no readiness probe was attempted");
        }

        throw new DriverUnavailableException(
            $"the selected VM did not become ready (last probe {DescribeProbe(last)}); {DiagnoseRootAccess(driver)}");
    }

    /// <summary>
    /// Formats one probe result as its exit code, timeout state, and redacted bounded one-line
    /// stderr tail for the readiness error.
    /// </summary>
    private static string DescribeProbe(ProcessResult result)
    {
        var status = result.TimedOut
            ? $"exit {result.ExitCode.ToString(CultureInfo.InvariantCulture)} (timed out)"
            : $"exit {result.ExitCode.ToString(CultureInfo.InvariantCulture)}";
        return status + StderrTail(result);
    }

    /// <summary>
    /// Runs one read-only root probe after readiness fails so the error can tell a guest with no
    /// usable current-user session (guest tools still respond as root) from an unresponsive guest.
    /// The result is guidance only and never changes VM state; a driver error is reported as
    /// unavailable without replacing the readiness error.
    /// </summary>
    private static string DiagnoseRootAccess(IVmDriver driver)
    {
        try
        {
            ProcessResult result = driver.ExecuteAsRoot(new ExecCommand(
                ["true"],
                "/",
                AsRoot: true,
                TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
                ReadOnlyProbe: true));
            return result.Succeeded
                ? "root probe succeeded: guest tools respond; check whether the guest test user is logged in"
                : $"root probe failed with {DescribeProbe(result)}; cause undetermined, check the guest tools";
        }
        catch (VmRunnerException exception)
        {
            return "root probe unavailable: " + SingleLineTail(exception.Message);
        }
    }

    /// <summary>
    /// The launch is retried only for the observed transient Tart control-socket connection failure
    /// (not timed out) and only after a read-only check proves that this run has no agent and no
    /// pid record, so a retry can never start a second agent.
    /// </summary>
    private static bool IsTransientLaunchFailure(ProcessResult launch) => TartDriver.IsTransientFailure(launch);

    private bool NoAgentAlive(IVmDriver driver, string runId)
    {
        waiter.Sleep(TimeSpan.FromSeconds(1));
        return driver.Execute(new ExecCommand(
            ["sh", "-c", AgentScripts.Verify(AgentScripts.RunPidPath(runId), runId)],
            "/",
            AsRoot: true,
            TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
            AuditAction: RecoveryActions.AgentVerify,
            ReadOnlyProbe: true)).Succeeded;
    }

    private static void RemoveOwnGuestState(IVmDriver driver, string guestRoot, string runId)
    {
        // Removing stale run directories and logs is idempotent and the caller holds the run lock,
        // so the identical root cleanup is retried on a transient guest-exec failure. The current
        // run's files are preserved on every attempt.
        ProcessResult result = driver.Execute(new ExecCommand(
            ["sh", "-c", AgentScripts.RemoveStaleRun(guestRoot, AgentScripts.ChannelRoot, "/tmp", runId)],
            "/",
            AsRoot: true,
            AuditAction: RecoveryActions.RunCleanup,
            RetryTransient: true,
            Cleanup: true));
        if (!result.Succeeded)
        {
            throw new DriverUnavailableException(
                $"cannot remove the guest run state: exit {result.ExitCode.ToString(CultureInfo.InvariantCulture)}");
        }
    }

    private static void ArmCleanupHold(IVmDriver driver, string runId)
    {
        ProcessResult result = driver.Execute(new ExecCommand(
            ["sh", "-c", ArmCleanupHoldScript(AgentScripts.ChannelDirectory(runId), runId)],
            "/",
            AsRoot: true,
            AuditAction: HoldArmAction,
            RetryTransient: true));
        if (result.TimedOut || result.ExitCode != 0 || result.StdOut.Trim() != CleanupHoldArmed)
        {
            throw new DriverUnavailableException(
                $"cannot arm the installed-panel guest cleanup hold: exit {result.ExitCode.ToString(CultureInfo.InvariantCulture)}"
                + (result.TimedOut ? " (timed out)" : string.Empty));
        }
    }

    private static void ReleaseCleanupHold(
        IVmDriver driver,
        string runId,
        List<string> logLines)
    {
        ProcessResult result = driver.Execute(new ExecCommand(
            ["sh", "-c", ReleaseCleanupHoldScript(AgentScripts.ChannelDirectory(runId))],
            "/",
            AsRoot: true,
            AuditAction: HoldReleaseAction,
            RetryTransient: true));
        if (result.TimedOut || result.ExitCode != 0 || result.StdOut.Trim() != CleanupHoldReleased)
        {
            throw new DriverUnavailableException(
                $"cannot release the installed-panel guest cleanup hold: exit {result.ExitCode.ToString(CultureInfo.InvariantCulture)}"
                + (result.TimedOut ? " (timed out)" : string.Empty));
        }

        logLines.Add("cleanup_hold=released");
    }

    private static void StopChannelAgent(IVmDriver driver, string runId, bool launchOutcomeKnown)
    {
        var script = AgentScripts.Stop(
            AgentScripts.SocketPath(runId),
            AgentScripts.ReadyPath(runId),
            AgentScripts.RunPidPath(runId),
            runId,
            launchOutcomeKnown);
        // A stop lost to a transient guest-exec failure would leave the agent alive and block every
        // later run, so it is retried; the script probes ownership before each signal.
        ProcessResult result = driver.Execute(new ExecCommand(
            ["sh", "-c", script],
            "/",
            AsRoot: true,
            AuditAction: RecoveryActions.AgentStop,
            RetryTransient: true));
        if (!result.Succeeded)
        {
            throw new DriverUnavailableException($"cannot stop the guest isolation channel agent: exit {result.ExitCode}");
        }
    }

    private void StartChannel(
        IVmDriver driver,
        string repo,
        string runId,
        IReadOnlyDictionary<string, string> environment,
        Action agentLaunching,
        Action launchResolved,
        List<string> logLines)
    {
        ProcessResult rootId = ProbeRoot(driver, repo, out var rootAttempts);
        if (rootId.Succeeded && rootId.StdOut.Trim() == "0")
        {
            StartVerifiedChannel(driver, repo, runId, environment, agentLaunching, launchResolved, logLines);
            return;
        }

        throw RootAccessFailure(rootId, rootAttempts);
    }

    private static DriverUnavailableException RootAccessFailure(ProcessResult rootId, int rootAttempts)
    {
        if (rootId.Succeeded)
        {
            return new DriverUnavailableException("the guest runner requires root access for the isolation channel");
        }

        return new DriverUnavailableException(
            "cannot verify guest root access"
            + (rootAttempts > 1 ? $" after {rootAttempts.ToString(CultureInfo.InvariantCulture)} attempts" : string.Empty)
            + $": exit {rootId.ExitCode.ToString(CultureInfo.InvariantCulture)}: {SecretRedactor.Redact(rootId.StdErr.Trim())}");
    }

    private void StartVerifiedChannel(
        IVmDriver driver,
        string repo,
        string runId,
        IReadOnlyDictionary<string, string> environment,
        Action agentLaunching,
        Action launchResolved,
        List<string> logLines)
    {
        var nodePath = ValidateGuestUserAndNode(driver, repo);
        var channelDirectory = AgentScripts.ChannelDirectory(runId);
        var socketPath = AgentScripts.SocketPath(runId);
        var readyPath = AgentScripts.ReadyPath(runId);
        var pidPath = AgentScripts.RunPidPath(runId);
        var logPath = AgentScripts.LogPath(runId);
        var launchScript = AgentScripts.Launch(
            AgentScripts.ChannelRoot,
            channelDirectory,
            AgentScripts.TempPath(runId),
            socketPath,
            readyPath,
            pidPath,
            logPath,
            [
                nodePath,
                "--experimental-strip-types",
                $"{repo}/{AgentRelativePath}",
                "--socket",
                socketPath,
                "--run",
                runId,
                "--repo",
                repo,
                "--ready",
                readyPath,
            ]);
        agentLaunching();
        ExecuteLaunch(driver, repo, runId, launchScript, launchResolved);
        // The agent is registered: from here a missing pid record means a stop removed it.
        launchResolved();
        WaitForChannel(driver, repo, socketPath, readyPath, logPath, logLines);
        VerifyChannelProof(driver, repo, environment);
    }

    private static string ValidateGuestUserAndNode(IVmDriver driver, string repo)
    {
        ProcessResult userId = driver.Execute(new ExecCommand(
            ["id", "-u"],
            repo,
            TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
            ReadOnlyProbe: true));
        if (!userId.Succeeded || userId.StdOut.Trim().Length == 0 || userId.StdOut.Trim() == "0")
        {
            throw new DriverUnavailableException("the guest test user must be non-root");
        }

        ProcessResult node = driver.Execute(new ExecCommand(
            ["sh", "-c", "command -v node"],
            repo,
            TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
            ReadOnlyProbe: true));
        var nodePath = node.StdOut.Trim();
        if (!node.Succeeded || !nodePath.StartsWith('/', StringComparison.Ordinal))
        {
            throw new DriverUnavailableException("the guest does not provide a node executable");
        }

        ProcessResult nodeVersion = driver.Execute(new ExecCommand(
            [nodePath, "--version"],
            repo,
            TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
            ReadOnlyProbe: true));
        if (!nodeVersion.Succeeded || !ProvisionCatalog.NodeSatisfies(nodeVersion.StdOut))
        {
            throw new DriverUnavailableException(
                $"guest node {nodeVersion.StdOut.Trim()} is older than required {ProvisionCatalog.RequiredNodeVersion}; run provision");
        }

        return nodePath;
    }

    private void ExecuteLaunch(
        IVmDriver driver,
        string repo,
        string runId,
        string launchScript,
        Action launchResolved)
    {
        ProcessResult launch = driver.Execute(new ExecCommand(["sh", "-c", launchScript], repo, AsRoot: true));
        for (var attempt = 1;
            attempt < MaxLaunchAttempts && IsTransientLaunchFailure(launch) && NoAgentAlive(driver, runId);
            attempt++)
        {
            launch = driver.Execute(new ExecCommand(["sh", "-c", launchScript], repo, AsRoot: true));
        }

        if (!launch.Succeeded)
        {
            if (!launch.TimedOut && launch.StdErr.Contains(AgentScripts.RegistrationFailedMessage, StringComparison.Ordinal))
            {
                launchResolved();
            }

            throw new DriverUnavailableException($"cannot start the guest isolation channel: exit {launch.ExitCode}");
        }
    }

    private void WaitForChannel(
        IVmDriver driver,
        string repo,
        string socketPath,
        string readyPath,
        string logPath,
        List<string> logLines)
    {
        var ready = false;
        for (var attempt = 0; attempt < channelAttempts; attempt++)
        {
            ProcessResult probe = driver.Execute(new ExecCommand(
                ["sh", "-c", $"test -S {ShellQuote.Quote(socketPath)} && test -f {ShellQuote.Quote(readyPath)}"],
                repo));
            if (probe.Succeeded)
            {
                ready = true;
                break;
            }

            waiter.Sleep(TimeSpan.FromSeconds(1));
        }

        if (!ready)
        {
            throw new DriverUnavailableException(
                "the guest isolation channel did not become ready; agent output: "
                + DescribeAgentLog(driver, repo, logPath, logLines));
        }
    }

    private static void VerifyChannelProof(
        IVmDriver driver,
        string repo,
        IReadOnlyDictionary<string, string> environment)
    {
        ProcessResult proof = driver.Execute(new ExecCommand(
            [
                "dotnet",
                "run",
                "--project",
                "src/OcFleet.VmRunner/OcFleet.VmRunner.csproj",
                "-c",
                "Release",
                "--",
                "guard",
                "--surface",
                "vm-run",
            ],
            repo,
            environment));
        if (!proof.Succeeded)
        {
            throw new DriverUnavailableException(
                $"the guest isolation channel proof failed: {proof.StdErr.Trim()}");
        }
    }

    /// <summary>
    /// Probes root access, retrying a timeout or a transient Tart guest-exec failure so a
    /// transient guest-exec error is never reported as lost privilege. A definite result is
    /// returned at once.
    /// </summary>
    private ProcessResult ProbeRoot(IVmDriver driver, string repo, out int attempts)
    {
        var attempt = 1;
        while (true)
        {
            ProcessResult result = driver.Execute(new ExecCommand(
                ["id", "-u"],
                repo,
                AsRoot: true,
                TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
                ReadOnlyProbe: true));
            if (result.Succeeded
                || !(result.TimedOut || result.ExitCode == 255 || TartDriver.IsTransientFailure(result))
                || attempt == MaxRootProbeAttempts)
            {
                attempts = attempt;
                return result;
            }

            attempt++;
            waiter.Sleep(TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>
    /// Reads the tail of the agent log before teardown removes it. The redacted tail goes into the
    /// run evidence in full (capped at <see cref="AgentScripts.LogTailBytes"/>) and a shorter,
    /// single-line form is returned for the error text. An absent, empty, or unreadable log is
    /// reported as "no agent output".
    /// </summary>
    private static string DescribeAgentLog(IVmDriver driver, string repo, string logPath, List<string> logLines)
    {
        const string NoOutput = "no agent output";
        ProcessResult result = driver.Execute(new ExecCommand(
            ["sh", "-c", AgentScripts.ReadLogTail(logPath)],
            repo,
            AsRoot: true,
            TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
            ReadOnlyProbe: true));
        var tail = result.Succeeded ? SecretRedactor.Redact(result.StdOut.Trim()) : string.Empty;
        if (tail.Length == 0)
        {
            logLines.Add($"agent_log={NoOutput}");
            return NoOutput;
        }

        logLines.Add("agent_log_begin");
        logLines.Add(tail);
        logLines.Add("agent_log_end");
        var singleLine = string.Join(" | ", tail.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return singleLine.Length <= ErrorTailCharacters ? singleLine : "..." + singleLine[^ErrorTailCharacters..];
    }

    private static string StderrTail(ProcessResult result)
    {
        var tail = SingleLineTail(result.StdErr);
        return tail.Length == 0 ? string.Empty : ": " + tail;
    }

    private static string SingleLineTail(string text)
    {
        var redacted = SecretRedactor.Redact(text.Trim());
        if (redacted.Length == 0)
        {
            return string.Empty;
        }

        var singleLine = string.Join(" | ", redacted.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return singleLine.Length <= ErrorTailCharacters ? singleLine : "..." + singleLine[^ErrorTailCharacters..];
    }

    private string? RunSuites(
        IVmDriver driver,
        VmRunRequest request,
        string repo,
        IReadOnlyDictionary<string, string> environment,
        string commandsDirectory,
        List<string> logLines,
        SuiteExecutionState suiteState)
    {
        var steps = new List<(string Label, string RelativeDirectory, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? ExtraEnvironment)>();
        AddSuiteSteps(request, steps);
        var installedPanel = request.Suite == "installed-panel";
        var index = 0;
        foreach ((string Label, string RelativeDirectory, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? ExtraEnvironment) step in steps)
        {
            index++;
            var failure = RunSuiteStep(
                driver,
                repo,
                environment,
                commandsDirectory,
                step,
                index,
                logLines,
                installedPanel,
                suiteState);
            if (failure is not null)
            {
                return failure;
            }
        }

        return null;
    }

    private void AddSuiteSteps(
        VmRunRequest request,
        List<(string Label, string RelativeDirectory, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? ExtraEnvironment)> steps)
    {
        if (!request.SkipSetup && request.Suite is not ("board" or "installed-panel"))
        {
            steps.Add((InstallDependenciesLabel, "plugin", ["npm", "ci"], null));
        }

        if (request.UpdateBaselines)
        {
            steps.Add((
                "reviewed visual baseline update",
                "plugin",
                ["npm", "run", "test:visual:update", "--", "--review-note", request.ReviewNote.Trim()],
                null));
        }
        else
        {
            steps.AddRange(Suites(request.Suite));
        }
    }

    private static string? RunSuiteStep(
        IVmDriver driver,
        string repo,
        IReadOnlyDictionary<string, string> environment,
        string commandsDirectory,
        (string Label, string RelativeDirectory, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? ExtraEnvironment) step,
        int index,
        List<string> logLines,
        bool installedPanel,
        SuiteExecutionState suiteState)
    {
        var stepEnvironment = new Dictionary<string, string>(environment, StringComparer.Ordinal);
        if (step.ExtraEnvironment is not null)
        {
            foreach (KeyValuePair<string, string> pair in step.ExtraEnvironment)
            {
                stepEnvironment[pair.Key] = pair.Value;
            }
        }

        var workingDirectory = step.RelativeDirectory == "."
            ? repo
            : $"{repo}/{step.RelativeDirectory}";
        if (installedPanel)
        {
            suiteState.Dispatched = true;
        }

        // Only dependency installation is idempotent enough to retry on a transient
        // guest-exec failure; suite commands can have side effects and stay fail-closed.
        ProcessResult result = driver.Execute(new ExecCommand(
            step.Arguments,
            workingDirectory,
            stepEnvironment,
            RetryTransient: step.Label == InstallDependenciesLabel));
        if (installedPanel)
        {
            suiteState.TeardownVerified = HasVerifiedTeardownReceipt(result);
        }

        WriteCommandEvidence(commandsDirectory, index, step.Label, result);
        logLines.Add($"command={step.Label} exit={result.ExitCode} timed_out={result.TimedOut}");
        if (result.ExitCode != 0 || result.TimedOut)
        {
            return $"command '{step.Label}' failed with exit {result.ExitCode}"
                + (result.TimedOut ? " (timed out)" : string.Empty)
                + StderrTail(result);
        }

        return null;
    }

    internal static bool HasVerifiedTeardownReceipt(ProcessResult result)
    {
        if (result.TimedOut)
        {
            return false;
        }

        var receipts = result.StdOut.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Contains("installed-panel:", StringComparison.Ordinal)
                && line.Contains("teardown", StringComparison.OrdinalIgnoreCase))
            .ToList();
        return receipts.Count == 1
            && string.Equals(receipts[0], InstalledPanelCheck.TeardownReceipt, StringComparison.Ordinal);
    }

    private sealed class SuiteExecutionState
    {
        public bool Dispatched { get; set; }

        public bool TeardownVerified { get; set; }
    }

    private IReadOnlyList<(string Label, string RelativeDirectory, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? ExtraEnvironment)> Suites(
        string suite)
    {
        return suite switch
        {
            "e2e" => [("e2e", "plugin", ["npm", "run", "test:e2e"], null)],
            "visual" => [("visual", "plugin", ["npm", "run", "test:visual"], null)],
            "coverage" => [("coverage", "plugin", ["npm", "run", "test:coverage"], null)],
            "all" => [
                ("e2e", "plugin", ["npm", "run", "test:e2e"], null),
                ("coverage", "plugin", ["npm", "run", "test:coverage"], null),
            ],
            "board" => [
                ("launch-check", ".", ["bash", "apps/board-prototype/scripts/launch-check.sh", "--evidence-dir", "artifacts/board-prototype/evidence"], null),
                ("measure", ".", ["bash", "apps/board-prototype/scripts/measure.sh", "artifacts/board-prototype/measurements.json"], new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["BOARD_PROTOTYPE_ARTIFACTS"] = "artifacts/board-prototype/publish",
                }),
                ("package-smoke", ".", ["bash", "apps/board-prototype/scripts/package.sh", "--rids", "host", "--smoke", "--output-dir", "artifacts/board-prototype/package"], null),
            ],
            "installed-panel" => [
                ("installed-panel", ".", ["dotnet", "run", "--project", "src/OcFleet.VmRunner/OcFleet.VmRunner.csproj", "-c", "Release", "--", "installed-panel", "run", "--evidence-dir", "artifacts/installed-panel"], new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["OC_FLEET_BUILD_STAMP"] = installedPanelBuildStamp,
                }),
            ],
            _ => throw new PolicyDeniedException($"unsupported VM suite '{suite}'"),
        };
    }

    private static Dictionary<string, string> GuestEnvironment(string runId) =>
        new(StringComparer.Ordinal)
        {
            ["OC_FLEET_UI_ISOLATION"] = "vm",
            ["OC_FLEET_E2E_KEEP_ARTIFACTS"] = "1",
            ["OC_FLEET_UI_ISOLATION_CHANNEL"] = AgentScripts.SocketPath(runId),
            ["OC_FLEET_UI_ISOLATION_RUN"] = runId,
            ["TMPDIR"] = AgentScripts.TempPath(runId),
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
            ["UseSharedCompilation"] = "false",
        };

    private static void CollectArtifacts(
        IVmDriver driver,
        string repo,
        string runDirectory,
        string suite,
        List<string> logLines)
    {
        IEnumerable<string> paths = suite switch
        {
            "board" => PluginArtifacts.Concat(BoardArtifacts),
            "installed-panel" => PluginArtifacts.Concat(InstalledPanelArtifacts),
            _ => PluginArtifacts,
        };
        foreach (var relative in paths)
        {
            var guestPath = $"{repo}/{relative}";
            var existed = GuestPathExists(driver, guestPath);
            if (!existed)
            {
                continue;
            }

            var hostPath = Path.Combine(runDirectory, relative);
            driver.CopyOut(guestPath, hostPath, runDirectory);
            logLines.Add($"artifact={relative}");
        }
    }

    /// <summary>
    /// Probes whether a guest artifact path exists, retrying a bounded number of times for a
    /// transient hypervisor probe failure. The probe is read-only, so a retry cannot duplicate
    /// work; a persistent failure is still returned to the caller.
    /// </summary>
    private static bool GuestPathExists(IVmDriver driver, string guestPath)
    {
        var attempt = 1;
        while (true)
        {
            try
            {
                return driver.PathExists(guestPath);
            }
            catch (CommandPolicyException) when (attempt < MaxPathProbeAttempts)
            {
                attempt++;
            }
        }
    }

    private static void WriteCommandEvidence(string commandsDirectory, int index, string label, ProcessResult result)
    {
        var slug = EvidenceSlugSeparator().Replace(label.ToLowerInvariant(), "-").Trim('-');
        var prefix = Path.Combine(commandsDirectory, $"{index.ToString("D2", CultureInfo.InvariantCulture)}-{slug}");
        File.WriteAllBytes(prefix + ".stdout.txt", result.StandardOutput);
        File.WriteAllText(prefix + ".stderr.txt", SecretRedactor.Redact(result.StdErr), new UTF8Encoding(false));
    }

    private static void WriteEvidence(List<string> logLines, string runDirectory)
    {
        File.WriteAllText(
            Path.Combine(runDirectory, "run.log"),
            string.Join('\n', logLines) + "\n",
            new UTF8Encoding(false));
    }
}
