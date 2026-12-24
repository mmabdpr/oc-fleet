using System.Text;

namespace OcFleet.VmRunner.Tests;

public sealed class ParallelsProbeRetryTests
{
    private const string SelectedId = "11111111-2222-3333-4444-555555555555";
    private const string TransientMessage = "PrlJob_GetResult: Invalid argument";

    private sealed class Fixture
    {
        private readonly Queue<ProcessResult> _guestResults = new();

        public Fixture(string? vmUser = null)
        {
            Process = new FakeProcessPort
            {
                RunHandler = request => request.AuditAction == "isolation"
                    ? new ProcessResult(0, Encoding.UTF8.GetBytes(ProcessParallelsTests.ValidIsolationJson("selected-vm")), [])
                    : _guestResults.Dequeue(),
            };
            var policy = new VmPolicy("parallels", "selected-vm", SelectedId, ["selected-vm", "a", "b"]);
            Driver = new ParallelsDriver(policy, Process, "prlctl", vmUser, "/repo", false, Delays.Add);
            Driver.VerifyIsolation();
            Process.Requests.Clear();
        }

        public FakeProcessPort Process { get; }

        public ParallelsDriver Driver { get; }

        public List<TimeSpan> Delays { get; } = [];

        public void Script(params ProcessResult[] results)
        {
            foreach (var result in results)
            {
                _guestResults.Enqueue(result);
            }
        }
    }

    private static ProcessResult Transient() =>
        new(255, [], Encoding.UTF8.GetBytes(TransientMessage));

    private static ProcessResult Ok() =>
        new(0, Encoding.UTF8.GetBytes("/usr/bin/node\n"), []);

    private static ExecCommand Probe(bool asRoot = false) =>
        new(["sh", "-c", "command -v node"], string.Empty, AsRoot: asRoot, ReadOnlyProbe: true);

    // Test kind: contract test for the Parallels adapter over a scripted process port.
    [Fact]
    public void ReadOnlyProbeRecoversWhenTransientFailureIsFollowedBySuccess()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Script(Transient(), Ok());

        // Act
        var result = fixture.Driver.Execute(Probe());

