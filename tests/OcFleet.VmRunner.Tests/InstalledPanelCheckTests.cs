using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OcFleet.VmRunner.Tests;

public sealed class InstalledPanelCheckTests
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private sealed class PanelProcessHandle : IProcessHandle
    {
        public int Id { get; set; }

        public bool HasExited { get; set; }

        public int ExitCode { get; set; }

        public string Stderr { get; set; } = string.Empty;

        public bool WaitResult { get; set; } = true;

        public bool KillThrows { get; set; }

        public int KillCount { get; private set; }

        public bool Disposed { get; private set; }

        public bool WaitForExit(int timeoutMilliseconds)
        {
            _ = timeoutMilliseconds;
            if (WaitResult)
            {
                HasExited = true;
            }

            return WaitResult;
        }

        public string ReadStandardError() => Stderr;

        public void Kill()
        {
            if (KillThrows)
            {
                throw new InvalidOperationException("process already exited");
            }

            KillCount++;
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class PanelFixture : IDisposable
    {
        public TestWorkspace Workspace { get; } = new();

        public string RepoRoot { get; }

        public FakeProcessPort Process { get; } = new();

        public FakeWaiter Waiter { get; } = new();

        public FakeHostGuard Guard { get; } = new();

        public StringWriter Output { get; } = new();

        public List<PanelProcessHandle> Handles { get; } = [];

        public List<int> SignaledPids { get; } = [];

        public FakeDriveClient Drive { get; }

        public ProcessResult OsRelease { get; set; } = ProcessText("ID=ubuntu\nVERSION_ID=\"26.04\"\n");

        public ProcessResult Architecture { get; set; } = ProcessText("arm64\n");

        public ProcessResult Package { get; set; } = ProcessText("install ok installed|2.6.1|arm64\n");

        public ProcessResult Launcher { get; set; } = Success();

        public ProcessResult Cli { get; set; } = Success();

        public bool MacOs { get; set; }

        public ProcessResult MacVersion { get; set; } = ProcessText("26.6.2\n");

        public ProcessResult MacArchitecture { get; set; } = ProcessText("arm64\n");

        public ProcessResult BundleIdentifier { get; set; } = ProcessText("ai.opencode.desktop\n");

        public ProcessResult BundleVersion { get; set; } = ProcessText("2.6.1\n");

        public ProcessResult CliVersion { get; set; } = ProcessText("2.6.1\n");

        public ProcessResult LauncherSlices { get; set; } = ProcessText("arm64\n");

        public ProcessResult CliSlices { get; set; } = ProcessText("x86_64 arm64\n");

        public ProcessResult Signature { get; set; } = Success();

        public string? PidFileContent { get; set; }

        public bool PidFileMissing { get; set; }

        public bool PidFileDelayed { get; set; }

        public bool ForeignChildParent { get; set; }

        public bool SharedChildGroup { get; set; }

        public bool ProfileProcessRemains { get; set; }

        public List<(bool Ctrl, bool Command)> SelectAllModifiers { get; } = [];

        public ProcessResult? CommandListing { get; set; }

        private const int ChildOffset = 1000;

        private readonly List<(string Path, int Pid)> _delayedPidFiles = [];

        public string? MissingTool { get; set; }

        public ProcessResult Chmod { get; set; } = Success();

        public ProcessResult Git { get; set; } = Success();

        public ProcessResult Install { get; set; } = ProcessText("installed oc-fleet 0.8.23+abc1234\n");

        public ProcessResult Verify { get; set; } = ProcessText("installed oc-fleet 0.8.23+abc1234 matches this checkout\n");

        public ProcessResult Seed { get; set; } = ProcessText("ok\n");

        public ProcessResult Init { get; set; } = ProcessText("ok\n");

        public bool PromptByLabel { get; set; }

        public bool MissingComposer { get; set; }

        public bool MissingSend { get; set; }

        public bool CreateBoardOnInit { get; set; } = true;

        public bool NoCheckAgainAfterInit { get; set; }

        public bool DefaultLayoutSidebar { get; set; }

        public bool LayoutClickIgnored { get; set; }

        public bool NoSelectedLayout { get; set; }

        public bool EnableStays { get; set; }

        public bool NoSessionTitle { get; set; }

        public bool MissingTaskDetails { get; set; }

        public bool TaskDetailsStays { get; set; }

        public bool NoVerticalScroll { get; set; }

        public bool NoHorizontalScroll { get; set; }

        public bool ReviewOffscreen { get; set; }

        public bool MissingReview { get; set; }

        public bool MissingStateElement { get; set; }

        public string? MissingActionLabel { get; set; }

        public bool ActionDisabled { get; set; }

        public bool NarrowPopupEnabled { get; set; }

        public bool MissingSurface { get; set; }

        public bool MissingRoute { get; set; }

        public bool WrongSelectedTab { get; set; }

        public bool UnselectedSidebarEntry { get; set; }

        public string? WrongRouteAfterPopup { get; set; }

        public bool PopupTitleUnselected { get; set; }

        public bool PopupTitleSelected { get; set; }

        public bool PopupMissingDialog { get; set; }

        public bool CompactPopup { get; set; }

        public bool PopupActionOnlyInDialog { get; set; }

        public bool PopupTitleOnlyInDialog { get; set; }

        public bool PopupActionOrphanParent { get; set; }

        public bool PopupParentCycle { get; set; }

        public bool BackgroundDuplicateFirst { get; set; }

        public bool SideActionInsideDialog { get; set; }

        public bool SideTitleInsideDialog { get; set; }

        public bool CommandMissing { get; set; }

        public bool RenameCommandIgnored { get; set; }

        public bool RenameWrongInput { get; set; }

        public bool RenameInputMissing { get; set; }

        public bool RenameInputByIdOnly { get; set; }

        public bool RenameInputStays { get; set; }

        public string? RenamedSessionTitle { get; set; }

        public bool EmptySnapshot { get; set; }

        public string CaptureFormat { get; set; } = "png";

        public int? CaptureWidth { get; set; }

        public int? CaptureHeight { get; set; }

        public byte CaptureColorType { get; set; } = 2;

        public byte[]? CaptureData { get; set; }

        public bool ServerDelayed { get; set; }

        public bool DriveDelayed { get; set; }

        public bool ServerMissingDirectory { get; set; }

        public bool ServerNotReady { get; set; }

        public bool ServerLongOutput { get; set; }

        public bool DriveNotReady { get; set; }

        public bool DriveLongOutput { get; set; }

        public bool HandshakeFails { get; set; }

        public bool NoOpencodeLog { get; set; }

        public bool EmptyOpencodeLogDirectory { get; set; }

        public bool EmptyOpencodeLogDirectoryCreated { get; private set; }

        public bool MakeOpencodeLogUnreadable { get; set; }

        public bool MakeTempRootReadOnlyOnTeardown { get; set; }

        public bool ListProcessesFails { get; set; }

        public bool ListProcessesTimesOut { get; set; }

        public string? MalformedTeardownListing { get; set; }

        public bool IncludeKernelThread { get; set; }

        public bool SuppressHandlesInTeardownListing { get; set; }

        public bool SurvivingSessionMember { get; set; }

        public int SignalsBeforeExit { get; set; } = 1;

        public bool KillSignalsFail { get; set; }

        public bool KillFailureStillExits { get; set; }

        public bool HandlesExitDuringRun { get; set; }

        public bool WaitForExitTimesOut { get; set; }

        public bool HandleKillThrows { get; set; }

        public bool WrongLaunchSession { get; set; }

        public bool OmitLaunchHandle { get; set; }

        public Exception? DriveDisposeError { get; set; }

        public Exception? UnexpectedDriveError { get; set; }

        public bool BoardRequested { get; set; }

        public string? LastTempRoot { get; private set; }

        public string? ProfileRoot { get; private set; }

        public string? WorkspacePath { get; private set; }

        public string? ServerLogPath { get; private set; }

        public string? AppLogPath { get; private set; }

        public string? ManifestPath { get; private set; }

        public string? ManifestContent { get; private set; }

        private bool _serverLogWritten;
        private bool _driveLogWritten;
        private bool _rootRemoved;
        private int _nextPid = 4242;
        private readonly Dictionary<int, int> _signalCounts = [];

        public PanelFixture()
        {
            RepoRoot = Workspace.PathFor("repo");
            Directory.CreateDirectory(RepoRoot);
            Drive = new FakeDriveClient(this);
            Process.RunHandler = HandleRun;
            Process.StartHandler = HandleStart;
            Waiter.OnSleep = HandleSleep;
        }

        public InstalledPanelCheck CreateCheck() =>
            new(RepoRoot, Process, Guard, Waiter, Output, _ => Drive);

        public InstalledPanelCheck CreateCheckWithoutDrive() =>
            new(RepoRoot, Process, Guard, Waiter, Output);

        public void Dispose()
        {
            if (LastTempRoot is not null && Directory.Exists(LastTempRoot) && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    LastTempRoot,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            Workspace.Dispose();
        }

        private PanelProcessHandle HandleStart(ProcessRequest request)
        {
            var handle = new PanelProcessHandle
            {
                Id = _nextPid++,
                WaitResult = !WaitForExitTimesOut,
                KillThrows = HandleKillThrows,
            };
            Handles.Add(handle);
            if (request.Arguments.Count > 1)
            {
                if (request.Arguments[1].Contains("serve --hostname", StringComparison.Ordinal))
                {
                    StartServer(request);
                }
                else if (request.Arguments[1].Contains("--server", StringComparison.Ordinal))
                {
                    StartDesktop(request);
                }
            }

            if (MacOs)
            {
                WritePidFile(request.Arguments[^1], handle.Id + ChildOffset);
            }

            return handle;
        }

        private void WritePidFile(string path, int pid)
        {
            if (PidFileMissing)
            {
                return;
            }

            if (PidFileDelayed)
            {
                _delayedPidFiles.Add((path, pid));
                return;
            }

            File.WriteAllText(path, PidFileContent ?? $"{pid}\n");
        }

        private void StartServer(ProcessRequest request)
        {
            ServerLogPath = request.Arguments[4];
            ProfileRoot = Path.GetDirectoryName(request.WorkingDirectory);
            var stateHome = request.Environment!["XDG_STATE_HOME"];
            ManifestPath = Path.Combine(
                stateHome,
                "opencode-drive",
                "instances",
                "oc-fleet-installed-panel.json");
            ManifestContent = File.ReadAllText(ManifestPath);
            if (ServerDelayed || ServerMissingDirectory)
            {
                File.Delete(ServerLogPath);
            }
            else
            {
                File.WriteAllText(ServerLogPath, ServerOutput());
            }
        }

        private void StartDesktop(ProcessRequest request)
        {
            WorkspacePath = request.Arguments[5];
            ProfileRoot = request.Environment!["RUNE_DIRS_ROOT"];
            AppLogPath = request.Arguments[6];
            if (DriveDelayed)
            {
                File.Delete(AppLogPath);
            }
            else
            {
                File.WriteAllText(AppLogPath, DriveOutput());
            }

            WriteOpencodeLog(request);
        }

        private void WriteOpencodeLog(ProcessRequest request)
        {
            var logDirectory = Path.Combine(request.Environment!["XDG_DATA_HOME"], "opencode", "log");
            if (NoOpencodeLog)
            {
                if (EmptyOpencodeLogDirectory)
                {
                    _ = Directory.CreateDirectory(logDirectory);
                    EmptyOpencodeLogDirectoryCreated = true;
                }

                return;
            }

            _ = Directory.CreateDirectory(logDirectory);
            var logPath = Path.Combine(logDirectory, "opencode.log");
            File.WriteAllText(logPath, "loading plugin\n");
            if (MakeOpencodeLogUnreadable && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(logPath, UnixFileMode.None);
            }
        }

        private string ServerOutput()
        {
            if (ServerNotReady)
            {
                return "server still starting\n";
            }

            if (ServerLongOutput)
            {
                return new string('a', 700) + "server-tail";
            }

            return "server listening on http://127.0.0.1:4567\n";
        }

        private string DriveOutput()
        {
            if (DriveNotReady)
            {
                return "rune-drive: starting\n";
            }

            if (DriveLongOutput)
            {
                return new string('b', 700) + "drive-tail";
            }

            return "rune-drive: serving ws://127.0.0.1:4568\n";
        }

        private void HandleSleep(TimeSpan duration)
        {
            _ = duration;
            if (HandlesExitDuringRun)
            {
                foreach (PanelProcessHandle handle in Handles)
                {
                    handle.HasExited = true;
                }
            }

            foreach ((string path, int pid) in _delayedPidFiles)
            {
                File.WriteAllText(path, $"{pid}\n");
            }

            _delayedPidFiles.Clear();
            WriteDelayedLogs();
            RemoveProfileIfRequested();
        }

        private void WriteDelayedLogs()
        {
            if (ServerDelayed && !_serverLogWritten && ServerLogPath is not null)
            {
                File.WriteAllText(ServerLogPath, ServerOutput());
                _serverLogWritten = true;
            }

            if (DriveDelayed && !_driveLogWritten && AppLogPath is not null)
            {
                File.WriteAllText(AppLogPath, DriveOutput());
                _driveLogWritten = true;
            }
        }

        private void RemoveProfileIfRequested()
        {
            if (ServerMissingDirectory && !_rootRemoved && ProfileRoot is not null)
            {
                Directory.Delete(ProfileRoot, recursive: true);
                _rootRemoved = true;
            }
        }

        private ProcessResult HandleRun(ProcessRequest request) => request.FileName switch
        {
            "uname" => HandleUname(request),
            "sw_vers" => MacVersion,
            "plutil" => request.Arguments[1] == "CFBundleIdentifier" ? BundleIdentifier : BundleVersion,
            "lipo" => request.Arguments[1].EndsWith("opencode-cli", StringComparison.Ordinal)
                ? CliSlices
                : LauncherSlices,
            "codesign" => Signature,
            "cat" => request.Arguments[0].EndsWith("opencode-cli.version", StringComparison.Ordinal)
                ? CliVersion
                : OsRelease,
            "dpkg" => Architecture,
            "dpkg-query" => Package,
            "chmod" => Chmod,
            "git" => HandleGit(request),
            "bash" => request.Arguments.Count > 1 && request.Arguments[1] == "--verify" ? Verify : Install,
            "dotnet" => HandleEngine(request),
            "ps" => request.Arguments[^1] == "pid=,command="
                ? CommandListing ?? DefaultCommandListing()
                : HandleProcessListing(request),
            "/bin/sh" => HandleShell(request),
            _ => Success(),
        };

        private ProcessResult HandleUname(ProcessRequest request)
        {
            if (request.Arguments[0] != "-s")
            {
                return MacArchitecture;
            }

            return ProcessText(MacOs ? "Darwin\n" : "Linux\n");
        }

        private ProcessResult HandleEngine(ProcessRequest request)
        {
            string input = request.StandardInput is null
                ? string.Empty
                : Encoding.UTF8.GetString(request.StandardInput);
            if (!input.Contains("\"name\":\"fleet_init\"", StringComparison.Ordinal))
            {
                return Seed;
            }

            BoardRequested = true;
            if (CreateBoardOnInit && WorkspacePath is not null)
            {
                string board = Path.Combine(WorkspacePath, ".fleet", "board.sqlite3");
                Directory.CreateDirectory(Path.GetDirectoryName(board)!);
                File.WriteAllText(board, string.Empty);
            }

            return Init;
        }

        private ProcessResult HandleGit(ProcessRequest request)
        {
            if (request.Arguments.Count > 0
                && request.Arguments[0] == "init"
                && request.WorkingDirectory.Length > 0)
            {
                Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, ".git"));
            }

            return Git;
        }

        private ProcessResult HandleShell(ProcessRequest request)
        {
            var script = request.Arguments[1];
            if (script.Contains("test -x", StringComparison.Ordinal))
            {
                return request.Arguments[3] is "/usr/bin/opencode" or "/Applications/OpenCode.app/Contents/MacOS/OpenCode"
                    ? Launcher
                    : Cli;
            }

            if (script.Contains("for tool", StringComparison.Ordinal))
            {
                return HandleToolProbe(request);
            }

            if (script.Contains("kill -", StringComparison.Ordinal))
            {
                return HandleSignal(request);
            }

            return Success();
        }

        private ProcessResult HandleToolProbe(ProcessRequest request)
        {
            if (MissingTool is null)
            {
                return Success();
            }

            return request.Arguments.Skip(3).Contains(MissingTool, StringComparer.Ordinal)
                ? Exit(1, MissingTool, string.Empty)
                : Success();
        }

        private ProcessResult HandleProcessListing(ProcessRequest request)
        {
            bool teardown = IsTeardownListing(request);
            if (teardown)
            {
                ApplyTeardownSideEffects(request);
                ProcessResult? failure = TeardownListingOverride();
                if (failure is not null)
                {
                    return failure;
                }
            }

            var lines = new List<string>();
            if (!(teardown && SuppressHandlesInTeardownListing))
            {
                AddHandleLines(lines, teardown);
            }

            if (teardown && SurvivingSessionMember && Handles.Count > 0)
            {
                lines.Add($"9001 {Handles[^1].Id}");
            }

            if (IncludeKernelThread)
            {
                lines.Add("2       0");
            }

            lines.Add("9999 9998");
            return ProcessText(string.Join('\n', lines) + "\n");
        }

        private ProcessResult DefaultCommandListing()
        {
            string escaped = ProfileProcessRemains
                ? $" 7777 helper --user-data-dir={ProfileRoot}/home\n"
                : string.Empty;
            return ProcessText("    1 /sbin/launchd\n" + escaped);
        }

        private static bool IsTeardownListing(ProcessRequest request) =>
            request.Environment is not null && request.Environment.ContainsKey("OC_FLEET_PANEL_ROOT");

        private ProcessResult? TeardownListingOverride()
        {
            if (ListProcessesFails)
            {
                return Exit(1, string.Empty, "ps failed");
            }

            if (ListProcessesTimesOut)
            {
                return new ProcessResult(124, [], [], TimedOut: true);
            }

            return MalformedTeardownListing is null ? null : ProcessText(MalformedTeardownListing);
        }

        private void AddHandleLines(List<string> lines, bool teardown)
        {
            for (var index = 0; index < Handles.Count; index++)
            {
                PanelProcessHandle handle = Handles[index];
                if (handle.HasExited)
                {
                    continue;
                }

                if (!teardown && index == 0 && OmitLaunchHandle)
                {
                    continue;
                }

                if (MacOs)
                {
                    AddChildLine(lines, handle, teardown);
                }
                else if (!teardown && index == 0 && WrongLaunchSession)
                {
                    lines.Add($"{handle.Id} {handle.Id + 1000}");
                }
                else
                {
                    lines.Add($"{handle.Id} {handle.Id}");
                }
            }
        }

        private void AddChildLine(List<string> lines, PanelProcessHandle handle, bool teardown)
        {
            int child = handle.Id + ChildOffset;
            if (teardown)
            {
                lines.Add($"{child} {child}");
                return;
            }

            int parent = ForeignChildParent ? 1 : handle.Id;
            int group = SharedChildGroup ? handle.Id : child;
            lines.Add($"{child} {parent} {group}");
        }

        private ProcessResult HandleSignal(ProcessRequest request)
        {
            var pid = int.Parse(request.Arguments[4], System.Globalization.CultureInfo.InvariantCulture);
            SignaledPids.Add(pid);
            if (KillSignalsFail)
            {
                if (KillFailureStillExits)
                {
                    ExitHandle(pid);
                }

                return Exit(1, string.Empty, "kill failed");
            }

            if (pid == 9001 && SurvivingSessionMember)
            {
                return Success();
            }

            PanelProcessHandle? handle = Handles.Find(
                candidate => candidate.Id == (MacOs ? pid - ChildOffset : pid));
            if (handle is not null)
            {
                pid = handle.Id;
                _ = _signalCounts.TryGetValue(pid, out var count);
                count++;
                _signalCounts[pid] = count;
                if (count >= SignalsBeforeExit)
                {
                    ExitHandle(pid);
                }
            }

            return Success();
        }

        private void ExitHandle(int pid)
        {
            PanelProcessHandle? handle = Handles.Find(candidate => candidate.Id == pid);
            if (handle is not null)
            {
                handle.HasExited = true;
                handle.ExitCode = 143;
            }
        }

        private void ApplyTeardownSideEffects(ProcessRequest request)
        {
            var panelRoot = request.Environment!["OC_FLEET_PANEL_ROOT"];
            LastTempRoot = Path.GetDirectoryName(panelRoot);
            if (MakeTempRootReadOnlyOnTeardown
                && LastTempRoot is not null
                && Directory.Exists(LastTempRoot)
                && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(LastTempRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
        }

        private static ProcessResult Success() => new(0, [], []);
    }

    private sealed class FakeDriveClient(PanelFixture fixture) : IDriveClient
    {
        private enum Stage
        {
            Consent,
            Desktop,
            RenameInput,
            SessionReady,
            SettingsTabs,
            SettingsSidebar,
            MissingBoard,
            Board,
            TaskDetails,
            Popup,
            Side,
            NarrowPopup,
            AfterNarrow,
            SidebarMain,
            SidebarSelected,
            SidebarSide,
            SidebarPopup,
            SidebarPopupClosed,
        }

        private Stage _stage = Stage.Consent;
        private bool _paletteOpen;
        private bool _sessionRenamed;
        private string _query = string.Empty;
        private int _width = 1600;
        private int _height = 1000;
        private int _cardX = 1000;
        private int _cardY = 200;
        private int _horizontalScrolls;

        public int HandshakeCount { get; private set; }

        public bool Disposed { get; private set; }

        public List<string> ClickedNodeIds { get; } = [];

        public void Handshake()
        {
            HandshakeCount++;
            if (fixture.HandshakeFails)
            {
                throw new InstalledPanelException("drive handshake failed");
            }

            if (fixture.UnexpectedDriveError is not null)
            {
                ExceptionDispatchInfo.Capture(fixture.UnexpectedDriveError).Throw();
            }
        }

        public UiState State()
        {
            if (fixture.MissingStateElement)
            {
                return new UiState([]);
            }

            var elements = new List<UiElement>();
            if (_stage is Stage.Board or Stage.TaskDetails or Stage.Popup or Stage.Side
                or Stage.NarrowPopup or Stage.SidebarSide or Stage.SidebarPopup)
            {
                var enabled = _stage switch
                {
                    Stage.NarrowPopup => fixture.NarrowPopupEnabled,
                    _ => !fixture.ActionDisabled,
                };
                elements.Add(new UiElement("fleet-switch-view", 10, 100, 100, 100, 30, enabled, false, true, false));
            }

            if (_stage is Stage.Board or Stage.TaskDetails)
            {
                elements.Add(new UiElement("fleet-card-T-0003", 20, _cardX, _cardY, 200, 80, true, false, true, false));
            }

            if (fixture.BackgroundDuplicateFirst
                && _stage is Stage.Popup or Stage.NarrowPopup or Stage.SidebarPopup)
            {
                elements.Add(new UiElement("background-action", 11, 10, 10, 40, 20, false, false, true, false));
            }

            return new UiState(elements);
        }

        private static readonly HashSet<Stage> StartupStages =
        [
            Stage.Consent,
            Stage.Desktop,
            Stage.RenameInput,
            Stage.SessionReady,
            Stage.SettingsTabs,
            Stage.SettingsSidebar,
            Stage.MissingBoard,
        ];

        private static readonly HashSet<Stage> BoardStages =
        [
            Stage.Board,
            Stage.TaskDetails,
            Stage.Popup,
            Stage.Side,
            Stage.NarrowPopup,
            Stage.AfterNarrow,
        ];

        public UiSnapshot Snapshot()
        {
            if (fixture.EmptySnapshot)
            {
                return new UiSnapshot([]);
            }

            var nodes = new List<UiNode>();
            if (_stage != Stage.Consent && fixture.EnableStays)
            {
                nodes.Add(Node("button", "Enable", "enable-stuck"));
            }

            if (StartupStages.Contains(_stage))
            {
                AddStartupNodes(nodes);
            }
            else if (BoardStages.Contains(_stage))
            {
                AddBoardStageNodes(nodes);
            }
            else
            {
                AddSidebarStageNodes(nodes);
            }

            if (_paletteOpen)
            {
                nodes.Add(Node("dialog", "Search files, commands, and sessions", "palette"));
                nodes.Add(Node("textbox", _query, "palette-query"));
                nodes.Add(Node("searchbox", _query, "palette-search"));
                if (!fixture.CommandMissing)
                {
                    nodes.Add(Node("option", _query, "palette-option"));
                }
            }

            if (_width <= 760)
            {
                _ = nodes.RemoveAll(node => node.Role == "tab" && node.Parent is null);
            }

            return new UiSnapshot(nodes);
        }

        public bool Matches(string text) => false;

        public void Type(string text)
        {
            if (_paletteOpen)
            {
                _query += text;
            }
        }

        public void Press(string key, bool ctrl = false, bool shift = false, bool command = false)
        {
            if (key == "a")
            {
                fixture.SelectAllModifiers.Add((ctrl, command));
                return;
            }

            if (key == "p" && shift && IsShortcut(ctrl, command))
            {
                _paletteOpen = true;
                _query = string.Empty;
                return;
            }

            if (key == "Enter" && _stage == Stage.RenameInput)
            {
                HandleRenameSave();
                return;
            }

            if (key == "Escape")
            {
                HandleEscape();
            }
        }

        private bool IsShortcut(bool ctrl, bool command) =>
            fixture.MacOs ? command && !ctrl : ctrl && !command;

        private void HandleEscape()
        {
            if (_stage == Stage.TaskDetails && !fixture.TaskDetailsStays)
            {
                _stage = Stage.Board;
                return;
            }

            if (_stage == Stage.NarrowPopup)
            {
                _stage = Stage.AfterNarrow;
                return;
            }

            if (_stage == Stage.SidebarPopup)
            {
                _stage = fixture.WrongRouteAfterPopup == "sidebar-popup"
                    ? Stage.SidebarPopupClosed
                    : Stage.SidebarSide;
            }
        }

        public void Click(UiNode node)
        {
            ClickedNodeIds.Add(node.Id);
            if (_paletteOpen)
            {
                _paletteOpen = false;
                ExecuteCommand(node.Label);
                return;
            }

            if (HandlePrimaryClick(node))
            {
                return;
            }

            HandleBoardClick(node);
        }

        public void Scroll(int x, int y, string direction)
        {
            _ = x;
            _ = y;
            if (direction == "down" && !fixture.NoVerticalScroll)
            {
                _cardY -= 40;
            }
            else if (direction == "right" && !fixture.NoHorizontalScroll)
            {
                _cardX -= 40;
                _horizontalScrolls++;
            }
        }

        public void Resize(int width, int height)
        {
            _width = width;
            _height = height;
        }

        public CapturedImage Capture()
        {
            var width = fixture.CaptureWidth ?? _width;
            var height = fixture.CaptureHeight ?? _height;
            var data = fixture.CaptureData ?? Png(width, height, fixture.CaptureColorType);
            return new CapturedImage(fixture.CaptureFormat, width, height, 1, data);
        }

        public void Dispose()
        {
            Disposed = true;
            if (fixture.DriveDisposeError is not null)
            {
                ExceptionDispatchInfo.Capture(fixture.DriveDisposeError).Throw();
            }
        }

        private bool HandlePrimaryClick(UiNode node)
        {
            if (node.Label == "Enable")
            {
                _stage = Stage.Desktop;
                return true;
            }

            if (node.Label == "Send")
            {
                HandleSendClick();
                return true;
            }

            if (node.Label == "Settings")
            {
                _stage = Stage.SettingsTabs;
                return true;
            }

            if (node.Label == "Back to app")
            {
                _stage = _stage == Stage.SettingsTabs ? Stage.SessionReady : Stage.SidebarMain;
                return true;
            }

            if (node.Label == "Sidebar" && _stage == Stage.SettingsTabs)
            {
                HandleSidebarLayoutClick();
                return true;
            }

            return false;
        }

        private void HandleSendClick()
        {
            if (_stage == Stage.Desktop)
            {
                _stage = Stage.SessionReady;
            }
        }

        private void HandleRenameSave()
        {
            if (fixture.RenameInputStays)
            {
                return;
            }

            if (!fixture.NoSessionTitle)
            {
                _sessionRenamed = true;
            }

            _stage = Stage.SessionReady;
        }

        private void HandleSidebarLayoutClick()
        {
            if (!fixture.LayoutClickIgnored)
            {
                _stage = Stage.SettingsSidebar;
            }
        }

        private void HandleBoardClick(UiNode node)
        {
            if (_stage == Stage.MissingBoard)
            {
                HandleMissingBoardClick(node);
            }
            else if (_stage == Stage.Board)
            {
                HandleBoardCardClick(node);
            }
            else if (_stage == Stage.Popup)
            {
                HandlePopupClick(node);
            }
            else if (_stage is Stage.SidebarMain or Stage.SidebarSelected)
            {
                HandleSidebarSessionClick(node);
            }
        }

        private void HandleMissingBoardClick(UiNode node)
        {
            if (node.Label is "Check again" or "Refresh")
            {
                _stage = Stage.Board;
            }
        }

        private void HandleBoardCardClick(UiNode node)
        {
            if (node.Label is not null && node.Label.Contains("Backlog card 01", StringComparison.Ordinal))
            {
                _stage = Stage.TaskDetails;
            }
        }

        private void HandlePopupClick(UiNode node)
        {
            if (node.Label == "Side panel" || (node.Label == "⤢" && node.Id == "fleet-switch-view"))
            {
                _stage = Stage.Side;
            }
        }

        private void HandleSidebarSessionClick(UiNode node)
        {
            if (node.Role != "tab" && node.Label == "Greeting")
            {
                _stage = Stage.SidebarSelected;
            }
        }

        private static UiNode Node(
            string role,
            string? label,
            string id,
            bool selected = false,
            bool focused = false,
            bool focusable = true,
            string? parent = null) =>
            new(id, parent, role, label, 0, focused, selected, focusable);

        private void ExecuteCommand(string? label)
        {
            if (label is null)
            {
                return;
            }

            if (label.Contains("Rename session", StringComparison.Ordinal))
            {
                if (!fixture.RenameCommandIgnored)
                {
                    _stage = Stage.RenameInput;
                }
            }
            else if (label.Contains("Fleet: Toggle panel", StringComparison.Ordinal))
            {
                _stage = _stage switch
                {
                    Stage.SessionReady => Stage.MissingBoard,
                    Stage.Side => Stage.NarrowPopup,
                    Stage.SidebarSelected => Stage.SidebarSide,
                    _ => _stage,
                };
            }
            else if (label.Contains("Fleet: Switch board view", StringComparison.Ordinal))
            {
                _stage = _stage switch
                {
                    Stage.Board => Stage.Popup,
                    Stage.AfterNarrow => Stage.Side,
                    Stage.SidebarSide => Stage.SidebarPopup,
                    _ => _stage,
                };
            }
        }

        private void AddStartupNodes(List<UiNode> nodes)
        {
            switch (_stage)
            {
                case Stage.Consent:
                    nodes.Add(Node("text", "Enable the Fleet plugin", "enable-label"));
                    nodes.Add(Node("button", "Enable", "enable"));
                    break;
                case Stage.Desktop:
                    AddComposer(nodes, fixture.MissingComposer);
                    if (!fixture.MissingSend)
                    {
                        nodes.Add(Node("button", "Send", "send"));
                    }

                    break;
                case Stage.RenameInput:
                    AddRenameInput(nodes);
                    break;
                case Stage.SessionReady:
                    AddSessionReady(nodes);
                    break;
                case Stage.SettingsTabs:
                    AddSettings(nodes, tabs: true);
                    break;
                case Stage.SettingsSidebar:
                    AddSettings(nodes, tabs: false);
                    break;
                case Stage.MissingBoard:
                    AddMissingBoard(nodes);
                    break;
            }
        }

        private void AddBoardStageNodes(List<UiNode> nodes)
        {
            switch (_stage)
            {
                case Stage.Board:
                    AddBoard(nodes);
                    break;
                case Stage.TaskDetails:
                    AddBoard(nodes);
                    if (!fixture.MissingTaskDetails)
                    {
                        nodes.Add(Node("dialog", "Task details", "task-details"));
                    }

                    break;
                case Stage.Popup:
                    AddPopup(nodes, fixture.CompactPopup ? "⤢" : "Side panel", selfTitled: false);
                    break;
                case Stage.Side:
                    AddSide(nodes);
                    break;
                case Stage.NarrowPopup:
                    AddPopup(nodes, "Popup only", selfTitled: false);
                    break;
                case Stage.AfterNarrow:
                    nodes.Add(Node("button", "Popup only", "popup-only", focusable: false));
                    if (fixture.WrongRouteAfterPopup == "narrow-popup")
                    {
                        nodes.Add(Node("tab", "Other", "tab-other", selected: true));
                        nodes.Add(Node("tab", "Greeting", "tab-route"));
                    }
                    else
                    {
                        nodes.Add(Node("tab", "Greeting", "tab-route", selected: true));
                    }

                    break;
            }
        }

        private void AddSidebarStageNodes(List<UiNode> nodes)
        {
            switch (_stage)
            {
                case Stage.SidebarMain:
                    nodes.Add(Node("text", "New session", "new-session"));
                    nodes.Add(Node("tab", "Greeting", "tab-route", selected: true));
                    nodes.Add(Node("option", "Greeting", "sidebar-session"));
                    break;
                case Stage.SidebarSelected:
                    nodes.Add(Node("text", "New session", "new-session"));
                    nodes.Add(Node("tab", "Greeting", "tab-route"));
                    nodes.Add(Node("option", "Greeting", "sidebar-session", selected: true));
                    break;
                case Stage.SidebarSide:
                    nodes.Add(Node("text", "Fleet board", "fleet-title"));
                    nodes.Add(Node("button", "Popup", "fleet-switch-view"));
                    if (fixture.UnselectedSidebarEntry)
                    {
                        nodes.Add(Node("tab", "Greeting", "tab-route", selected: true));
                        nodes.Add(Node("option", "Greeting", "sidebar-session"));
                    }
                    else
                    {
                        nodes.Add(Node("option", "Greeting", "sidebar-session", selected: true));
                    }

                    break;
                case Stage.SidebarPopup:
                    AddPopup(nodes, fixture.CompactPopup ? "⤢" : "Side panel", selfTitled: true);
                    break;
                case Stage.SidebarPopupClosed:
                    nodes.Add(Node("text", "Fleet board", "fleet-title"));
                    nodes.Add(Node("button", "Popup", "fleet-switch-view"));
                    nodes.Add(Node("tab", "Greeting", "tab-route", selected: true));
                    nodes.Add(Node("option", "Greeting", "sidebar-session"));
                    break;
            }
        }

        private void AddComposer(List<UiNode> nodes, bool missing)
        {
            if (missing)
            {
                nodes.Add(Node("textbox", null, "empty"));
            }
            else if (fixture.PromptByLabel)
            {
                nodes.Add(Node("textbox", "prompt", "composer"));
            }
            else
            {
                nodes.Add(Node("textbox", null, "prompt"));
            }
        }

        private void AddRenameInput(List<UiNode> nodes)
        {
            if (fixture.RenameInputMissing)
            {
                return;
            }

            if (fixture.RenameWrongInput)
            {
                nodes.Add(Node("textbox", "other", "other-input"));
                return;
            }

            if (fixture.RenameInputByIdOnly)
            {
                nodes.Add(Node("textbox", null, "rename-input"));
                return;
            }

            nodes.Add(Node("textbox", "rename", string.Empty));
        }

        private void AddSessionReady(List<UiNode> nodes)
        {
            nodes.Add(Node("tab", null, "tab-null", selected: true));
            nodes.Add(Node("tab", string.Empty, "tab-empty", selected: true));
            nodes.Add(Node("tab", "Greeting", "tab-nonselected"));
            nodes.Add(Node("tab", "Session", "tab-session", selected: true));
            if (_sessionRenamed)
            {
                nodes.Add(Node("tab", fixture.RenamedSessionTitle ?? "Greeting", "tab-route", selected: true));
            }

            nodes.Add(Node("button", "Settings", "settings"));
        }

        private void AddSettings(List<UiNode> nodes, bool tabs)
        {
            nodes.Add(Node("button", "Back to app", "back"));
            nodes.Add(Node("text", "Layout", "layout-heading"));
            nodes.Add(Node("generic", "Other", "layout-other", selected: true));
            if (fixture.NoSelectedLayout)
            {
                return;
            }

            if (tabs)
            {
                nodes.Add(Node("generic", fixture.DefaultLayoutSidebar ? "Sidebar" : "Tabs", "layout-current", selected: true));
                nodes.Add(Node("button", "Sidebar", "layout-sidebar"));
                nodes.Add(Node("button", "Tabs", "layout-tabs"));
            }
            else
            {
                nodes.Add(Node("generic", "Sidebar", "layout-current", selected: true));
                nodes.Add(Node("button", "Tabs", "layout-tabs"));
            }
        }

        private void AddMissingBoard(List<UiNode> nodes)
        {
            nodes.Add(Node("text", "Fleet board", "fleet-title"));
            nodes.Add(Node("text", "No Fleet board in this workspace", "missing-heading"));
            nodes.Add(Node("text", "Fleet is not initialized in this workspace. Create a board with the fleet_init tool, then choose Check again.", "missing-guidance"));
            if (fixture.BoardRequested && fixture.NoCheckAgainAfterInit)
            {
                nodes.Add(Node("button", "Refresh", "refresh"));
            }
            else
            {
                nodes.Add(Node("button", "Check again", "check-again"));
            }

            AddComposer(nodes, missing: false);
            nodes.Add(Node("button", "Send", "send"));

            nodes.Add(Node("tab", "Greeting", "tab-route", selected: true));
        }

        private void AddBoard(List<UiNode> nodes)
        {
            nodes.Add(Node("text", null, "card-empty"));
            if (!fixture.MissingSurface)
            {
                if (fixture.SideTitleInsideDialog)
                {
                    nodes.Add(Node("dialog", null, "side-title-dialog"));
                    nodes.Add(Node("text", "Fleet board", "fleet-title", parent: "side-title-dialog"));
                }
                else
                {
                    nodes.Add(Node("text", "Fleet board", "fleet-title"));
                }
            }

            if (fixture.MissingActionLabel != "Popup")
            {
                if (fixture.SideActionInsideDialog)
                {
                    nodes.Add(Node("dialog", null, "side-action-dialog"));
                    nodes.Add(Node("button", "Popup", "fleet-switch-view", parent: "side-action-dialog"));
                }
                else
                {
                    nodes.Add(Node("button", "Popup", "fleet-switch-view"));
                }
            }

            if (!fixture.MissingRoute)
            {
                if (fixture.WrongSelectedTab)
                {
                    nodes.Add(Node("option", "Greeting", "sidebar-like-route", selected: true));
                    nodes.Add(Node("tab", "Greeting", "tab-route"));
                    nodes.Add(Node("tab", "Other", "tab-other", selected: true));
                }
                else
                {
                    nodes.Add(Node("tab", "Greeting", "tab-route", selected: true));
                }
            }

            nodes.Add(Node("button", "List", "fleet-view-list"));
            nodes.Add(Node("button", "Board", "fleet-view-board"));
            nodes.Add(Node("text", "Backlog", "column-backlog"));
            nodes.Add(Node("text", "Ready", "column-ready"));
            nodes.Add(Node("text", "In progress", "column-doing"));
            if (!fixture.MissingReview && (!fixture.ReviewOffscreen || _horizontalScrolls >= 3))
            {
                nodes.Add(Node("text", "Review", "column-review"));
            }

            nodes.Add(Node("text", "Backlog card 01 with a long wrapping title for vertical scrolling", "card-01"));
            nodes.Add(Node("text", "Ready card 01 for installed panel verification", "ready-01"));
            nodes.Add(Node("button", null, "fleet-card-T-0003"));
        }

        private void AddPopup(List<UiNode> nodes, string actionLabel, bool selfTitled)
        {
            if (fixture.BackgroundDuplicateFirst)
            {
                AddBackgroundPopupDuplicates(nodes, actionLabel);
            }

            if (fixture.PopupMissingDialog)
            {
                AddOutsidePopupNodes(nodes, actionLabel);
                return;
            }

            if (fixture.PopupActionOnlyInDialog)
            {
                nodes.Add(Node("text", "Fleet board", "outside-title"));
            }
            else if (fixture.PopupTitleOnlyInDialog)
            {
                nodes.Add(Node("button", actionLabel, "outside-action"));
            }

            AddPopupDialog(nodes, actionLabel, selfTitled);
        }

        private static void AddBackgroundPopupDuplicates(List<UiNode> nodes, string actionLabel)
        {
            nodes.Add(Node("text", "Fleet board", "background-title"));
            nodes.Add(Node("button", actionLabel, "background-action"));
            nodes.Add(Node("tab", "Greeting", "background-route", selected: true));
        }

        private static void AddOutsidePopupNodes(List<UiNode> nodes, string actionLabel)
        {
            nodes.Add(Node("text", "Fleet board", "outside-title"));
            nodes.Add(Node("button", actionLabel, "outside-action"));
        }

        private void AddPopupDialog(List<UiNode> nodes, string actionLabel, bool selfTitled)
        {
            const string DialogId = "fleet-dialog";
            const string BodyId = "fleet-dialog-body";
            string? dialogLabel = selfTitled ? "Fleet board" : null;
            nodes.Add(Node("dialog", dialogLabel, DialogId));
            nodes.Add(Node("generic", null, BodyId, parent: DialogId));
            if (fixture.PopupParentCycle)
            {
                nodes.Add(Node("generic", null, "cycle-a", parent: "cycle-b"));
                nodes.Add(Node("generic", null, "cycle-b", parent: "cycle-a"));
            }

            if (!selfTitled && !fixture.PopupActionOnlyInDialog)
            {
                nodes.Add(Node("text", "Fleet board", "fleet-dialog-title", parent: BodyId));
            }

            nodes.Add(Node("button", "Dismiss", "popup-dismiss", parent: BodyId));
            if (!fixture.PopupTitleOnlyInDialog)
            {
                nodes.Add(Node("button", actionLabel, "fleet-switch-view", parent: PopupActionParent()));
            }

            if (fixture.PopupTitleUnselected)
            {
                nodes.Add(Node("text", "Greeting", "popup-route", parent: BodyId));
            }

            if (fixture.PopupTitleSelected)
            {
                nodes.Add(Node("tab", "Greeting", "popup-route", selected: true, parent: BodyId));
            }
        }

        private string? PopupActionParent()
        {
            if (fixture.PopupActionOrphanParent)
            {
                return "missing-parent";
            }

            return fixture.PopupParentCycle ? "cycle-a" : "fleet-dialog-body";
        }

        private void AddSide(List<UiNode> nodes)
        {
            nodes.Add(Node("text", "Fleet board", "fleet-title"));
            nodes.Add(Node("button", "Popup", "fleet-switch-view"));
            nodes.Add(Node("button", "Settings", "settings"));
            if (fixture.WrongRouteAfterPopup == "tabs-popup")
            {
                nodes.Add(Node("tab", "Other", "tab-other", selected: true));
                nodes.Add(Node("tab", "Greeting", "tab-route"));
            }
            else
            {
                nodes.Add(Node("tab", "Greeting", "tab-route", selected: true));
            }
        }
    }

    private const string MacLauncher = "/Applications/OpenCode.app/Contents/MacOS/OpenCode";
    private const string MacCli = "/Applications/OpenCode.app/Contents/Resources/opencode-cli";

    private static readonly IReadOnlyDictionary<string, FailureCase> MacProbeFailureMap =
        new Dictionary<string, FailureCase>(StringComparer.Ordinal)
        {
            ["old-macos"] = new(
                "installed-panel requires macOS 13 or later, found '12.7.6'",
                fixture => fixture.MacVersion = ProcessText("12.7.6\n")),
            ["unreadable-macos-version"] = new(
                "installed-panel requires macOS 13 or later, found ''",
                fixture => fixture.MacVersion = ProcessText("\n")),
            ["wrong-arch"] = new(
                "installed-panel requires an arm64 guest, found 'x86_64'",
                fixture => fixture.MacArchitecture = ProcessText("x86_64\n")),
            ["missing-bundle"] = new(
                "read OpenCode Desktop bundle identifier failed with exit 1: no such file",
                fixture => fixture.BundleIdentifier = Exit(1, string.Empty, "no such file")),
            ["wrong-bundle"] = new(
                "OpenCode Desktop bundle identifier must be 'ai.opencode.desktop', found 'example.other'",
                fixture => fixture.BundleIdentifier = ProcessText("example.other\n")),
            ["wrong-bundle-version"] = new(
                "OpenCode Desktop bundle version must be '2.6.1', found '2.5.0'",
                fixture => fixture.BundleVersion = ProcessText("2.5.0\n")),
            ["wrong-cli-version"] = new(
                "OpenCode CLI version must be '2.6.1', found '2.5.0'",
                fixture => fixture.CliVersion = ProcessText("2.5.0\n")),
            ["launcher-not-executable"] = new(
                $"OpenCode Desktop launcher {MacLauncher} is not executable",
                fixture => fixture.Launcher = Exit(1)),
            ["cli-not-executable"] = new(
                $"OpenCode CLI {MacCli} is not executable",
                fixture => fixture.Cli = Exit(1)),
            ["launcher-wrong-slice"] = new(
                $"OpenCode Desktop launcher {MacLauncher} has no arm64 slice: 'x86_64'",
                fixture => fixture.LauncherSlices = ProcessText("x86_64\n")),
            ["cli-wrong-slice"] = new(
                $"OpenCode CLI {MacCli} has no arm64 slice: 'x86_64'",
                fixture => fixture.CliSlices = ProcessText("x86_64\n")),
            ["bad-signature"] = new(
                "verify OpenCode Desktop publisher signature failed with exit 3: code failed to satisfy",
                fixture => fixture.Signature = Exit(3, string.Empty, "code failed to satisfy")),
            ["tools-missing"] = new(
                "missing desktop or build tool: dotnet",
                fixture => fixture.MissingTool = "dotnet"),
        };

    public static TheoryData<string> MacProbeFailureCases() => new(MacProbeFailureMap.Keys);

    // Test kind: state-based unit test.
    [Fact]
    public void ProbeAcceptsThePinnedMacOsBundle()
    {
        using var fixture = new PanelFixture { MacOs = true };

        var exit = fixture.CreateCheck().Probe();

        Assert.Equal(0, exit);
        Assert.Equal(
            $"installed-panel: guest macos 26.6.2 arm64; opencode 2.6.1; launcher {MacLauncher}; desktop tools ready\n",
            fixture.Output.ToString());
        Assert.Empty(fixture.Handles);
    }

    // Test kind: contract test for the read-only macOS probe requests at the process port.
    [Fact]
    public void MacOsProbeUsesOnlyReadOnlyRequests()
    {
        using var fixture = new PanelFixture { MacOs = true };

        _ = fixture.CreateCheck().Probe();

        Assert.Equal(
            ["uname", "sw_vers", "uname", "plutil", "plutil", "cat", "/bin/sh", "/bin/sh", "lipo", "lipo", "codesign", "/bin/sh"],
            fixture.Process.Requests.Select(request => request.FileName));
        ProcessRequest tools = fixture.Process.Requests[^1];
        Assert.Equal(["git", "node", "npm", "dotnet", "zsh"], tools.Arguments.Skip(3));
        ProcessRequest signature = fixture.Process.Requests[^2];
        Assert.Equal(
            [
                "--verify",
                "--deep",
                "--strict",
                "-R=anchor apple generic and certificate leaf[subject.OU] = \"5NZ4Q7NXJ4\"",
                "/Applications/OpenCode.app",
            ],
            signature.Arguments);
    }

    // Test kind: state-based unit test.
    [Theory]
    [MemberData(nameof(MacProbeFailureCases))]
    public void ProbeRejectsInvalidMacOsGuestEvidence(string scenario)
    {
        using var fixture = new PanelFixture { MacOs = true };
        FailureCase failure = MacProbeFailureMap[scenario];
        failure.Configure(fixture);

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Probe());

        Assert.Equal(failure.Expected, error.Message);
        Assert.Empty(fixture.Handles);
    }

    // Test kind: collaboration test for the attestation guardrail.
    [Fact]
    public void DeniedMacOsAttestationReachesNoProcessRequest()
    {
        using var fixture = new PanelFixture { MacOs = true };
        fixture.Guard.Result = new GuardResult(1, null, "host desktop refused");

        _ = Assert.Throws<InstalledPanelException>(
            () => fixture.CreateCheck().Run(fixture.Workspace.PathFor("evidence"), "abc1234"));

        Assert.Empty(fixture.Process.Requests);
    }

    // Test kind: contract test for the macOS launch requests at the process port.
    [Fact]
    public void RunOnMacOsLaunchesBundledServerAndDesktopInOwnProcessGroups()
    {
        using var fixture = new PanelFixture { MacOs = true };

        var exit = fixture.CreateCheck().Run(fixture.Workspace.PathFor("evidence"), "abc1234");

        Assert.Equal(0, exit);
        ProcessRequest[] launches = fixture.Process.Requests
            .Where(request => request.FileName == "/bin/sh" && request.Arguments[1].Contains("set -m", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal([MacCli, MacLauncher], launches.Select(request => request.Arguments[3]));
        Assert.All(
            launches,
            request =>
            {
                Assert.DoesNotContain("setsid", request.Arguments[1], StringComparison.Ordinal);
                Assert.DoesNotContain("dbus", request.Arguments[1], StringComparison.Ordinal);
                Assert.Equal(request.Environment!["HOME"], request.Environment["CFFIXED_USER_HOME"]);
            });
    }

    // Test kind: collaboration test for teardown of owned macOS process groups.
    [Fact]
    public void RunOnMacOsSignalsOnlyOwnedGroupMembersAndRecordsTeardown()
    {
        using var fixture = new PanelFixture { MacOs = true, PidFileDelayed = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        Assert.Equal([5243, 5242], fixture.SignaledPids);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("teardown_session=desktop session=5243 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("guest_os=macos 26.6.2\n", runLog, StringComparison.Ordinal);
        Assert.Contains("installed-panel: teardown=verified", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test for ambiguous ownership.
    [Theory]
    [InlineData("missing-pid-file")]
    [InlineData("invalid-pid-file")]
    [InlineData("foreign-parent")]
    [InlineData("shared-group")]
    public void RunOnMacOsWithUnverifiedOwnershipSignalsNothingAndWithholdsReceipt(string scenario)
    {
        using var fixture = new PanelFixture
        {
            MacOs = true,
            PidFileMissing = scenario == "missing-pid-file",
            PidFileContent = scenario == "invalid-pid-file" ? "0\n" : null,
            ForeignChildParent = scenario == "foreign-parent",
            SharedChildGroup = scenario == "shared-group",
        };

        var error = Assert.Throws<InstalledPanelException>(
            () => fixture.CreateCheck().Run(fixture.Workspace.PathFor("evidence"), "abc1234"));

        Assert.Contains("did not have a verified dedicated session", File.ReadAllText(
            Path.Combine(fixture.Workspace.PathFor("evidence"), "run.log")), StringComparison.Ordinal);
        Assert.NotEmpty(error.Message);
        Assert.Empty(fixture.SignaledPids);
        Assert.DoesNotContain("teardown=verified", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test for a process that escaped its launch group.
    [Theory]
    [InlineData(false, "processes still reference the isolated profile: 7777")]
    [InlineData(true, "list guest process commands failed with exit 1: ps failed")]
    public void RunOnMacOsWithholdsReceiptWhenProfileProcessesCannotBeRuledOut(bool listingFails, string expected)
    {
        using var fixture = new PanelFixture
        {
            MacOs = true,
            ProfileProcessRemains = !listingFails,
            CommandListing = listingFails ? Exit(1, string.Empty, "ps failed") : null,
        };

        var error = Assert.Throws<InstalledPanelException>(
            () => fixture.CreateCheck().Run(fixture.Workspace.PathFor("evidence"), "abc1234"));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(7777, fixture.SignaledPids);
        Assert.DoesNotContain("teardown=verified", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: contract test for the platform select-all shortcut.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunSelectsRenameTextWithThePlatformShortcut(bool macOs)
    {
        using var fixture = new PanelFixture { MacOs = macOs };

        _ = fixture.CreateCheck().Run(fixture.Workspace.PathFor("evidence"), "abc1234");

        Assert.NotEmpty(fixture.SelectAllModifiers);
        Assert.All(fixture.SelectAllModifiers, modifiers => Assert.Equal((!macOs, macOs), modifiers));
    }

    private sealed record FailureCase(string Expected, Action<PanelFixture> Configure);

    private static readonly IReadOnlyDictionary<string, FailureCase> ProbeFailureMap =
        new Dictionary<string, FailureCase>(StringComparer.Ordinal)
        {
            ["wrong-os"] = new(
                "installed-panel requires Ubuntu 26.04 guest, found ID='debian', VERSION_ID='12'",
                fixture => fixture.OsRelease = ProcessText("ID=debian\nVERSION_ID=\"12\"\n")),
            ["missing-version"] = new(
                "installed-panel requires Ubuntu 26.04 guest, found ID='ubuntu', VERSION_ID=''",
                fixture => fixture.OsRelease = ProcessText("ID=ubuntu\n")),
            ["wrong-version"] = new(
                "installed-panel requires Ubuntu 26.04 guest, found ID='ubuntu', VERSION_ID='24.04'",
                fixture => fixture.OsRelease = ProcessText("ID=ubuntu\nVERSION_ID=\"24.04\"\n")),
            ["arch-read-failed"] = new(
                "read guest architecture failed with exit 2: boom",
                fixture => fixture.Architecture = Exit(2, string.Empty, "boom")),
            ["wrong-arch"] = new(
                "installed-panel requires an arm64 guest, found 'x64'",
                fixture => fixture.Architecture = ProcessText("x64\n")),
            ["package-read-failed"] = new(
                "read OpenCode Desktop package failed with exit 3: nope",
                fixture => fixture.Package = Exit(3, string.Empty, "nope")),
            ["package-malformed"] = new(
                "OpenCode Desktop 2.6.1 arm64 is not installed: 'install ok installed|2.6.1'",
                fixture => fixture.Package = ProcessText("install ok installed|2.6.1\n")),
            ["package-wrong-status"] = new(
                "OpenCode Desktop 2.6.1 arm64 is not installed: 'deinstall ok config-files|2.6.1|arm64'",
                fixture => fixture.Package = ProcessText("deinstall ok config-files|2.6.1|arm64\n")),
            ["package-wrong-version"] = new(
                "OpenCode Desktop 2.6.1 arm64 is not installed: 'install ok installed|2.5.0|arm64'",
                fixture => fixture.Package = ProcessText("install ok installed|2.5.0|arm64\n")),
            ["package-wrong-arch"] = new(
                "OpenCode Desktop 2.6.1 arm64 is not installed: 'install ok installed|2.6.1|amd64'",
                fixture => fixture.Package = ProcessText("install ok installed|2.6.1|amd64\n")),
            ["launcher-missing"] = new(
                "OpenCode Desktop launcher /usr/bin/opencode is not executable",
                fixture => fixture.Launcher = Exit(1)),
            ["cli-missing"] = new(
                "OpenCode CLI /usr/share/opencode/opencode-cli is not executable",
                fixture => fixture.Cli = Exit(1)),
            ["tools-missing"] = new(
                "missing desktop or build tool: dotnet",
                fixture => fixture.MissingTool = "dotnet"),
            ["zsh-missing"] = new(
                "missing desktop or build tool: zsh",
                fixture => fixture.MissingTool = "zsh"),
            ["setsid-missing"] = new(
                "missing desktop or build tool: setsid",
                fixture => fixture.MissingTool = "setsid"),
            ["timeout-empty"] = new(
                "read guest operating system failed with exit 124 (timed out)",
                fixture => fixture.OsRelease = new ProcessResult(124, [], [], TimedOut: true)),
            ["exit-with-detail"] = new(
                "read guest operating system failed with exit 5: out\nerr",
                fixture => fixture.OsRelease = Exit(5, " out \n", " err \n")),
        };

    public static TheoryData<string> ProbeFailureCases() => new(ProbeFailureMap.Keys);

    [Fact]
    public void ProbeReportsGuestAndDesktopReadinessWithoutMutation()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture();

        var exit = fixture.CreateCheck().Probe();

        Assert.Equal(0, exit);
        Assert.Equal(
            "installed-panel: guest ubuntu 26.04 arm64; opencode 2.6.1; launcher /usr/bin/opencode; desktop tools ready\n",
            fixture.Output.ToString());
        Assert.Equal(
            ["uname", "cat", "dpkg", "dpkg-query", "/bin/sh", "/bin/sh", "/bin/sh"],
            fixture.Process.Requests.Select(request => request.FileName));
        Assert.Null(fixture.Guard.Surface);
        Assert.Empty(fixture.Handles);
        Assert.Equal(0, fixture.Drive.HandshakeCount);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName is "bash" or "dotnet");
    }

    // Test kind: contract test for the probe tool-check argv at the process port.
    [Fact]
    public void ProbeRequestsRequiredDesktopToolsIncludingZshAndSetsid()
    {
        using var fixture = new PanelFixture();

        var exit = fixture.CreateCheck().Probe();

        Assert.Equal(0, exit);
        ProcessRequest probe = Assert.Single(
            fixture.Process.Requests,
            request => request.FileName == "/bin/sh"
                && request.Arguments.Count > 1
                && request.Arguments[1].Contains("for tool", StringComparison.Ordinal));
        Assert.Equal(
            ["dbus-run-session", "git", "node", "npm", "dotnet", "zsh", "setsid"],
            probe.Arguments.Skip(3));
    }

    [Theory]
    [MemberData(nameof(ProbeFailureCases))]
    public void ProbeRejectsInvalidGuestEvidence(string scenario)
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture();
        FailureCase failure = ProbeFailureMap[scenario];
        failure.Configure(fixture);

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Probe());

        Assert.Equal(failure.Expected, error.Message);
        Assert.Null(fixture.Guard.Surface);
        Assert.Empty(fixture.Handles);
    }

    [Fact]
    public void RunRecordsObservedRouteAndViewActionStateForCurrentLayouts()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.DoesNotContain("route=session", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("enabled=", runLog, StringComparison.Ordinal);
        Assert.Contains(
            "observed=tabs layout=Tabs route_source=selected-tab route_before=Greeting popup_route=hidden route_after=Greeting view=side action=Popup focusable=true surface=fleet-board viewport=1600x1000",
            runLog,
            StringComparison.Ordinal);
        Assert.Contains(
            "observed=tabs-popup layout=Tabs route_source=selected-tab route_before=Greeting popup_route=hidden route_after=Greeting view=popup action=Side panel focusable=true surface=fleet-board viewport=1600x1000",
            runLog,
            StringComparison.Ordinal);
        Assert.Contains(
            "observed=narrow-popup layout=Tabs route_source=selected-tab route_before=Greeting popup_route=hidden route_after=Greeting view=popup action=Popup only focusable=false surface=fleet-board viewport=760x900",
            runLog,
            StringComparison.Ordinal);
        Assert.Contains(
            "observed=sidebar layout=Sidebar route_source=selected-sidebar-entry route_before=Greeting popup_route=hidden route_after=Greeting view=side action=Popup focusable=true surface=fleet-board viewport=1600x1000",
            runLog,
            StringComparison.Ordinal);
        Assert.Contains(
            "observed=sidebar-popup layout=Sidebar route_source=selected-sidebar-entry route_before=Greeting popup_route=hidden route_after=Greeting view=popup action=Side panel focusable=true surface=fleet-board viewport=1600x1000",
            runLog,
            StringComparison.Ordinal);
    }

    [Fact]
    public void RunLaunchesServerAndDesktopInIsolatedProfileWithSharedCredentials()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        Assert.Equal("installed-panel", fixture.Guard.Surface);
        Assert.Equal(1, fixture.Drive.HandshakeCount);
        var server = fixture.Process.Requests.Single(
            request => request.FileName == "/bin/sh"
                && request.Arguments[1].Contains("serve --hostname", StringComparison.Ordinal));
        Assert.Equal(fixture.ProfileRoot, Path.GetDirectoryName(server.WorkingDirectory));
        Assert.Equal("/usr/share/opencode/opencode-cli", server.Arguments[3]);
        Assert.Equal("1", server.Environment!["OPENCODE_DISABLE_MODELS_FETCH"]);
        Assert.False(string.IsNullOrEmpty(server.Environment["OPENCODE_SERVER_PASSWORD"]));
        var desktop = fixture.Process.Requests.Single(
            request => request.FileName == "/bin/sh"
                && request.Arguments[1].Contains("dbus-run-session", StringComparison.Ordinal));
        Assert.Equal("/usr/bin/opencode", desktop.Arguments[3]);
        Assert.Equal("http://127.0.0.1:4567", desktop.Arguments[4]);
        Assert.Equal(fixture.WorkspacePath, desktop.Arguments[5]);
        Assert.Equal(fixture.ProfileRoot, desktop.Environment!["RUNE_DIRS_ROOT"]);
        Assert.Equal("oc-fleet-installed-panel", desktop.Environment["OPENCODE_DRIVE"]);
        Assert.Equal(server.Environment["OPENCODE_SERVER_PASSWORD"], desktop.Environment["OPENCODE_SERVER_PASSWORD"]);
    }

    [Fact]
    public void RunWritesInstalledDriveManifestForCaptureViewport()
    {
        // Test kind: contract test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        Assert.NotNull(fixture.ManifestContent);
        using var manifest = JsonDocument.Parse(fixture.ManifestContent);
        JsonElement manifestRoot = manifest.RootElement;
        Assert.Equal("ws://127.0.0.1:0", manifestRoot.GetProperty("endpoints").GetProperty("ui").GetString());
        Assert.Equal(1600, manifestRoot.GetProperty("viewport").GetProperty("cols").GetInt32());
        Assert.Equal(1000, manifestRoot.GetProperty("viewport").GetProperty("rows").GetInt32());
        Assert.Equal(1, manifestRoot.GetProperty("display").GetProperty("scale").GetDouble());
        Assert.Equal("dark", manifestRoot.GetProperty("display").GetProperty("theme").GetString());
    }

    [Fact]
    public void RunSeedsTheWorkspaceThroughFleetInitAndEngineCommands()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var init = fixture.Process.Requests.Single(
            request => request.FileName == "dotnet"
                && Encoding.UTF8.GetString(request.StandardInput!).Contains("\"name\":\"fleet_init\"", StringComparison.Ordinal));
        var initInput = Encoding.UTF8.GetString(init.StandardInput!);
        Assert.Contains("\"method\":\"tool\"", initInput, StringComparison.Ordinal);
        Assert.Contains("\"name\":\"fleet_init\"", initInput, StringComparison.Ordinal);
        Assert.Equal(fixture.WorkspacePath, init.WorkingDirectory);
        var seed = fixture.Process.Requests.Single(
            request => request.FileName == "dotnet"
                && Encoding.UTF8.GetString(request.StandardInput!).Contains("add-01", StringComparison.Ordinal));
        var seedInput = Encoding.UTF8.GetString(seed.StandardInput!);
        Assert.Contains("add-01", seedInput, StringComparison.Ordinal);
        Assert.Contains("T-0013", seedInput, StringComparison.Ordinal);
        Assert.Contains("T-0014", seedInput, StringComparison.Ordinal);
        Assert.Equal(fixture.WorkspacePath, seed.WorkingDirectory);
        Assert.Equal(18, seedInput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void RunStopsOwnedSessionsAndRemovesOwnedProfileDirectory()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        Assert.True(fixture.Drive.Disposed);
        Assert.Equal(2, fixture.Handles.Count);
        Assert.Equal([4242, 4243], fixture.Handles.Select(handle => handle.Id));
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(1, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        Assert.Equal([4242, 4243], fixture.SignaledPids.Distinct().OrderBy(pid => pid));
        Assert.DoesNotContain(9999, fixture.SignaledPids);
        Assert.NotNull(fixture.LastTempRoot);
        Assert.False(Directory.Exists(fixture.LastTempRoot));
        Assert.Equal(
            1,
            fixture.Output.ToString().Split('\n').Count(line => line.Trim() == "installed-panel: teardown=verified"));
        Assert.Empty(Directory.GetDirectories(fixture.Workspace.Root, "installed-panel-*"));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("teardown_session=desktop session=4243 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown_session=server session=4242 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunSignalsTeardownMembersWithScopedKillHelper()
    {
        // Test kind: contract test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var memberSignals = fixture.Process.Requests.Where(
            request => request.FileName == "/bin/sh"
                && request.Arguments[1].StartsWith("kill -", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(memberSignals);
        Assert.All(memberSignals, request =>
        {
            Assert.Equal("kill -s \"$1\" \"$2\"", request.Arguments[1]);
            Assert.Equal("installed-panel", request.Arguments[2]);
            Assert.True(request.Arguments[3] is "TERM" or "KILL");
            Assert.True(int.TryParse(request.Arguments[4], out _));
        });
    }

    [Fact]
    public void RunRecordsInstallAndSessionProvenanceInRunLog()
    {
        // Test kind: contract test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("guest_os=ubuntu 26.04\n", runLog, StringComparison.Ordinal);
        Assert.Contains("guest_arch=arm64\n", runLog, StringComparison.Ordinal);
        Assert.Contains("opencode_version=2.6.1\n", runLog, StringComparison.Ordinal);
        Assert.Contains("launcher=/usr/bin/opencode\n", runLog, StringComparison.Ordinal);
        Assert.Contains("build_stamp=abc1234\n", runLog, StringComparison.Ordinal);
        Assert.Contains("plugin_install=ok\n", runLog, StringComparison.Ordinal);
        Assert.Contains("server=http://127.0.0.1:4567\n", runLog, StringComparison.Ordinal);
        Assert.Contains("drive_endpoint=ws://127.0.0.1:4568\n", runLog, StringComparison.Ordinal);
        Assert.Contains("drive_handshake=ok\n", runLog, StringComparison.Ordinal);
        Assert.Contains("session_title=Greeting\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("failure=", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunRecordsWorkflowAndLogCollectionInRunLog()
    {
        // Test kind: contract test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("command=Rename session\n", runLog, StringComparison.Ordinal);
        Assert.Contains("fleet_init=board-created\n", runLog, StringComparison.Ordinal);
        Assert.Contains("seeded_tasks=18\n", runLog, StringComparison.Ordinal);
        Assert.Contains("command=Fleet: Toggle panel\n", runLog, StringComparison.Ordinal);
        Assert.Contains("command=Fleet: Switch board view\n", runLog, StringComparison.Ordinal);
        Assert.Contains("log=app.log\n", runLog, StringComparison.Ordinal);
        Assert.Contains("log=server.log\n", runLog, StringComparison.Ordinal);
        Assert.Contains("log=opencode.log\n", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunCopiesScreenshotsAndLogsIntoEvidenceDirectory()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        string[] pngs =
        [
            "00-plugin-consent.png",
            "00-desktop.png",
            "03-missing-board.png",
            "04-fleet-init.png",
            "05-columns.png",
            "06-task-detail.png",
            "07-column-scrolled.png",
            "08-board-horizontal.png",
            "09-popup.png",
            "10-narrow.png",
            "11-narrow-popup.png",
            "12-settings.png",
            "13-layout-sidebar.png",
            "14-sidebar-session.png",
            "14-sidebar-panel.png",
            "16-sidebar-popup.png",
        ];
        Assert.Equal(
            pngs.OrderBy(name => name, StringComparer.Ordinal),
            Directory.GetFiles(evidence, "*.png").Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal));
        Assert.All(pngs, name => Assert.Contains($"screenshot={name} bytes=33\n", runLog, StringComparison.Ordinal));
        Assert.Equal(33, new FileInfo(Path.Combine(evidence, "00-desktop.png")).Length);
        Assert.True(File.Exists(Path.Combine(evidence, "app.log")));
        Assert.True(File.Exists(Path.Combine(evidence, "server.log")));
        Assert.True(File.Exists(Path.Combine(evidence, "opencode.log")));
    }

    [Fact]
    public void RunSupportsLabelledComposerAndRgbaCapture()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture
        {
            PromptByLabel = true,
            CaptureColorType = 6,
        };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("log=opencode.log\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("failure=", runLog, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(evidence, "app.log")));
        Assert.True(File.Exists(Path.Combine(evidence, "server.log")));
        Assert.True(File.Exists(Path.Combine(evidence, "opencode.log")));
        Assert.Equal(33, new FileInfo(Path.Combine(evidence, "05-columns.png")).Length);
    }

    [Fact]
    public void RunCopiesLogsAndSucceedsWhenOptionalLogDirectoryHasNoLogFile()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture
        {
            NoOpencodeLog = true,
            EmptyOpencodeLogDirectory = true,
        };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("log=app.log\n", runLog, StringComparison.Ordinal);
        Assert.Contains("log=server.log\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("log=opencode.log", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("failure=", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.True(fixture.EmptyOpencodeLogDirectoryCreated);
        Assert.False(File.Exists(Path.Combine(evidence, "opencode.log")));
    }

    [Fact]
    public void RunFailsAndStillStopsProcessesWhenOptionalLogCannotBeRead()
    {
        // Test kind: collaboration test.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = new PanelFixture { MakeOpencodeLogUnreadable = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith(
            "cleanup failed: collect-logs: collect opencode.log failed reading ",
            error.Message,
            StringComparison.Ordinal);
        Assert.True(fixture.Drive.Disposed);
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(1, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("log=app.log\n", runLog, StringComparison.Ordinal);
        Assert.Contains("log=server.log\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("log=opencode.log", runLog, StringComparison.Ordinal);
        Assert.Contains("cleanup_error=collect-logs: collect opencode.log failed reading ", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.Contains("failure=cleanup failed: collect-logs: ", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("verified installed Desktop panel", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(evidence, "app.log")));
        Assert.True(File.Exists(Path.Combine(evidence, "server.log")));
        Assert.False(File.Exists(Path.Combine(evidence, "opencode.log")));
    }

    [Fact]
    public void RunFailsAndStillStopsProcessesWhenEvidenceLogCannotBeWritten()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");
        _ = Directory.CreateDirectory(Path.Combine(evidence, "app.log"));

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith(
            "cleanup failed: collect-logs: collect app.log failed writing ",
            error.Message,
            StringComparison.Ordinal);
        Assert.True(fixture.Drive.Disposed);
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(1, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.DoesNotContain("log=app.log", runLog, StringComparison.Ordinal);
        Assert.Contains("log=server.log\n", runLog, StringComparison.Ordinal);
        Assert.Contains("log=opencode.log\n", runLog, StringComparison.Ordinal);
        Assert.Contains("cleanup_error=collect-logs: collect app.log failed writing ", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.Contains("failure=cleanup failed: collect-logs: ", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("verified installed Desktop panel", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(evidence, "app.log")));
        Assert.True(Directory.Exists(Path.Combine(evidence, "app.log")));
        Assert.True(File.Exists(Path.Combine(evidence, "server.log")));
        Assert.True(File.Exists(Path.Combine(evidence, "opencode.log")));
    }

    [Fact]
    public void RunFailsAndStillTearsDownWhenDriveDisposalFails()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture
        {
            DriveDisposeError = new InstalledPanelException("drive dispose failed"),
        };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("cleanup failed: dispose-drive: drive dispose failed", error.Message);
        Assert.True(fixture.Drive.Disposed);
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(1, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("log=app.log\n", runLog, StringComparison.Ordinal);
        Assert.Contains("log=server.log\n", runLog, StringComparison.Ordinal);
        Assert.Contains("log=opencode.log\n", runLog, StringComparison.Ordinal);
        Assert.Contains("cleanup_error=dispose-drive: drive dispose failed\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.Contains("failure=cleanup failed: dispose-drive: drive dispose failed\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("verified installed Desktop panel", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenTeardownProcessListingFails()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { ListProcessesFails = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal(
            "cleanup failed: teardown: desktop: list guest processes failed with exit 1: ps failed; "
            + "server: list guest processes failed with exit 1: ps failed",
            error.Message);
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(1, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        Assert.NotNull(fixture.LastTempRoot);
        Assert.True(Directory.Exists(fixture.LastTempRoot));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("cleanup_error=teardown: desktop: list guest processes failed with exit 1: ps failed", runLog, StringComparison.Ordinal);
        Assert.Contains("failure=cleanup failed: teardown: ", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown=owned-service-stopped", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("verified installed Desktop panel", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenTeardownProcessListingTimesOut()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { ListProcessesTimesOut = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Contains(
            "desktop: list guest processes failed with exit 124 (timed out)",
            error.Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "server: list guest processes failed with exit 124 (timed out)",
            error.Message,
            StringComparison.Ordinal);
        Assert.All(fixture.Handles, handle => Assert.True(handle.Disposed));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("cleanup_error=teardown: ", runLog, StringComparison.Ordinal);
        Assert.Contains("(timed out)", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown=owned-service-stopped", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunAcceptsKernelThreadsWithoutSessionInGuestListing()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { IncludeKernelThread = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("teardown=owned-service-stopped", runLog, StringComparison.Ordinal);
        Assert.Equal([4243, 4242], fixture.SignaledPids);
    }

    [Theory]
    [InlineData("not-a-process\n")]
    [InlineData("abc 1\n")]
    [InlineData("1 abc\n")]
    [InlineData("0 1\n")]
    [InlineData("1 -1\n")]
    public void RunFailsWhenTeardownProcessListingIsMalformed(string listing)
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { MalformedTeardownListing = listing };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Contains(
            $"guest process listing contains invalid line '{listing.Trim()}'",
            error.Message,
            StringComparison.Ordinal);
        Assert.All(fixture.Handles, handle => Assert.True(handle.Disposed));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("cleanup_error=teardown: ", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown=owned-service-stopped", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenTeardownFindsSurvivingSessionMember()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { SurvivingSessionMember = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Contains(
            "desktop: owned desktop session 4243 still has member processes: 9001",
            error.Message,
            StringComparison.Ordinal);
        Assert.Contains(9001, fixture.SignaledPids);
        Assert.DoesNotContain(9999, fixture.SignaledPids);
        Assert.All(fixture.Handles, handle => Assert.True(handle.Disposed));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("teardown_session=server session=4242 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("cleanup_error=teardown: desktop: owned desktop session 4243 still has member processes: 9001\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown=owned-service-stopped", runLog, StringComparison.Ordinal);
        Assert.Contains("failure=cleanup failed: teardown: ", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenLaunchedProcessDoesNotExitWithinBoundedTeardownWait()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture
        {
            SuppressHandlesInTeardownListing = true,
            WaitForExitTimesOut = true,
        };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Contains(
            "desktop: launched desktop pid 4243 did not exit within bounded teardown wait",
            error.Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "server: launched server pid 4242 did not exit within bounded teardown wait",
            error.Message,
            StringComparison.Ordinal);
        Assert.Empty(fixture.SignaledPids);
        Assert.All(fixture.Handles, handle => Assert.True(handle.Disposed));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("cleanup_error=teardown: ", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown=owned-service-stopped", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown_session=", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenStoppingSessionMemberFails()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { KillSignalsFail = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Contains(
            "desktop: stop desktop session member pid 4243 failed with exit 1: kill failed",
            error.Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "server: stop server session member pid 4242 failed with exit 1: kill failed",
            error.Message,
            StringComparison.Ordinal);
        Assert.Equal([4242, 4243], fixture.SignaledPids.Distinct().OrderBy(pid => pid));
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(1, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("cleanup_error=teardown: ", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown=owned-service-stopped", runLog, StringComparison.Ordinal);
        Assert.Contains("failure=cleanup failed: teardown: ", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenTrackedHandleKillThrowsAndProcessStaysAlive()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture
        {
            HandleKillThrows = true,
            WaitForExitTimesOut = true,
        };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Contains(
            "desktop: stop launched desktop pid 4243 failed: process already exited",
            error.Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "server: stop launched server pid 4242 failed: process already exited",
            error.Message,
            StringComparison.Ordinal);
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(0, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("cleanup_error=teardown: ", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown=owned-service-stopped", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunSucceedsWhenKillReportsProcessAlreadyExited()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { HandleKillThrows = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(0, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        Assert.Empty(fixture.SignaledPids);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("teardown_session=desktop session=4243 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown_session=server session=4242 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunSucceedsWhenOwnedProcessExitsDuringBoundedTeardownPolling()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { SignalsBeforeExit = 2 };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        Assert.Equal(2, fixture.SignaledPids.Count(pid => pid == 4243));
        Assert.Equal(2, fixture.SignaledPids.Count(pid => pid == 4242));
        Assert.DoesNotContain(9999, fixture.SignaledPids);
        Assert.All(fixture.Handles, handle => Assert.True(handle.Disposed));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("teardown_session=desktop session=4243 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown_session=server session=4242 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("failure=", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunSucceedsWhenLaunchedProcessesAlreadyExited()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { HandlesExitDuringRun = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        Assert.Empty(fixture.SignaledPids);
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(0, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("teardown_session=desktop session=4243 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown_session=server session=4242 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("failure=", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunSucceedsWhenSignalReportsFailureButMemberIsAlreadyGone()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture
        {
            KillSignalsFail = true,
            KillFailureStillExits = true,
        };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        Assert.Equal([4242, 4243], fixture.SignaledPids.Distinct().OrderBy(pid => pid));
        Assert.All(fixture.Handles, handle => Assert.True(handle.Disposed));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("teardown_session=desktop session=4243 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown_session=server session=4242 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("failure=", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunSucceedsWhenOwnedProcessExitsOnFinalTeardownAttempt()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { SignalsBeforeExit = 20 };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        Assert.Equal(20, fixture.SignaledPids.Count(pid => pid == 4243));
        Assert.Equal(20, fixture.SignaledPids.Count(pid => pid == 4242));
        Assert.All(fixture.Handles, handle => Assert.True(handle.Disposed));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("teardown_session=desktop session=4243 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown_session=server session=4242 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("failure=", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunSignalsOnlyOwnedSessionsAndLeavesUnrelatedProcessUntouched()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        Assert.Equal([4242, 4243], fixture.SignaledPids.Distinct().OrderBy(pid => pid));
        Assert.DoesNotContain(9999, fixture.SignaledPids);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.DoesNotContain("9999", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenLaunchProcessIsInAnotherSession()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { WrongLaunchSession = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal(
            "launched server pid 4242 is in session 5242; expected its own session 4242",
            error.Message);
        Assert.Single(fixture.Handles);
        Assert.True(fixture.Handles[0].Disposed);
        Assert.Single(Directory.GetDirectories(fixture.Workspace.Root, "installed-panel-*"));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains(
            "cleanup_error=teardown: server: launched server pid 4242 did not have a verified dedicated session\n",
            runLog,
            StringComparison.Ordinal);
        Assert.Contains("failure=launched server pid 4242 is in session 5242; expected its own session 4242\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown=owned-service-stopped", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenLaunchProcessIsMissingFromGuestListing()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { OmitLaunchHandle = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal(
            "launched server pid 4242 was not observed in the guest process listing",
            error.Message);
        Assert.Single(fixture.Handles);
        Assert.True(fixture.Handles[0].Disposed);
        Assert.Single(Directory.GetDirectories(fixture.Workspace.Root, "installed-panel-*"));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains(
            "cleanup_error=teardown: server: launched server pid 4242 did not have a verified dedicated session\n",
            runLog,
            StringComparison.Ordinal);
        Assert.DoesNotContain("teardown=owned-service-stopped", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunRetainsPrimaryUiFailureWhenTeardownAlsoFails()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture
        {
            NoSessionTitle = true,
            ListProcessesFails = true,
        };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("a routed session tab was not observed; visible nodes: ", error.Message, StringComparison.Ordinal);
        Assert.True(fixture.Drive.Disposed);
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(1, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        Assert.NotNull(fixture.LastTempRoot);
        Assert.True(Directory.Exists(fixture.LastTempRoot));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("failure=a routed session tab was not observed; visible nodes: ", runLog, StringComparison.Ordinal);
        Assert.Contains("cleanup_error=teardown: desktop: list guest processes failed with exit 1: ps failed", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown=owned-service-stopped", runLog, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(evidence, "run.log")));
    }

    // Test kind: collaboration guardrail; failing to start the process listing or signal helper
    // while tearing down the desktop session is recorded for that session, the server session is
    // still torn down, the primary UI failure is preserved, and no teardown receipt is emitted.
    [Theory]
    [InlineData("process-list")]
    [InlineData("signal-helper")]
    public void RunReportsDesktopProcessStartupFailureAndStillTearsDownServer(string failure)
    {
        using var fixture = new PanelFixture { NoSessionTitle = true };
        FailDesktopProcessStartup(fixture, failure);
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("a routed session tab was not observed; visible nodes: ", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, fixture.Handles.Count);
        Assert.All(fixture.Handles, handle => Assert.True(handle.Disposed));
        Assert.Equal(1, fixture.Handles[0].KillCount);
        Assert.Equal(1, fixture.Handles[1].KillCount);
        Assert.Contains(4242, fixture.SignaledPids);
        Assert.DoesNotContain("installed-panel: teardown=verified", fixture.Output.ToString(), StringComparison.Ordinal);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains(
            failure == "process-list"
                ? "cleanup_error=teardown: desktop: cannot start process 'ps': boom"
                : "cleanup_error=teardown: desktop: cannot start process '/bin/sh': boom",
            runLog,
            StringComparison.Ordinal);
        Assert.Contains("teardown_session=server session=4242 members=0\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown=owned-service-stopped", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunStopsOwnedSessionsAndWritesFailureEvidenceWhenScreenshotCannotBeWritten()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");
        _ = Directory.CreateDirectory(evidence);
        _ = Directory.CreateDirectory(Path.Combine(evidence, "00-plugin-consent.png"));

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("installed-panel file operation failed: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("00-plugin-consent.png", error.Message, StringComparison.Ordinal);
        Assert.True(fixture.Drive.Disposed);
        Assert.Equal(2, fixture.Handles.Count);
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(1, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        Assert.Equal([4242, 4243], fixture.SignaledPids.Distinct().OrderBy(pid => pid));
        Assert.NotNull(fixture.LastTempRoot);
        Assert.False(Directory.Exists(fixture.LastTempRoot));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains($"failure={error.Message}\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown_session=desktop session=4243 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown_session=server session=4242 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("cleanup_error=", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("screenshot=00-plugin-consent.png", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("verified installed Desktop panel", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(evidence, "app.log")));
        Assert.True(File.Exists(Path.Combine(evidence, "server.log")));
        Assert.True(File.Exists(Path.Combine(evidence, "opencode.log")));
        Assert.Empty(Directory.GetDirectories(fixture.Workspace.Root, "installed-panel-*"));
    }

    [Fact]
    public void RunFailsWithoutReportingSuccessWhenRunLogCannotBeWritten()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");
        _ = Directory.CreateDirectory(evidence);
        _ = Directory.CreateDirectory(Path.Combine(evidence, "run.log"));

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("write run evidence failed: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("run.log", error.Message, StringComparison.Ordinal);
        Assert.True(fixture.Drive.Disposed);
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(1, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        Assert.NotNull(fixture.LastTempRoot);
        Assert.False(Directory.Exists(fixture.LastTempRoot));
        Assert.DoesNotContain("verified installed Desktop panel", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void RunRetainsPrimaryFailureWhenScreenshotAndRunLogCannotBeWritten()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");
        _ = Directory.CreateDirectory(evidence);
        _ = Directory.CreateDirectory(Path.Combine(evidence, "00-plugin-consent.png"));
        _ = Directory.CreateDirectory(Path.Combine(evidence, "run.log"));

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("installed-panel file operation failed: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("00-plugin-consent.png", error.Message, StringComparison.Ordinal);
        Assert.Contains("; write run evidence failed: ", error.Message, StringComparison.Ordinal);
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(1, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        Assert.NotNull(fixture.LastTempRoot);
        Assert.False(Directory.Exists(fixture.LastTempRoot));
        Assert.DoesNotContain("verified installed Desktop panel", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenEvidenceDirectoryCannotBeCreated()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");
        File.WriteAllText(evidence, "not a directory");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("installed-panel file operation failed: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("; write run evidence failed: ", error.Message, StringComparison.Ordinal);
        Assert.Equal("installed-panel", fixture.Guard.Surface);
        Assert.Empty(fixture.Handles);
        Assert.Equal(0, fixture.Drive.HandshakeCount);
        Assert.True(File.Exists(evidence));
        Assert.Empty(Directory.GetDirectories(fixture.Workspace.Root, "installed-panel-*"));
    }

    [Theory]
    [InlineData("installed-panel is not isolated")]
    [InlineData(null)]
    public void RunRejectsFailedAttestationBeforeProbeOrDispatch(string? message)
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        fixture.Guard.Result = new GuardResult(1, null, message);
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal(message ?? "installed-panel is not isolated", error.Message);
        Assert.Equal("installed-panel", fixture.Guard.Surface);
        Assert.Empty(fixture.Process.Requests);
        Assert.False(Directory.Exists(evidence));
        Assert.Equal(
            1,
            fixture.Output.ToString().Split('\n').Count(line => line.Trim() == "installed-panel: teardown=verified"));
    }

    [Fact]
    public void RunRejectsInvalidGuestProofBeforeProfileOrUiDispatch()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture();
        fixture.Package = ProcessText("install ok installed|2.5.0|arm64\n");
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal(
            "OpenCode Desktop 2.6.1 arm64 is not installed: 'install ok installed|2.5.0|arm64'",
            error.Message);
        Assert.False(Directory.Exists(evidence));
        Assert.Empty(fixture.Handles);
        Assert.Equal(0, fixture.Drive.HandshakeCount);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "bash");
        Assert.Empty(Directory.GetDirectories(fixture.Workspace.Root, "installed-panel-*"));
        Assert.Equal(
            1,
            fixture.Output.ToString().Split('\n').Count(line => line.Trim() == "installed-panel: teardown=verified"));
    }

    [Fact]
    public void RunWritesFailureEvidenceWhenProfileCreationFails()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        fixture.Chmod = Exit(1);
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("prepare isolated runtime directory failed with exit 1", error.Message);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("failure=prepare isolated runtime directory failed with exit 1\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown=", runLog, StringComparison.Ordinal);
        Assert.Empty(fixture.Handles);
        Assert.Equal(0, fixture.Drive.HandshakeCount);
        Assert.Empty(Directory.GetDirectories(fixture.Workspace.Root, "installed-panel-*"));
    }

    [Fact]
    public void RunFailsBeforeUiWhenPluginInstallFails()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        fixture.Install = Exit(2, string.Empty, "npm failed");
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("install oc-fleet plugin failed with exit 2: npm failed", error.Message);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("failure=install oc-fleet plugin failed with exit 2: npm failed\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown_session=", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("log=app.log", runLog, StringComparison.Ordinal);
        Assert.Empty(fixture.Handles);
        Assert.Equal(0, fixture.Drive.HandshakeCount);
        Assert.Empty(Directory.GetDirectories(fixture.Workspace.Root, "installed-panel-*"));
    }

    [Theory]
    [InlineData("not-ready")]
    [InlineData("long-output")]
    [InlineData("missing-directory")]
    public void RunFailsWhenOpenCodeServerDoesNotBecomeReady(string scenario)
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        switch (scenario)
        {
            case "not-ready":
                fixture.ServerNotReady = true;
                break;
            case "long-output":
                fixture.ServerLongOutput = true;
                break;
            case "missing-directory":
                fixture.ServerMissingDirectory = true;
                break;
            default:
                throw new InvalidOperationException($"unknown scenario '{scenario}'");
        }

        var evidence = fixture.Workspace.PathFor("evidence");
        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("OpenCode server did not become ready: ", error.Message, StringComparison.Ordinal);
        if (scenario == "not-ready")
        {
            Assert.Contains("server still starting", error.Message, StringComparison.Ordinal);
        }
        else if (scenario == "long-output")
        {
            Assert.Contains("server-tail", error.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.EndsWith("(no output)", error.Message, StringComparison.Ordinal);
        }

        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("teardown_session=server session=4242 members=0\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown_session=desktop", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        if (scenario != "missing-directory")
        {
            Assert.Contains("log=server.log\n", runLog, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("log=app.log", runLog, StringComparison.Ordinal);
        Assert.Single(fixture.Handles);
        Assert.Equal(4242, fixture.Handles[0].Id);
        Assert.Equal([4242], fixture.SignaledPids.Distinct().OrderBy(pid => pid));
        Assert.DoesNotContain(9999, fixture.SignaledPids);
        Assert.True(fixture.Handles[0].Disposed);
    }

    [Fact]
    public void RunRetriesWhenServerLogAppearsLate()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { ServerDelayed = true, DriveNotReady = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("OpenCode Desktop Drive endpoint did not become ready: ", error.Message, StringComparison.Ordinal);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("server=http://127.0.0.1:4567\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.Equal(2, fixture.Handles.Count);
    }

    [Theory]
    [InlineData("not-ready")]
    [InlineData("long-output")]
    public void RunFailsWhenDriveDoesNotBecomeReady(string scenario)
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        if (scenario == "not-ready")
        {
            fixture.DriveNotReady = true;
        }
        else
        {
            fixture.DriveLongOutput = true;
        }

        var evidence = fixture.Workspace.PathFor("evidence");
        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("OpenCode Desktop Drive endpoint did not become ready: ", error.Message, StringComparison.Ordinal);
        Assert.Contains(scenario == "not-ready" ? "rune-drive: starting" : "drive-tail", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(evidence, "00-desktop.png")));
        Assert.Equal(0, fixture.Drive.HandshakeCount);
    }

    [Fact]
    public void RunDisposesDriveWhenHandshakeFailsAfterLateEndpointLog()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { DriveDelayed = true, HandshakeFails = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("drive handshake failed", error.Message);
        Assert.Equal(1, fixture.Drive.HandshakeCount);
        Assert.True(fixture.Drive.Disposed);
        Assert.Contains("log=opencode.log\n", File.ReadAllText(Path.Combine(evidence, "run.log")), StringComparison.Ordinal);
        Assert.Equal(2, fixture.Handles.Count);
        Assert.All(fixture.Handles, handle => Assert.True(handle.Disposed));
    }

    [Fact]
    public void RunStopsBothOwnedSessionsAndWritesEvidenceWhenDriveReplyIsUnexpected()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture
        {
            UnexpectedDriveError = new InvalidOperationException("unexpected drive response body"),
        };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("installed-panel failed unexpectedly: unexpected drive response body", error.Message);
        Assert.True(fixture.Drive.Disposed);
        Assert.Equal(2, fixture.Handles.Count);
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(1, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        Assert.Equal([4242, 4243], fixture.SignaledPids.Distinct().OrderBy(pid => pid));
        Assert.NotNull(fixture.LastTempRoot);
        Assert.False(Directory.Exists(fixture.LastTempRoot));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("failure=installed-panel failed unexpectedly: unexpected drive response body\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown_session=desktop session=4243 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown_session=server session=4242 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.Equal(
            1,
            fixture.Output.ToString().Split('\n').Count(line => line.Trim() == "installed-panel: teardown=verified"));
    }

    [Fact]
    public void RunTearsDownBothOwnedSessionsWhenDriveDisposalThrowsUnexpectedError()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture
        {
            DriveDisposeError = new InvalidOperationException("dispose fault"),
        };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("cleanup failed: dispose-drive: dispose fault", error.Message);
        Assert.True(fixture.Drive.Disposed);
        Assert.Equal(2, fixture.Handles.Count);
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(1, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("cleanup_error=dispose-drive: dispose fault\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown_session=desktop session=4243 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown_session=server session=4242 members=0\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.Equal(
            1,
            fixture.Output.ToString().Split('\n').Count(line => line.Trim() == "installed-panel: teardown=verified"));
    }

    [Fact]
    public void RunFailsWhenDefaultLayoutIsNotTabs()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { DefaultLayoutSidebar = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("default layout was 'Sidebar'; expected Tabs", error.Message);
        Assert.False(File.Exists(Path.Combine(evidence, "12-settings.png")));
    }

    [Fact]
    public void RunFailsWhenSidebarLayoutSelectionDoesNotApply()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { LayoutClickIgnored = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("selected layout was 'Tabs'; expected Sidebar", error.Message);
        Assert.False(File.Exists(Path.Combine(evidence, "13-layout-sidebar.png")));
    }

    [Fact]
    public void RunFailsWhenSelectedLayoutIsMissing()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { NoSelectedLayout = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("selected layout was not observed; visible nodes: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("generic:Other", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenPluginConsentDoesNotClear()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { EnableStays = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("UI node 'Enable plugin button' remained visible; visible nodes: ", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(evidence, "00-desktop.png")));
    }

    [Fact]
    public void RunFailsWhenSessionTitleNeverArrives()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { NoSessionTitle = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("a routed session tab was not observed; visible nodes: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("tab:Session", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RunRenamesSessionThroughInlineHeaderInputBeforeObservingRoute()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture();
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("command=Rename session\n", runLog, StringComparison.Ordinal);
        Assert.Contains("session_title=Greeting\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("failure=", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunRenamesSessionWhenInlineInputMatchesById()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { RenameInputByIdOnly = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("session_title=Greeting\n", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsRenameCheckpointWhenSelectedTabDoesNotShowGreeting()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { RenamedSessionTitle = "Hello" };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("a routed session tab was not observed; visible nodes: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("tab:Hello", error.Message, StringComparison.Ordinal);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.DoesNotContain("session_title=Hello", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenRenameCommandOpensNoInput()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { RenameCommandIgnored = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("UI node 'rename session input' was not observed; visible nodes: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("tab:Session", error.Message, StringComparison.Ordinal);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("failure=UI node 'rename session input' was not observed; visible nodes: ", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("observed=tabs ", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenRenameInputHasAnotherIdentity()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { RenameWrongInput = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("UI node 'rename session input' was not observed; visible nodes: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("textbox:other (other-input)", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenRenameInputIsMissing()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { RenameInputMissing = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("UI node 'rename session input' was not observed; visible nodes: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("(no visible nodes)", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenRenameInputStaysOpen()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { RenameInputStays = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("UI node 'rename session input' remained visible; visible nodes: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("textbox:rename", error.Message, StringComparison.Ordinal);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.DoesNotContain("observed=tabs ", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenSessionComposerIsMissing()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { MissingComposer = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("UI node 'session composer' was not observed; visible nodes: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("textbox:empty", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenSessionSendButtonIsMissing()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { MissingSend = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("UI node 'session send button' was not observed; visible nodes: ", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenFleetInitDoesNotCreateBoard()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { CreateBoardOnInit = false };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("fleet_init did not initialize the Fleet board", error.Message);
        Assert.True(File.Exists(Path.Combine(evidence, "04-fleet-init.png")));
        Assert.Contains("failure=fleet_init did not initialize the Fleet board\n", File.ReadAllText(Path.Combine(evidence, "run.log")), StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenEngineRejectsFleetInit()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { Init = ProcessText("{\"error\":\"bad init\"}\n") };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("installed engine rejected fleet_init: {\"error\":\"bad init\"}", error.Message);
        Assert.True(File.Exists(Path.Combine(evidence, "04-fleet-init.png")));
        Assert.Contains(
            "failure=installed engine rejected fleet_init: {\"error\":\"bad init\"}\n",
            File.ReadAllText(Path.Combine(evidence, "run.log")),
            StringComparison.Ordinal);
    }

    [Fact]
    public void RunRefreshesBoardWhenCheckAgainHasBeenReplaced()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { NoCheckAgainAfterInit = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("observed=tabs ", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("failure=", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenEngineRejectsSeededTasks()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture
        {
            Seed = ProcessText("{\"error\":\"bad task\"}\n"),
            MakeTempRootReadOnlyOnTeardown = true,
        };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("installed engine rejected seeded tasks: {\"error\":\"bad task\"}", error.Message);
        Assert.NotNull(fixture.LastTempRoot);
        Assert.True(Directory.Exists(fixture.LastTempRoot));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains(
            "failure=installed engine rejected seeded tasks: {\"error\":\"bad task\"}\n",
            runLog,
            StringComparison.Ordinal);
        Assert.Contains("cleanup_error=remove-temp: ", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenTaskDetailsDialogDoesNotOpen()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { MissingTaskDetails = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("UI node 'Task details dialog' was not observed; visible nodes: ", error.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(evidence, "05-columns.png")));
        Assert.False(File.Exists(Path.Combine(evidence, "06-task-detail.png")));
    }

    [Fact]
    public void RunFailsWhenTaskDetailsDialogStaysOpen()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { TaskDetailsStays = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("UI node 'Task details dialog' remained visible; visible nodes: ", error.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(evidence, "06-task-detail.png")));
    }

    [Fact]
    public void RunFailsWhenBacklogColumnDoesNotScrollVertically()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { NoVerticalScroll = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("backlog column did not scroll vertically", error.Message);
        Assert.False(File.Exists(Path.Combine(evidence, "07-column-scrolled.png")));
    }

    [Fact]
    public void RunFailsWhenBoardDoesNotScrollHorizontally()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { NoHorizontalScroll = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("board did not scroll horizontally", error.Message);
        Assert.True(File.Exists(Path.Combine(evidence, "07-column-scrolled.png")));
        Assert.False(File.Exists(Path.Combine(evidence, "08-board-horizontal.png")));
    }

    [Fact]
    public void RunObservesOffscreenReviewColumnAfterHorizontalScroll()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { ReviewOffscreen = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        Assert.True(File.Exists(Path.Combine(evidence, "08-board-horizontal.png")));
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains("screenshot=08-board-horizontal.png bytes=33\n", runLog, StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("failure=", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenReviewColumnNeverAppears()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { MissingReview = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith(
            "UI node 'Review column' was not observed; visible nodes: ",
            error.Message,
            StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(evidence, "07-column-scrolled.png")));
        Assert.False(File.Exists(Path.Combine(evidence, "08-board-horizontal.png")));
        Assert.True(fixture.Drive.Disposed);
        Assert.All(fixture.Handles, handle =>
        {
            Assert.Equal(1, handle.KillCount);
            Assert.True(handle.Disposed);
        });
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains(
            "failure=UI node 'Review column' was not observed; visible nodes: ",
            runLog,
            StringComparison.Ordinal);
        Assert.Contains("teardown=owned-service-stopped\n", runLog, StringComparison.Ordinal);
        Assert.Equal(
            1,
            fixture.Output.ToString().Split('\n').Count(line => line.Trim() == "installed-panel: teardown=verified"));
    }

    [Fact]
    public void RunFailsWhenInteractiveActionElementIsMissingFromState()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { MissingStateElement = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("UI element 'action 'Popup'' was not observed", error.Message);
    }

    public static TheoryData<string> ObserveViewFailureCases() =>
        new()
        {
            "missing-action",
            "unfocusable-wide-action",
            "missing-surface",
            "missing-route",
            "unfocusable-narrow-action",
        };

    [Theory]
    [MemberData(nameof(ObserveViewFailureCases))]
    public void RunRejectsInvalidObservedViewState(string scenario)
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture();
        var expected = string.Empty;
        var observedCase = "tabs";
        switch (scenario)
        {
            case "missing-action":
                fixture.MissingActionLabel = "Popup";
                expected = "side action 'Popup' outside dialogs was not observed for tabs; visible nodes: ";
                break;
            case "unfocusable-wide-action":
                fixture.ActionDisabled = true;
                expected = "observed action 'Popup' focusable=false; expected true";
                break;
            case "missing-surface":
                fixture.MissingSurface = true;
                expected = "Fleet board surface outside dialogs was missing for tabs; visible nodes: ";
                break;
            case "missing-route":
                fixture.MissingRoute = true;
                expected = "selected tab route 'Greeting' was not observed for tabs route before; visible nodes: ";
                break;
            case "unfocusable-narrow-action":
                fixture.NarrowPopupEnabled = true;
                expected = "observed action 'Popup only' focusable=true; expected false";
                observedCase = "narrow-popup";
                break;
            default:
                throw new InvalidOperationException($"unknown scenario '{scenario}'");
        }

        var evidence = fixture.Workspace.PathFor("evidence");
        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith(expected, error.Message, StringComparison.Ordinal);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains($"failure={expected}", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain($"observed={observedCase} ", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenSelectedTabRouteIsNotSelectedGreeting()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { WrongSelectedTab = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith(
            "selected tab route 'Greeting' was not observed for tabs route before; visible nodes: ",
            error.Message,
            StringComparison.Ordinal);
        Assert.Contains("option:Greeting", error.Message, StringComparison.Ordinal);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains($"failure={error.Message}\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("observed=tabs ", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenSidebarEntryIsNotObservedSelected()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { UnselectedSidebarEntry = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith(
            "selected sidebar entry route 'Greeting' was not observed for sidebar route before; visible nodes: ",
            error.Message,
            StringComparison.Ordinal);
        Assert.Contains("tab:Greeting", error.Message, StringComparison.Ordinal);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains($"failure={error.Message}\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("observed=sidebar ", runLog, StringComparison.Ordinal);
    }

    public static TheoryData<string> WrongRouteAfterPopupCases() =>
        new()
        {
            "tabs-popup",
            "narrow-popup",
            "sidebar-popup",
        };

    [Theory]
    [MemberData(nameof(WrongRouteAfterPopupCases))]
    public void RunFailsWhenRouteIsNotSelectedAfterClosingPopup(string scenario)
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { WrongRouteAfterPopup = scenario };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        var expected = scenario == "sidebar-popup"
            ? $"selected sidebar entry route 'Greeting' was not observed for {scenario} route after; visible nodes: "
            : $"selected tab route 'Greeting' was not observed for {scenario} route after; visible nodes: ";
        Assert.StartsWith(expected, error.Message, StringComparison.Ordinal);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains($"failure={error.Message}\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain($"observed={scenario} ", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenPopupRouteTitleExistsUnselected()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { PopupTitleUnselected = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith(
            "popup route 'Greeting' was observed unselected for tabs-popup; visible nodes: ",
            error.Message,
            StringComparison.Ordinal);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains($"failure={error.Message}\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("observed=tabs-popup ", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunLogsSelectedPopupRouteWhenTitleIsSelectedInsideDialog()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { PopupTitleSelected = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains(
            "observed=tabs-popup layout=Tabs route_source=selected-tab route_before=Greeting popup_route=Greeting route_after=Greeting view=popup action=Side panel focusable=true surface=fleet-board viewport=1600x1000",
            runLog,
            StringComparison.Ordinal);
        Assert.Contains(
            "observed=narrow-popup layout=Tabs route_source=selected-tab route_before=Greeting popup_route=Greeting route_after=Greeting view=popup action=Popup only focusable=false surface=fleet-board viewport=760x900",
            runLog,
            StringComparison.Ordinal);
        Assert.Contains(
            "observed=sidebar-popup layout=Sidebar route_source=selected-sidebar-entry route_before=Greeting popup_route=Greeting route_after=Greeting view=popup action=Side panel focusable=true surface=fleet-board viewport=1600x1000",
            runLog,
            StringComparison.Ordinal);
    }

    [Fact]
    public void RunReturnsToSidePanelThroughCompactPopupViewAction()
    {
        // Test kind: contract test. A compact popup shows the view switch as an icon.
        using var fixture = new PanelFixture { CompactPopup = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains(
            "observed=tabs-popup layout=Tabs route_source=selected-tab route_before=Greeting popup_route=hidden route_after=Greeting view=popup action=⤢ focusable=true surface=fleet-board viewport=1600x1000",
            runLog,
            StringComparison.Ordinal);
    }

    public static TheoryData<string> PopupScopeFailureCases() =>
        new()
        {
            "no-dialog",
            "action-only-behind-dialog",
            "title-only-behind-dialog",
            "orphan-action-parent",
            "parent-cycle",
        };

    [Theory]
    [MemberData(nameof(PopupScopeFailureCases))]
    public void RunFailsWhenPopupDialogScopeIsNotObserved(string scenario)
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture();
        switch (scenario)
        {
            case "no-dialog":
                fixture.PopupMissingDialog = true;
                break;
            case "action-only-behind-dialog":
                fixture.PopupActionOnlyInDialog = true;
                break;
            case "title-only-behind-dialog":
                fixture.PopupTitleOnlyInDialog = true;
                break;
            case "orphan-action-parent":
                fixture.PopupActionOrphanParent = true;
                break;
            case "parent-cycle":
                fixture.PopupParentCycle = true;
                break;
            default:
                throw new InvalidOperationException($"unknown scenario '{scenario}'");
        }

        var evidence = fixture.Workspace.PathFor("evidence");
        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith(
            "popup dialog with action 'Side panel' and Fleet board title was not observed for tabs-popup; visible nodes: ",
            error.Message,
            StringComparison.Ordinal);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains($"failure={error.Message}\n", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("observed=tabs-popup ", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunScopesPopupActionToDialogWhenBackgroundDuplicateIsListedFirst()
    {
        // Test kind: collaboration test.
        using var fixture = new PanelFixture { BackgroundDuplicateFirst = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var exit = fixture.CreateCheck().Run(evidence, "abc1234");

        Assert.Equal(0, exit);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains(
            "observed=tabs-popup layout=Tabs route_source=selected-tab route_before=Greeting popup_route=hidden route_after=Greeting view=popup action=Side panel focusable=true surface=fleet-board viewport=1600x1000",
            runLog,
            StringComparison.Ordinal);
        Assert.Contains("fleet-view-board", fixture.Drive.ClickedNodeIds);
        Assert.Contains("fleet-switch-view", fixture.Drive.ClickedNodeIds);
        Assert.DoesNotContain("background-action", fixture.Drive.ClickedNodeIds);
    }

    public static TheoryData<string> SideScopeFailureCases() =>
        new()
        {
            "action-inside-dialog",
            "title-inside-dialog",
        };

    [Theory]
    [MemberData(nameof(SideScopeFailureCases))]
    public void RunRejectsSideActionAndTitleInsideDialogs(string scenario)
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture();
        var expected = string.Empty;
        switch (scenario)
        {
            case "action-inside-dialog":
                fixture.SideActionInsideDialog = true;
                expected = "side action 'Popup' outside dialogs was not observed for tabs; visible nodes: ";
                break;
            case "title-inside-dialog":
                fixture.SideTitleInsideDialog = true;
                expected = "Fleet board surface outside dialogs was missing for tabs; visible nodes: ";
                break;
            default:
                throw new InvalidOperationException($"unknown scenario '{scenario}'");
        }

        var evidence = fixture.Workspace.PathFor("evidence");
        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith(expected, error.Message, StringComparison.Ordinal);
        var runLog = File.ReadAllText(Path.Combine(evidence, "run.log"));
        Assert.Contains($"failure={expected}", runLog, StringComparison.Ordinal);
        Assert.DoesNotContain("observed=tabs ", runLog, StringComparison.Ordinal);
    }

    [Fact]
    public void RunFailsWhenSessionRenameCommandIsMissingFromPalette()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { CommandMissing = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.StartsWith("UI node 'command 'Rename session'' was not observed; visible nodes: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("textbox:Rename session", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RunRejectsEmptyUiSnapshotWithEmptyNodeDescription()
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture { EmptySnapshot = true };
        var evidence = fixture.Workspace.PathFor("evidence");

        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal("UI node 'Enable plugin button' was not observed; visible nodes: (no visible nodes)", error.Message);
    }

    private static readonly IReadOnlyDictionary<string, FailureCase> CaptureFailureMap =
        new Dictionary<string, FailureCase>(StringComparer.Ordinal)
        {
            ["format"] = new(
                "screenshot 00-plugin-consent.png has format 'jpeg'",
                fixture => fixture.CaptureFormat = "jpeg"),
            ["width"] = new(
                "screenshot 00-plugin-consent.png has dimensions 1601x1000; expected 1600x1000",
                fixture => fixture.CaptureWidth = 1601),
            ["height"] = new(
                "screenshot 00-plugin-consent.png has dimensions 1600x999; expected 1600x1000",
                fixture => fixture.CaptureHeight = 999),
            ["short-data"] = new(
                "screenshot 00-plugin-consent.png is not a valid PNG artifact",
                fixture => fixture.CaptureData = Png(1600, 1000)[..20]),
            ["bad-signature"] = new(
                "screenshot 00-plugin-consent.png is not a valid PNG artifact",
                fixture => fixture.CaptureData = Mutate(Png(1600, 1000), data => data[0] = 0)),
            ["data-width"] = new(
                "screenshot 00-plugin-consent.png has dimensions 1599x1000; expected 1600x1000",
                fixture => fixture.CaptureData = Mutate(
                    Png(1600, 1000),
                    data => BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(16, 4), 1599))),
            ["bit-depth"] = new(
                "screenshot 00-plugin-consent.png has an unsupported PNG header",
                fixture => fixture.CaptureData = Mutate(Png(1600, 1000), data => data[24] = 7)),
            ["color-type"] = new(
                "screenshot 00-plugin-consent.png has an unsupported PNG header",
                fixture => fixture.CaptureData = Mutate(Png(1600, 1000), data => data[25] = 3)),
            ["interlace"] = new(
                "screenshot 00-plugin-consent.png has an unsupported PNG header",
                fixture => fixture.CaptureData = Mutate(Png(1600, 1000), data => data[28] = 1)),
        };

    public static TheoryData<string> CaptureFailureCases() => new(CaptureFailureMap.Keys);

    [Theory]
    [MemberData(nameof(CaptureFailureCases))]
    public void RunRejectsInvalidScreenshotArtifact(string scenario)
    {
        // Test kind: state-based unit test.
        using var fixture = new PanelFixture();
        FailureCase failure = CaptureFailureMap[scenario];
        failure.Configure(fixture);

        var evidence = fixture.Workspace.PathFor("evidence");
        var error = Assert.Throws<InstalledPanelException>(() => fixture.CreateCheck().Run(evidence, "abc1234"));

        Assert.Equal(failure.Expected, error.Message);
        Assert.False(File.Exists(Path.Combine(evidence, "00-plugin-consent.png")));
    }

    [Fact]
    public void CreateDriveClientUsesDefaultWebSocketAdapterWhenNoFactoryIsInjected()
    {
        // Test kind: contract test.
        using var fixture = new PanelFixture();
        using IDriveClient client = fixture.CreateCheckWithoutDrive().CreateDriveClient(new Uri("ws://127.0.0.1:9/"));

        Assert.IsType<DriveClient>(client);
    }

    private static byte[] Png(int width, int height, byte colorType = 2)
    {
        var data = new byte[33];
        PngSignature.CopyTo(data, 0);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(8, 4), 13);
        Encoding.ASCII.GetBytes("IHDR").CopyTo(data, 12);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(16, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(20, 4), height);
        data[24] = 8;
        data[25] = colorType;
        data[28] = 0;
        return data;
    }

    private static byte[] Mutate(byte[] data, Action<byte[]> mutation)
    {
        mutation(data);
        return data;
    }


    private static ProcessResult Exit(int code, string stdout = "", string stderr = "") =>
        new(code, Encoding.UTF8.GetBytes(stdout), Encoding.UTF8.GetBytes(stderr));
    private static readonly string[] ExpectedDriveCapabilities =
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

    // Test kind: contract test for the loopback OpenCode Drive WebSocket adapter.
    [Theory]
    [InlineData("relative/path")]
    [InlineData("http://127.0.0.1:9000/")]
    [InlineData("ws://localhost:9000/")]
    [InlineData("ws://127.0.0.1:0/")]
    public void DriveClientRejectsNonLoopbackEndpoint(string address)
    {
        // Arrange
        var endpoint = Uri.TryCreate(address, UriKind.Absolute, out Uri? absolute)
            ? absolute
            : new Uri(address, UriKind.Relative);

        // Act
        var error = Assert.Throws<InstalledPanelException>(() => new DriveClient(endpoint));

        // Assert
        Assert.Contains("ws://127.0.0.1:<port>", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test for the OpenCode Drive handshake request shape.
    [Fact]
    public void DriveClientHandshakeSendsRequiredCapabilities()
    {
        // Arrange
        using var server = new LoopbackDriveServer(request => HandshakeResponse(request));
        using var client = new DriveClient(server.Endpoint);

        // Act
        client.Handshake();

        // Assert
        using var request = JsonDocument.Parse(Assert.Single(server.Requests));
        var root = request.RootElement;
        Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
        Assert.Equal(1, root.GetProperty("id").GetInt32());
        Assert.Equal("simulation.handshake", root.GetProperty("method").GetString());
        var parameters = root.GetProperty("params");
        Assert.Equal("oc-fleet-vm-runner", parameters.GetProperty("client").GetProperty("name").GetString());
        Assert.Equal("1", parameters.GetProperty("client").GetProperty("version").GetString());
        Assert.Equal("ui", parameters.GetProperty("expectedRole").GetString());
        Assert.Equal([1], parameters.GetProperty("offeredVersions").EnumerateArray().Select(value => value.GetInt32()));
        Assert.Equal(
            ExpectedDriveCapabilities,
            parameters.GetProperty("requiredCapabilities").EnumerateArray().Select(value => value.GetString()!));
        Assert.Empty(parameters.GetProperty("optionalCapabilities").EnumerateArray());
    }

    // Test kind: contract test for the OpenCode Drive repeat handshake guard.
    [Fact]
    public void DriveClientRejectsRepeatHandshake()
    {
        // Arrange
        using var server = new LoopbackDriveServer(request => HandshakeResponse(request));
        using var client = new DriveClient(server.Endpoint);
        client.Handshake();

        // Act
        var error = Assert.Throws<InstalledPanelException>(() => client.Handshake());

        // Assert
        Assert.Equal("OpenCode Drive handshake was already completed", error.Message);
        Assert.Single(server.Requests);
    }

    // Test kind: contract test for invalid OpenCode Drive handshake responses.
    [Theory]
    [InlineData("protocol-version", "unsupported protocol version")]
    [InlineData("role", "did not accept the ui role")]
    [InlineData("server-name", "unexpected server")]
    [InlineData("server-version", "unexpected server")]
    [InlineData("missing-capability", "missing required capabilities")]
    [InlineData("surface", "did not offer the image surface")]
    [InlineData("missing-field", "handshake response is invalid")]
    [InlineData("wrong-type", "handshake response is invalid")]
    public void DriveClientRejectsInvalidHandshake(string scenario, string expectedMessage)
    {
        // Arrange
        using var server = new LoopbackDriveServer(request => HandshakeResponse(
            request,
            result => MutateHandshake(result, scenario)));
        using var client = new DriveClient(server.Endpoint);

        // Act
        var error = Assert.Throws<InstalledPanelException>(() => client.Handshake());

        // Assert
        Assert.Contains(expectedMessage, error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test for OpenCode Drive ui.state result mapping.
    [Fact]
    public void DriveClientMapsState()
    {
        // Arrange
        using var server = new LoopbackDriveServer(
            request =>
            {
                using var document = JsonDocument.Parse(request);
                var method = document.RootElement.GetProperty("method").GetString();
                return method switch
                {
                    "simulation.handshake" => HandshakeResponse(request),
                    "ui.state" => JsonRpcResponse(
                        request,
                        JsonNode.Parse(
                            """{"elements":[{"id":"button-1","num":7,"x":10,"y":20,"width":30,"height":40,"focusable":true,"focused":false,"clickable":true,"editor":false}]}""")!),
                    _ => throw new InvalidOperationException($"unexpected method {method}"),
                };
            });
        using var client = new DriveClient(server.Endpoint);
        client.Handshake();

        // Act
        UiState state = client.State();

        // Assert
        UiElement element = Assert.Single(state.Elements);
        Assert.Equal("button-1", element.Id);
        Assert.Equal((7, 10d, 20d, 30d, 40d), (element.Num, element.X, element.Y, element.Width, element.Height));
        Assert.True(element.Focusable);
        Assert.False(element.Focused);
        Assert.True(element.Clickable);
        Assert.False(element.Editor);
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("ui.state", Method(server.Requests[1]));
        Assert.False(HasParams(server.Requests[1]));
    }

    // Test kind: contract test for OpenCode Drive ui.snapshot result mapping across fragmented frames.
    [Fact]
    public void DriveClientMapsSnapshotAcrossFragmentedFrames()
    {
        // Arrange
        using var server = new LoopbackDriveServer(
            request =>
            {
                using var document = JsonDocument.Parse(request);
                var method = document.RootElement.GetProperty("method").GetString();
                return method switch
                {
                    "simulation.handshake" => HandshakeResponse(request),
                    "ui.snapshot" => JsonRpcResponse(
                        request,
                        JsonNode.Parse(
                            """{"format":"opencode-ui-snapshot-v1","nodes":[{"id":"n1","parent":"root","role":"button","label":"Side panel","element":7,"focused":true,"selected":true,"expanded":false},{"id":"n2","role":"generic","element":8}]}""")!),
                    _ => throw new InvalidOperationException($"unexpected method {method}"),
                };
            },
            response => [response[..(response.Length / 2)], response[(response.Length / 2)..]]);
        using var client = new DriveClient(server.Endpoint);
        client.Handshake();

        // Act
        UiSnapshot snapshot = client.Snapshot();

        // Assert
        Assert.Equal(2, snapshot.Nodes.Count);
        Assert.Equal("n1", snapshot.Nodes[0].Id);
        Assert.Equal("root", snapshot.Nodes[0].Parent);
        Assert.Equal("button", snapshot.Nodes[0].Role);
        Assert.Equal("Side panel", snapshot.Nodes[0].Label);
        Assert.Equal(7, snapshot.Nodes[0].Element);
        Assert.True(snapshot.Nodes[0].Focused);
        Assert.True(snapshot.Nodes[0].Selected);
        Assert.False(snapshot.Nodes[0].Expanded);
        Assert.Null(snapshot.Nodes[1].Parent);
        Assert.Null(snapshot.Nodes[1].Label);
        Assert.False(snapshot.Nodes[1].Focused);
        Assert.False(snapshot.Nodes[1].Selected);
        Assert.False(snapshot.Nodes[1].Expanded);
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("ui.snapshot", Method(server.Requests[1]));
        Assert.False(HasParams(server.Requests[1]));
    }

    // Test kind: contract test for OpenCode Drive ui.matches result mapping.
    [Fact]
    public void DriveClientMapsMatches()
    {
        // Arrange
        using var server = new LoopbackDriveServer(
            request =>
            {
                using var document = JsonDocument.Parse(request);
                var method = document.RootElement.GetProperty("method").GetString();
                return method switch
                {
                    "simulation.handshake" => HandshakeResponse(request),
                    "ui.matches" => JsonRpcResponse(request, JsonValue.Create(true)!),
                    _ => throw new InvalidOperationException($"unexpected method {method}"),
                };
            });
        using var client = new DriveClient(server.Endpoint);
        client.Handshake();

        // Act
        var matches = client.Matches("Side panel");

        // Assert
        Assert.True(matches);
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("ui.matches", Method(server.Requests[1]));
        Assert.Equal("Side panel", Params(server.Requests[1]).GetProperty("text").GetString());
    }

    // Test kind: contract test for OpenCode Drive ui.captureImage result mapping.
    [Fact]
    public void DriveClientMapsCapture()
    {
        // Arrange
        using var server = new LoopbackDriveServer(
            request =>
            {
                using var document = JsonDocument.Parse(request);
                var method = document.RootElement.GetProperty("method").GetString();
                return method switch
                {
                    "simulation.handshake" => HandshakeResponse(request),
                    "ui.captureImage" => JsonRpcResponse(
                        request,
                        JsonSerializer.SerializeToNode(
                            new { format = "png", width = 1600, height = 1000, scale = 1.0, data = Convert.ToBase64String([1, 2, 3]) })!),
                    _ => throw new InvalidOperationException($"unexpected method {method}"),
                };
            });
        using var client = new DriveClient(server.Endpoint);
        client.Handshake();

        // Act
        CapturedImage image = client.Capture();

        // Assert
        Assert.Equal(("png", 1600, 1000, 1d), (image.Format, image.Width, image.Height, image.Scale));
        Assert.Equal([1, 2, 3], image.Data);
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("ui.captureImage", Method(server.Requests[1]));
        Assert.False(HasParams(server.Requests[1]));
    }

    // Test kind: contract test for OpenCode Drive ui.type command shape.
    [Fact]
    public void DriveClientSendsTypeCommand()
    {
        // Arrange
        using var server = EchoServer();
        using var client = new DriveClient(server.Endpoint);
        client.Handshake();

        // Act
        client.Type("hello");

        // Assert
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("ui.type", Method(server.Requests[1]));
        Assert.Equal("hello", Params(server.Requests[1]).GetProperty("text").GetString());
    }

    // Test kind: contract test for OpenCode Drive ui.press command shape.
    [Fact]
    public void DriveClientSendsPressCommand()
    {
        // Arrange
        using var server = EchoServer();
        using var client = new DriveClient(server.Endpoint);
        client.Handshake();

        // Act
        client.Press("p", ctrl: true, shift: true);

        // Assert
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("ui.press", Method(server.Requests[1]));
        var press = Params(server.Requests[1]);
        Assert.Equal("p", press.GetProperty("key").GetString());
        Assert.True(press.GetProperty("modifiers").GetProperty("ctrl").GetBoolean());
        Assert.True(press.GetProperty("modifiers").GetProperty("shift").GetBoolean());
    }

    // Test kind: contract test for the OpenCode Drive Cmd modifier used on macOS.
    [Fact]
    public void DriveClientSendsTheCommandKeyAsSuper()
    {
        // Arrange
        using var server = EchoServer();
        using var client = new DriveClient(server.Endpoint);
        client.Handshake();

        // Act
        client.Press("p", shift: true, command: true);

        // Assert
        JsonElement modifiers = Params(server.Requests[1]).GetProperty("modifiers");
        Assert.True(modifiers.GetProperty("super").GetBoolean());
        Assert.False(modifiers.GetProperty("ctrl").GetBoolean());
    }

    // Test kind: contract test for OpenCode Drive ui.click command shape.
    [Fact]
    public void DriveClientSendsClickCommand()
    {
        // Arrange
        using var server = EchoServer();
        using var client = new DriveClient(server.Endpoint);
        client.Handshake();

        // Act
        client.Click(new UiNode("node-7", "parent", "button", "Side panel", 7, true, true, false));

        // Assert
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("ui.click", Method(server.Requests[1]));
        var click = Params(server.Requests[1]);
        Assert.Equal(7, click.GetProperty("target").GetInt32());
        Assert.Equal(0, click.GetProperty("x").GetDouble());
        Assert.Equal(0, click.GetProperty("y").GetDouble());
        Assert.Equal("node-7", click.GetProperty("semantic").GetProperty("id").GetString());
    }

    // Test kind: contract test for OpenCode Drive ui.mouse scroll command shape.
    [Fact]
    public void DriveClientSendsScrollCommand()
    {
        // Arrange
        using var server = EchoServer();
        using var client = new DriveClient(server.Endpoint);
        client.Handshake();

        // Act
        client.Scroll(100, 200, "down");

        // Assert
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("ui.mouse", Method(server.Requests[1]));
        var scroll = Params(server.Requests[1]);
        Assert.Equal("scroll", scroll.GetProperty("action").GetString());
        Assert.Equal(100, scroll.GetProperty("x").GetInt32());
        Assert.Equal(200, scroll.GetProperty("y").GetInt32());
        Assert.Equal("down", scroll.GetProperty("direction").GetString());
    }

    // Test kind: contract test for OpenCode Drive ui.resize command shape.
    [Fact]
    public void DriveClientSendsResizeCommand()
    {
        // Arrange
        using var server = EchoServer();
        using var client = new DriveClient(server.Endpoint);
        client.Handshake();

        // Act
        client.Resize(760, 900);

        // Assert
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("ui.resize", Method(server.Requests[1]));
        var resize = Params(server.Requests[1]);
        Assert.Equal(760, resize.GetProperty("cols").GetInt32());
        Assert.Equal(900, resize.GetProperty("rows").GetInt32());
    }

    // Test kind: contract test for protocol errors, malformed responses and closed connections.
    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":{"code":-32000,"message":"boom"}}""", "OpenCode Drive simulation.handshake failed: boom")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":{"code":-32000}}""", "OpenCode Drive simulation.handshake failed: unknown error")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":{"code":-32000,"message":null}}""", "OpenCode Drive simulation.handshake failed: unknown error")]
    [InlineData("""{"jsonrpc":"2.0","id":1}""", "OpenCode Drive simulation.handshake returned no result")]
    public void DriveClientReportsProtocolErrors(string response, string expected)
    {
        // Arrange
        using var server = new LoopbackDriveServer(_ => response);
        using var client = new DriveClient(server.Endpoint);

        // Act
        var error = Assert.Throws<InstalledPanelException>(() => client.Handshake());

        // Assert
        Assert.Equal(expected, error.Message);
    }

    // Test kind: contract test for malformed OpenCode Drive JSON responses.
    [Fact]
    public void DriveClientReportsMalformedJsonResponse()
    {
        // Arrange
        using var server = new LoopbackDriveServer(_ => "not-json");
        using var client = new DriveClient(server.Endpoint);

        // Act
        var error = Assert.Throws<InstalledPanelException>(() => client.Handshake());

        // Assert
        Assert.StartsWith(
            "OpenCode Drive simulation.handshake returned malformed JSON:",
            error.Message,
            StringComparison.Ordinal);
    }

    // Test kind: contract test for malformed OpenCode Drive response envelopes.
    [Theory]
    [InlineData("""[]""", "OpenCode Drive simulation.handshake returned a non-object response")]
    [InlineData("""42""", "OpenCode Drive simulation.handshake returned a non-object response")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":"boom"}""", "OpenCode Drive simulation.handshake returned an invalid error envelope")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":[]}""", "OpenCode Drive simulation.handshake returned an invalid error envelope")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":{"code":-1,"message":42}}""", "OpenCode Drive simulation.handshake returned an invalid error message")]
    public void DriveClientReportsMalformedResponseEnvelopes(string response, string expected)
    {
        // Arrange
        using var server = new LoopbackDriveServer(_ => response);
        using var client = new DriveClient(server.Endpoint);

        // Act
        var error = Record.Exception(() => client.Handshake());

        // Assert
        var typed = Assert.IsType<InstalledPanelException>(error);
        Assert.Equal(expected, typed.Message);
    }

    // Test kind: contract test for invalid OpenCode Drive operation results.
    [Theory]
    [InlineData("ui.state", """{"elements":{}}""")]
    [InlineData("ui.snapshot", """{"format":"other","nodes":[]}""")]
    [InlineData("ui.snapshot", """{"format":"opencode-ui-snapshot-v1"}""")]
    [InlineData("ui.matches", """{"value":true}""")]
    [InlineData("ui.captureImage", """{"format":"jpeg","width":1,"height":1,"scale":1,"data":""}""")]
    [InlineData("ui.captureImage", """{"format":"png","width":1,"height":1,"scale":1,"data":"not-base64!"}""")]
    public void DriveClientRejectsInvalidOperationResults(string operation, string resultJson)
    {
        // Arrange
        using var server = new LoopbackDriveServer(request =>
            request.Contains("\"method\":\"simulation.handshake\"", StringComparison.Ordinal)
                ? HandshakeResponse(request)
                : JsonRpcResponse(request, JsonNode.Parse(resultJson)!));
        using var client = new DriveClient(server.Endpoint);
        client.Handshake();

        // Act
        var error = Assert.Throws<InstalledPanelException>(() => Invoke(operation, client));

        // Assert
        Assert.StartsWith($"OpenCode Drive {operation} returned an invalid result:", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test for OpenCode Drive connection failures and timeouts.
    [Fact]
    public void DriveClientReportsConnectionFailure()
    {
        // Arrange
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var client = new DriveClient(new Uri($"ws://127.0.0.1:{port}/"));

        // Act
        var error = Assert.Throws<InstalledPanelException>(() => client.Handshake());

        // Assert
        Assert.StartsWith("OpenCode Drive connect failed:", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test for bounded OpenCode Drive request timeout.
    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    public async Task DriveClientTimesOutStalledRequest(int acceptDelayMilliseconds)
    {
        // Arrange
        using var server = new LoopbackDriveServer(_ => string.Empty)
        {
            Stall = true,
            AcceptDelay = TimeSpan.FromMilliseconds(acceptDelayMilliseconds),
        };
        using var client = new DriveClient(
            server.Endpoint,
            requestTimeout: TimeSpan.FromMilliseconds(150),
            connectTimeout: TimeSpan.FromSeconds(30));

        // Act
        var error = await Assert.ThrowsAsync<InstalledPanelException>(() => HandshakeWithinGuard(client));

        // Assert
        Assert.Equal("OpenCode Drive simulation.handshake timed out", error.Message);
    }

    // Test kind: contract test for bounded OpenCode Drive connect timeout.
    [Fact]
    public async Task DriveClientTimesOutStalledConnect()
    {
        // Arrange
        using var server = new LoopbackDriveServer(_ => string.Empty) { NeverAccept = true };
        using var client = new DriveClient(
            server.Endpoint,
            requestTimeout: TimeSpan.FromMinutes(5),
            connectTimeout: TimeSpan.FromMilliseconds(150));

        // Act
        var error = await Assert.ThrowsAsync<InstalledPanelException>(() => HandshakeWithinGuard(client));

        // Assert
        Assert.Equal("OpenCode Drive connect timed out", error.Message);
    }

    // Test kind: contract test for server-closed OpenCode Drive connections.
    [Fact]
    public void DriveClientReportsClosedConnection()
    {
        // Arrange
        using var server = new LoopbackDriveServer(_ => string.Empty) { CloseWithoutResponse = true };
        using var client = new DriveClient(server.Endpoint);

        // Act
        var error = Assert.Throws<InstalledPanelException>(() => client.Handshake());

        // Assert
        Assert.Equal("OpenCode Drive closed the connection", error.Message);
    }

    // Test kind: state-based unit test for idempotent DriveClient disposal.
    [Fact]
    public void DriveClientDisposeIsIdempotent()
    {
        // Arrange
        var client = new DriveClient(new Uri("ws://127.0.0.1:9000/"));
        client.Dispose();
        Action dispose = client.Dispose;

        // Act
        var error = Record.Exception(dispose);

        // Assert
        Assert.Null(error);
    }

    // Fails with TimeoutException, instead of hanging the run, if the client never times out.
    private static Task HandshakeWithinGuard(DriveClient client) =>
        Task.Factory
            .StartNew(client.Handshake, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .WaitAsync(TimeSpan.FromSeconds(60));

    private static void Invoke(string operation, DriveClient client)
    {
        switch (operation)
        {
            case "ui.state":
                _ = client.State();
                break;
            case "ui.snapshot":
                _ = client.Snapshot();
                break;
            case "ui.matches":
                _ = client.Matches("Fleet");
                break;
            case "ui.captureImage":
                _ = client.Capture();
                break;
            default:
                throw new InvalidOperationException($"unexpected operation {operation}");
        }
    }

    private static string Method(string request)
    {
        using var document = JsonDocument.Parse(request);
        return document.RootElement.GetProperty("method").GetString()!;
    }

    private static LoopbackDriveServer EchoServer() =>
        new(request => request.Contains("\"method\":\"simulation.handshake\"", StringComparison.Ordinal)
            ? HandshakeResponse(request)
            : JsonRpcResponse(request, new JsonObject()));

    private static bool HasParams(string request)
    {
        using var document = JsonDocument.Parse(request);
        return document.RootElement.TryGetProperty("params", out _);
    }

    private static JsonElement Params(string request)
    {
        using var document = JsonDocument.Parse(request);
        return document.RootElement.GetProperty("params").Clone();
    }

    private static void MutateHandshake(JsonObject result, string scenario)
    {
        switch (scenario)
        {
            case "protocol-version":
                result["protocolVersion"] = 2;
                break;
            case "role":
                result["role"] = "server";
                break;
            case "server-name":
                result["server"]!.AsObject()["name"] = "other";
                break;
            case "server-version":
                result["server"]!.AsObject()["version"] = "2.6.0";
                break;
            case "missing-capability":
                result["capabilities"]!.AsArray().RemoveAt(0);
                result["capabilities"]!.AsArray().Add(42);
                break;
            case "surface":
                result["surface"] = "text";
                break;
            case "missing-field":
                _ = result.Remove("surface");
                break;
            case "wrong-type":
                result["protocolVersion"] = "one";
                break;
            default:
                throw new InvalidOperationException($"unexpected scenario {scenario}");
        }
    }

    private static JsonNode HandshakeResult() => JsonNode.Parse(
        """
        {"protocolVersion":1,"role":"ui","server":{"name":"opencode-rune","version":"2.6.1"},"capabilities":["ui.type","ui.press","ui.enter","ui.arrow","ui.focus","ui.click","ui.click.semantic","ui.mouse","ui.resize","ui.matches","ui.state","ui.snapshot","ui.captureImage"],"surface":"image"}
        """)!;

    private static string HandshakeResponse(string request, Action<JsonObject>? mutate = null)
    {
        JsonNode result = HandshakeResult();
        if (mutate is not null)
        {
            mutate(result.AsObject());
        }

        return JsonRpcResponse(request, result);
    }

    private static string JsonRpcResponse(string request, JsonNode result)
    {
        using var document = JsonDocument.Parse(request);
        var id = document.RootElement.GetProperty("id").GetInt32();
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result,
        }.ToJsonString();
    }

    private sealed class LoopbackDriveServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Func<string, string> _handler;
        private readonly Func<string, IReadOnlyList<string>>? _fragmenter;
        private readonly Task _acceptLoop;
        private readonly List<string> _requests = [];

        public LoopbackDriveServer(
            Func<string, string> handler,
            Func<string, IReadOnlyList<string>>? fragmenter = null)
        {
            _handler = handler;
            _fragmenter = fragmenter;
            var port = FreePort();
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            Endpoint = new Uri($"ws://127.0.0.1:{port}/");
            _acceptLoop = Task.Run(AcceptLoop);
        }

        public Uri Endpoint { get; }

        public IReadOnlyList<string> Requests
        {
            get
            {
                lock (_requests)
                {
                    return [.. _requests];
                }
            }
        }

        public bool Stall { get; init; }

        public TimeSpan AcceptDelay { get; init; }

        public bool NeverAccept { get; init; }

        public bool CloseWithoutResponse { get; init; }

        public void Dispose()
        {
            _stop.Cancel();
            try
            {
                _listener.Close();
            }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException)
            {
                _ = error;
            }

            try
            {
                _acceptLoop.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException error)
            {
                _ = error;
            }

            _stop.Dispose();
        }

        private static int FreePort()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        private async Task AcceptLoop()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().WaitAsync(_stop.Token);
                }
                catch (Exception error) when (error is OperationCanceledException or HttpListenerException or ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(() => HandleClientAsync(context));
            }
        }

        private async Task HandleClientAsync(HttpListenerContext context)
        {
            try
            {
                await Task.Delay(NeverAccept ? Timeout.InfiniteTimeSpan : AcceptDelay, _stop.Token);
                HttpListenerWebSocketContext websocket = await context.AcceptWebSocketAsync(null);
                using WebSocket socket = websocket.WebSocket;
                await ServeSocketAsync(socket);
            }
            catch (Exception error) when (error is OperationCanceledException
                or IOException
                or WebSocketException
                or HttpListenerException
                or ObjectDisposedException)
            {
                _ = error;
            }
        }

        private async Task ServeSocketAsync(WebSocket socket)
        {
            while (socket.State == WebSocketState.Open && !_stop.IsCancellationRequested)
            {
                var request = await ReceiveRequestAsync(socket);
                if (request is null)
                {
                    return;
                }

                lock (_requests)
                {
                    _requests.Add(request);
                }

                if (CloseWithoutResponse)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closing", _stop.Token);
                    return;
                }

                if (Stall)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, _stop.Token);
                    return;
                }

                var response = _handler(request);
                IReadOnlyList<string> responses = _fragmenter?.Invoke(response) ?? [response];
                await SendResponsesAsync(socket, responses);
            }
        }

        private async Task<string?> ReceiveRequestAsync(WebSocket socket)
        {
            var buffer = new byte[65536];
            using var message = new MemoryStream();
            while (true)
            {
                WebSocketReceiveResult received = await socket.ReceiveAsync(buffer, _stop.Token);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", _stop.Token);
                    return null;
                }

                await message.WriteAsync(buffer.AsMemory(0, received.Count), _stop.Token);
                if (received.EndOfMessage)
                {
                    return Encoding.UTF8.GetString(message.ToArray());
                }
            }
        }

        private async Task SendResponsesAsync(WebSocket socket, IReadOnlyList<string> responses)
        {
            for (var index = 0; index < responses.Count; index++)
            {
                await socket.SendAsync(
                    Encoding.UTF8.GetBytes(responses[index]),
                    WebSocketMessageType.Text,
                    endOfMessage: index == responses.Count - 1,
                    _stop.Token);
            }
        }
    }

    private static void FailDesktopProcessStartup(PanelFixture fixture, string failure)
    {
        Func<ProcessRequest, ProcessResult> defaults = fixture.Process.RunHandler;
        var failed = false;
        fixture.Process.RunHandler = request =>
        {
            var matches = failure == "process-list"
                ? request.FileName == "ps" && request.Environment?.ContainsKey("OC_FLEET_PANEL_ROOT") == true
                : request.FileName == "/bin/sh" && request.Arguments.Count > 4 && request.Arguments[4] == "4243";
            if (!failed && matches)
            {
                failed = true;
                throw new ProcessUnavailableException(
                    failure == "process-list"
                        ? "cannot start process 'ps': boom"
                        : "cannot start process '/bin/sh': boom");
            }

            return defaults(request);
        };
    }

    private static ProcessResult ProcessText(string text) => new(0, Encoding.UTF8.GetBytes(text), []);
}
