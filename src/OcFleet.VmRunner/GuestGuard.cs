using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OcFleet.VmRunner;

internal sealed record GuardResult(int ExitCode, string? StandardOutput, string? StandardError);

internal sealed partial class GuestGuard(
    IChannelFacts channelFacts,
    IChannelClient channelClient,
    IGuestHostProbe hostProbe,
    INonceSource nonceSource,
    IPathResolver pathResolver)
{
    internal const string MarkerEnvironment = "OC_FLEET_UI_ISOLATION";
    internal const string ChannelEnvironment = "OC_FLEET_UI_ISOLATION_CHANNEL";
    internal const string RunEnvironment = "OC_FLEET_UI_ISOLATION_RUN";
    internal const int RefusedExitCode = 3;

    private static readonly string[] VirtualizationVendors =
    [
        "qemu",
        "vmware",
        "virtualbox",
        "kvm",
        "google compute",
        "apple virtualization",
        "virtual machine",
    ];

    [GeneratedRegex(@"(^|\s)hypervisor(\s|$)", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex HypervisorFlag();

    private const string Guidance =
        "run this surface only inside the selected disposable VM through the oc-fleet-vm runner (see docs/TESTING.md)";

    public GuardResult Verify(
        string surface,
        IReadOnlyDictionary<string, string?> environment,
        string workingDirectory)
    {
        var problem = VerificationProblem(environment, workingDirectory);
        if (problem is not null)
        {
            return new GuardResult(
                RefusedExitCode,
                null,
                $"board-prototype: refusing to run {surface} on the host: {problem}\n"
                + $"board-prototype: {Guidance}\n");
        }

        return new GuardResult(
            0,
            $"board-prototype: verified disposable-VM isolation for {surface}\n",
            null);
    }

    private string? VerificationProblem(
        IReadOnlyDictionary<string, string?> environment,
        string workingDirectory)
    {
        var problem = EvaluateEnvironment(environment, out var channelPath);
        return problem ?? ChannelProblem(environment, workingDirectory, channelPath);
    }

    private string? EvaluateEnvironment(
        IReadOnlyDictionary<string, string?> environment,
        out string channelPath)
    {
        channelPath = string.Empty;
        var marker = Value(environment, MarkerEnvironment);
        if (marker != "vm")
        {
            return "the isolation marker must be vm";
        }

        var virtualization = DetectVirtualization();
        if (virtualization.Length == 0)
        {
            return "the operating system does not report a virtualized guest";
        }

        channelPath = Value(environment, ChannelEnvironment);
        if (channelPath.Length == 0)
        {
            return "the isolation channel socket path is missing";
        }

        if (!Path.IsPathFullyQualified(channelPath))
        {
            return "the isolation channel socket path is not absolute";
        }

        return null;
    }

    private string? ChannelProblem(
        IReadOnlyDictionary<string, string?> environment,
        string workingDirectory,
        string channelPath)
    {
        var socketProblem = SocketProblem(channelPath);
        if (socketProblem is not null)
        {
            return socketProblem;
        }

        var nonce = nonceSource.NextHex();
        var response = channelClient.ReadChannel(channelPath, nonce);
        if (response is null)
        {
            return "the isolation channel did not answer the challenge";
        }

        JsonDocument assertion;
        try
        {
            assertion = JsonDocument.Parse(response);
        }
        catch (JsonException)
        {
            return "the isolation channel attestation is not valid JSON";
        }

        using (assertion)
        {
            return AttestationProblem(assertion.RootElement, environment, workingDirectory, nonce);
        }
    }

    private string? AttestationProblem(
        JsonElement root,
        IReadOnlyDictionary<string, string?> environment,
        string workingDirectory,
        string nonce)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return "the isolation channel attestation is not a JSON object";
        }

        if (StringProperty(root, "nonce") != nonce)
        {
            return "the isolation channel answered a different challenge";
        }

        var run = Value(environment, RunEnvironment);
        if (run.Length == 0)
        {
            return "the isolation run id is missing";
        }

        if (StringProperty(root, "run") != run)
        {
            return "the isolation channel names a different run";
        }

        var repo = StringProperty(root, "repo");
        if (repo is null || !Path.IsPathFullyQualified(repo))
        {
            return "the isolation channel does not name an absolute repository";
        }

        if (!Inside(workingDirectory, repo))
        {
            return "the test process is not running inside the attested repository";
        }

        return null;
    }

    private string? SocketProblem(string channelPath)
    {
        SocketInfo info = channelFacts.Lstat(channelPath);
        if (!info.Exists)
        {
            return "the isolation channel socket is missing";
        }

        if (!info.IsSocket)
        {
            return "the isolation channel path is not a Unix socket";
        }

        if (info.Uid != 0)
        {
            return "the isolation channel socket is not owned by root";
        }

        var currentUid = channelFacts.CurrentUid();
        if (currentUid is null)
        {
            return "the current user id cannot be determined";
        }

        if (currentUid == 0)
        {
            return "the test process runs as root";
        }

        var directory = Path.GetDirectoryName(channelPath) ?? "/";
        if (channelFacts.CanWrite(directory))
        {
            return "the isolation channel directory is writable by the test user";
        }

        return null;
    }

    private string DetectVirtualization()
    {
        if (hostProbe.SystemName == "Darwin")
        {
            return hostProbe.ReadMacVirtualization() ?? string.Empty;
        }

        if (hostProbe.SystemName != "Linux")
        {
            return string.Empty;
        }

        var product = hostProbe.ReadTextFile("/sys/class/dmi/id/product_name");
        if (product is not null)
        {
            var lower = product.ToLowerInvariant();
            var vendor = Array.Find(
                VirtualizationVendors,
                item => lower.Contains(item, StringComparison.Ordinal));
            if (vendor is not null)
            {
                return $"dmi:{vendor}";
            }
        }

        var hypervisorType = hostProbe.ReadTextFile("/sys/hypervisor/type");
        if (!string.IsNullOrWhiteSpace(hypervisorType))
        {
            return hypervisorType.Trim();
        }

        var cpuInfo = hostProbe.ReadTextFile("/proc/cpuinfo");
        return cpuInfo is not null && HypervisorFlag().IsMatch(cpuInfo) ? "hypervisor" : string.Empty;
    }

    private bool Inside(string child, string parent) =>
        IsInside(Canonical(child), Canonical(parent));

    internal static bool IsInside(string canonicalChild, string canonicalParent)
    {
        if (string.Equals(canonicalChild, canonicalParent, StringComparison.Ordinal))
        {
            return true;
        }

        var prefix = canonicalParent[^1] == Path.DirectorySeparatorChar
            ? canonicalParent
            : canonicalParent + Path.DirectorySeparatorChar;
        return canonicalChild.StartsWith(prefix, StringComparison.Ordinal);
    }

    private string Canonical(string path) => pathResolver.Canonical(path);

    private static string Value(IReadOnlyDictionary<string, string?> environment, string key) =>
        environment.TryGetValue(key, out var value) && value is not null ? value : string.Empty;

    private static string? StringProperty(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

internal sealed class SystemChannelFacts(IProcessPort process) : IChannelFacts
{
    public SocketInfo Lstat(string path)
    {
        ProcessResult result = process.Run(new ProcessRequest(
            "/bin/sh",
            [
                "-c",
                "if stat -f '%HT %u' \"$1\" 2>/dev/null; then :; else stat -c '%F %u' \"$1\" 2>/dev/null; fi",
                "oc-fleet-stat",
                path,
            ],
            Directory.GetCurrentDirectory(),
            ProcessTimeouts.ProbeMilliseconds));
        if (!result.Succeeded)
        {
            return new SocketInfo(false, false, -1);
        }

        var fields = result.StdOut.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 2 || !int.TryParse(fields[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
        {
            return new SocketInfo(false, false, -1);
        }

        var type = string.Join(' ', fields[..^1]).ToLowerInvariant();
        return new SocketInfo(true, type.Contains("socket", StringComparison.Ordinal), uid);
    }

    public int? CurrentUid()
    {
        ProcessResult result = process.Run(new ProcessRequest(
            "/bin/sh",
            ["-c", "id -u"],
            Directory.GetCurrentDirectory(),
            ProcessTimeouts.ProbeMilliseconds));
        if (!result.Succeeded)
        {
            return null;
        }

        return int.TryParse(result.StdOut.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var uid)
            ? uid
            : null;
    }

    public bool CanWrite(string path)
    {
        ProcessResult result = process.Run(new ProcessRequest(
            "/bin/sh",
            ["-c", "test -w \"$1\"", "oc-fleet-write", path],
            Directory.GetCurrentDirectory(),
            ProcessTimeouts.ProbeMilliseconds));
        return result.Succeeded;
    }
}

internal sealed class UnixChannelClient(int timeoutMilliseconds = ProcessTimeouts.ChannelMilliseconds) : IChannelClient
{
    public string? ReadChannel(string path, string nonce)
    {
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.ReceiveTimeout = timeoutMilliseconds;
            socket.SendTimeout = timeoutMilliseconds;
            socket.Connect(new UnixDomainSocketEndPoint(path));
            var request = Encoding.UTF8.GetBytes(nonce + "\n");
            socket.Send(request);
            var buffer = new byte[4096];
            using var response = new MemoryStream();
            while (response.Length < 65_536)
            {
                if (!socket.Poll(timeoutMilliseconds * 1000, SelectMode.SelectRead))
                {
                    return null;
                }

                var count = socket.Receive(buffer);
                if (count == 0)
                {
                    break;
                }

                var newline = Array.IndexOf(buffer, (byte)'\n', 0, count);
                if (newline >= 0)
                {
                    response.Write(buffer, 0, newline);
                    break;
                }

                response.Write(buffer, 0, count);
            }

            if (response.Length == 0)
            {
                return null;
            }

            return Encoding.UTF8.GetString(response.ToArray());
        }
        catch (Exception error) when (error is SocketException or IOException or ObjectDisposedException)
        {
            return null;
        }
    }
}

internal sealed class SystemGuestHostProbe : IGuestHostProbe
{
    private readonly IProcessPort _process;
    private readonly bool _darwin;

    public SystemGuestHostProbe(IProcessPort process, string? systemName = null)
    {
        _process = process;
        SystemName = systemName ?? CurrentSystemName(
            OperatingSystem.IsMacOS(),
            OperatingSystem.IsLinux(),
            RuntimeInformation.OSDescription);
        _darwin = SystemName == "Darwin";
    }

    public string SystemName { get; }

    internal static string CurrentSystemName(bool isMacOS, bool isLinux, string description)
    {
        if (isMacOS)
        {
            return "Darwin";
        }

        if (isLinux)
        {
            return "Linux";
        }

        return description.Split(' ')[0];
    }

    public string? ReadMacVirtualization()
    {
        if (!_darwin)
        {
            return null;
        }

        ProcessResult result = _process.Run(new ProcessRequest(
            "sysctl",
            ["-n", "kern.hv_vmm_present"],
            Directory.GetCurrentDirectory(),
            ProcessTimeouts.ProbeMilliseconds));
        return result.Succeeded && result.StdOut.Trim() == "1" ? "hypervisor" : null;
    }

    public string? ReadTextFile(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}

internal sealed class ProcessPathResolver(IProcessPort process) : IPathResolver
{
    public string Canonical(string path)
    {
        var full = Path.GetFullPath(path);
        var suffix = new Stack<string>();
        var existing = full;
        while (!File.Exists(existing) && !Directory.Exists(existing))
        {
            suffix.Push(Path.GetFileName(existing));
            existing = Path.GetDirectoryName(existing)!;
        }

        var canonicalBase = ResolveExisting(existing);
        return suffix.Count == 0 ? canonicalBase : Path.Combine([canonicalBase, .. suffix]);
    }

    private string ResolveExisting(string path)
    {
        ProcessResult result = process.Run(new ProcessRequest(
            "/bin/sh",
            ["-c", "cd \"$1\" 2>/dev/null && pwd -P || printf '%s' \"$1\"", "oc-fleet-realpath", path],
            Directory.GetCurrentDirectory(),
            ProcessTimeouts.ProbeMilliseconds));
        return result.Succeeded ? result.StdOut.TrimEnd('\n') : path;
    }
}