        // Assert
        Assert.True(result.Succeeded);
        Assert.Equal(2, fixture.Process.Requests.Count);
        Assert.Equal(fixture.Process.Requests[0], fixture.Process.Requests[1]);
        Assert.Single(fixture.Delays);
    }

    // Test kind: contract test for the Parallels adapter over a scripted process port.
    [Fact]
    public void ReadOnlyProbeSurfacesOriginalErrorAfterThreeAttempts()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Script(Transient(), Transient(), Transient());

        // Act
        var result = fixture.Driver.Execute(Probe());

        // Assert
        Assert.Equal(255, result.ExitCode);
        Assert.Equal(TransientMessage, result.StdErr);
        Assert.Equal(3, fixture.Process.Requests.Count);
        Assert.Equal(2, fixture.Delays.Count);
    }

    // Test kind: contract test for the root execution path.
    [Fact]
    public void ReadOnlyRootProbeRecoversWhenTransientFailureIsFollowedBySuccess()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Script(Transient(), Ok());

        // Act
        var result = fixture.Driver.ExecuteAsRoot(Probe(asRoot: true));

        // Assert
        Assert.True(result.Succeeded);
        Assert.Equal(2, fixture.Process.Requests.Count);
        Assert.All(fixture.Process.Requests, request => Assert.Equal("exec-root", request.AuditAction));
    }

    // Test kind: contract test for the Parallels adapter with a named guest user.
    [Fact]
    public void ReadOnlyProbeForNamedUserRetriesWithTheSameRequest()
    {
        // Arrange
        var fixture = new Fixture("tester");
        fixture.Script(Transient(), Ok());

        // Act
        var result = fixture.Driver.Execute(Probe());

        // Assert
        Assert.True(result.Succeeded);
        Assert.Equal(fixture.Process.Requests[0].Arguments, fixture.Process.Requests[1].Arguments);
        Assert.Contains("tester", fixture.Process.Requests[0].Arguments);
    }

    // Test kind: guardrail test that non-idempotent execution is never retried.
    [Fact]
    public void UnflaggedExecIsNeverRetried()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Script(Transient());

        // Act
        var result = fixture.Driver.Execute(new ExecCommand(["sh", "-c", "make"], string.Empty));

        // Assert
        Assert.Equal(255, result.ExitCode);
        Assert.Single(fixture.Process.Requests);
        Assert.Empty(fixture.Delays);
    }

    // Test kind: guardrail test that non-idempotent root execution is never retried.
    [Fact]
    public void UnflaggedRootExecIsNeverRetried()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Script(Transient());

        // Act
        var result = fixture.Driver.ExecuteAsRoot(new ExecCommand(["sh", "-c", "apt-get install"], string.Empty, AsRoot: true));

        // Assert
        Assert.Equal(255, result.ExitCode);
        Assert.Single(fixture.Process.Requests);
    }

    // Test kind: guardrail test that guest file copies are never retried.
    [Fact]
    public void CopyOutIsNeverRetried()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Script(Transient());

        // Act
        var error = Assert.Throws<CommandPolicyException>(() =>
            fixture.Driver.CopyOut("/guest", Path.GetTempPath(), Path.GetTempPath()));

        // Assert
        Assert.Contains("255", error.Message, StringComparison.Ordinal);
        Assert.Single(fixture.Process.Requests);
    }

    // Test kind: unit test for the retry condition.
    [Fact]
    public void ReadOnlyProbeDoesNotRetryOtherErrorMessages()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Script(new ProcessResult(255, [], Encoding.UTF8.GetBytes("permission denied")));

        // Act
        var result = fixture.Driver.Execute(Probe());

        // Assert
        Assert.Equal(255, result.ExitCode);
        Assert.Single(fixture.Process.Requests);
    }

    // Test kind: unit test for the retry condition.
    [Fact]
    public void ReadOnlyProbeDoesNotRetryOtherExitCodes()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Script(new ProcessResult(1, [], Encoding.UTF8.GetBytes(TransientMessage)));

        // Act
        var result = fixture.Driver.Execute(Probe());

        // Assert
        Assert.Equal(1, result.ExitCode);
        Assert.Single(fixture.Process.Requests);
    }

    // Test kind: unit test for the retry condition.
    [Fact]
    public void ReadOnlyProbeDoesNotRetryTimeouts()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Script(new ProcessResult(255, [], Encoding.UTF8.GetBytes(TransientMessage), TimedOut: true));

        // Act
        var result = fixture.Driver.Execute(Probe());

        // Assert
        Assert.True(result.TimedOut);
        Assert.Single(fixture.Process.Requests);
    }

    // Test kind: collaboration test that every provisioning probe is flagged and no action is.
    [Fact]
    public void ProvisionProbesAreReadOnlyAndActionsAreNot()
    {
        // Arrange
        var steps = ProvisionCatalog.Steps;

        // Act
        var probeFlags = steps.Select(step => step.Probe.ReadOnlyProbe).ToList();
        var actionFlags = steps.Select(step => step.Action("tester").ReadOnlyProbe).ToList();

        // Assert
        Assert.All(probeFlags, Assert.True);
        Assert.All(actionFlags, Assert.False);
    }

    // Test kind: collaboration test that the guest user lookup is a read-only probe.
    [Fact]
    public void ProvisionUserLookupIsAReadOnlyProbe()
    {
        // Arrange
        var driver = new FakeVmDriver
        {
            ExecuteHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("tester\n"), []),
        };
        var provisioner = new GuestProvisioner(driver, new FakeAuditLog(), "selected-vm", "run", new StringWriter(), new StringWriter());

        // Act
        provisioner.Run(apply: false);

        // Assert
        Assert.True(driver.Executes[0].ReadOnlyProbe);
    }

    // Test kind: collaboration test that the channel probes are read-only and the launch is not.
    [Fact]
    public void ChannelSetupFlagsOnlyTheIdentityAndNodeProbes()
    {
        // Arrange
        var fixture = new VmRunnerServiceTests.ServiceFixture();
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        var flagged = fixture.Driver.Executes
            .Where(command => command.ReadOnlyProbe)
            .Select(command => string.Join(' ', command.Arguments))
            .ToList();
        Assert.Equal(["id -u", "id -u", "sh -c command -v node", "/usr/bin/node --version"], flagged);
    }
}
