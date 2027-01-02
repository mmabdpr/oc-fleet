using System.Text;

namespace OcFleet.VmRunner.Tests;

/// <summary>
/// True external-boundary integration is opt-in and limited to the single
/// selected assigned VM from the local policy. It never provisions, clones,
/// deletes, or touches unassigned VMs and runs only when explicitly requested.
/// </summary>
public sealed class SelectedGuestIntegrationTests
{
    // Test kind: true external-boundary integration test (opt-in only; launches the shipped Release executable against the selected clone).
    [Fact]
    public void SelectedAssignedGuestIsHeadlessAndAcceptsACommandWhenOptedIn()
    {
        // Arrange
        if (Environment.GetEnvironmentVariable("OC_FLEET_VM_INTEGRATION") != "1")
        {
            return;
        }

        var executable = Path.Combine(
            RepositoryRoot(),
            "src",
            "OcFleet.VmRunner",
            "bin",
            "Release",
            "net11.0",
            OperatingSystem.IsWindows() ? "OcFleet.VmRunner.exe" : "OcFleet.VmRunner");
        var marker = "oc-fleet-guest-marker-" + Guid.NewGuid().ToString("N");
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        string? tartHome = Environment.GetEnvironmentVariable("TART_HOME");
        if (tartHome is not null)
        {
            environment["TART_HOME"] = tartHome;
        }

        // Act
        ProcessResult result = new SystemProcessPort().Run(new ProcessRequest(
            executable,
            ["exec", "--", "printf", "%s", marker],
            RepositoryRoot(),
            Environment: environment));

        // Assert
        Assert.True(
            result.Succeeded,
            $"shipped executable selected guest exec failed with exit {result.ExitCode}: {result.StdErr}");
        Assert.Contains(marker, result.StdOut, StringComparison.Ordinal);
    }

    // Test kind: collaboration test over CliApplication, the default Tart driver, and the owned process port with a temporary receipt and clone identity fixture.
    [Fact]
    public void SelectedGuestExecForwardsNonDefaultTartHome()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var selected = "fixture-clone";
        var tartHome = Path.GetFullPath(Path.Combine(workspace.Root, "custom-tart-home"));
        var receiptDirectory = Path.Combine(workspace.Root, ".fleet", "vm-receipts");
        Directory.CreateDirectory(receiptDirectory);
        File.WriteAllText(
            Path.Combine(workspace.Root, ".fleet", "vm-targets.json"),
            "{\"driver\":\"tart\",\"selected\":\"fixture-clone\",\"selectedId\":\"ui-test-base\","
                + "\"allowed\":[\"fixture-clone\",\"fixture-a\",\"fixture-b\"]}");
        File.WriteAllText(
            Path.Combine(receiptDirectory, $"clone-{selected}.receipt"),
            $"clone={selected}\nbase=ui-test-base\nhome={tartHome}\nstate=started\nidentity=fixture-identity\n");
        var cloneDirectory = Path.Combine(tartHome, "vms", selected);
        Directory.CreateDirectory(cloneDirectory);
        File.WriteAllText(Path.Combine(cloneDirectory, "config.json"), "{\"macAddress\":\"fixture-identity\"}");
        var process = new FakeProcessPort
        {
            RunHandler = request => HandleSelectedGuestExecProcess(workspace.Root, selected, request),
        };

        // Act
        var exit = RunSelectedGuestExec(
            process,
            name => name == "TART_HOME" ? tartHome : null,
            workspace.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains(
            process.Requests,
            request => IsSelectedGuestExecRequest(request, selected));
        var tartRequests = process.Requests.Where(request => request.FileName == "tart-ui").ToArray();
        Assert.NotEmpty(tartRequests);
        Assert.All(tartRequests, request => Assert.Equal(tartHome, request.Environment?["TART_HOME"]));
    }

    private static int RunSelectedGuestExec(
        IProcessPort process,
        Func<string, string?> environmentLookup,
        string currentDirectory)
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? tartHome = environmentLookup("TART_HOME");
        if (tartHome is not null)
        {
            environment["TART_HOME"] = tartHome;
        }

        using var locks = new TestWorkspace();
        var application = new CliApplication(
            process,
            new SystemClock(),
            new GuidRunIdSource(),
            new FileVmPolicyStore(),
            new ThreadWaiter(),
            new FileRunLock(locks.Root),
            new GuestGuard(
                new SystemChannelFacts(process),
                new UnixChannelClient(),
                new SystemGuestHostProbe(process),
                new SecureNonceSource(),
                new ProcessPathResolver(process)),
            null,
            Console.Out,
            Console.Error);

        return application.Run(
            ["exec", "--", "true"],
            environment,
            currentDirectory);
    }

    private static bool IsSelectedGuestExecRequest(ProcessRequest request, string selected) =>
        request.FileName == "tart-ui"
        && request.Arguments.Count == 5
        && request.Arguments[0] == "exec"
        && request.Arguments[1] == selected
        && request.Arguments[2] == "zsh"
        && request.Arguments[3] == "-lc"
        && request.Arguments[4] == "true";

    private static ProcessResult HandleSelectedGuestExecProcess(
        string workspaceRoot,
        string selected,
        ProcessRequest request)
    {
        if (request.FileName == "git")
        {
            return new ProcessResult(0, Encoding.UTF8.GetBytes($"worktree {workspaceRoot}\n"), []);
        }

        if (request.FileName != "tart-ui")
        {
            return new ProcessResult(0, [], []);
        }

        if (request.Arguments is ["--help"])
        {
            return new ProcessResult(0, Encoding.UTF8.GetBytes("usage: tart-ui"), []);
        }

        if (request.Arguments is ["status"])
        {
            return new ProcessResult(
                0,
                Encoding.UTF8.GetBytes(
                    "Source Name Disk Size Accessed State\n"
                    + "local ui-test-base 100 GB 32 GB 25 minutes ago stopped\n"
                    + $"local {selected} 100 GB 32 GB 1 minute ago running\n"),
                []);
        }

        return request.Arguments.Count > 0 && request.Arguments[0] == "exec"
            ? new ProcessResult(0, Encoding.UTF8.GetBytes("ok"), [])
            : new ProcessResult(0, [], []);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("repository root was not found");
    }
}
