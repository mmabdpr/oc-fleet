using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace OcFleet.VmRunner.Tests;


public sealed class GuestGuardTests
{
    private const string SocketPath = "/run/oc-fleet/channel.sock";

    private sealed class Fixture
    {
        public FakeChannelFacts Facts { get; } = new();
        public FakeChannelClient Client { get; } = new();
        public FakeGuestHostProbe Probe { get; } = new() { SystemName = "Linux", FileReader = path => path == "/sys/class/dmi/id/product_name" ? "QEMU Standard PC" : null };
        public FakePathResolver Paths { get; } = new();
        public FakeNonceSource Nonces { get; } = new();
        public Dictionary<string, string?> Environment { get; } = new(StringComparer.Ordinal)
        {
            ["OC_FLEET_UI_ISOLATION"] = "vm",
            ["OC_FLEET_UI_ISOLATION_CHANNEL"] = SocketPath,
            ["OC_FLEET_UI_ISOLATION_RUN"] = "run-1",
        };

        public Fixture()
        {
            Paths.Map["/repo"] = "/repo";
            Paths.Map["/repo/sub"] = "/repo/sub";
            Paths.Map["/outside"] = "/outside";
            Client.Handler = (_, nonce) => JsonSerializer.Serialize(new
            {
                nonce,
                run = "run-1",
                repo = "/repo",
            });
        }

        public GuestGuard Build() => new(Facts, Client, Probe, Nonces, Paths);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GuestGuardAcceptsVerifiedVmIsolation()
    {
        // Arrange
        var fixture = new Fixture();
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo/sub");

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.StandardError);
        Assert.Contains("verified disposable-VM isolation for launch-check", result.StandardOutput, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(null, "isolation marker")]
    [InlineData("bad", "isolation marker")]
    [InlineData("ci", "isolation marker must be vm")]
    public void GuestGuardRefusesMissingOrInvalidMarker(string? marker, string expected)
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Environment["OC_FLEET_UI_ISOLATION"] = marker;
        fixture.Environment["CI"] = "true";
        fixture.Environment["GITHUB_ACTIONS"] = "true";
        fixture.Environment["RUNNER_ENVIRONMENT"] = "github-hosted";
        fixture.Environment["GITHUB_RUN_ID"] = "run-1";
        fixture.Environment["GITHUB_WORKSPACE"] = "/repo";
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(GuestGuard.RefusedExitCode, result.ExitCode);
        Assert.Null(result.StandardOutput);
        Assert.Contains(expected, result.StandardError, StringComparison.Ordinal);
        Assert.Contains("docs/TESTING.md", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("python", result.StandardError, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("Windows", null, null)]
    [InlineData("Darwin", null, null)]
    [InlineData("Linux", null, null)]
    public void GuestGuardRefusesHostsWithoutKernelVirtualization(string system, string? product, string? cpuInfo)
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Probe.SystemName = system;
        fixture.Probe.MacVirtualization = null;
        fixture.Probe.FileReader = path => path switch
        {
            "/sys/class/dmi/id/product_name" => product,
            "/proc/cpuinfo" => cpuInfo,
            _ => null,
        };
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(GuestGuard.RefusedExitCode, result.ExitCode);
        Assert.Contains("does not report a virtualized guest", result.StandardError, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GuestGuardAcceptsDarwinKernelHypervisor()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Probe.SystemName = "Darwin";
        fixture.Probe.MacVirtualization = "hypervisor";
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(0, result.ExitCode);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("QEMU", "hypervisor-type", "cpuinfo", "0")]
    [InlineData("unknown", "hypervisor-type", "cpuinfo", "0")]
    [InlineData("unknown", "  ", "flags : hypervisor", "0")]
    [InlineData("unknown", "  ", "flags : none", "3")]
    [InlineData("unknown", "  ", null, "3")]
    public void GuestGuardDetectsLinuxVirtualizationFromDmiHypervisorOrCpu(
        string product,
        string? hypervisorType,
        string? cpuInfo,
        string expectedExit)
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Probe.FileReader = path => path switch
        {
            "/sys/class/dmi/id/product_name" => product,
            "/sys/hypervisor/type" => hypervisorType,
            "/proc/cpuinfo" => cpuInfo,
            _ => null,
        };
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(expectedExit, result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GuestGuardDetectsLinuxNullProductAndHypervisorType()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Probe.FileReader = path => path == "/sys/hypervisor/type" ? "xen" : null;
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(0, result.ExitCode);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GuestGuardAcceptsTartAppleVirtualizationDmiWithoutHypervisorOrCpuFlag()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Probe.FileReader = path => path switch
        {
            "/sys/class/dmi/id/product_name" => "Apple Virtualization Generic Platform\n",
            "/proc/cpuinfo" => "flags : none",
            _ => null,
        };
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.StandardError);
    }

