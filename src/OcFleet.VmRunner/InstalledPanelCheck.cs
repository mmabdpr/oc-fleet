using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OcFleet.VmRunner;

internal sealed class InstalledPanelException(string message) : VmRunnerException("installed_panel_failed", message);

internal sealed record UiElement(
    string Id,
    int Num,
    double X,
    double Y,
    double Width,
    double Height,
    bool Focusable,
    bool Focused,
    bool Clickable,
    bool Editor);

internal sealed record UiNode(
    string Id,
    string? Parent,
    string Role,
    string? Label,
    int Element,
    bool Focused,
    bool Selected,
    bool Expanded);

internal sealed record UiSnapshot(IReadOnlyList<UiNode> Nodes);

internal sealed record UiState(IReadOnlyList<UiElement> Elements);

internal sealed record CapturedImage(string Format, int Width, int Height, double Scale, byte[] Data);

internal interface IDriveClient : IDisposable
{
    void Handshake();

    UiState State();

    UiSnapshot Snapshot();

    bool Matches(string text);

    void Type(string text);

    void Press(string key, bool ctrl = false, bool shift = false, bool command = false);

    void Click(UiNode node);

    void Scroll(int x, int y, string direction);

    void Resize(int width, int height);

    CapturedImage Capture();
}

internal sealed class DriveClient : IDriveClient
{
    private static readonly string[] RequiredCapabilities =
    [
        "ui.type",
        "ui.press",
        "ui.enter",
        "ui.arrow",
        "ui.focus",
        "ui.click",
        "ui.click.semantic",
        "ui.mouse",
        "ui.resize",
        "ui.matches",
        "ui.state",
        "ui.snapshot",
        "ui.captureImage",
    ];

    private static readonly int[] OfferedVersions = [1];

    private readonly Uri _endpoint;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _requestTimeout;
    private readonly ClientWebSocket _socket = new();
    private int _nextId;
    private bool _connected;
    private bool _disposed;

    public DriveClient(Uri endpoint, TimeSpan? requestTimeout = null, TimeSpan? connectTimeout = null)
    {
        if (!endpoint.IsAbsoluteUri
            || endpoint.Scheme != "ws"
            || endpoint.Host != "127.0.0.1"
            || endpoint.Port <= 0)
        {
            throw new InstalledPanelException(
                $"OpenCode Drive endpoint must be a ws://127.0.0.1:<port> address, found '{endpoint}'");
        }

        _endpoint = endpoint;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(30);
        _connectTimeout = connectTimeout ?? _requestTimeout;
    }

    public void Handshake()
    {
        if (_connected)
        {
            throw new InstalledPanelException("OpenCode Drive handshake was already completed");
        }

        Run("OpenCode Drive connect", _connectTimeout, token => _socket.ConnectAsync(_endpoint, token));
        JsonElement result = Call(
            "simulation.handshake",
            new
            {
                client = new { name = "oc-fleet-vm-runner", version = "1" },
                expectedRole = "ui",
                offeredVersions = OfferedVersions,
                requiredCapabilities = RequiredCapabilities,
                optionalCapabilities = Array.Empty<string>(),
            });
        ValidateHandshake(result);
        _connected = true;
    }

    public UiState State()
    {
        JsonElement result = Call("ui.state", null);
        return Parse("ui.state", () => new UiState(
            result.GetProperty("elements")
                .EnumerateArray()
                .Select(element => new UiElement(
                    element.GetProperty("id").GetString()!,
                    element.GetProperty("num").GetInt32(),
                    element.GetProperty("x").GetDouble(),
                    element.GetProperty("y").GetDouble(),
                    element.GetProperty("width").GetDouble(),
                    element.GetProperty("height").GetDouble(),
                    element.GetProperty("focusable").GetBoolean(),
                    element.GetProperty("focused").GetBoolean(),
                    element.GetProperty("clickable").GetBoolean(),
                    element.GetProperty("editor").GetBoolean()))
                .ToArray()));
    }

    public UiSnapshot Snapshot()
    {
        JsonElement result = Call("ui.snapshot", null);
        return Parse("ui.snapshot", () =>
        {
            if (result.GetProperty("format").GetString() != "opencode-ui-snapshot-v1")
            {
                throw new InvalidOperationException("unexpected snapshot format");
            }

            return new UiSnapshot(
                result.GetProperty("nodes")
                    .EnumerateArray()
                    .Select(node => new UiNode(
                        node.GetProperty("id").GetString()!,
                        OptionalString(node, "parent"),
                        node.GetProperty("role").GetString()!,
                        OptionalString(node, "label"),
                        node.GetProperty("element").GetInt32(),
                        OptionalBool(node, "focused"),
                        OptionalBool(node, "selected"),
                        OptionalBool(node, "expanded")))
                    .ToArray());
        });
    }

    public bool Matches(string text)
    {
        JsonElement result = Call("ui.matches", new { text });
        return Parse("ui.matches", () => result.GetBoolean());
    }

    public void Type(string text)
    {
        _ = Call("ui.type", new { text });
    }

    public void Press(string key, bool ctrl = false, bool shift = false, bool command = false)
    {
        object modifiers = command
            ? new { ctrl, shift, super = true }
            : new { ctrl, shift };
        _ = Call("ui.press", new { key, modifiers });
    }

    public void Click(UiNode node)
    {
        _ = Call(
            "ui.click",
            new
            {
                target = node.Element,
                x = 0,
                y = 0,
                semantic = new { id = node.Id },
            });
    }

    public void Scroll(int x, int y, string direction)
    {
        _ = Call("ui.mouse", new { action = "scroll", x, y, direction });
    }

    public void Resize(int width, int height)
    {
        _ = Call("ui.resize", new { cols = width, rows = height });
    }

    public CapturedImage Capture()
    {
        JsonElement result = Call("ui.captureImage", null);
        return Parse("ui.captureImage", () =>
        {
            if (result.GetProperty("format").GetString() != "png")
            {
                throw new InvalidOperationException("unexpected capture format");
            }

            var data = result.GetProperty("data").GetString()!;
            return new CapturedImage(
                "png",
                result.GetProperty("width").GetInt32(),
                result.GetProperty("height").GetInt32(),
                result.GetProperty("scale").GetDouble(),
                Convert.FromBase64String(data));
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _socket.Dispose();
    }

    private static void ValidateHandshake(JsonElement result)
    {
        try
        {
            if (result.GetProperty("protocolVersion").GetInt32() != 1)
            {
                throw new InstalledPanelException("OpenCode Drive handshake returned an unsupported protocol version");
            }

            if (result.GetProperty("role").GetString() != "ui")
            {
                throw new InstalledPanelException("OpenCode Drive handshake did not accept the ui role");
            }

            JsonElement server = result.GetProperty("server");
            if (server.GetProperty("name").GetString() != "opencode-rune"
                || server.GetProperty("version").GetString() != InstalledPanelCheck.ExpectedVersion)
            {
                throw new InstalledPanelException("OpenCode Drive handshake identified an unexpected server");
            }

            var capabilities = result.GetProperty("capabilities")
                .EnumerateArray()
                .Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString()!)
                .ToHashSet(StringComparer.Ordinal);
            if (Array.Exists(RequiredCapabilities, capability => !capabilities.Contains(capability)))
            {
                throw new InstalledPanelException("OpenCode Drive handshake is missing required capabilities");
            }

            if (result.GetProperty("surface").GetString() != "image")
            {
                throw new InstalledPanelException("OpenCode Drive handshake did not offer the image surface");
            }
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException)
        {
            throw new InstalledPanelException($"OpenCode Drive handshake response is invalid: {error.Message}");
        }
    }

    private JsonElement Call(string method, object? parameters)
    {
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = ++_nextId,
            ["method"] = method,
        };
        if (parameters is not null)
        {
            request["params"] = JsonSerializer.SerializeToNode(parameters);
        }

        var payload = Encoding.UTF8.GetBytes(request.ToJsonString());
        Run($"OpenCode Drive {method}", _requestTimeout, token => _socket.SendAsync(
            payload,
            WebSocketMessageType.Text,
            endOfMessage: true,
            token));
        var response = Run($"OpenCode Drive {method}", _requestTimeout, token => ReceiveMessageAsync(token));
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(response);
        }
        catch (JsonException error)
        {
            throw new InstalledPanelException($"OpenCode Drive {method} returned malformed JSON: {error.Message}");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InstalledPanelException($"OpenCode Drive {method} returned a non-object response");
            }

            if (root.TryGetProperty("error", out JsonElement error))
            {
                if (error.ValueKind != JsonValueKind.Object)
                {
                    throw new InstalledPanelException($"OpenCode Drive {method} returned an invalid error envelope");
                }

                if (!error.TryGetProperty("message", out JsonElement detail))
                {
                    throw new InstalledPanelException($"OpenCode Drive {method} failed: unknown error");
                }

                var message = detail.ValueKind switch
                {
                    JsonValueKind.String => detail.ToString(),
                    JsonValueKind.Null => "unknown error",
                    _ => throw new InstalledPanelException(
                        $"OpenCode Drive {method} returned an invalid error message"),
                };
                throw new InstalledPanelException($"OpenCode Drive {method} failed: {message}");
            }

            if (!root.TryGetProperty("result", out JsonElement result))
            {
                throw new InstalledPanelException($"OpenCode Drive {method} returned no result");
            }

            return result.Clone();
        }
    }

    private async Task<string> ReceiveMessageAsync(CancellationToken token)
    {
        var buffer = new byte[81920];
        using var message = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult received = await _socket.ReceiveAsync(buffer, token);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                throw new InstalledPanelException("OpenCode Drive closed the connection");
            }

            await message.WriteAsync(buffer.AsMemory(0, received.Count), token);
            if (received.EndOfMessage)
            {
                return Encoding.UTF8.GetString(message.ToArray());
            }
        }
    }

    private static void Run(string action, TimeSpan limit, Func<CancellationToken, Task> operation) =>
        Run<object?>(action, limit, async token =>
        {
            await operation(token);
            return null;
        });

    private static T Run<T>(string action, TimeSpan limit, Func<CancellationToken, Task<T>> operation)
    {
        using var timeout = new CancellationTokenSource(limit);
        try
        {
            return operation(timeout.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new InstalledPanelException($"{action} timed out");
        }
        catch (WebSocketException error)
        {
            throw new InstalledPanelException($"{action} failed: {error.Message}");
        }
    }

    private static T Parse<T>(string method, Func<T> parse)
    {
        try
        {
            return parse();
        }
        catch (Exception error) when (error is KeyNotFoundException
            or InvalidOperationException
            or FormatException)
        {
            throw new InstalledPanelException($"OpenCode Drive {method} returned an invalid result: {error.Message}");
        }
    }

    private static string? OptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool OptionalBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.GetBoolean();
}

