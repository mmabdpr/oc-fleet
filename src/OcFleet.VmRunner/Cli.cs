using System.Collections;
using System.Globalization;
using OcFleet.Core;

namespace OcFleet.VmRunner;

internal sealed class UsageException(string message) : VmRunnerException("usage", message);

internal sealed class CliApplication(
    IProcessPort process,
    IClock clock,
    IRunIdSource runIds,
    IVmPolicyStore policyStore,
    IWaiter waiter,
    IRunLock runLock,
    GuestGuard guestGuard,
    Func<VmPolicy, IVmDriver>? driverFactory,
    TextWriter output,
    TextWriter error,
    IVmBatchSource? batchSource = null,
    IBoardProbe? boardProbe = null,
    IBoardInstallFileSystem? installFileSystem = null,
    Func<BoardAppOptions, int>? boardAppRunner = null)
{
    private static readonly string[] ForbiddenOptions =
    [
        "--driver",
        "--base",
        "--vm",
        "--target",
        "--clone",
        "--provision",
        "--delete",
        "--qemu",
        "--host-ui",
        "--ssh",
        "--vm-user",
        "--from",
        "--graphics",
    ];

    private const string UsageText =
        "usage: oc-fleet-vm <command> [options]\n"
        + "commands: check, run, recover, exec, provision, guard, coverage, trx-count, board, installed-panel, receipt\n"
        + "run: [--workspace DIR] [--suite NAME] [--artifacts DIR] [--guest-root DIR] [--review-note TEXT] [--keep] [--update-baselines] [--skip-setup] [--dry-run] [--commit SHA] [--task ID]\n"
        + "provision: [--plan|--dry-run] (read-only probes against the running selected clone)\n"
        + "receipt: verify DIR --pin FILE (offline check of a published run receipt)\n"
        + "help: --help, -h, help";

    public int Run(
        string[] args,
        IReadOnlyDictionary<string, string?> environment,
        string currentDirectory)
    {
        try
        {
            if (args.Length == 1 && args[0] is "--help" or "-h" or "help")
            {
                output.WriteLine(UsageText);
                return 0;
            }

            RejectForbiddenOptions(args);
            if (args.Length == 0)
            {
                throw new UsageException("expected a command: check, run, recover, exec, provision, guard, coverage, trx-count, board, installed-panel, or receipt");
            }

            return Dispatch(args, environment, currentDirectory);
        }
        catch (VmRunnerException exception)
        {
            error.WriteLine($"oc-fleet-vm: {exception.Message}");
            return exception.Code is "usage" or "policy_denied" or "command_denied" ? 2 : 1;
        }
        catch (FleetException exception)
        {
            error.WriteLine($"oc-fleet-vm: {exception.Code}: {exception.Message}");
            return 1;
        }
    }

    private int Dispatch(
        string[] args,
        IReadOnlyDictionary<string, string?> environment,
        string currentDirectory)
    {
        return args[0] switch
        {
            "check" => RunCheck(args.Skip(1).ToArray(), environment, currentDirectory),
            "run" => RunVm(args.Skip(1).ToArray(), environment, currentDirectory),
            "recover" => RunRecover(args.Skip(1).ToArray(), environment, currentDirectory),
            "exec" => RunExec(args.Skip(1).ToArray(), environment, currentDirectory),
            "provision" => RunProvision(args.Skip(1).ToArray(), environment, currentDirectory),
            "guard" => RunGuard(args.Skip(1).ToArray(), environment, currentDirectory),
            "coverage" => RunCoverage(args.Skip(1).ToArray()),
            "trx-count" => RunTrxCount(args.Skip(1).ToArray()),
            "board" => RunBoard(args.Skip(1).ToArray(), environment, currentDirectory),
            "installed-panel" => RunInstalledPanel(args.Skip(1).ToArray(), environment, currentDirectory),
            "receipt" => RunReceipt(args.Skip(1).ToArray(), currentDirectory),
            _ => throw new UsageException($"unknown command '{args[0]}'"),
        };
    }

    private int RunCheck(string[] args, IReadOnlyDictionary<string, string?> environment, string currentDirectory)
    {
        if (args.Length > 0)
        {
            throw new UsageException($"unknown check option '{args[0]}'");
        }

        return VmService(environment, currentDirectory).Check(ResolveRoot(currentDirectory));
    }

    private int RunRecover(string[] args, IReadOnlyDictionary<string, string?> environment, string currentDirectory)
    {
        if (args.Length > 0)
        {
            throw new UsageException($"unknown recover option '{args[0]}'");
        }

        return VmService(environment, currentDirectory).Recover(ResolveRoot(currentDirectory));
    }

    private int RunVm(string[] args, IReadOnlyDictionary<string, string?> environment, string currentDirectory)
    {
        RunVmOptions options = ParseRunVmOptions(args, currentDirectory);
        ValidateBaselineUpdate(options);
        var root = ResolveRoot(currentDirectory);
        var fullWorkspace = Path.GetFullPath(options.Workspace);
        VmReceiptCapture? receipts = ReceiptCaptureFor(environment, root, fullWorkspace, options);
        if (options.DryRun)
        {
            VmPolicy policy = new PolicyGuard(policyStore).Require(root);
            output.WriteLine($"policy ok: selected clone '{policy.Selected}' clones reserved base '{policy.SelectedId}'; dry run, nothing booted");
            return 0;
        }

        var buildStamp = options.Suite == "installed-panel" ? ResolveBuildStamp(fullWorkspace, options.Commit) : string.Empty;
        var request = new VmRunRequest(
            root,
            fullWorkspace,
            options.Suite,
            Path.GetFullPath(options.Artifacts ?? Path.Combine(fullWorkspace, "artifacts", "ui-vm")),
            options.GuestRoot,
            options.Keep,
            options.UpdateBaselines,
            options.ReviewNote,
            options.SkipSetup,
            options.Commit);
        return VmService(environment, currentDirectory, buildStamp, receipts).Run(request);
    }

    private VmReceiptCapture? ReceiptCaptureFor(
        IReadOnlyDictionary<string, string?> environment,
        string root,
        string workspace,
        RunVmOptions options)
    {
        var keyPath = environment.GetValueOrDefault(ReceiptSigner.KeyVariable);
        if (string.IsNullOrEmpty(keyPath))
        {
            return null;
        }

        if (batchSource is null)
        {
            throw new ReceiptException(
                "vm_receipt_unavailable",
                $"{ReceiptSigner.KeyVariable} is set but this build has no artifact batch source to sign; unset it");
        }

        if (options.Commit is null)
        {
            throw new GitStagingException("vm_git_commit", "a run receipt needs a pinned commit; pass --commit SHA");
        }

        if (options.TaskId is null || !VmReceiptContract.IsTaskId(options.TaskId))
        {
            throw new ReceiptException(
                "vm_receipt_task",
                "a run receipt needs its task; pass --task ID, 'T-' followed by at least four digits");
        }

        var signer = ReceiptSigner.Load(keyPath, [root, workspace]);
        var publisher = new AtomicRunRecordPublisher(signer, new FileReceiptStore(), clock);
        return new VmReceiptCapture(batchSource, publisher, options.TaskId, options.Commit);
    }

    private int RunReceipt(string[] args, string currentDirectory)
    {
        if (args is not ["verify", var directory, "--pin", var pin]
            || string.IsNullOrWhiteSpace(directory)
            || string.IsNullOrWhiteSpace(pin))
        {
            throw new UsageException("usage: receipt verify DIR --pin FILE");
        }

        VmReceipt receipt = ReceiptVerification.Verify(directory, pin, currentDirectory);
        output.WriteLine(
            $"receipt ok: run {receipt.RunId} task {receipt.TaskId} head {receipt.HeadSha} "
            + $"suite {receipt.Suite} vm {receipt.Vm}, {receipt.Files.Count} file(s)");
        return 0;
    }

    private string ResolveBuildStamp(string root, string? commit)
    {
        ProcessResult result = process.Run(new ProcessRequest(
            "git",
            ["rev-parse", "--short", "HEAD"],
            root,
            ProcessTimeouts.ProbeMilliseconds,
            ScrubGitEnvironment: commit is not null));
        if (!result.Succeeded)
        {
            throw new PolicyDeniedException("cannot determine the short commit stamp for the installed-panel suite");
        }

        var stamp = result.StdOut.Trim();
        if (stamp.Length == 0)
        {
            throw new PolicyDeniedException("cannot determine the short commit stamp for the installed-panel suite");
        }

        return stamp;
    }

    private static RunVmOptions ParseRunVmOptions(string[] args, string currentDirectory)
    {
        var options = new RunVmOptions { Workspace = currentDirectory };
        for (var index = 0; index < args.Length; index++)
        {
            var flag = args[index];
            if (flag == "--workspace")
            {
                options.Workspace = TakeValue(args, ref index, flag);
                continue;
            }

            if (TryApplyRunVmValueOption(args, ref index, flag, options)
                || TryApplyRunVmBooleanOption(flag, options))
            {
                continue;
            }

            throw new UsageException($"unknown run option '{flag}'");
        }

        return options;
    }

    private static bool TryApplyRunVmValueOption(
        string[] args,
        ref int index,
        string flag,
        RunVmOptions options)
    {
        if (flag == "--suite")
        {
            options.Suite = TakeValue(args, ref index, flag);
            if (options.Suite is not ("e2e" or "visual" or "coverage" or "all" or "board" or "installed-panel"))
            {
                throw new UsageException($"unsupported suite '{options.Suite}'");
            }

            return true;
        }

        if (flag == "--artifacts")
        {
            options.Artifacts = TakeValue(args, ref index, flag);
            return true;
        }

        if (flag == "--guest-root")
        {
            options.GuestRoot = TakeValue(args, ref index, flag);
            return true;
        }

        if (flag == "--commit")
        {
            options.Commit = TakeValue(args, ref index, flag);
            return true;
        }

        if (flag == "--task")
        {
            options.TaskId = TakeValue(args, ref index, flag);
            return true;
        }

        if (flag == "--review-note")
        {
            options.ReviewNote = TakeValue(args, ref index, flag);
            return true;
        }

        return false;
    }

    private static bool TryApplyRunVmBooleanOption(string flag, RunVmOptions options)
    {
        if (flag == "--keep")
        {
            options.Keep = true;
            return true;
        }

        if (flag == "--update-baselines")
        {
            options.UpdateBaselines = true;
            return true;
        }

        if (flag == "--skip-setup")
        {
            options.SkipSetup = true;
            return true;
        }

        if (flag == "--dry-run")
        {
            options.DryRun = true;
            return true;
        }

        return false;
    }

    private static void ValidateBaselineUpdate(RunVmOptions options)
    {
        if (!options.UpdateBaselines)
        {
            return;
        }

        if (options.Suite is "board" or "installed-panel")
        {
            throw new UsageException($"--update-baselines cannot be combined with --suite {options.Suite}");
        }

        if (options.ReviewNote.Trim().Length < 12)
        {
            throw new UsageException("--update-baselines requires --review-note with at least 12 characters");
        }
    }

    private sealed class RunVmOptions
    {
        public string Workspace { get; set; } = string.Empty;
        public string Suite { get; set; } = "e2e";
        public string? Artifacts { get; set; }
        public string GuestRoot { get; set; } = string.Empty;
        public bool Keep { get; set; }
        public bool UpdateBaselines { get; set; }
        public bool SkipSetup { get; set; }
        public bool DryRun { get; set; }
        public string ReviewNote { get; set; } = string.Empty;
        public string? Commit { get; set; }
        public string? TaskId { get; set; }
    }

    private int RunExec(string[] args, IReadOnlyDictionary<string, string?> environment, string currentDirectory)
    {
        var workingDirectory = string.Empty;
        var asRoot = false;
        var command = new List<string>();
        var collecting = false;
        for (var index = 0; index < args.Length; index++)
        {
            if (collecting)
            {
                command.Add(args[index]);
                continue;
            }

            var flag = args[index];
            if (flag == "--")
            {
                collecting = true;
            }
            else if (flag == "--cwd")
            {
                workingDirectory = TakeValue(args, ref index, flag);
            }
            else if (flag == "--as-root")
            {
                asRoot = true;
            }
            else
            {
                throw new UsageException($"unknown exec option '{flag}'");
            }
        }

        if (command.Count == 0)
        {
            throw new UsageException("exec requires -- <command>");
        }

        return VmService(environment, currentDirectory).Exec(new VmExecRequest(
            ResolveRoot(currentDirectory),
            currentDirectory,
            workingDirectory,
            command,
            asRoot));
    }

    private int RunProvision(string[] args, IReadOnlyDictionary<string, string?> environment, string currentDirectory)
    {
        var unknown = Array.Find(args, flag => flag is not ("--plan" or "--dry-run"));
        if (unknown is not null)
        {
            throw new UsageException($"unknown provision option '{unknown}'");
        }

        return VmService(environment, currentDirectory).Provision(new VmProvisionRequest(ResolveRoot(currentDirectory)));
    }

    private int RunGuard(string[] args, IReadOnlyDictionary<string, string?> environment, string currentDirectory)
    {
        string? surface = null;
        for (var index = 0; index < args.Length; index++)
        {
            var flag = args[index];
            if (flag == "--surface")
            {
                surface = TakeValue(args, ref index, flag);
            }
            else
            {
                throw new UsageException($"unknown guard option '{flag}'");
            }
        }

        if (surface is null)
        {
            throw new UsageException("guard requires --surface <name>");
        }

        GuardResult result = guestGuard.Verify(surface, environment, currentDirectory);
        if (result.StandardOutput is not null)
        {
            output.Write(result.StandardOutput);
        }

        if (result.StandardError is not null)
        {
            error.Write(result.StandardError);
        }

        return result.ExitCode;
    }

    private int RunCoverage(string[] args)
    {
        if (args.Length > 1 || (args.Length == 1 && args[0].StartsWith('-', StringComparison.Ordinal)))
        {
            throw new UsageException("coverage accepts one directory argument");
        }

        return CoverageChecker.Run(args.Length == 0 ? "artifacts/coverage" : args[0], output, error);
    }

    private int RunTrxCount(string[] args)
    {
        if (args.Length != 1 || args[0].StartsWith('-', StringComparison.Ordinal))
        {
            throw new UsageException("trx-count requires one directory argument");
        }

        return TrxCounter.Count(args[0], output, error);
    }

    private int RunInstalledPanel(
        string[] args,
        IReadOnlyDictionary<string, string?> environment,
        string currentDirectory)
    {
        if (args.Length == 0)
        {
            throw new UsageException("installed-panel requires probe or run");
        }

        var subcommand = args[0];
        var rest = args.Skip(1).ToArray();
        var hostGuard = new EnvironmentHostGuard(
            guestGuard,
            () => environment,
            () => currentDirectory);
        var check = new InstalledPanelCheck(currentDirectory, process, hostGuard, waiter, output);
        return subcommand switch
        {
            "probe" => RunInstalledPanelProbe(rest, check),
            "run" => RunInstalledPanelRun(rest, check, environment, currentDirectory),
            _ => throw new UsageException($"unknown installed-panel command '{subcommand}'"),
        };
    }

    private static int RunInstalledPanelProbe(string[] args, InstalledPanelCheck check)
    {
        if (args.Length > 0)
        {
            throw new UsageException($"unknown installed-panel probe option '{args[0]}'");
        }

        return check.Probe();
    }

    private static int RunInstalledPanelRun(
        string[] args,
        InstalledPanelCheck check,
        IReadOnlyDictionary<string, string?> environment,
        string currentDirectory)
    {
        string? evidenceDirectory = null;
        for (var index = 0; index < args.Length; index++)
        {
            var flag = args[index];
            if (flag == "--evidence-dir")
            {
                evidenceDirectory = TakeValue(args, ref index, flag);
            }
            else
            {
                throw new UsageException($"unknown installed-panel run option '{flag}'");
            }
        }

        return check.Run(
            evidenceDirectory ?? Path.Combine(currentDirectory, "artifacts", "installed-panel"),
            RequireBuildStamp(environment));
    }

    private static string RequireBuildStamp(IReadOnlyDictionary<string, string?> environment)
    {
        if (!environment.TryGetValue("OC_FLEET_BUILD_STAMP", out string? stamp)
            || string.IsNullOrWhiteSpace(stamp))
        {
            throw new UsageException("installed-panel requires OC_FLEET_BUILD_STAMP with the short commit stamp");
        }

        return stamp.Trim();
    }

    private int RunBoard(string[] args, IReadOnlyDictionary<string, string?> environment, string currentDirectory)
    {
        if (args.Length == 0)
        {
            throw new UsageException("board requires launch-check, measure, package, or app");
        }

        var subcommand = args[0];
        var rest = args.Skip(1).ToArray();
        var commands = new BoardCommandRunner(process);
        var launcher = new BoardAppLauncher(process, waiter, clock);
        var hostGuard = new EnvironmentHostGuard(
            guestGuard,
            () => environment,
            () => currentDirectory);
        return subcommand switch
        {
            "launch-check" => RunLaunchCheck(rest, currentDirectory, commands, launcher, hostGuard),
            "measure" => RunMeasure(rest, currentDirectory, commands, launcher, hostGuard, environment),
            "package" => RunPackage(rest, currentDirectory, commands, launcher, hostGuard),
            "app" => RunBoardApp(rest, currentDirectory, commands),
            _ => throw new UsageException($"unknown board command '{subcommand}'"),
        };
    }

    private int RunBoardApp(string[] args, string currentDirectory, BoardCommandRunner commands)
    {
        BoardAppOptions options = ParseBoardAppOptions(args);
        if (boardAppRunner is not null)
        {
            return boardAppRunner(options);
        }

        return new BoardAppBundle(
                currentDirectory,
                commands,
                output,
                OperatingSystem.IsMacOS(),
                boardProbe ?? new SqliteBoardProbe(new SystemFleetFileSystem()),
                installFileSystem ?? new SystemBoardInstallFileSystem())
            .Run(options);
    }

    private static BoardAppOptions ParseBoardAppOptions(string[] args)
    {
        string? root = null;
        string? identity = null;
        string? installDirectory = null;
        var install = false;
        for (var index = 0; index < args.Length; index++)
        {
            var flag = args[index];
            switch (flag)
            {
                case "--root":
                    root = TakeValue(args, ref index, flag);
                    break;
                case "--identity":
                    identity = TakeValue(args, ref index, flag);
                    break;
                case "--install":
                    install = true;
                    break;
                case "--install-dir":
                    installDirectory = TakeValue(args, ref index, flag);
                    break;
                default:
                    throw new UsageException($"unknown board app option '{flag}'");
            }
        }

        if (root is null)
        {
            throw new UsageException("board app requires --root <dir>");
        }

        return new BoardAppOptions(root, identity, install, installDirectory);
    }

    private int RunLaunchCheck(
        string[] args,
        string currentDirectory,
        BoardCommandRunner commands,
        BoardAppLauncher launcher,
        IHostGuard guard)
    {
        string? evidenceDirectory = null;
        for (var index = 0; index < args.Length; index++)
        {
            var flag = args[index];
            if (flag == "--evidence-dir")
            {
                evidenceDirectory = TakeValue(args, ref index, flag);
            }
            else
            {
                throw new UsageException($"unknown board launch-check option '{flag}'");
            }
        }

        return new BoardLaunchCheck(currentDirectory, commands, launcher, guard, output)
            .Run(evidenceDirectory);
    }

    private int RunMeasure(
        string[] args,
        string currentDirectory,
        BoardCommandRunner commands,
        BoardAppLauncher launcher,
        IHostGuard guard,
        IReadOnlyDictionary<string, string?> environment)
    {
        string? outputPath = null;
        var startupRuns = 5;
        for (var index = 0; index < args.Length; index++)
        {
            var flag = args[index];
            if (flag == "--startup-runs")
            {
                var raw = TakeValue(args, ref index, flag);
                if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out startupRuns)
                    || startupRuns <= 0)
                {
                    throw new UsageException("--startup-runs must be a positive integer");
                }
            }
            else if (flag.StartsWith('-', StringComparison.Ordinal))
            {
                throw new UsageException($"unknown board measure option '{flag}'");
            }
            else if (outputPath is null)
            {
                outputPath = flag;
            }
            else
            {
                throw new UsageException("board measure accepts one output path");
            }
        }

        if (outputPath is null)
        {
            throw new UsageException("board measure requires an output path");
        }

        return new BoardMeasure(currentDirectory, commands, launcher, guard, environment, output)
            .Run(outputPath, startupRuns);
    }

    private int RunPackage(
        string[] args,
        string currentDirectory,
        BoardCommandRunner commands,
        BoardAppLauncher launcher,
        IHostGuard guard)
    {
        string? version = null;
        string? rids = null;
        string? outputDirectory = null;
        long? sourceDateEpoch = null;
        var verify = false;
        var smoke = false;
        for (var index = 0; index < args.Length; index++)
        {
            var flag = args[index];
            switch (flag)
            {
                case "--version":
                    version = TakeValue(args, ref index, flag);
                    break;
                case "--rids":
                    rids = TakeValue(args, ref index, flag);
                    break;
                case "--output-dir":
                    outputDirectory = TakeValue(args, ref index, flag);
                    break;
                case "--source-date-epoch":
                    var raw = TakeValue(args, ref index, flag);
                    if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch))
                    {
                        throw new UsageException("--source-date-epoch must be an integer");
                    }

                    sourceDateEpoch = epoch;
                    break;
                case "--verify":
                    verify = true;
                    break;
                case "--smoke":
                    smoke = true;
                    break;
                default:
                    throw new UsageException($"unknown board package option '{flag}'");
            }
        }

        return new BoardPackage(currentDirectory, commands, launcher, guard, output)
            .Run(new PackageOptions(version, rids, outputDirectory, sourceDateEpoch, verify, smoke));
    }

    private VmRunnerService VmService(
        IReadOnlyDictionary<string, string?> environment,
        string currentDirectory,
        string installedPanelBuildStamp = "",
        VmReceiptCapture? receipts = null) =>
        new(
            new PolicyGuard(policyStore),
            driverFactory is null
                ? (policy, root, runId, audit) => new TartDriver(
                    policy,
                    new AuditingProcessPort(process, audit, clock, runId, policy.Selected),
                    Path.Combine(root, ".fleet", "vm-receipts"),
                    workingDirectory: currentDirectory,
                    tartHome: environment.GetValueOrDefault("TART_HOME"))
                : (policy, _, _, _) => driverFactory(policy),
            path => new JsonlAuditLog(path),
            runLock,
            runIds,
            waiter,
            output,
            error,
            installedPanelBuildStamp: installedPanelBuildStamp,
            receipts: receipts,
            candidateSource: new GitCandidateSource(process));

    private string ResolveRoot(string currentDirectory) =>
        new MainRootLocator(process).Find(currentDirectory);

    private static void RejectForbiddenOptions(string[] args)
    {
        foreach (var argument in args)
        {
            foreach (var forbidden in ForbiddenOptions)
            {
                if (argument == forbidden
                    || argument.StartsWith(forbidden + "=", StringComparison.Ordinal)
                    || argument.StartsWith(forbidden + "-", StringComparison.Ordinal))
                {
                    throw new PolicyDeniedException(
                        $"option '{forbidden}' is refused: target overrides, discovery, cloning, provisioning, and host UI are not allowed");
                }
            }
        }
    }

    private static string TakeValue(string[] args, ref int index, string flag)
    {
        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
        {
            throw new UsageException($"option '{flag}' needs a value");
        }

        index++;
        return args[index];
    }
}