    // Test kind: state-based unit test. Vendor-list parity matrix shared with
    // plugin/test/runtime-isolation.test.ts: each fixture supplies only a DMI
    // product name and no hypervisor type or CPU flag.
    [Theory]
    [InlineData("QEMU Standard PC")]
    [InlineData("VMware Virtual Platform")]
    [InlineData("VirtualBox")]
    [InlineData("KVM")]
    [InlineData("Google Compute Engine")]
    [InlineData("Apple Virtualization Generic Platform")]
    [InlineData("Virtual Machine")]
    public void GuestGuardAcceptsEverySupportedDmiVendorPhraseWithoutOtherSignals(string product)
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Probe.FileReader = path => path switch
        {
            "/sys/class/dmi/id/product_name" => product,
            "/proc/cpuinfo" => "flags : none",
            _ => null,
        };
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.StandardError);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GuestGuardRefusesTartAppleVirtualizationDmiWithNonRootOwnedSocket()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Probe.FileReader = path => path switch
        {
            "/sys/class/dmi/id/product_name" => "Apple Virtualization Generic Platform\n",
            "/proc/cpuinfo" => "flags : none",
            _ => null,
        };
        fixture.Facts.Info = new SocketInfo(true, true, 1);
        fixture.Facts.Uid = 501;
        fixture.Facts.Writable = false;
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(GuestGuard.RefusedExitCode, result.ExitCode);
        Assert.Contains("not owned by root", result.StandardError, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("MacBookPro16,1")]
    [InlineData("Mac14,2")]
    [InlineData("Apple Inc.")]
    [InlineData("ThinkPad")]
    public void GuestGuardRefusesPhysicalOrNonVirtualDmiWithoutOtherSignals(string product)
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Probe.FileReader = path => path switch
        {
            "/sys/class/dmi/id/product_name" => product,
            "/proc/cpuinfo" => "flags : none",
            _ => null,
        };
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(GuestGuard.RefusedExitCode, result.ExitCode);
        Assert.Contains("does not report a virtualized guest", result.StandardError, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(null, "missing")]
    [InlineData("", "missing")]
    [InlineData("relative/channel.sock", "not absolute")]
    public void GuestGuardRefusesMissingOrRelativeChannelPath(string? channel, string expected)
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Environment["OC_FLEET_UI_ISOLATION_CHANNEL"] = channel;
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(GuestGuard.RefusedExitCode, result.ExitCode);
        Assert.Contains(expected, result.StandardError, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(false, false, 0, 0, 501, false, "socket is missing")]
    [InlineData(true, false, 0, 0, 501, false, "not a Unix socket")]
    [InlineData(true, true, 1, 0, 501, false, "not owned by root")]
    [InlineData(true, true, 0, 0, null, false, "user id cannot be determined")]
    [InlineData(true, true, 0, 0, 0, false, "runs as root")]
    [InlineData(true, true, 0, 0, 501, true, "directory is writable")]
    public void GuestGuardRefusesUnsafeChannelSocketFacts(
        bool exists,
        bool isSocket,
        int infoUid,
        int unused,
        int? currentUid,
        bool writable,
        string expected)
    {
        // Arrange
        _ = unused;
        var fixture = new Fixture();
        fixture.Facts.Info = new SocketInfo(exists, isSocket, infoUid);
        fixture.Facts.Uid = currentUid;
        fixture.Facts.Writable = writable;
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(GuestGuard.RefusedExitCode, result.ExitCode);
        Assert.Contains(expected, result.StandardError, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GuestGuardHandlesRootChannelPathDirectoryFallback()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Environment["OC_FLEET_UI_ISOLATION_CHANNEL"] = "/";
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(0, result.ExitCode);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(null, "did not answer")]
    [InlineData("not json", "not valid JSON")]
    [InlineData("[]", "not a JSON object")]
    public void GuestGuardRefusesBadChannelResponses(string? response, string expected)
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Client.Handler = (_, _) => response;
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(GuestGuard.RefusedExitCode, result.ExitCode);
        Assert.Contains(expected, result.StandardError, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("{\"nonce\":\"different\",\"run\":\"run-1\",\"repo\":\"/repo\"}", "different challenge")]
    [InlineData("{\"run\":\"run-1\",\"repo\":\"/repo\"}", "different challenge")]
    [InlineData("{\"nonce\":123,\"run\":\"run-1\",\"repo\":\"/repo\"}", "different challenge")]
    public void GuestGuardRefusesWrongChallengeNonce(string response, string expected)
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Client.Handler = (_, _) => response;
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(GuestGuard.RefusedExitCode, result.ExitCode);
        Assert.Contains(expected, result.StandardError, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GuestGuardRefusesMissingRunId()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Environment.Remove("OC_FLEET_UI_ISOLATION_RUN");
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(GuestGuard.RefusedExitCode, result.ExitCode);
        Assert.Contains("run id is missing", result.StandardError, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("other-run", "/repo", "different run")]
    [InlineData("run-1", "relative/repo", "absolute repository")]
    [InlineData("run-1", null, "absolute repository")]
    [InlineData("run-1", "/repo", "not running inside the attested repository")]
    public void GuestGuardRefusesRunRepoAndWorkingDirectoryMismatch(string run, string? repo, string expected)
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Client.Handler = (_, nonce) => JsonSerializer.Serialize(new { nonce, run, repo });
        GuestGuard guard = fixture.Build();
        var cwd = expected.Contains("not running", StringComparison.Ordinal) ? "/outside" : "/repo/sub";

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, cwd);

        // Assert
        Assert.Equal(GuestGuard.RefusedExitCode, result.ExitCode);
        Assert.Contains(expected, result.StandardError, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GuestGuardRefusesHostedCiMarkerBeforeChannelAccess()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Environment["OC_FLEET_UI_ISOLATION"] = "ci";
        fixture.Environment["CI"] = "true";
        fixture.Environment["GITHUB_ACTIONS"] = "true";
        fixture.Environment["RUNNER_ENVIRONMENT"] = "github-hosted";
        fixture.Environment["GITHUB_RUN_ID"] = "run-1";
        fixture.Environment["GITHUB_WORKSPACE"] = "/repo";
        var accessed = false;
        fixture.Client.Handler = (_, _) =>
        {
            accessed = true;
            return null;
        };
        GuestGuard guard = fixture.Build();

        // Act
        GuardResult result = guard.Verify("launch-check", fixture.Environment, "/repo");

        // Assert
        Assert.Equal(GuestGuard.RefusedExitCode, result.ExitCode);
        Assert.Contains("isolation marker must be vm", result.StandardError, StringComparison.Ordinal);
        Assert.False(accessed);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("/repo", "/repo", true)]
    [InlineData("/repo/sub", "/repo", true)]
    [InlineData("/repo", "/", true)]
    [InlineData("/other", "/repo", false)]
    public void GuestGuardIsInsideComparesCanonicalPaths(string path, string root, bool expected)
    {
        // Arrange
        // Act
        var inside = GuestGuard.IsInside(path, root);

        // Assert
        Assert.Equal(expected, inside);
    }

    // Test kind: collaboration test for environment-backed guard adapter.
    [Fact]
    public void EnvironmentHostGuardForwardsSurfaceEnvironmentAndDirectory()
    {
        // Arrange
        var fixture = new Fixture();
        GuestGuard guard = fixture.Build();
        var adapter = new EnvironmentHostGuard(guard, () => fixture.Environment, () => "/repo");

        // Act
        GuardResult result = adapter.Verify("launch-check");

        // Assert
        Assert.Equal(0, result.ExitCode);
    }

    // Test kind: contract test for the real Unix stat adapter.
    [Fact]
    public void SystemChannelFactsReportsSocketFacts()
    {
        // Arrange
        var path = ShortSocketPath();
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        var facts = new SystemChannelFacts(new SystemProcessPort());

        // Act
        SocketInfo info = facts.Lstat(path);

        // Assert
        Assert.True(info.Exists);
        Assert.True(info.IsSocket);
        Assert.True(info.Uid >= 0);
    }

    // Test kind: contract test for the real Unix stat adapter.
    [Fact]
    public void SystemChannelFactsReportsCurrentUid()
    {
        // Arrange
        var facts = new SystemChannelFacts(new SystemProcessPort());

        // Act
        var uid = facts.CurrentUid();

        // Assert
        Assert.NotNull(uid);
        Assert.True(uid >= 0);
    }

    // Test kind: contract test for the real Unix stat adapter.
    [Fact]
    public void SystemChannelFactsReportsWritableDirectory()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var facts = new SystemChannelFacts(new SystemProcessPort());

        // Act
        var writable = facts.CanWrite(workspace.Root);

        // Assert
        Assert.True(writable);
    }