internal sealed class InstalledPanelCheck(
    string repoRoot,
    IProcessPort process,
    IHostGuard guard,
    IWaiter waiter,
    TextWriter output,
    Func<Uri, IDriveClient>? driveFactory = null)
{
    internal const string Surface = "installed-panel";
    internal const string ExpectedVersion = "2.6.1";
    internal const string TeardownReceipt = "installed-panel: teardown=verified";
    private const string ExpectedOsVersion = "26.04";
    private const string ExpectedSessionTitle = "Greeting";
    private const string LauncherPath = "/usr/bin/opencode";
    private const string CliPath = "/usr/share/opencode/opencode-cli";
    private const string MacBundlePath = "/Applications/OpenCode.app";
    private const string MacLauncherPath = MacBundlePath + "/Contents/MacOS/OpenCode";
    private const string MacCliPath = MacBundlePath + "/Contents/Resources/opencode-cli";
    private const string MacBundleIdentifier = "ai.opencode.desktop";
    private const string MacPublisherRequirement =
        "-R=anchor apple generic and certificate leaf[subject.OU] = \"5NZ4Q7NXJ4\"";
    private const int MinimumMacOsMajorVersion = 13;
    private const string MacServerScript =
        "set -m; \"$1\" serve --hostname 127.0.0.1 --port 0 > \"$2\" 2>&1 & "
        + "printf '%s\\n' \"$!\" > \"$3\"; wait \"$!\"";
    private const string MacDesktopScript =
        "set -m; \"$1\" --server \"$2\" --directory \"$3\" > \"$4\" 2>&1 & "
        + "printf '%s\\n' \"$!\" > \"$5\"; wait \"$!\"";
    private const string ExpectedArchitecture = "arm64";
    private const string DriveInstance = "oc-fleet-installed-panel";
    private const int WideWidth = 1600;
    private const int WideHeight = 1000;
    private const int NarrowWidth = 760;
    private const int NarrowHeight = 900;
    private const int WaitAttempts = 60;
    private const int StartupAttempts = 120;
    private const int TeardownAttempts = 20;
    private const int TeardownTermAttempts = 10;
    private const string PanelRootEnvironment = "OC_FLEET_PANEL_ROOT";
    private static readonly TimeSpan TeardownPollInterval = TimeSpan.FromMilliseconds(250);
    private const string MissingBoardGuidance =
        "Fleet is not initialized in this workspace. Create a board with the fleet_init tool, then choose Check again.";
    private const string FleetBoardTitle = "Fleet board";
    private const string TaskDetailsTitle = "Task details";
    private const string BacklogCardTitle = "Backlog card 01";
    private const string ReadyCardTitle = "Ready card 01";

    private static readonly string[] RequiredTools =
    [
        "dbus-run-session",
        "git",
        "node",
        "npm",
        "dotnet",
        "zsh",
        "setsid",
    ];

    private static readonly string[] MacRequiredTools =
    [
        "git",
        "node",
        "npm",
        "dotnet",
        "zsh",
    ];

    private static readonly Regex ServerEndpointPattern = new(
        @"server listening on (http://127\.0\.0\.1:\d+)",
        RegexOptions.CultureInvariant);

    private static readonly Regex DriveEndpointPattern = new(
        @"rune-drive:\s+(?:serving\s+)?ws://127\.0\.0\.1:(\d+)",
        RegexOptions.CultureInvariant);

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private sealed record GuestProbe(string OsId, string OsVersion, string Architecture, string PackageVersion)
    {
        public bool IsMacOs => OsId == "macos";

        public string Launcher => IsMacOs ? MacLauncherPath : LauncherPath;
    }

    private sealed record ProcessEntry(int Pid, int SessionId);

    private sealed class LaunchedProcess(string label, IProcessHandle handle)
    {
        public string Label { get; } = label;

        public IProcessHandle Handle { get; } = handle;

        // The Linux launcher leads its own session; on macOS this becomes the child's process group.
        public int SessionId { get; set; } = handle.Id;

        public string? PidFile { get; init; }

        public bool SessionVerified { get; set; }
    }

    private sealed record ProfileLayout(
        string Root,
        string Home,
        string ConfigHome,
        string DataHome,
        string StateHome,
        string CacheHome,
        string RuntimeDir,
        string Temp,
        string Workspace,
        string ConfigDirectory)
    {
        public Dictionary<string, string> Environment(string? buildStamp = null)
        {
            var environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["HOME"] = Home,
                ["XDG_CONFIG_HOME"] = ConfigHome,
                ["XDG_DATA_HOME"] = DataHome,
                ["XDG_STATE_HOME"] = StateHome,
                ["XDG_CACHE_HOME"] = CacheHome,
                ["XDG_RUNTIME_DIR"] = RuntimeDir,
                ["TMPDIR"] = Temp,
            };
            if (buildStamp is not null)
            {
                environment["OC_FLEET_BUILD_STAMP"] = buildStamp;
            }

            return environment;
        }
    }

    private bool _macOs;

    internal IDriveClient CreateDriveClient(Uri endpoint)
    {
        if (driveFactory is not null)
        {
            return driveFactory(endpoint);
        }

        return new DriveClient(endpoint);
    }

    public int Probe()
    {
        GuestProbe probe = ProbeGuest();
        output.WriteLine(
            $"installed-panel: guest {probe.OsId} {probe.OsVersion} {probe.Architecture}; "
            + $"opencode {probe.PackageVersion}; launcher {probe.Launcher}; desktop tools ready");
        return 0;
    }

    public int Run(string evidenceDirectory, string buildStamp)
    {
        GuestProbe probe;
        try
        {
            RequireAttestation();
            probe = ProbeGuest();
            _macOs = probe.IsMacOs;
        }
        catch
        {
            output.WriteLine(TeardownReceipt);
            throw;
        }

        string evidenceRoot = Path.GetFullPath(evidenceDirectory);
        string parent = Path.GetDirectoryName(Path.GetFullPath(repoRoot))!;
        string tempRoot = Path.Combine(parent, $"installed-panel-{Guid.NewGuid():N}");
        var log = new List<string>
        {
            $"guest_os={probe.OsId} {probe.OsVersion}",
            $"guest_arch={probe.Architecture}",
            $"opencode_version={probe.PackageVersion}",
            $"launcher={probe.Launcher}",
            $"build_stamp={buildStamp}",
        };
        ProfileLayout? profile = null;
        var launched = new List<LaunchedProcess>();
        IDriveClient? drive = null;
        VmRunnerException? failure = null;
        var cleanupFailures = new List<string>();
        var teardownVerified = false;
        try
        {
            try
            {
                _ = Directory.CreateDirectory(evidenceRoot);
                _ = Directory.CreateDirectory(tempRoot);
                profile = CreateProfile(Path.Combine(tempRoot, "profile"));
                InstallPlugin(profile, buildStamp, log);
                log.Add("plugin_install=ok");
                Uri endpoint = StartUi(profile, launched, log);
                drive = CreateDriveClient(endpoint);
                drive.Handshake();
                log.Add("drive_handshake=ok");
                VerifyInstalledPanel(profile, drive, evidenceRoot, log);
            }
            catch (VmRunnerException exception)
            {
                failure = exception;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failure = new InstalledPanelException(
                    $"installed-panel file operation failed: {exception.Message}");
            }
            catch (Exception exception)
            {
                failure = new InstalledPanelException(
                    $"installed-panel failed unexpectedly: {exception.Message}");
            }
        }
        finally
        {
            teardownVerified = CleanupRun(drive, profile, evidenceRoot, launched, cleanupFailures, log);
        }

        if (teardownVerified)
        {
            output.WriteLine(TeardownReceipt);
            DeleteDirectory(tempRoot, cleanupFailures, log);
        }

        return FinishRun(evidenceRoot, failure, cleanupFailures, log);
    }

    private bool CleanupRun(
        IDriveClient? drive,
        ProfileLayout? profile,
        string evidenceRoot,
        List<LaunchedProcess> launched,
        List<string> cleanupFailures,
        List<string> log)
    {
        var teardownVerified = false;
        try
        {
            DisposeDrive(drive, cleanupFailures, log);
        }
        finally
        {
            teardownVerified = CopyAndTeardown(profile, evidenceRoot, launched, cleanupFailures, log);
        }

        return teardownVerified;
    }

    private bool CopyAndTeardown(
        ProfileLayout? profile,
        string evidenceRoot,
        List<LaunchedProcess> launched,
        List<string> cleanupFailures,
        List<string> log)
    {
        if (profile is null)
        {
            return true;
        }

        var teardownSucceeded = false;
        try
        {
            CopyEvidenceSafely(profile, evidenceRoot, cleanupFailures, log);
        }
        finally
        {
            teardownSucceeded = TeardownSafely(profile, launched, cleanupFailures, log);
        }

        return teardownSucceeded;
    }

    private int FinishRun(
        string evidenceRoot,
        VmRunnerException? failure,
        List<string> cleanupFailures,
        List<string> log)
    {
        VmRunnerException? finalFailure = failure;
        if (finalFailure is null && cleanupFailures.Count > 0)
        {
            finalFailure = new InstalledPanelException(
                "cleanup failed: " + string.Join("; ", cleanupFailures));
        }

        if (finalFailure is not null)
        {
            log.Add($"failure={finalFailure.Message}");
        }

        try
        {
            WriteEvidence(evidenceRoot, log);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InstalledPanelException(
                finalFailure is null
                    ? $"write run evidence failed: {error.Message}"
                    : $"{finalFailure.Message}; write run evidence failed: {error.Message}");
        }

        if (finalFailure is not null)
        {
            throw finalFailure;
        }

        output.WriteLine($"installed-panel: verified installed Desktop panel; evidence is in {evidenceRoot}");
        return 0;
    }

    private static void DisposeDrive(
        IDriveClient? drive,
        List<string> cleanupFailures,
        List<string> log)
    {
        if (drive is null)
        {
            return;
        }

        try
        {
            drive.Dispose();
        }
        catch (Exception error)
        {
            RecordCleanupFailure(cleanupFailures, log, "dispose-drive", error.Message);
        }
    }

    private static void CopyEvidenceSafely(
        ProfileLayout profile,
        string evidenceRoot,
        List<string> cleanupFailures,
        List<string> log)
    {
        try
        {
            CopyEvidence(profile, evidenceRoot, log);
        }
        catch (Exception error)
        {
            RecordCleanupFailure(cleanupFailures, log, "collect-logs", error.Message);
        }
    }

    private bool TeardownSafely(
        ProfileLayout profile,
        List<LaunchedProcess> launched,
        List<string> cleanupFailures,
        List<string> log)
    {
        try
        {
            Teardown(profile, launched, log);
            return true;
        }
        catch (Exception error)
        {
            RecordCleanupFailure(cleanupFailures, log, "teardown", error.Message);
            return false;
        }
    }

    private static void RecordCleanupFailure(
        List<string> cleanupFailures,
        List<string> log,
        string stage,
        string message)
    {
        cleanupFailures.Add($"{stage}: {message}");
        log.Add($"cleanup_error={stage}: {message}");
    }

    private void RequireAttestation()
    {
        GuardResult result = guard.Verify(Surface);
        if (result.ExitCode != 0)
        {
            throw new InstalledPanelException(result.StandardError ?? "installed-panel is not isolated");
        }
    }

    private GuestProbe ProbeGuest()
    {
        ProcessResult kernel = Require(
            process.Run(new ProcessRequest("uname", ["-s"], repoRoot, ProcessTimeouts.ProbeMilliseconds)),
            "read guest kernel");
        return kernel.StdOut.Trim() == "Darwin" ? ProbeMacOsGuest() : ProbeUbuntuGuest();
    }

    private GuestProbe ProbeMacOsGuest()
    {
        string osVersion = ReadValue("sw_vers", ["-productVersion"], "read guest operating system");
        if (!int.TryParse(osVersion.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out int major)
            || major < MinimumMacOsMajorVersion)
        {
            throw new InstalledPanelException(
                $"installed-panel requires macOS {MinimumMacOsMajorVersion} or later, found '{osVersion}'");
        }

        string arch = ReadValue("uname", ["-m"], "read guest architecture");
        if (arch != ExpectedArchitecture)
        {
            throw new InstalledPanelException(
                $"installed-panel requires an {ExpectedArchitecture} guest, found '{arch}'");
        }

        RequireBundleValue("CFBundleIdentifier", MacBundleIdentifier, "bundle identifier");
        RequireBundleValue("CFBundleShortVersionString", ExpectedVersion, "bundle version");
        string cliVersion = ReadValue("cat", [MacCliPath + ".version"], "read OpenCode CLI version");
        if (cliVersion != ExpectedVersion)
        {
            throw new InstalledPanelException(
                $"OpenCode CLI version must be '{ExpectedVersion}', found '{cliVersion}'");
        }

        RequireExecutable(MacLauncherPath, "OpenCode Desktop launcher");
        RequireExecutable(MacCliPath, "OpenCode CLI");
        RequireArchitectureSlice(MacLauncherPath, "OpenCode Desktop launcher");
        RequireArchitectureSlice(MacCliPath, "OpenCode CLI");
        _ = Require(
            process.Run(new ProcessRequest(
                "codesign",
                ["--verify", "--deep", "--strict", MacPublisherRequirement, MacBundlePath],
                repoRoot,
                ProcessTimeouts.CommandMilliseconds)),
            "verify OpenCode Desktop publisher signature");
        RequireTools(MacRequiredTools);
        return new GuestProbe("macos", osVersion, arch, ExpectedVersion);
    }

    private string ReadValue(string fileName, IReadOnlyList<string> arguments, string action) =>
        Require(
            process.Run(new ProcessRequest(fileName, arguments, repoRoot, ProcessTimeouts.ProbeMilliseconds)),
            action).StdOut.Trim();

    private void RequireBundleValue(string key, string expected, string label)
    {
        string actual = ReadValue(
            "plutil",
            ["-extract", key, "raw", "-o", "-", MacBundlePath + "/Contents/Info.plist"],
            $"read OpenCode Desktop {label}");
        if (actual != expected)
        {
            throw new InstalledPanelException(
                $"OpenCode Desktop {label} must be '{expected}', found '{actual}'");
        }
    }

    private void RequireArchitectureSlice(string path, string label)
    {
        string slices = ReadValue("lipo", ["-archs", path], $"read {label} architectures");
        if (!slices.Split(' ').Contains(ExpectedArchitecture, StringComparer.Ordinal))
        {
            throw new InstalledPanelException(
                $"{label} {path} has no {ExpectedArchitecture} slice: '{slices}'");
        }
    }

    private void RequireTools(string[] requiredTools)
    {
        ProcessResult tools = process.Run(new ProcessRequest(
            "/bin/sh",
            [
                "-c",
                "for tool in \"$@\"; do command -v \"$tool\" >/dev/null || { printf '%s' \"$tool\"; exit 1; }; done",
                "installed-panel",
                .. requiredTools,
            ],
            repoRoot,
            ProcessTimeouts.ProbeMilliseconds));
        if (!tools.Succeeded)
        {
            throw new InstalledPanelException($"missing desktop or build tool: {tools.StdOut.Trim()}");
        }
    }

    private GuestProbe ProbeUbuntuGuest()
    {
        ProcessResult os = Require(
            process.Run(new ProcessRequest("cat", ["/etc/os-release"], repoRoot, ProcessTimeouts.ProbeMilliseconds)),
            "read guest operating system");
        string osId = Field(os.StdOut, "ID=");
        string osVersion = Field(os.StdOut, "VERSION_ID=");
        if (osId != "ubuntu" || osVersion != ExpectedOsVersion)
        {
            throw new InstalledPanelException(
                $"installed-panel requires Ubuntu {ExpectedOsVersion} guest, "
                + $"found ID='{osId}', VERSION_ID='{osVersion}'");
        }

        ProcessResult architecture = Require(
            process.Run(new ProcessRequest("dpkg", ["--print-architecture"], repoRoot, ProcessTimeouts.ProbeMilliseconds)),
            "read guest architecture");
        var arch = architecture.StdOut.Trim();
        if (arch != ExpectedArchitecture)
        {
            throw new InstalledPanelException(
                $"installed-panel requires an {ExpectedArchitecture} guest, found '{arch}'");
        }

        ProcessResult package = Require(
            process.Run(new ProcessRequest(
                "dpkg-query",
                ["-W", "-f=${Status}|${Version}|${Architecture}", "opencode"],
                repoRoot,
                ProcessTimeouts.ProbeMilliseconds)),
            "read OpenCode Desktop package");
        string[] fields = package.StdOut.Trim().Split('|');
        if (fields.Length != 3
            || fields[0] != "install ok installed"
            || fields[1] != ExpectedVersion
            || fields[2] != ExpectedArchitecture)
        {
            throw new InstalledPanelException(
                $"OpenCode Desktop {ExpectedVersion} {ExpectedArchitecture} is not installed: '{package.StdOut.Trim()}'");
        }

        RequireExecutable(LauncherPath, "OpenCode Desktop launcher");
        RequireExecutable(CliPath, "OpenCode CLI");

        RequireTools(RequiredTools);
        return new GuestProbe(osId, osVersion, arch, fields[1]);
    }

    private void RequireExecutable(string path, string label)
    {
        ProcessResult result = process.Run(new ProcessRequest(
            "/bin/sh",
            ["-c", "test -x \"$1\"", "installed-panel", path],
            repoRoot,
            ProcessTimeouts.ProbeMilliseconds));
        if (!result.Succeeded)
        {
            throw new InstalledPanelException($"{label} {path} is not executable");
        }
    }

    private static string Field(string text, string prefix)
    {
        var line = Array.Find(
            text.Split('\n'),
            item => item.StartsWith(prefix, StringComparison.Ordinal));
        return line is null ? string.Empty : line[prefix.Length..].Trim().Trim('"');
    }

    private ProfileLayout CreateProfile(string root)
    {
        string home = Path.Combine(root, "home");
        string config = Path.Combine(home, ".config");
        string data = Path.Combine(home, ".local", "share");
        string state = Path.Combine(home, ".local", "state");
        string cache = Path.Combine(home, ".cache");
        string runtime = Path.Combine(root, "run");
        string temp = Path.Combine(root, "tmp");
        string workspace = Path.Combine(root, "workspace");
        string configDirectory = Path.Combine(config, "opencode");
        foreach (var directory in new[] { home, config, data, state, cache, runtime, temp, workspace, configDirectory })
        {
            Directory.CreateDirectory(directory);
        }

        Require(
            process.Run(new ProcessRequest(
                "chmod",
                ["700", runtime],
                root,
                ProcessTimeouts.ProbeMilliseconds)),
            "prepare isolated runtime directory");
        File.WriteAllText(
            Path.Combine(configDirectory, "opencode.json"),
            """
            {
              "$schema": "https://opencode.ai/config.json",
              "plugins": [
                { "package": "./plugins/oc-fleet" }
              ]
            }
            """ + "\n",
            new UTF8Encoding(false));
        var profile = new ProfileLayout(root, home, config, data, state, cache, runtime, temp, workspace, configDirectory);
        Dictionary<string, string> environment = profile.Environment();
        environment["GIT_CONFIG_NOSYSTEM"] = "1";
        environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        Require(
            process.Run(new ProcessRequest(
                "git",
                ["init", "-q", "-b", "main"],
                workspace,
                ProcessTimeouts.ProbeMilliseconds,
                environment)),
            "initialize isolated workspace");
        File.WriteAllText(
            Path.Combine(workspace, "README.md"),
            "# Generic installed-panel workspace\n",
            new UTF8Encoding(false));
        Require(
            process.Run(new ProcessRequest(
                "git",
                ["add", "README.md"],
                workspace,
                ProcessTimeouts.ProbeMilliseconds,
                environment)),
            "stage generic workspace file");
        Require(
            process.Run(new ProcessRequest(
                "git",
                [
                    "-c", "user.name=Installed Panel",
                    "-c", "user.email=installed-panel@example.invalid",
                    "-c", "commit.gpgsign=false",
                    "commit", "-q", "-m", "Initial generic workspace",
                ],
                workspace,
                ProcessTimeouts.ProbeMilliseconds,
                environment)),
            "commit generic workspace");
        return profile;
    }

    private void InstallPlugin(ProfileLayout profile, string buildStamp, List<string>? log)
    {
        Dictionary<string, string> environment = profile.Environment(buildStamp);
        ProcessResult install = Require(
            process.Run(new ProcessRequest("bash", ["install.sh"], repoRoot, ProcessTimeouts.CommandMilliseconds, environment)),
            "install oc-fleet plugin");
        ProcessResult verify = Require(
            process.Run(new ProcessRequest("bash", ["install.sh", "--verify"], repoRoot, ProcessTimeouts.CommandMilliseconds, environment)),
            "verify oc-fleet plugin");
        if (log is not null)
        {
            log.Add("install_stdout=" + install.StdOut.Trim());
            log.Add("verify_stdout=" + verify.StdOut.Trim());
        }
    }

    private Uri StartUi(
        ProfileLayout profile,
        List<LaunchedProcess> launched,
        List<string> log)
    {
        WriteDriveManifest(profile);
        var password = Guid.NewGuid().ToString("N");
        var serverLog = Path.Combine(profile.Root, "server.log");
        File.WriteAllText(serverLog, string.Empty, new UTF8Encoding(false));
        Dictionary<string, string> serverEnvironment = profile.Environment();
        serverEnvironment["OPENCODE_SERVER_PASSWORD"] = password;
        serverEnvironment["OPENCODE_DISABLE_MODELS_FETCH"] = "1";
        var serverPidFile = Path.Combine(profile.Root, "server.pid");
        StartOwned(
            _macOs
                ? [MacServerScript, "installed-panel", MacCliPath, serverLog, serverPidFile]
                :
                [
                    "exec setsid \"$1\" serve --hostname 127.0.0.1 --port 0 > \"$2\" 2>&1",
                    "installed-panel",
                    CliPath,
                    serverLog,
                ],
            profile,
            serverEnvironment,
            "server",
            serverPidFile,
            launched);
        string serverUrl = WaitForServer(serverLog);
        log.Add($"server={serverUrl}");
        var appLog = Path.Combine(profile.Root, "app.log");
        File.WriteAllText(appLog, string.Empty, new UTF8Encoding(false));
        Dictionary<string, string> launchEnvironment = profile.Environment();
        launchEnvironment["RUNE_DIRS_ROOT"] = profile.Root;
        launchEnvironment["OPENCODE_DRIVE"] = DriveInstance;
        launchEnvironment["OPENCODE_SERVER_PASSWORD"] = password;
        launchEnvironment["OPENCODE_DISABLE_MODELS_FETCH"] = "1";
        var appPidFile = Path.Combine(profile.Root, "app.pid");
        StartOwned(
            _macOs
                ? [MacDesktopScript, "installed-panel", MacLauncherPath, serverUrl, profile.Workspace, appLog, appPidFile]
                :
                [
                    "exec setsid dbus-run-session -- \"$1\" --server \"$2\" --directory \"$3\" > \"$4\" 2>&1",
                    "installed-panel",
                    LauncherPath,
                    serverUrl,
                    profile.Workspace,
                    appLog,
                ],
            profile,
            launchEnvironment,
            "desktop",
            appPidFile,
            launched);
        Uri endpoint = WaitForDrive(appLog);
        log.Add($"drive_endpoint={endpoint.GetLeftPart(UriPartial.Authority)}");
        return endpoint;
    }

    private static void WriteDriveManifest(ProfileLayout profile)
    {
        string directory = Path.Combine(profile.StateHome, "opencode-drive", "instances");
        Directory.CreateDirectory(directory);
        var manifest = new JsonObject
        {
            ["endpoints"] = new JsonObject { ["ui"] = "ws://127.0.0.1:0" },
            ["viewport"] = new JsonObject { ["cols"] = WideWidth, ["rows"] = WideHeight },
            ["display"] = new JsonObject { ["scale"] = 1, ["theme"] = "dark" },
        };
        File.WriteAllText(
            Path.Combine(directory, DriveInstance + ".json"),
            manifest.ToJsonString(),
            new UTF8Encoding(false));
    }

    private string WaitForServer(string serverLog)
    {
        for (var attempt = 0; attempt < StartupAttempts; attempt++)
        {
            Match match = ServerEndpointPattern.Match(ReadIfExists(serverLog));
            if (match.Success)
            {
                return match.Groups[1].Value;
            }

            waiter.Sleep(TimeSpan.FromMilliseconds(500));
        }

        throw new InstalledPanelException($"OpenCode server did not become ready: {ReadTail(serverLog)}");
    }

    private Uri WaitForDrive(string appLog)
    {
        for (var attempt = 0; attempt < StartupAttempts; attempt++)
        {
            Match match = DriveEndpointPattern.Match(ReadIfExists(appLog));
            if (match.Success)
            {
                int port = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                return new Uri($"ws://127.0.0.1:{port}/");
            }

            waiter.Sleep(TimeSpan.FromMilliseconds(500));
        }

        throw new InstalledPanelException($"OpenCode Desktop Drive endpoint did not become ready: {ReadTail(appLog)}");
    }

    private static string ReadIfExists(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return string.Empty;
        }
    }

    private static string ReadTail(string path)
    {
        string text = ReadIfExists(path).Trim();
        if (text.Length == 0)
        {
            return "(no output)";
        }

        return text.Length <= 600 ? text : text[^600..];
    }

    private void VerifyInstalledPanel(
        ProfileLayout profile,
        IDriveClient drive,
        string evidenceRoot,
        List<string> log)
    {
        UiNode enable = WaitForNode(
            drive,
            node => node.Role == "button" && LabelIs(node, "Enable"),
            "Enable plugin button",
            out _);
        Capture(drive, evidenceRoot, "00-plugin-consent.png", WideWidth, WideHeight, log);
        drive.Click(enable);
        WaitForNodeGone(
            drive,
            node => node.Role == "button" && LabelIs(node, "Enable"),
            "Enable plugin button",
            out _);
        waiter.Sleep(TimeSpan.FromSeconds(2));
        Capture(drive, evidenceRoot, "00-desktop.png", WideWidth, WideHeight, log);
        StartSession(drive);
        RenameSession(drive, log);
        string sessionTitle = ObserveSessionTitle(drive);
        log.Add($"session_title={sessionTitle}");
        OpenSettings(drive);
        string tabsLayout = ReadSelectedLayout(drive);
        if (tabsLayout != "Tabs")
        {
            throw new InstalledPanelException($"default layout was '{tabsLayout}'; expected Tabs");
        }

        Capture(drive, evidenceRoot, "12-settings.png", WideWidth, WideHeight, log);
        ClickButton(drive, "Back to app");
        _ = WaitForRoute(drive, tabsLayout, sessionTitle, "tabs route");
        RunCommand(drive, log, "Fleet: Toggle panel");
        WaitForNode(drive, node => LabelIs(node, FleetBoardTitle), "Fleet board title", out _);
        WaitForNode(drive, node => LabelIs(node, "No Fleet board in this workspace"), "missing board heading", out _);
        WaitForNode(drive, node => LabelIs(node, MissingBoardGuidance), "missing board guidance", out _);
        WaitForNode(
            drive,
            node => node.Role == "button" && LabelIs(node, "Check again"),
            "Check again button",
            out _);
        Capture(drive, evidenceRoot, "03-missing-board.png", WideWidth, WideHeight, log);
        InitializeBoard(profile, drive, evidenceRoot, log);
        SeedTasks(profile, log);
        RefreshAfterSeed(drive);
        SelectBoardView(drive);
        WaitForNode(drive, node => LabelIs(node, "Backlog"), "Backlog column", out _);
        WaitForNode(drive, node => LabelIs(node, "Ready"), "Ready column", out _);
        WaitForNode(drive, node => LabelIs(node, "In progress"), "In progress column", out _);
        WaitForNode(drive, node => LabelContains(node, BacklogCardTitle), "seeded backlog card", out _);
        WaitForNode(drive, node => LabelContains(node, ReadyCardTitle), "seeded ready card", out _);
        string wideViewport = Capture(drive, evidenceRoot, "05-columns.png", WideWidth, WideHeight, log);
        ObserveSide(drive, "tabs", tabsLayout, sessionTitle, "Popup", expectedFocusable: true, wideViewport, log);
        CaptureTaskDetail(drive, evidenceRoot, log);
        ScrollBoard(drive, evidenceRoot, log);
        string tabsRouteBefore = WaitForRoute(drive, tabsLayout, sessionTitle, "tabs-popup route before");
        RunCommand(drive, log, "Fleet: Switch board view");
        PopupObservation tabsPopup = WaitForPopupScope(drive, "tabs-popup", "Side panel");
        string popupViewport = Capture(drive, evidenceRoot, "09-popup.png", WideWidth, WideHeight, log);
        PanelObservation tabsPopupObservation = ObservePopup(
            drive,
            tabsPopup,
            "tabs-popup",
            sessionTitle,
            "Side panel",
            expectedFocusable: true);
        drive.Click(tabsPopupObservation.Action);
        WaitForNodeGone(drive, node => node.Role == "dialog", "popup dialog", out _);
        string tabsRouteAfter = WaitForRoute(drive, tabsLayout, sessionTitle, "tabs-popup route after");
        LogObserved(
            log,
            "tabs-popup",
            tabsLayout,
            RouteSource(tabsLayout),
            tabsRouteBefore,
            tabsPopupObservation.PopupRoute,
            tabsRouteAfter,
            tabsPopupObservation.View,
            tabsPopupObservation.Action.Label!,
            tabsPopupObservation.Focusable,
            tabsPopupObservation.SurfaceSlug,
            popupViewport);
        WaitForNode(
            drive,
            node => node.Role == "button" && LabelIs(node, "Popup"),
            "Popup action",
            out _);
        string narrowRouteBefore = WaitForRoute(drive, tabsLayout, sessionTitle, "narrow-popup route before");
        drive.Resize(NarrowWidth, NarrowHeight);
        waiter.Sleep(TimeSpan.FromSeconds(2));
        Capture(drive, evidenceRoot, "10-narrow.png", NarrowWidth, NarrowHeight, log);
        RunCommand(drive, log, "Fleet: Toggle panel");
        PopupObservation narrowPopup = WaitForPopupScope(drive, "narrow-popup", "Popup only");
        string narrowViewport = Capture(drive, evidenceRoot, "11-narrow-popup.png", NarrowWidth, NarrowHeight, log);
        PanelObservation narrowPopupObservation = ObservePopup(
            drive,
            narrowPopup,
            "narrow-popup",
            sessionTitle,
            "Popup only",
            expectedFocusable: false);
        drive.Press("Escape");
        WaitForNodeGone(drive, node => node.Role == "dialog", "popup dialog", out _);
        waiter.Sleep(TimeSpan.FromSeconds(1));
        drive.Resize(WideWidth, WideHeight);
        waiter.Sleep(TimeSpan.FromSeconds(2));
        string narrowRouteAfter = WaitForRoute(drive, tabsLayout, sessionTitle, "narrow-popup route after");
        LogObserved(
            log,
            "narrow-popup",
            tabsLayout,
            RouteSource(tabsLayout),
            narrowRouteBefore,
            narrowPopupObservation.PopupRoute,
            narrowRouteAfter,
            narrowPopupObservation.View,
            narrowPopupObservation.Action.Label!,
            narrowPopupObservation.Focusable,
            narrowPopupObservation.SurfaceSlug,
            narrowViewport);
        ResetToSidePanel(drive, log, tabsLayout, sessionTitle);
        OpenSettings(drive);
        ClickLayout(drive, "Sidebar");
        string sidebarLayout = ReadSelectedLayout(drive);
        if (sidebarLayout != "Sidebar")
        {
            throw new InstalledPanelException($"selected layout was '{sidebarLayout}'; expected Sidebar");
        }

        Capture(drive, evidenceRoot, "13-layout-sidebar.png", WideWidth, WideHeight, log);
        ClickButton(drive, "Back to app");
        waiter.Sleep(TimeSpan.FromSeconds(2));
        SelectSidebarSession(drive, sidebarLayout, sessionTitle, evidenceRoot, log);
        RunCommand(drive, log, "Fleet: Toggle panel");
        WaitForNode(drive, node => LabelIs(node, FleetBoardTitle), "Sidebar Fleet board title", out _);
        string sidebarViewport = Capture(drive, evidenceRoot, "14-sidebar-panel.png", WideWidth, WideHeight, log);
        ObserveSide(drive, "sidebar", sidebarLayout, sessionTitle, "Popup", expectedFocusable: true, sidebarViewport, log);
        string sidebarRouteBefore = WaitForRoute(drive, sidebarLayout, sessionTitle, "sidebar-popup route before");
        RunCommand(drive, log, "Fleet: Switch board view");
        PopupObservation sidebarPopup = WaitForPopupScope(drive, "sidebar-popup", "Side panel");
        string sidebarPopupViewport = Capture(drive, evidenceRoot, "16-sidebar-popup.png", WideWidth, WideHeight, log);
        PanelObservation sidebarPopupObservation = ObservePopup(
            drive,
            sidebarPopup,
            "sidebar-popup",
            sessionTitle,
            "Side panel",
            expectedFocusable: true);
        drive.Press("Escape");
        WaitForNodeGone(drive, node => node.Role == "dialog", "popup dialog", out _);
        string sidebarRouteAfter = WaitForRoute(drive, sidebarLayout, sessionTitle, "sidebar-popup route after");
        LogObserved(
            log,
            "sidebar-popup",
            sidebarLayout,
            RouteSource(sidebarLayout),
            sidebarRouteBefore,
            sidebarPopupObservation.PopupRoute,
            sidebarRouteAfter,
            sidebarPopupObservation.View,
            sidebarPopupObservation.Action.Label!,
            sidebarPopupObservation.Focusable,
            sidebarPopupObservation.SurfaceSlug,
            sidebarPopupViewport);
    }

    private void ResetToSidePanel(
        IDriveClient drive,
        List<string> log,
        string layout,
        string sessionTitle)
    {
        RunCommand(drive, log, "Fleet: Switch board view");
        WaitForNode(
            drive,
            node => node.Role == "button" && LabelIs(node, "Popup"),
            "tabs side action after narrow popup",
            out _);
        _ = WaitForRoute(drive, layout, sessionTitle, "tabs route after narrow popup");
        waiter.Sleep(TimeSpan.FromSeconds(5));
    }

    private void OpenSettings(IDriveClient drive)
    {
        ClickButton(drive, "Settings");
        WaitForNode(drive, node => LabelIs(node, "Back to app"), "Back to app button", out _);
        WaitForNode(drive, node => LabelIs(node, "Layout"), "Layout heading", out _);
    }

    private void ClickLayout(IDriveClient drive, string layout)
    {
        UiNode node = WaitForNode(drive, candidate => LabelIs(candidate, layout), $"layout '{layout}'", out _);
        drive.Click(node);
        waiter.Sleep(TimeSpan.FromMilliseconds(500));
    }

    private static string ReadSelectedLayout(IDriveClient drive)
    {
        UiSnapshot snapshot = drive.Snapshot();
        UiNode? node = FindNode(snapshot, candidate => candidate.Selected && candidate.Label is "Tabs" or "Sidebar");
        if (node?.Label is null)
        {
            throw new InstalledPanelException($"selected layout was not observed; visible nodes: {Describe(snapshot)}");
        }

        return node.Label;
    }

    private void ClickButton(IDriveClient drive, string label)
    {
        UiNode node = WaitForNode(
            drive,
            candidate => candidate.Role == "button" && LabelIs(candidate, label),
            $"button '{label}'",
            out _);
        drive.Click(node);
        waiter.Sleep(TimeSpan.FromMilliseconds(500));
    }

    private void RunCommand(IDriveClient drive, List<string> log, string command)
    {
        drive.Press("p", ctrl: !_macOs, shift: true, command: _macOs);
        waiter.Sleep(TimeSpan.FromSeconds(1));
        drive.Type(command);
        waiter.Sleep(TimeSpan.FromMilliseconds(500));
        UiNode? result = WaitForNode(
            drive,
            node => node.Label is not null
                && node.Label.Contains(command, StringComparison.Ordinal)
                && node.Role != "textbox"
                && node.Role != "searchbox",
            $"command '{command}'",
            out _);
        drive.Click(result);
        waiter.Sleep(TimeSpan.FromSeconds(1));
        log.Add($"command={command}");
    }

    private void StartSession(IDriveClient drive)
    {
        UiNode editor = WaitForNode(
            drive,
            node => node.Role == "textbox"
                && (LabelIs(node, "prompt") || node.Id.Contains("prompt", StringComparison.Ordinal)),
            "session composer",
            out _);
        drive.Click(editor);
        waiter.Sleep(TimeSpan.FromMilliseconds(300));
        drive.Type("hello");
        waiter.Sleep(TimeSpan.FromMilliseconds(300));
        UiNode send = WaitForNode(
            drive,
            node => node.Role == "button" && LabelIs(node, "Send"),
            "session send button",
            out _);
        drive.Click(send);
        waiter.Sleep(TimeSpan.FromSeconds(2));
    }

    private void RenameSession(IDriveClient drive, List<string> log)
    {
        RunCommand(drive, log, "Rename session");
        UiNode input = WaitForNode(drive, IsRenameInput, "rename session input", out _);
        drive.Click(input);
        waiter.Sleep(TimeSpan.FromMilliseconds(300));
        drive.Press("a", ctrl: !_macOs, command: _macOs);
        drive.Type("Greeting");
        waiter.Sleep(TimeSpan.FromMilliseconds(300));
        drive.Press("Enter");
        WaitForNodeGone(drive, IsRenameInput, "rename session input", out _);
        waiter.Sleep(TimeSpan.FromMilliseconds(500));
    }

    private static bool IsRenameInput(UiNode node)
    {
        if (node.Role != "textbox")
        {
            return false;
        }

        if (node.Label is not null && node.Label.Contains("rename", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return node.Id.Contains("rename", StringComparison.OrdinalIgnoreCase);
    }

    private string ObserveSessionTitle(IDriveClient drive)
    {
        for (var attempt = 0; attempt < WaitAttempts; attempt++)
        {
            UiSnapshot snapshot = drive.Snapshot();
            UiNode? node = FindNode(
                snapshot,
                candidate => candidate.Role == "tab"
                    && candidate.Selected
                    && LabelIs(candidate, ExpectedSessionTitle));
            if (node?.Label is { } label)
            {
                return label;
            }

            waiter.Sleep(TimeSpan.FromMilliseconds(500));
        }

        throw new InstalledPanelException($"a routed session tab was not observed; visible nodes: {Describe(drive.Snapshot())}");
    }

    private void SelectSidebarSession(
        IDriveClient drive,
        string layout,
        string sessionTitle,
        string evidenceRoot,
        List<string> log)
    {
        UiNode session = WaitForNode(
            drive,
            node => LabelIs(node, sessionTitle) && node.Role != "tab",
            $"sidebar session '{sessionTitle}'",
            out _);
        drive.Click(session);
        waiter.Sleep(TimeSpan.FromSeconds(1));
        _ = WaitForRoute(drive, layout, sessionTitle, $"selected sidebar session '{sessionTitle}'");
        Capture(drive, evidenceRoot, "14-sidebar-session.png", WideWidth, WideHeight, log);
    }

    private void InitializeBoard(
        ProfileLayout profile,
        IDriveClient drive,
        string evidenceRoot,
        List<string> log)
    {
        var engine = Path.Combine(profile.DataHome, "oc-fleet", "engine", "oc-fleet-engine.dll");
        const string Request =
            "{\"id\":\"init-1\",\"method\":\"tool\",\"params\":{\"name\":\"fleet_init\",\"input\":{}}}\n";
        ProcessResult result = Require(
            process.Run(new ProcessRequest(
                "dotnet",
                [engine, "--root", profile.Workspace],
                profile.Workspace,
                ProcessTimeouts.CommandMilliseconds,
                profile.Environment(),
                new UTF8Encoding(false).GetBytes(Request))),
            "initialize installed-panel Fleet board");
        Capture(drive, evidenceRoot, "04-fleet-init.png", WideWidth, WideHeight, log);
        if (result.StdOut.Contains("\"error\"", StringComparison.Ordinal))
        {
            throw new InstalledPanelException($"installed engine rejected fleet_init: {result.StdOut.Trim()}");
        }

        var board = Path.Combine(profile.Workspace, ".fleet", "board.sqlite3");
        if (!File.Exists(board))
        {
            throw new InstalledPanelException("fleet_init did not initialize the Fleet board");
        }

        log.Add("fleet_init=board-created");
    }

    private void RefreshAfterSeed(IDriveClient drive)
    {
        UiNode? checkAgain = FindNode(
            drive.Snapshot(),
            node => node.Role == "button" && LabelIs(node, "Check again"));
        if (checkAgain is not null)
        {
            drive.Click(checkAgain);
        }
        else
        {
            UiNode refresh = WaitForNode(
                drive,
                node => node.Role == "button" && LabelIs(node, "Refresh"),
                "Refresh button",
                out _);
            drive.Click(refresh);
        }

        waiter.Sleep(TimeSpan.FromSeconds(1));
    }

    private void SelectBoardView(IDriveClient drive)
    {
        UiNode board = WaitForNode(
            drive,
            node => node.Role == "button" && LabelIs(node, "Board"),
            "Board view button",
            out _);
        drive.Click(board);
        waiter.Sleep(TimeSpan.FromMilliseconds(300));
    }

    private void CaptureTaskDetail(IDriveClient drive, string evidenceRoot, List<string> log)
    {
        UiNode card = WaitForNode(
            drive,
            node => LabelContains(node, "Backlog card 01"),
            "backlog card 01",
            out _);
        drive.Click(card);
        WaitForNode(drive, node => LabelIs(node, TaskDetailsTitle), "Task details dialog", out _);
        Capture(drive, evidenceRoot, "06-task-detail.png", WideWidth, WideHeight, log);
        drive.Press("Escape");
        WaitForNodeGone(drive, node => LabelIs(node, TaskDetailsTitle), "Task details dialog", out _);
    }

    private void ScrollBoard(IDriveClient drive, string evidenceRoot, List<string> log)
    {
        UiElement verticalBefore = WaitForStateElement(drive, "fleet-card-T-0003", "backlog card 03 for vertical scroll");
        for (var index = 0; index < 2; index++)
        {
            drive.Scroll(
                (int)(verticalBefore.X + (verticalBefore.Width / 2)),
                (int)(verticalBefore.Y + (verticalBefore.Height / 2)),
                "down");
        }

        waiter.Sleep(TimeSpan.FromMilliseconds(300));
        UiElement verticalAfter = WaitForStateElement(drive, "fleet-card-T-0003", "scrolled backlog card 03");
        if (verticalAfter.Y >= verticalBefore.Y)
        {
            throw new InstalledPanelException("backlog column did not scroll vertically");
        }

        Capture(drive, evidenceRoot, "07-column-scrolled.png", WideWidth, WideHeight, log);
        UiElement horizontalBefore = WaitForStateElement(drive, "fleet-card-T-0003", "backlog card 03 for horizontal scroll");
        for (var index = 0; index < 2; index++)
        {
            drive.Scroll(
                (int)(horizontalBefore.X + (horizontalBefore.Width / 2)),
                (int)(horizontalBefore.Y + (horizontalBefore.Height / 2)),
                "right");
        }

        waiter.Sleep(TimeSpan.FromMilliseconds(300));
        UiElement horizontalAfter = WaitForStateElement(drive, "fleet-card-T-0003", "horizontally scrolled backlog card 03");
        if (horizontalAfter.X >= horizontalBefore.X)
        {
            throw new InstalledPanelException("board did not scroll horizontally");
        }

        WaitForReviewColumn(drive);
        Capture(drive, evidenceRoot, "08-board-horizontal.png", WideWidth, WideHeight, log);
    }

    private void WaitForReviewColumn(IDriveClient drive)
    {
        UiSnapshot snapshot = drive.Snapshot();
        if (FindNode(snapshot, node => LabelIs(node, "Review")) is not null)
        {
            return;
        }

        for (var attempt = 0; attempt < WaitAttempts; attempt++)
        {
            UiElement anchor = WaitForStateElement(drive, "fleet-card-T-0003", "backlog card 03 for review scroll");
            drive.Scroll(
                (int)(anchor.X + (anchor.Width / 2)),
                (int)(anchor.Y + (anchor.Height / 2)),
                "right");
            waiter.Sleep(TimeSpan.FromMilliseconds(300));
            snapshot = drive.Snapshot();
            if (FindNode(snapshot, node => LabelIs(node, "Review")) is not null)
            {
                return;
            }
        }

        throw new InstalledPanelException(
            $"UI node 'Review column' was not observed; visible nodes: {Describe(snapshot)}");
    }


    private sealed record PopupScope(UiNode Action, UiNode Title);

    private sealed record PopupObservation(UiSnapshot Snapshot, PopupScope Scope);

    private sealed record PanelObservation(
        UiNode Action,
        string SurfaceSlug,
        string PopupRoute,
        string View,
        bool Focusable);

    private string WaitForRoute(
        IDriveClient drive,
        string layout,
        string sessionTitle,
        string description)
    {
        UiSnapshot snapshot = drive.Snapshot();
        for (var attempt = 0; attempt < WaitAttempts; attempt++)
        {
            if (FindRoute(snapshot, layout, sessionTitle) is not null)
            {
                return ReadRoute(snapshot, layout, sessionTitle, description);
            }

            waiter.Sleep(TimeSpan.FromMilliseconds(500));
            snapshot = drive.Snapshot();
        }

        return ReadRoute(snapshot, layout, sessionTitle, description);
    }

    private static UiNode? FindRoute(UiSnapshot snapshot, string layout, string sessionTitle)
    {
        bool tabs = string.Equals(layout, "Tabs", StringComparison.Ordinal);
        return FindNode(
            snapshot,
            node => node.Selected
                && LabelIs(node, sessionTitle)
                && (tabs ? node.Role == "tab" : node.Role != "tab"));
    }

    private static string ReadRoute(
        UiSnapshot snapshot,
        string layout,
        string sessionTitle,
        string description)
    {
        UiNode? route = FindRoute(snapshot, layout, sessionTitle);
        if (route?.Label is not { } label)
        {
            string source = string.Equals(layout, "Tabs", StringComparison.Ordinal)
                ? "selected tab"
                : "selected sidebar entry";
            throw new InstalledPanelException(
                $"{source} route '{sessionTitle}' was not observed for {description}; visible nodes: {Describe(snapshot)}");
        }

        return label;
    }

    private static string RouteSource(string layout) =>
        string.Equals(layout, "Tabs", StringComparison.Ordinal) ? "selected-tab" : "selected-sidebar-entry";

    private void ObserveSide(
        IDriveClient drive,
        string caseName,
        string layout,
        string sessionTitle,
        string actionLabel,
        bool expectedFocusable,
        string viewport,
        List<string> log)
    {
        UiSnapshot snapshot = drive.Snapshot();
        string routeSource = RouteSource(layout);
        string routeBefore = ReadRoute(snapshot, layout, sessionTitle, $"{caseName} route before");
        UiNode action = FindSideAction(snapshot, actionLabel, caseName);
        UiNode title = FindSideTitle(snapshot, caseName);
        string popupRoute = ReadPopupRoute(snapshot, sessionTitle, caseName);
        UiElement element = WaitForStateElement(drive, action.Id, $"action '{actionLabel}'");
        RequireFocusable(element, actionLabel, expectedFocusable);
        string routeAfter = ReadRoute(drive.Snapshot(), layout, sessionTitle, $"{caseName} route after");
        LogObserved(
            log,
            caseName,
            layout,
            routeSource,
            routeBefore,
            popupRoute,
            routeAfter,
            "side",
            action.Label!,
            element.Focusable,
            SurfaceName(title),
            viewport);
    }

    private PopupObservation WaitForPopupScope(
        IDriveClient drive,
        string caseName,
        string actionLabel)
    {
        for (var attempt = 0; attempt < WaitAttempts; attempt++)
        {
            UiSnapshot snapshot = drive.Snapshot();
            if (FindPopupScope(snapshot, actionLabel) is { } scope)
            {
                return new PopupObservation(snapshot, scope);
            }

            waiter.Sleep(TimeSpan.FromMilliseconds(500));
        }

        UiSnapshot final = drive.Snapshot();
        throw new InstalledPanelException(
            $"popup dialog with action '{actionLabel}' and Fleet board title was not observed for {caseName}; "
            + $"visible nodes: {Describe(final)}");
    }

    private PanelObservation ObservePopup(
        IDriveClient drive,
        PopupObservation popup,
        string caseName,
        string sessionTitle,
        string actionLabel,
        bool expectedFocusable)
    {
        string popupRoute = ReadPopupRoute(popup.Snapshot, sessionTitle, caseName);
        UiElement element = WaitForStateElement(drive, popup.Scope.Action.Id, $"action '{actionLabel}'");
        RequireFocusable(element, actionLabel, expectedFocusable);
        return new PanelObservation(
            popup.Scope.Action,
            SurfaceName(popup.Scope.Title),
            popupRoute,
            "popup",
            element.Focusable);
    }

    private static UiNode FindSideAction(UiSnapshot snapshot, string actionLabel, string caseName)
    {
        UiNode[] dialogs = Dialogs(snapshot);
        Dictionary<string, UiNode> byId = IndexNodes(snapshot);
        UiNode? action = FindNode(
            snapshot,
            node => node.Role == "button"
                && LabelIs(node, actionLabel)
                && !InsideAnyDialog(node, dialogs, byId));
        if (action is null)
        {
            throw new InstalledPanelException(
                $"side action '{actionLabel}' outside dialogs was not observed for {caseName}; visible nodes: {Describe(snapshot)}");
        }

        return action;
    }

    private static UiNode FindSideTitle(UiSnapshot snapshot, string caseName)
    {
        UiNode[] dialogs = Dialogs(snapshot);
        Dictionary<string, UiNode> byId = IndexNodes(snapshot);
        UiNode? title = FindNode(
            snapshot,
            node => LabelIs(node, FleetBoardTitle) && !InsideAnyDialog(node, dialogs, byId));
        if (title is null)
        {
            throw new InstalledPanelException(
                $"Fleet board surface outside dialogs was missing for {caseName}; visible nodes: {Describe(snapshot)}");
        }

        return title;
    }

    private static PopupScope? FindPopupScope(UiSnapshot snapshot, string actionLabel)
    {
        UiNode[] dialogs = Dialogs(snapshot);
        Dictionary<string, UiNode> byId = IndexNodes(snapshot);
        foreach (UiNode dialog in dialogs)
        {
            UiNode? action = null;
            UiNode? title = null;
            foreach (UiNode node in snapshot.Nodes)
            {
                if (!IsWithin(node, dialog.Id, byId))
                {
                    continue;
                }

                if (IsPopupAction(node, actionLabel))
                {
                    action = node;
                }

                if (LabelIs(node, FleetBoardTitle))
                {
                    title = node;
                }
            }

            if (action is not null && title is not null)
            {
                return new PopupScope(action, title);
            }
        }

        return null;
    }

    // A compact popup shows its view switch as an icon, so that control is also matched by id.
    private static bool IsPopupAction(UiNode node, string actionLabel) =>
        node.Role == "button"
        && (LabelIs(node, actionLabel)
            || (actionLabel == "Side panel" && node.Id == "fleet-switch-view" && LabelIs(node, "⤢")));

    private static string ReadPopupRoute(UiSnapshot snapshot, string sessionTitle, string caseName)
    {
        UiNode[] dialogs = Dialogs(snapshot);
        Dictionary<string, UiNode> byId = IndexNodes(snapshot);
        UiNode? route = null;
        foreach (UiNode node in snapshot.Nodes)
        {
            if (!LabelIs(node, sessionTitle) || !InsideAnyDialog(node, dialogs, byId))
            {
                continue;
            }

            if (!node.Selected)
            {
                throw new InstalledPanelException(
                    $"popup route '{sessionTitle}' was observed unselected for {caseName}; visible nodes: {Describe(snapshot)}");
            }

            route = node;
        }

        return route?.Label ?? "hidden";
    }

    private static UiNode[] Dialogs(UiSnapshot snapshot) =>
        snapshot.Nodes.Where(node => node.Role == "dialog").ToArray();

    private static Dictionary<string, UiNode> IndexNodes(UiSnapshot snapshot)
    {
        var byId = new Dictionary<string, UiNode>(StringComparer.Ordinal);
        foreach (UiNode node in snapshot.Nodes)
        {
            _ = byId.TryAdd(node.Id, node);
        }

        return byId;
    }

    private static bool InsideAnyDialog(
        UiNode node,
        IReadOnlyList<UiNode> dialogs,
        IReadOnlyDictionary<string, UiNode> byId) =>
        dialogs.Any(dialog => IsWithin(node, dialog.Id, byId));

    private static bool IsWithin(
        UiNode node,
        string rootId,
        IReadOnlyDictionary<string, UiNode> byId)
    {
        if (string.Equals(node.Id, rootId, StringComparison.Ordinal))
        {
            return true;
        }

        var visited = new HashSet<string>(StringComparer.Ordinal) { node.Id };
        UiNode current = node;
        while (current.Parent is { } parentId)
        {
            if (!visited.Add(parentId))
            {
                return false;
            }

            if (string.Equals(parentId, rootId, StringComparison.Ordinal))
            {
                return true;
            }

            if (!byId.TryGetValue(parentId, out UiNode? parent))
            {
                return false;
            }

            current = parent;
        }

        return false;
    }

    private static string SurfaceName(UiNode title) =>
        title.Label!.Replace(' ', '-').ToLowerInvariant();

    private static void RequireFocusable(
        UiElement element,
        string actionLabel,
        bool expectedFocusable)
    {
        if (element.Focusable != expectedFocusable)
        {
            throw new InstalledPanelException(
                $"observed action '{actionLabel}' focusable={element.Focusable.ToString().ToLowerInvariant()}; "
                + $"expected {expectedFocusable.ToString().ToLowerInvariant()}");
        }
    }

    private static void LogObserved(
        List<string> log,
        string caseName,
        string layout,
        string routeSource,
        string routeBefore,
        string popupRoute,
        string routeAfter,
        string view,
        string action,
        bool focusable,
        string surface,
        string viewport)
    {
        log.Add(
            $"observed={caseName} layout={layout} route_source={routeSource} route_before={routeBefore} "
            + $"popup_route={popupRoute} route_after={routeAfter} view={view} action={action} "
            + $"focusable={focusable.ToString().ToLowerInvariant()} surface={surface} viewport={viewport}");
    }

    private UiNode WaitForNode(
        IDriveClient drive,
        Func<UiNode, bool> predicate,
        string description,
        out UiSnapshot snapshot)
    {
        for (var attempt = 0; attempt < WaitAttempts; attempt++)
        {
            snapshot = drive.Snapshot();
            UiNode? node = FindNode(snapshot, predicate);
            if (node is not null)
            {
                return node;
            }

            waiter.Sleep(TimeSpan.FromMilliseconds(500));
        }

        snapshot = drive.Snapshot();
        throw new InstalledPanelException(
            $"UI node '{description}' was not observed; visible nodes: {Describe(snapshot)}");
    }

    private void WaitForNodeGone(
        IDriveClient drive,
        Func<UiNode, bool> predicate,
        string description,
        out UiSnapshot snapshot)
    {
        for (var attempt = 0; attempt < WaitAttempts; attempt++)
        {
            snapshot = drive.Snapshot();
            if (FindNode(snapshot, predicate) is null)
            {
                return;
            }

            waiter.Sleep(TimeSpan.FromMilliseconds(500));
        }

        snapshot = drive.Snapshot();
        throw new InstalledPanelException(
            $"UI node '{description}' remained visible; visible nodes: {Describe(snapshot)}");
    }

    private static UiNode? FindNode(UiSnapshot snapshot, Func<UiNode, bool> predicate) =>
        snapshot.Nodes.FirstOrDefault(node => predicate(node));

    private static string Describe(UiSnapshot snapshot) =>
        snapshot.Nodes.Count == 0
            ? "(no visible nodes)"
            : string.Join(
                "; ",
                snapshot.Nodes.Take(200).Select(
                    node => node.Label is null
                        ? $"{node.Role}:{node.Id}"
                        : $"{node.Role}:{node.Label} ({node.Id})"));

    private static bool LabelIs(UiNode node, string label) =>
        node.Label is not null && string.Equals(node.Label, label, StringComparison.Ordinal);

    private static bool LabelContains(UiNode node, string text) =>
        node.Label is not null && node.Label.Contains(text, StringComparison.Ordinal);

    private UiElement WaitForStateElement(IDriveClient drive, string id, string description)
    {
        for (var attempt = 0; attempt < WaitAttempts; attempt++)
        {
            UiElement? element = drive.State().Elements.FirstOrDefault(candidate => candidate.Id == id);
            if (element is not null)
            {
                return element;
            }

            waiter.Sleep(TimeSpan.FromMilliseconds(500));
        }

        throw new InstalledPanelException($"UI element '{description}' was not observed");
    }

    private static string Capture(
        IDriveClient drive,
        string evidenceRoot,
        string name,
        int expectedWidth,
        int expectedHeight,
        List<string> log)
    {
        CapturedImage image = drive.Capture();
        if (image.Format != "png")
        {
            throw new InstalledPanelException($"screenshot {name} has format '{image.Format}'");
        }

        if (image.Width != expectedWidth || image.Height != expectedHeight)
        {
            throw new InstalledPanelException(
                $"screenshot {name} has dimensions {image.Width}x{image.Height}; "
                + $"expected {expectedWidth}x{expectedHeight}");
        }

        ValidatePng(image.Data, name, expectedWidth, expectedHeight);
        File.WriteAllBytes(Path.Combine(evidenceRoot, name), image.Data);
        log.Add($"screenshot={name} bytes={image.Data.Length}");
        return $"{image.Width}x{image.Height}";
    }

    private static void ValidatePng(byte[] data, string name, int expectedWidth, int expectedHeight)
    {
        if (data.Length < 33 || !data.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature))
        {
            throw new InstalledPanelException($"screenshot {name} is not a valid PNG artifact");
        }

        int width = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16, 4));
        int height = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20, 4));
        if (width != expectedWidth || height != expectedHeight)
        {
            throw new InstalledPanelException(
                $"screenshot {name} has dimensions {width}x{height}; expected {expectedWidth}x{expectedHeight}");
        }

        if (data[24] != 8 || data[25] is not (2 or 6) || data[28] != 0)
        {
            throw new InstalledPanelException($"screenshot {name} has an unsupported PNG header");
        }
    }

    private void SeedTasks(ProfileLayout profile, List<string> log)
    {
        var requests = new List<string>();
        for (var index = 1; index <= 12; index++)
        {
            var suffix = index.ToString("D2", CultureInfo.InvariantCulture);
            requests.Add(
                "{\"id\":\"add-" + suffix + "\",\"method\":\"add\",\"params\":{"
                + "\"title\":\"Backlog card " + suffix + " with a long wrapping title for vertical scrolling\","
                + "\"body\":\"Installed-panel verification card.\","
                + "\"acceptance\":\"Renders in the backlog column.\","
                + "\"size\":\"S\",\"risk\":\"standard\"}}");
        }

        for (var index = 1; index <= 4; index++)
        {
            var suffix = index.ToString("D2", CultureInfo.InvariantCulture);
            requests.Add(
                "{\"id\":\"ready-" + suffix + "\",\"method\":\"add\",\"params\":{"
                + "\"title\":\"Ready card " + suffix + " for installed panel verification\","
                + "\"acceptance\":\"Renders in the ready column.\","
                + "\"ready\":true}}");
        }

        requests.Add("{\"id\":\"claim-1\",\"method\":\"claim\",\"params\":{\"id\":\"T-0013\",\"owner\":\"fleet-worker\"}}");
        requests.Add("{\"id\":\"block-1\",\"method\":\"block\",\"params\":{\"id\":\"T-0014\",\"reason\":\"Installed-panel blocked card\"}}");
        var engine = Path.Combine(profile.DataHome, "oc-fleet", "engine", "oc-fleet-engine.dll");
        var payload = string.Join('\n', requests) + "\n";
        ProcessResult result = Require(
            process.Run(new ProcessRequest(
                "dotnet",
                [engine, "--root", profile.Workspace],
                profile.Workspace,
                ProcessTimeouts.CommandMilliseconds,
                profile.Environment(),
                new UTF8Encoding(false).GetBytes(payload))),
            "seed installed-panel board tasks");
        if (result.StdOut.Contains("\"error\"", StringComparison.Ordinal))
        {
            throw new InstalledPanelException($"installed engine rejected seeded tasks: {result.StdOut.Trim()}");
        }

        log.Add("seeded_tasks=18");
    }

    private void StartOwned(
        IReadOnlyList<string> shellArguments,
        ProfileLayout profile,
        Dictionary<string, string> environment,
        string label,
        string pidFile,
        List<LaunchedProcess> launched)
    {
        if (_macOs)
        {
            // Keeps Foundation preferences and ~/Library lookups inside the isolated profile.
            environment["CFFIXED_USER_HOME"] = profile.Home;
        }

        IProcessHandle handle = process.Start(new ProcessRequest(
            "/bin/sh",
            ["-c", .. shellArguments],
            profile.Workspace,
            ProcessTimeouts.CommandMilliseconds,
            environment));
        var item = new LaunchedProcess(label, handle) { PidFile = _macOs ? pidFile : null };
        launched.Add(item);
        if (item.PidFile is null)
        {
            VerifySession(item);
        }
        else
        {
            VerifyProcessGroup(item, item.PidFile);
        }
    }

    private void VerifySession(LaunchedProcess launched)
    {
        List<ProcessEntry> entries = ListGuestProcesses(null);
        ProcessEntry? leader = entries.Find(entry => entry.Pid == launched.Handle.Id);
        if (leader is null)
        {
            throw new InstalledPanelException(
                $"launched {launched.Label} pid {launched.Handle.Id} was not observed in the guest process listing");
        }

        if (leader.SessionId != launched.SessionId)
        {
            throw new InstalledPanelException(
                $"launched {launched.Label} pid {launched.Handle.Id} is in session {leader.SessionId}; "
                + $"expected its own session {launched.SessionId}");
        }

        launched.SessionVerified = true;
    }

    private void VerifyProcessGroup(LaunchedProcess launched, string pidFile)
    {
        int child = WaitForChildPid(launched, pidFile);
        ProcessResult listing = Require(
            process.Run(new ProcessRequest(
                "ps",
                ["-axo", "pid=,ppid=,pgid="],
                repoRoot,
                ProcessTimeouts.ProbeMilliseconds)),
            "list guest processes");
        string[] expected =
        [
            child.ToString(CultureInfo.InvariantCulture),
            launched.Handle.Id.ToString(CultureInfo.InvariantCulture),
            child.ToString(CultureInfo.InvariantCulture),
        ];
        bool owned = Array.Exists(
            listing.StdOut.Split('\n'),
            line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries).SequenceEqual(expected));
        if (!owned)
        {
            throw new InstalledPanelException(
                $"launched {launched.Label} pid {child} is not a child of shell {launched.Handle.Id} "
                + "leading its own process group");
        }

        launched.SessionId = child;
        launched.SessionVerified = true;
    }

    private int WaitForChildPid(LaunchedProcess launched, string pidFile)
    {
        for (var attempt = 0; attempt < WaitAttempts; attempt++)
        {
            string content = ReadIfExists(pidFile);
            if (content.EndsWith('\n'))
            {
                return int.TryParse(content.AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
                    && pid > 0
                    ? pid
                    : throw new InstalledPanelException(
                        $"launched {launched.Label} reported an invalid child pid '{content.Trim()}'");
            }

            waiter.Sleep(TeardownPollInterval);
        }

        throw new InstalledPanelException($"launched {launched.Label} did not report its child pid");
    }

    private List<ProcessEntry> ListGuestProcesses(ProfileLayout? teardownProfile)
    {
        ProcessResult result = process.Run(new ProcessRequest(
            "ps",
            _macOs ? ["-axo", "pid=,pgid="] : ["-eo", "pid=,sid="],
            repoRoot,
            ProcessTimeouts.ProbeMilliseconds,
            TeardownEnvironment(teardownProfile)));
        return ParseProcessListing(result);
    }

    private static Dictionary<string, string>? TeardownEnvironment(ProfileLayout? teardownProfile) =>
        teardownProfile is null
            ? null
            : new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [PanelRootEnvironment] = teardownProfile.Root,
            };

    // A helper can leave its launch group, so an empty group alone does not prove a clean guest.
    private void RequireNoProfileProcesses(ProfileLayout profile)
    {
        ProcessResult result = Require(
            process.Run(new ProcessRequest(
                "ps",
                ["-axo", "pid=,command="],
                repoRoot,
                ProcessTimeouts.ProbeMilliseconds,
                TeardownEnvironment(profile))),
            "list guest process commands");
        string[] remaining = result.StdOut
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Contains(profile.Root, StringComparison.Ordinal))
            .Select(line => line.Split(' ')[0])
            .ToArray();
        if (remaining.Length > 0)
        {
            throw new InstalledPanelException(
                "processes still reference the isolated profile: " + string.Join(",", remaining));
        }
    }

    private static List<ProcessEntry> ParseProcessListing(ProcessResult result)
    {
        _ = Require(result, "list guest processes");
        var entries = new List<ProcessEntry>();
        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            entries.Add(ParseProcessEntry(line));
        }

        return entries;
    }

    private static ProcessEntry ParseProcessEntry(string line)
    {
        string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 2)
        {
            throw new InstalledPanelException($"guest process listing contains invalid line '{line}'");
        }

        bool validPid = int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
            && pid > 0;
        bool validSession = int.TryParse(
            fields[1],
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out int session);
        if (!validPid || !validSession)
        {
            throw new InstalledPanelException($"guest process listing contains invalid line '{line}'");
        }

        return new ProcessEntry(pid, session);
    }

    private void Teardown(ProfileLayout profile, List<LaunchedProcess> launched, List<string> log)
    {
        var failures = new List<string>();
        for (var index = launched.Count - 1; index >= 0; index--)
        {
            LaunchedProcess item = launched[index];
            try
            {
                StopOwnedProcess(profile, item, log);
            }
            catch (Exception error) when (error is InstalledPanelException or ProcessUnavailableException)
            {
                failures.Add($"{item.Label}: {error.Message}");
            }
        }

        launched.Clear();
        if (_macOs && failures.Count == 0)
        {
            RequireNoProfileProcesses(profile);
        }

        if (failures.Count > 0)
        {
            throw new InstalledPanelException(string.Join("; ", failures));
        }

        log.Add("teardown=owned-service-stopped");
    }

    private void StopOwnedProcess(ProfileLayout profile, LaunchedProcess launched, List<string> log)
    {
        try
        {
            StopTrackedHandle(launched);
            WaitForSessionEmpty(profile, launched, log);
        }
        finally
        {
            launched.Handle.Dispose();
        }
    }

    private static void StopTrackedHandle(LaunchedProcess launched)
    {
        IProcessHandle handle = launched.Handle;
        if (handle.HasExited)
        {
            return;
        }

        try
        {
            handle.Kill();
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            if (!handle.HasExited && !handle.WaitForExit(0))
            {
                throw new InstalledPanelException(
                    $"stop launched {launched.Label} pid {handle.Id} failed: {error.Message}");
            }
        }
    }

    private void WaitForSessionEmpty(ProfileLayout profile, LaunchedProcess launched, List<string> log)
    {
        for (var attempt = 0; attempt < TeardownAttempts; attempt++)
        {
            List<int> members = SessionMembers(profile, launched);
            if (SessionStopped(launched, members))
            {
                log.Add($"teardown_session={launched.Label} session={launched.SessionId} members=0");
                return;
            }

            SignalMembers(profile, launched, members, attempt);
            waiter.Sleep(TeardownPollInterval);
        }

        List<int> remaining = SessionMembers(profile, launched);
        if (SessionStopped(launched, remaining))
        {
            log.Add($"teardown_session={launched.Label} session={launched.SessionId} members=0");
            return;
        }

        if (remaining.Count > 0)
        {
            throw new InstalledPanelException(
                $"owned {launched.Label} session {launched.SessionId} still has member processes: "
                + string.Join(",", remaining));
        }

        throw new InstalledPanelException(
            $"launched {launched.Label} pid {launched.Handle.Id} did not exit within bounded teardown wait");
    }

    private static bool SessionStopped(LaunchedProcess launched, List<int> members)
    {
        if (members.Count > 0)
        {
            return false;
        }

        return launched.Handle.HasExited || launched.Handle.WaitForExit(0);
    }

    private List<int> SessionMembers(ProfileLayout profile, LaunchedProcess launched)
    {
        if (!launched.SessionVerified)
        {
            throw new InstalledPanelException(
                $"launched {launched.Label} pid {launched.Handle.Id} did not have a verified dedicated session");
        }

        return ListGuestProcesses(profile)
            .Where(entry => entry.SessionId == launched.SessionId)
            .Select(entry => entry.Pid)
            .ToList();
    }

    private void SignalMembers(
        ProfileLayout profile,
        LaunchedProcess launched,
        List<int> members,
        int attempt)
    {
        var signal = attempt < TeardownTermAttempts ? "TERM" : "KILL";
        foreach (int pid in members)
        {
            SignalMember(profile, launched, pid, signal);
        }
    }

    private void SignalMember(ProfileLayout profile, LaunchedProcess launched, int pid, string signal)
    {
        ProcessResult result = process.Run(new ProcessRequest(
            "/bin/sh",
            ["-c", "kill -s \"$1\" \"$2\"", "installed-panel", signal, pid.ToString(CultureInfo.InvariantCulture)],
            repoRoot,
            ProcessTimeouts.ProbeMilliseconds));
        if (result.Succeeded)
        {
            return;
        }

        if (!SessionMembers(profile, launched).Contains(pid))
        {
            return;
        }

        throw ProcessFailure(result, $"stop {launched.Label} session member pid {pid}");
    }

    private static void CopyEvidence(ProfileLayout profile, string evidenceRoot, List<string> log)
    {
        var failures = new List<string>();
        CopyOptionalLog(
            Path.Combine(profile.Root, "app.log"),
            Path.Combine(evidenceRoot, "app.log"),
            log,
            failures);
        CopyOptionalLog(
            Path.Combine(profile.Root, "server.log"),
            Path.Combine(evidenceRoot, "server.log"),
            log,
            failures);
        CopyOptionalLog(
            Path.Combine(profile.DataHome, "opencode", "log", "opencode.log"),
            Path.Combine(evidenceRoot, "opencode.log"),
            log,
            failures);
        if (failures.Count > 0)
        {
            throw new InstalledPanelException(string.Join("; ", failures));
        }
    }

    private static void CopyOptionalLog(
        string source,
        string destination,
        List<string> log,
        List<string> failures)
    {
        var name = Path.GetFileName(destination);
        byte[] content;
        try
        {
            content = File.ReadAllBytes(source);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            failures.Add($"collect {name} failed reading {source}: {error.Message}");
            return;
        }

        try
        {
            File.WriteAllBytes(destination, content);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            failures.Add($"collect {name} failed writing {destination}: {error.Message}");
            return;
        }

        log.Add($"log={name}");
    }

    private static void DeleteDirectory(
        string path,
        List<string> cleanupFailures,
        List<string> log)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RecordCleanupFailure(cleanupFailures, log, "remove-temp", error.Message);
        }
    }

    private static ProcessResult Require(ProcessResult result, string action)
    {
        if (result.ExitCode != 0 || result.TimedOut)
        {
            throw ProcessFailure(result, action);
        }

        return result;
    }

    private static InstalledPanelException ProcessFailure(ProcessResult result, string action)
    {
        var detail = (result.StdOut.Trim() + "\n" + result.StdErr.Trim()).Trim();
        return new InstalledPanelException(
            $"{action} failed with exit {result.ExitCode}"
            + (result.TimedOut ? " (timed out)" : string.Empty)
            + (detail.Length == 0 ? string.Empty : $": {detail}"));
    }

    private static void WriteEvidence(string evidenceRoot, List<string> log)
    {
        Directory.CreateDirectory(evidenceRoot);
        File.WriteAllText(
            Path.Combine(evidenceRoot, "run.log"),
            string.Join('\n', log) + "\n",
            new UTF8Encoding(false));
    }
}
