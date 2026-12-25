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
        var result = process.Run(new ProcessRequest(
            "git",
            ["worktree", "list", "--porcelain"],
            startDirectory,
            ProcessTimeouts.ProbeMilliseconds));
        if (!result.Succeeded)
        {
            throw new PolicyDeniedException("cannot determine the main project root for the VM policy");
        }

        foreach (var line in result.StdOut.Split('\n'))
        {
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                var root = line["worktree ".Length..].Trim();
                if (root.Length > 0)
                {
                    return Path.GetFullPath(root);
                }
            }
        }

        throw new PolicyDeniedException("cannot determine the main project root for the VM policy");
    }
}

internal sealed class VmRunnerService(
    PolicyGuard policyGuard,
    Func<VmPolicy, string, IAuditLog, IVmDriver> driverFactory,
    Func<string, IAuditLog> auditFactory,
    IRunLock runLock,
    IRunIdSource runIds,
    IWaiter waiter,
    TextWriter output,
    TextWriter error,
    int readyAttempts = 300,
    int channelAttempts = 60)
{
    private const string ChannelDirectory = "/var/run/oc-fleet-ui-isolation";
    private const string ChannelSocket = ChannelDirectory + "/attest.sock";
    private const int ErrorTailCharacters = 600;
    private const string InstallDependenciesLabel = "install dependencies";
    private const int MaxLaunchAttempts = 3;
    private const int MaxRootProbeAttempts = 3;

    private static readonly string[] TransientLaunchMessages =
    [
        "PrlJob_GetResult: Invalid argument",
        "PrlJob_GetRetCode: Invalid argument",
    ];
    private const string ChannelReady = ChannelDirectory + "/ready";
    private const string AgentRelativePath = "plugin/test/e2e/harness/isolation-agent.ts";
    private const string BaselinesRelativePath = "plugin/test/e2e/visual/baselines";
    private const string DefaultGuestRoot = "/tmp/oc-fleet-ui";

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

    public int Check(string root)
    {
        var policy = policyGuard.Require(root);
        var driver = Prepare(root, policy);
        driver.Check();
        driver.VerifyIsolation();
        output.WriteLine("VM policy is valid; the selected allowlisted VM is available and isolated.");
        return 0;
    }

    public int Exec(VmExecRequest request)
    {
        var policy = policyGuard.Require(request.Root);
        var driver = Prepare(request.Root, policy);
        driver.Check();
        driver.VerifyIsolation();
        // Arbitrary exec is not proven idempotent and stays fail-closed with no transient retry.
        var result = driver.Execute(new ExecCommand(
            request.Arguments,
            request.WorkingDirectory,
            Environment: null,
            request.AsRoot));
        output.Write(result.StdOut);
        error.Write(result.StdErr);
        return result.ExitCode;
    }

    /// <summary>
    /// Clears the unsafe in-use record left by a run that could not verify its guest agent
    /// stopped, but only when the guest is proven to hold no live agent. The check is read-only;
    /// the single mutation is clearing the record through the lease, after the verdict is
    /// written to the audit log. Any failure, live agent, unverifiable probe, or driver error
    /// keeps the record. Runs under the run lock, so it cannot race a live run.
    /// </summary>
    public int Recover(string root)
    {
        var policy = policyGuard.Require(root);
        using var lease = runLock.Recover(policy.SelectedId);
        var reason = lease.AgentInUseReason;
        if (reason is null)
        {
            output.WriteLine("ui-vm: no unsafe in-use record exists for the selected VM; nothing to recover");
            return 0;
        }

        if (reason.Length == 0 || !Regex.IsMatch(reason, "^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant))
        {
            return KeepRecord("the in-use record does not name a valid run");
        }

        var runId = runIds.Next();
        var audit = auditFactory(Path.Combine(root, ".fleet", "vm-audit", runId + ".jsonl"));
        var driver = driverFactory(policy, runId, audit);
        driver.Check();
        driver.VerifyIsolation();
        var state = driver.QueryState();
        string verdict;
        switch (state)
        {
            case VmPowerState.Stopped:
                verdict = $"verified: the VM is stopped, so no agent for run {reason} can be alive";
                break;
            case VmPowerState.Running:
                var result = driver.Execute(new ExecCommand(
                    ["sh", "-c", AgentScripts.Verify(AgentScripts.PidPath(ChannelDirectory, reason), reason)],
                    "/",
                    AsRoot: true,
                    TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
                    AuditAction: RecoveryActions.AgentVerify,
                    ReadOnlyProbe: true));
                if (!result.Succeeded)
                {
                    var detail = result.TimedOut ? "the check timed out" : result.StdErr.Trim();
                    return KeepRecord($"the guest check did not prove that no agent is alive (exit {result.ExitCode}): {detail}");
                }

                verdict = $"verified: no agent for run {reason} is alive";
                break;
            default:
                return KeepRecord($"the VM power state is {state}, so the guest cannot be verified");
        }

        audit.Append(new AuditRecord(
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            runId,
            policy.Selected,
            "recovery",
            RecoveryActions.AgentVerify,
            $"clear in-use record for run {reason}",
            0,
            null,
            verdict,
            null));
        lease.ClearAgentInUse();
        output.WriteLine($"ui-vm: {verdict}; the in-use record was cleared");
        return 0;
    }

    private int KeepRecord(string problem)
    {
        error.WriteLine($"ui-vm: {problem}; the marker is kept");
        return 1;
    }

    public int Provision(VmProvisionRequest request)
    {
        var policy = policyGuard.Require(request.Root);
        var runId = runIds.Next();
        var audit = auditFactory(Path.Combine(request.Root, ".fleet", "vm-audit", runId + ".jsonl"));
        var driver = driverFactory(policy, runId, audit);
        driver.Check();
        driver.VerifyIsolation();
        return new GuestProvisioner(driver, audit, policy.Selected, runId, output, error).Run(request.Apply);
    }

    public int Run(VmRunRequest request)
    {
        var policy = policyGuard.Require(request.Root);
        using var lease = runLock.Acquire(policy.SelectedId);
        var runId = runIds.Next();
        var runDirectory = Path.Combine(request.ArtifactsRoot, runId);
        if (Directory.Exists(runDirectory))
        {
            throw new EvidenceException($"evidence directory already exists: {runDirectory}");
        }

        var primaryAudit = auditFactory(Path.Combine(request.Root, ".fleet", "vm-audit", runId + ".jsonl"));
        var recoveryAudit = auditFactory(Path.Combine(runDirectory, "recovery-audit.jsonl"));
        var driver = driverFactory(policy, runId, new RecoveryAuditLog(primaryAudit, recoveryAudit));

        var workspace = Path.GetFullPath(request.Workspace);
        var guestRoot = request.GuestRoot.Length == 0 ? DefaultGuestRoot : request.GuestRoot;
        var repo = $"{guestRoot}/{runId}/repo";
        var guestEnvironment = GuestEnvironment(runId);
        var commandsDirectory = Path.Combine(runDirectory, "commands");
        Directory.CreateDirectory(commandsDirectory);

        string? primaryError = null;
        string? teardownError = null;
        string? collectError = null;
        var verified = false;
        var startDispatched = false;
        var started = false;
        var agentLaunched = false;
        var launchOutcomeKnown = false;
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
                ParallelsDriver.StopCommand(policy.SelectedId),
                null,
                null,
                null,
                null));
            logLines.Add("recovery=reserved");
            var state = driver.QueryState();
            logLines.Add($"vm_state={state}");
            switch (state)
            {
                case VmPowerState.Running:
                    break;
                case VmPowerState.Stopped:
                    Dispatch(driver, driver.Start, logLines, ref startDispatched);
                    break;
                case VmPowerState.Suspended or VmPowerState.Paused:
                    Dispatch(driver, driver.Resume, logLines, ref startDispatched);
                    break;
                default:
                    throw new DriverUnavailableException($"the selected VM is in an unsupported power state: {state}");
            }

            started = true;
            WaitForReady(driver);
            CleanStaleRuns(driver, guestRoot, runId);
            driver.CopyIn(workspace, repo, CopyExcludes);
            StartChannel(
                driver,
                repo,
                runId,
                guestEnvironment,
                () =>
                {
                    lease.MarkAgentInUse(runId);
                    agentLaunched = true;
                },
                () => launchOutcomeKnown = true,
                logLines);
            primaryError = RunSuites(driver, request, repo, guestEnvironment, commandsDirectory, logLines);
            if (primaryError is null && request.UpdateBaselines)
            {
                driver.CopyOut($"{repo}/{BaselinesRelativePath}", Path.Combine(workspace, BaselinesRelativePath), workspace);
                logLines.Add("baselines=updated");
            }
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
            try
            {
                if (verified && started)
                {
                    try
                    {
                        CollectArtifacts(driver, repo, runDirectory, request.Suite, logLines);
                    }
                    catch (VmRunnerException exception)
                    {
                        collectError = exception.Message;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        collectError = exception.Message;
                    }
                }
            }
            finally
            {
                try
                {
                    if (agentLaunched)
                    {
                        // The in-use record stays in place unless the agent exit is verified, so any
                        // failure here (including an unexpected exception) keeps the VM blocked.
                        StopChannelAgent(driver, runId, launchOutcomeKnown);
                        lease.ClearAgentInUse();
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
                finally
                {
                    if (startDispatched && !request.Keep)
                    {
                        logLines.Add("cleanup=stop");
                        try
                        {
                            driver.Stop();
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
                }
            }
        }

        logLines.Add($"primary_error={primaryError ?? "none"}");
        if (teardownError is not null)
        {
            logLines.Add($"teardown_error={teardownError}");
        }

        if (collectError is not null)
        {
            logLines.Add($"collect_error={collectError}");
        }

        var finalError = primaryError ?? teardownError ?? collectError;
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

    /// <summary>
    /// Runs one power command. When it fails before being dispatched, the state is re-read once: a VM
    /// that is now running (for example started by another actor between the first read and the
    /// command) is reused as is. The runner did not start it, so it never stops it afterwards.
    /// Any other state keeps the original failure; no second power command is ever issued.
    /// </summary>
    private static void Dispatch(IVmDriver driver, Action power, List<string> logLines, ref bool dispatched)
    {
        try
        {
            power();
        }
        catch (AuditFailedException exception) when (exception.Dispatched)
        {
            dispatched = true;
            logLines.Add("start_dispatched=true");
            throw;
        }
        catch (VmRunnerException exception) when (exception is not AuditFailedException && IsRunningNow(driver))
        {
            logLines.Add("start_recovered=reused_running_vm");
            return;
        }

        dispatched = true;
        logLines.Add("start_dispatched=true");
    }

    private static bool IsRunningNow(IVmDriver driver)
    {
        try
        {
            return driver.QueryState() == VmPowerState.Running;
        }
        catch (VmRunnerException)
        {
            return false;
        }
    }

    private IVmDriver Prepare(string root, VmPolicy policy, string? runId = null)
    {
        var actualRunId = runId ?? runIds.Next();
        var auditPath = Path.Combine(root, ".fleet", "vm-audit", actualRunId + ".jsonl");
        return driverFactory(policy, actualRunId, auditFactory(auditPath));
    }

    private void WaitForReady(IVmDriver driver)
    {
        ProcessResult? last = null;
        for (var attempt = 0; attempt < readyAttempts; attempt++)
        {
            var result = driver.Execute(new ExecCommand(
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
            var result = driver.ExecuteAsRoot(new ExecCommand(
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
    /// The launch is retried only for the observed transient guest-exec job-result failure (exit 255,
    /// not timed out) and only after a read-only check proves that this run has no agent and no
    /// pid record, so a retry can never start a second agent.
    /// </summary>
    private static bool IsTransientLaunchFailure(ProcessResult launch) =>
        launch.ExitCode == 255
        && !launch.TimedOut
        && TransientLaunchMessages.Any(message => launch.StdErr.Contains(message, StringComparison.Ordinal));

    private bool NoAgentAlive(IVmDriver driver, string runId)
    {
        waiter.Sleep(TimeSpan.FromSeconds(1));
        return driver.Execute(new ExecCommand(
            ["sh", "-c", AgentScripts.Verify(AgentScripts.PidPath(ChannelDirectory, runId), runId)],
            "/",
            AsRoot: true,
            TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
            AuditAction: RecoveryActions.AgentVerify,
            ReadOnlyProbe: true)).Succeeded;
    }

    private static void CleanStaleRuns(IVmDriver driver, string guestRoot, string runId)
    {
        // Removing stale run directories and logs is idempotent and the caller holds the run lock,
        // so the identical root cleanup is retried on a transient guest-exec failure. The current
        // run's files are preserved on every attempt.
        var result = driver.Execute(new ExecCommand(
            ["sh", "-c", AgentScripts.CleanStaleRuns(guestRoot, "/tmp", runId)],
            "/",
            AsRoot: true,
            RetryTransient: true));
        if (!result.Succeeded)
        {
            throw new DriverUnavailableException(
                $"cannot clean stale guest run directories: exit {result.ExitCode.ToString(CultureInfo.InvariantCulture)}: {SecretRedactor.Redact(result.StdErr.Trim())}");
        }
    }

    private static void StopChannelAgent(IVmDriver driver, string runId, bool launchOutcomeKnown)
    {
        var script = AgentScripts.Stop(ChannelSocket, ChannelReady, AgentScripts.PidPath(ChannelDirectory, runId), runId, launchOutcomeKnown);
        // A stop lost to a transient guest-exec failure would leave the agent alive and block every
        // later run, so it is retried; the script probes ownership before each signal.
        var result = driver.Execute(new ExecCommand(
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
        var (rootId, rootAttempts) = ProbeRoot(driver, repo);
        if (rootId.Succeeded && rootId.StdOut.Trim() == "0")
        {
            var userId = driver.Execute(new ExecCommand(
                ["id", "-u"],
                repo,
                TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
                ReadOnlyProbe: true));
            if (!userId.Succeeded || userId.StdOut.Trim().Length == 0 || userId.StdOut.Trim() == "0")
            {
                throw new DriverUnavailableException("the guest test user must be non-root");
            }

            var node = driver.Execute(new ExecCommand(
                ["sh", "-c", "command -v node"],
                repo,
                TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
                ReadOnlyProbe: true));
            var nodePath = node.StdOut.Trim();
            if (!node.Succeeded || !nodePath.StartsWith('/', StringComparison.Ordinal))
            {
                throw new DriverUnavailableException("the guest does not provide a node executable");
            }

            var nodeVersion = driver.Execute(new ExecCommand(
                [nodePath, "--version"],
                repo,
                TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
                ReadOnlyProbe: true));
            if (!nodeVersion.Succeeded || !ProvisionCatalog.NodeSatisfies(nodeVersion.StdOut))
            {
                throw new DriverUnavailableException(
                    $"guest node {nodeVersion.StdOut.Trim()} is older than required {ProvisionCatalog.RequiredNodeVersion}; run provision");
            }

            var logPath = $"/tmp/oc-fleet-ui-attest-{runId}.log";
            var launchScript = AgentScripts.Launch(
                ChannelDirectory,
                ChannelSocket,
                ChannelReady,
                AgentScripts.PidPath(ChannelDirectory, runId),
                logPath,
                [
                    nodePath,
                    "--experimental-strip-types",
                    $"{repo}/{AgentRelativePath}",
                    "--socket",
                    ChannelSocket,
                    "--run",
                    runId,
                    "--repo",
                    repo,
                    "--ready",
                    ChannelReady,
                ]);
            agentLaunching();
            var launch = driver.Execute(new ExecCommand(["sh", "-c", launchScript], repo, AsRoot: true));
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

            // The agent is registered: from here a missing pid record means a stop removed it.
            launchResolved();

            var ready = false;
            for (var attempt = 0; attempt < channelAttempts; attempt++)
            {
                var probe = driver.Execute(new ExecCommand(
                    ["sh", "-c", $"test -S {ShellQuote.Quote(ChannelSocket)} && test -f {ShellQuote.Quote(ChannelReady)}"],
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

            var proof = driver.Execute(new ExecCommand(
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

            return;
        }

        if (rootId.Succeeded)
        {
            throw new DriverUnavailableException("the guest runner requires root access for the isolation channel");
        }

        throw new DriverUnavailableException(
            "cannot verify guest root access"
            + (rootAttempts > 1 ? $" after {rootAttempts.ToString(CultureInfo.InvariantCulture)} attempts" : string.Empty)
            + $": exit {rootId.ExitCode.ToString(CultureInfo.InvariantCulture)}: {SecretRedactor.Redact(rootId.StdErr.Trim())}");
    }

    /// <summary>
    /// Probes root access, retrying only a transport failure (exit 255 or a timeout) so a transient
    /// guest-exec error is never reported as lost privilege. A definite result is returned at once.
    /// </summary>
    private (ProcessResult Result, int Attempts) ProbeRoot(IVmDriver driver, string repo)
    {
        var attempt = 1;
        while (true)
        {
            var result = driver.Execute(new ExecCommand(
                ["id", "-u"],
                repo,
                AsRoot: true,
                TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
                ReadOnlyProbe: true));
            if (result.Succeeded || !(result.TimedOut || result.ExitCode == 255) || attempt == MaxRootProbeAttempts)
            {
                return (result, attempt);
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
        var result = driver.Execute(new ExecCommand(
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

    private static string? RunSuites(
        IVmDriver driver,
        VmRunRequest request,
        string repo,
        IReadOnlyDictionary<string, string> environment,
        string commandsDirectory,
        List<string> logLines)
    {
        var steps = new List<(string Label, string RelativeDirectory, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? ExtraEnvironment)>();
        if (!request.SkipSetup && request.Suite != "board")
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
            foreach (var suite in Suites(request.Suite))
            {
                steps.Add(suite);
            }
        }

        var index = 0;
        foreach (var step in steps)
        {
            index++;
            var stepEnvironment = new Dictionary<string, string>(environment, StringComparer.Ordinal);
            if (step.ExtraEnvironment is not null)
            {
                foreach (var pair in step.ExtraEnvironment)
                {
                    stepEnvironment[pair.Key] = pair.Value;
                }
            }

            var workingDirectory = step.RelativeDirectory == "."
                ? repo
                : $"{repo}/{step.RelativeDirectory}";
            // Only dependency installation is idempotent enough to retry on a transient
            // guest-exec failure; suite commands can have side effects and stay fail-closed.
            var result = driver.Execute(new ExecCommand(
                step.Arguments,
                workingDirectory,
                stepEnvironment,
                RetryTransient: step.Label == InstallDependenciesLabel));
            WriteCommandEvidence(commandsDirectory, index, step.Label, result);
            logLines.Add($"command={step.Label} exit={result.ExitCode} timed_out={result.TimedOut}");
            if (result.ExitCode != 0 || result.TimedOut)
            {
                return $"command '{step.Label}' failed with exit {result.ExitCode}"
                    + (result.TimedOut ? " (timed out)" : string.Empty)
                    + StderrTail(result);
            }
        }

        return null;
    }

    private static IReadOnlyList<(string Label, string RelativeDirectory, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? ExtraEnvironment)> Suites(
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
            _ => throw new PolicyDeniedException($"unsupported VM suite '{suite}'"),
        };
    }

    private static Dictionary<string, string> GuestEnvironment(string runId) =>
        new(StringComparer.Ordinal)
        {
            ["OC_FLEET_UI_ISOLATION"] = "vm",
            ["OC_FLEET_E2E_KEEP_ARTIFACTS"] = "1",
            ["OC_FLEET_UI_ISOLATION_CHANNEL"] = ChannelSocket,
            ["OC_FLEET_UI_ISOLATION_RUN"] = runId,
        };

    private static void CollectArtifacts(
        IVmDriver driver,
        string repo,
        string runDirectory,
        string suite,
        List<string> logLines)
    {
        var paths = suite == "board"
            ? PluginArtifacts.Concat(BoardArtifacts)
            : PluginArtifacts;
        foreach (var relative in paths)
        {
            var guestPath = $"{repo}/{relative}";
            var existed = driver.PathExists(guestPath);
            if (!existed)
            {
                continue;
            }

            var hostPath = Path.Combine(runDirectory, relative);
            driver.CopyOut(guestPath, hostPath, runDirectory);
            logLines.Add($"artifact={relative}");
        }
    }

    private static void WriteCommandEvidence(string commandsDirectory, int index, string label, ProcessResult result)
    {
        var slug = Regex.Replace(label.ToLowerInvariant(), "[^a-z0-9]+", "-", RegexOptions.CultureInvariant).Trim('-');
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