    // Test kind: contract test for the real Unix stat adapter.
    [Fact]
    public void SystemChannelFactsReportsMissingDirectoryNotWritable()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var facts = new SystemChannelFacts(new SystemProcessPort());

        // Act
        var writable = facts.CanWrite(workspace.PathFor("missing-dir"));

        // Assert
        Assert.False(writable);
    }

    // Test kind: contract test for the real Unix stat adapter on regular files.
    [Fact]
    public void SystemChannelFactsReportsRegularPath()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var file = workspace.PathFor("file.txt");
        File.WriteAllText(file, "x");
        var facts = new SystemChannelFacts(new SystemProcessPort());

        // Act
        SocketInfo regular = facts.Lstat(file);

        // Assert
        Assert.True(regular.Exists);
        Assert.False(regular.IsSocket);
    }

    // Test kind: contract test for the real Unix stat adapter on missing paths.
    [Fact]
    public void SystemChannelFactsReportsMissingPath()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var facts = new SystemChannelFacts(new SystemProcessPort());

        // Act
        SocketInfo missing = facts.Lstat(workspace.PathFor("missing"));

        // Assert
        Assert.False(missing.Exists);
        Assert.False(missing.IsSocket);
        Assert.Equal(-1, missing.Uid);
    }

    // Test kind: state-based unit test for malformed adapter outputs.
    [Theory]
    [InlineData(1, "socket 501", false)]
    [InlineData(0, "one", false)]
    [InlineData(0, "socket not-a-number", false)]
    [InlineData(0, "socket 7", true)]
    public void SystemChannelFactsParsesCommandOutputSafely(int exitCode, string stdout, bool exists)
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(exitCode, Encoding.UTF8.GetBytes(stdout), []),
        };
        var facts = new SystemChannelFacts(process);

        // Act
        SocketInfo info = facts.Lstat("/tmp/socket");

        // Assert
        Assert.Equal(exists, info.Exists);
        Assert.Equal(30_000, process.Requests[0].TimeoutMilliseconds);
    }

    // Test kind: state-based unit test for malformed current uid output.
    [Theory]
    [InlineData(1, "501", null)]
    [InlineData(0, "not-a-number", null)]
    [InlineData(0, "501\n", 501)]
    public void SystemChannelFactsParsesCurrentUidSafely(int exitCode, string stdout, int? expected)
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(exitCode, Encoding.UTF8.GetBytes(stdout), []),
        };
        var facts = new SystemChannelFacts(process);

        // Act
        var uid = facts.CurrentUid();

        // Assert
        Assert.Equal(expected, uid);
        Assert.Equal(30_000, process.Requests[0].TimeoutMilliseconds);
    }

    // Test kind: contract test for bounded host probe timeout on channel facts.
    [Fact]
    public void SystemChannelFactsCanWriteUsesShortHostProbeTimeout()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, [], []),
        };
        var facts = new SystemChannelFacts(process);

        // Act
        var writable = facts.CanWrite("/tmp");

        // Assert
        Assert.True(writable);
        Assert.Equal(30_000, process.Requests[0].TimeoutMilliseconds);
    }

    // Test kind: contract test for the real Unix channel client.
    [Fact]
    public void UnixChannelClientReadsLineDelimitedAttestation()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var path = ShortSocketPath();
        using var server = new UnixServer(path, Encoding.UTF8.GetBytes("{\"ok\":true}\n"));

        // Act
        var response = new UnixChannelClient().ReadChannel(path, "nonce");

        // Assert
        Assert.Equal("{\"ok\":true}", response);
        server.Complete();
    }

    // Test kind: contract test for the Unix channel client without newline.
    [Fact]
    public void UnixChannelClientReadsUntilServerClose()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var path = ShortSocketPath();
        using var server = new UnixServer(path, Encoding.UTF8.GetBytes("{\"ok\":true}"));

        // Act
        var response = new UnixChannelClient().ReadChannel(path, "nonce");

        // Assert
        Assert.Equal("{\"ok\":true}", response);
        server.Complete();
    }

    // Test kind: contract test for empty Unix channel responses.
    [Fact]
    public void UnixChannelClientTreatsEmptyResponseAsUnavailable()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var path = ShortSocketPath();
        using var server = new UnixServer(path, []);

        // Act
        var response = new UnixChannelClient().ReadChannel(path, "nonce");

        // Assert
        Assert.Null(response);
        server.Complete();
    }

    // Test kind: contract test for missing Unix socket path.
    [Fact]
    public void UnixChannelClientTreatsMissingSocketAsUnavailable()
    {
        // Arrange
        using var workspace = new TestWorkspace();

        // Act
        var response = new UnixChannelClient().ReadChannel(ShortSocketPath("missing"), "nonce");

        // Assert
        Assert.Null(response);
    }

    // Test kind: contract test for oversized Unix channel response bound.
    [Fact]
    public void UnixChannelClientBoundsOversizedResponses()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var path = ShortSocketPath();
        var payload = Enumerable.Repeat((byte)'x', 70_000).ToArray();
        using var server = new UnixServer(path, payload);

        // Act
        var response = new UnixChannelClient().ReadChannel(path, "nonce");

        // Assert
        Assert.Equal(65_536, response!.Length);
        server.Complete();
    }

    // Test kind: contract test for bounded Unix channel timeout.
    [Fact]
    public void UnixChannelClientTimesOutWaitingForAttestation()
    {
        // Arrange
        var path = ShortSocketPath();
        using var server = new SilentUnixServer(path);
        var client = new UnixChannelClient(timeoutMilliseconds: 100);

        // Act
        var response = client.ReadChannel(path, "nonce");

        // Assert
        Assert.Null(response);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(true, false, "macOS 15.0", "Darwin")]
    [InlineData(false, true, "Ubuntu 24.04.1 LTS", "Linux")]
    [InlineData(false, false, "Windows 11 Pro", "Windows")]
    public void SystemGuestHostProbeMapsOperatingSystemChecksToGuestSystemName(
        bool isMacOS,
        bool isLinux,
        string description,
        string expected)
    {
        // Arrange

        // Act
        var name = SystemGuestHostProbe.CurrentSystemName(isMacOS, isLinux, description);

        // Assert
        Assert.Equal(expected, name);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SystemGuestHostProbeReportsDefaultOperatingSystemNameWhenOmitted()
    {
        // Arrange
        var process = new FakeProcessPort();
        string expected;
        if (OperatingSystem.IsMacOS())
        {
            expected = "Darwin";
        }
        else if (OperatingSystem.IsLinux())
        {
            expected = "Linux";
        }
        else
        {
            expected = RuntimeInformation.OSDescription.Split(' ')[0];
        }

        // Act
        var probe = new SystemGuestHostProbe(process);

        // Assert
        Assert.Equal(expected, probe.SystemName);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(0, "1\n", "hypervisor")]
    [InlineData(0, "0\n", null)]
    [InlineData(1, "1\n", null)]
    [InlineData(0, " 1 ", "hypervisor")]
    public void SystemGuestHostProbeReadsKernelVirtualization(int exitCode, string stdout, string? expected)
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(exitCode, Encoding.UTF8.GetBytes(stdout), []),
        };
        var probe = new SystemGuestHostProbe(process, "Darwin");

        // Act
        var value = probe.ReadMacVirtualization();

        // Assert
        Assert.Equal(expected, value);
        Assert.Equal(30_000, process.Requests[0].TimeoutMilliseconds);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SystemGuestHostProbeSkipsKernelProbeOnNonDarwin()
    {
        // Arrange
        var process = new FakeProcessPort();
        var probe = new SystemGuestHostProbe(process, "Linux");

        // Act
        var value = probe.ReadMacVirtualization();

        // Assert
        Assert.Null(value);
        Assert.Empty(process.Requests);
    }

    // Test kind: contract test for system file probe boundary.
    [Fact]
    public void SystemGuestHostProbeReadsExistingFile()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var file = workspace.PathFor("file.txt");
        File.WriteAllText(file, "content");
        var probe = new SystemGuestHostProbe(new FakeProcessPort(), "Linux");

        // Act
        var content = probe.ReadTextFile(file);

        // Assert
        Assert.Equal("content", content);
    }

    // Test kind: contract test for system file probe boundary.
    [Fact]
    public void SystemGuestHostProbeTreatsMissingFileAsAbsent()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var probe = new SystemGuestHostProbe(new FakeProcessPort(), "Linux");

        // Act
        var content = probe.ReadTextFile(workspace.PathFor("missing.txt"));

        // Assert
        Assert.Null(content);
    }

    // Test kind: contract test for system file probe boundary.
    [Fact]
    public void SystemGuestHostProbeTreatsDirectoryAsAbsent()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var probe = new SystemGuestHostProbe(new FakeProcessPort(), "Linux");

        // Act
        var content = probe.ReadTextFile(workspace.Root);

        // Assert
        Assert.Null(content);
    }

    // Test kind: contract test for canonical path resolution.
    [Fact]
    public void ProcessPathResolverAnchorsMissingSuffixesAndRealPathsExistingAncestors()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var existing = workspace.PathFor("existing");
        Directory.CreateDirectory(existing);
        var process = new FakeProcessPort
        {
            RunHandler = request => request.Arguments[0] == "-c"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes("/canonical/existing\n"), [])
                : new ProcessResult(0, [], []),
        };
        var resolver = new ProcessPathResolver(process);

        // Act
        var canonical = resolver.Canonical(Path.Combine(existing, "missing", "file.txt"));

        // Assert
        Assert.Equal(Path.Combine("/canonical/existing", "missing", "file.txt"), canonical);
        Assert.NotEmpty(process.Requests);
        Assert.All(process.Requests, request => Assert.Equal(30_000, request.TimeoutMilliseconds));
    }

    // Test kind: contract test for canonical path failure fallback.
    [Fact]
    public void ProcessPathResolverFallsBackWhenCanonicalizationFails()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(1, [], []),
        };
        var resolver = new ProcessPathResolver(process);

        // Act
        var canonical = resolver.Canonical(workspace.Root);

        // Assert
        Assert.Equal(Path.GetFullPath(workspace.Root), canonical);
    }

    private static string ShortSocketPath(string suffix = "") =>
        Path.Combine("/tmp", "ocf-" + Guid.NewGuid().ToString("N")[..8] + suffix + ".sock");

    private sealed class SilentUnixServer : IDisposable
    {
        private readonly Socket _listener;
        private readonly Task _task;
        private readonly string _path;
        private readonly ManualResetEventSlim _release = new(false);

        public SilentUnixServer(string path)
        {
            _path = path;
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(path));
            _listener.Listen(1);
            _task = Task.Run(() =>
            {
                try
                {
                    using Socket connection = _listener.Accept();
                    var buffer = new byte[256];
                    _ = connection.Receive(buffer);
                    _release.Wait(TimeSpan.FromSeconds(5));
                }
                catch (SocketException error)
                {
                    _ = error;
                }
                catch (ObjectDisposedException error)
                {
                    _ = error;
                }
            });
        }

        public void Dispose()
        {
            _release.Set();
            _listener.Dispose();
            _task.Wait(TimeSpan.FromSeconds(5));
            _release.Dispose();
            File.Delete(_path);
        }
    }

    private sealed class UnixServer : IDisposable
    {
        private readonly Socket _listener;
        private readonly Task _task;
        private readonly string _path;

        public UnixServer(string path, byte[] response)
        {
            _path = path;
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(path));
            _listener.Listen(1);
            _task = Task.Run(() =>
            {
                try
                {
                    using Socket connection = _listener.Accept();
                    var buffer = new byte[256];
                    _ = connection.Receive(buffer);
                    if (response.Length == 0)
                    {
                        connection.Shutdown(SocketShutdown.Both);
                        return;
                    }

                    connection.Send(response);
                    connection.Shutdown(SocketShutdown.Send);
                    Thread.Sleep(20);
                }
                catch (SocketException error)
                {
                    _ = error;
                }
            });
        }

        public void Complete() => _task.Wait(TimeSpan.FromSeconds(5));

        public void Dispose()
        {
            _listener.Dispose();
            _task.Wait(TimeSpan.FromSeconds(1));
            File.Delete(_path);
        }
    }
}
