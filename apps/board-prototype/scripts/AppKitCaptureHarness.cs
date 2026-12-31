using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BoardPrototypeCapture;

internal static class Program
{
    private const uint Utf8 = 0x08000100;
    private const int AxValueCgPoint = 1;
    private const int AxValueCgSize = 2;
    private const int CfNumberInt = 9;
    private const int CfNumberDouble = 13;

    public static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: AppKitCaptureHarness <app-directory> <capture-directory>");
            return 2;
        }

        var harness = new CaptureRun(Path.GetFullPath(args[0]), Path.GetFullPath(args[1]));
        return harness.Run();
    }

    internal sealed class CaptureRun
    {
        private readonly string appDirectory;
        private readonly string captureDirectory;
        private readonly string executable;
        private readonly string fixture;
        private readonly string workspaceBase;
        private readonly List<CaptureRecord> captures = [];
        private readonly List<string> statusLabels = [];
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private readonly StringBuilder checks = new();
        private IntPtr originalDisplayMode;
        private bool displayChanged;
        private bool darkModeChanged;

        public CaptureRun(string appDirectory, string captureDirectory)
        {
            this.appDirectory = appDirectory;
            this.captureDirectory = captureDirectory;
            executable = Path.Combine(appDirectory, "BoardPrototype");
            fixture = Path.GetFullPath(Path.Combine(
                appDirectory,
                "..",
                "..",
                "..",
                "..",
                "BoardPrototype.Fixture",
                "bin",
                "Release",
                "net11.0",
                "BoardFixture.dll"));
            workspaceBase = Path.Combine(
                "/tmp",
                "bp" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        }

        public int Run()
        {
            try
            {
                Require(File.Exists(executable), "shipped BoardPrototype executable is missing: " + executable);
                Require(File.Exists(fixture), "BoardFixture assembly is missing: " + fixture);
                Require(AxIsProcessTrusted() != 0, "the capture harness is not trusted for macOS accessibility");
                Require(CgPreflightScreenCaptureAccess() != 0, "the capture harness lacks screen recording access");
                Directory.CreateDirectory(captureDirectory);
                Directory.CreateDirectory(workspaceBase);
                originalDisplayMode = CgDisplayCopyDisplayMode(CgMainDisplayId());
                SetDisplayMode(1024, 768, 2048, 1536);
                ConfirmDisplayCaptureSize();

                Progress("running");
                CaptureRunningWithKeyboardAccessibilityAndDock();
                Progress("dark");
                CaptureDark();
                Progress("narrow");
                CaptureNarrow();
                Progress("paused");
                CapturePaused();
                Progress("paused-scheduled");
                CapturePausedScheduled();
                Progress("empty");
                CaptureEmpty();
                Progress("loading");
                CaptureLoading();
                Progress("read-error");
                CaptureReadErrorWithLastGood();
                Progress("error-no-snapshot");
                CaptureReadErrorWithoutSnapshot();
                Progress("welcome-and-restore");
                CaptureWelcomeAndRestore();
                WriteMetadata();
                Console.WriteLine("CAPTURE_OK");
                return 0;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception);
                return 1;
            }
            finally
            {
                RestoreDisplayMode();
                if (originalDisplayMode != IntPtr.Zero)
                {
                    CfRelease(originalDisplayMode);
                    originalDisplayMode = IntPtr.Zero;
                }

                RestoreLightMode();
                try
                {
                    if (Directory.Exists(workspaceBase))
                    {
                        Directory.Delete(workspaceBase, recursive: true);
                    }
                }
                catch (IOException exception)
                {
                    Console.Error.WriteLine("capture cleanup: " + exception.Message);
                }
                catch (UnauthorizedAccessException exception)
                {
                    Console.Error.WriteLine("capture cleanup: " + exception.Message);
                }
            }
        }

        private void CaptureRunningWithKeyboardAccessibilityAndDock()
        {
            string root = CreateFixtureRoot("r");
            string ready = Path.Combine(workspaceBase, "running-ready.json");
            using AppSession app = Launch(root, null, ready);
            WaitReadyStatus(ready, "running", 15000);
            (IntPtr status, string label) = WaitStatusItem(
                app.Pid,
                "Fleet status: Running.",
                10000);
            statusLabels.Add(label);
            Require(
                label == "Fleet status: Running. 2 ready, 2 in progress, 1 in review, 2 blocked. Opens Fleet popover.",
                "unexpected running status label: " + label);
            StatusFrame frame = StatusItemFrame(status);
            Require(frame.Size.Width >= 44, "status item width is below 44 points");
            Press(status);
            WaitPopoverWindow(app.Pid, 5000);
            Sleep(300);
            PopoverNode popover = InspectPopover(status, app.Pid);
            Require(popover.Buttons.Count == 2, "running popover must expose two actions");
            Require(
                popover.Buttons[0].Label == "Open Board" && popover.Buttons[1].Label == "Refresh",
                "running popover actions are not Open Board then Refresh");
            RequireVertex(popover, "Alder Workspace");
            RequireVertex(popover, "Running");
            RequireVertex(popover, "Ready");
            RequireVertex(popover, "In progress");
            RequireVertex(popover, "Review");
            RequireVertex(popover, "Blocked");
            RequireVertex(popover, "Fleet loop not paused · 10 tasks");
            Require(popover.Buttons[0].Focused, "Open Board must start focused");
            Require(!popover.Buttons[1].Focused, "Refresh must not start focused");
            CapturePopover(app.Pid, "after-popover-running.png");
            CaptureMenuBar(status, "after-menubar-running.png");

            SendKey(48);
            WaitUntil(
                () =>
                {
                    PopoverNode current = InspectPopover(status, app.Pid);
                    return current.Buttons.Count == 2 && current.Buttons[1].Focused;
                },
                3000,
                "Tab did not move focus to Refresh");
            CapturePopover(app.Pid, "after-keyboard-focus-refresh.png");

            SendKey(48);
            WaitUntil(
                () => InspectPopover(status, app.Pid).Buttons.Count == 2 &&
                    InspectPopover(status, app.Pid).Buttons[0].Focused,
                3000,
                "Tab did not loop focus back to Open Board");
            SendKey(48);
            WaitUntil(
                () => InspectPopover(status, app.Pid).Buttons.Count == 2 &&
                    InspectPopover(status, app.Pid).Buttons[1].Focused,
                3000,
                "second Tab did not return focus to Refresh");

            SendKey(53);
            WaitPopoverClosed(app.Pid, 3000);
            Sleep(300);
            Require(FindStatusItem(app.Pid, out _), "status item disappeared after Escape");
            CaptureMenuBar(status, "after-menubar-focus.png");
            Record("keyboard.tabFocusRefresh=true");
            Record("keyboard.tabLoopsToOpenBoard=true");
            Record("keyboard.escapeClosesPopover=true");
            Record("keyboard.statusItemRemainsAfterEscape=true");

            Press(status);
            WaitPopoverWindow(app.Pid, 5000);
            Sleep(250);
            PopoverNode reopened = InspectPopover(status, app.Pid);
            Require(reopened.Buttons.Count == 2 && reopened.Buttons[0].Focused, "reopened popover must focus Open Board");
            SendKey(53);
            WaitPopoverClosed(app.Pid, 3000);
            Sleep(300);

            Require(BoardWindow(app.Pid) is not null, "board window must be visible before closing it");
            CloseBoardWindow(app.Pid);
            WaitUntil(() => BoardWindow(app.Pid) is null, 3000, "closing the board window did not hide it");
            Require(FindStatusItem(app.Pid, out _), "status item disappeared after closing the board window");
            Record("window.closeHidesBoardWindowWhileStatusItemRemains=true");

            Press(status);
            WaitPopoverWindow(app.Pid, 5000);
            Sleep(250);
            PopoverNode actionPopover = InspectPopover(status, app.Pid);
            IntPtr openBoard = actionPopover.Buttons[0].Element;
            Press(openBoard);
            WaitUntil(() => BoardWindow(app.Pid) is not null, 3000, "Open Board did not restore the hidden window");
            WaitPopoverClosed(app.Pid, 3000);
            Sleep(300);
            Record("actions.openBoardRestoresHiddenWindow=true");

            CloseBoardWindow(app.Pid);
            WaitUntil(() => BoardWindow(app.Pid) is null, 3000, "closing the restored board window did not hide it");
            PressDockItem("BoardPrototype", app.Pid);
            WaitUntil(() => BoardWindow(app.Pid) is not null, 5000, "Dock click did not reopen the hidden board window");
            Record("window.dockReopenShowsHiddenWindow=true");
            Record("accessibility.statusItemLabel=" + label);
            Record("accessibility.popoverButtons=Open Board,Refresh");
            Record("accessibility.noQuitAction=true");
            Record("accessibility.role=AXPopover");
            Record("accessibility.voiceOverInterface=macOS accessibility tree (the API VoiceOver consumes)");
            Record("mouse.statusItemPressOpensPopover=true");
        }

        private void CaptureDark()
        {
            RunChecked(
                "/usr/bin/osascript",
                ["-e", "tell application \"System Events\" to tell appearance preferences to set dark mode to true"],
                workspaceBase);
            darkModeChanged = true;
            Sleep(500);
            Require(
                RunChecked("/usr/bin/defaults", ["read", "-g", "AppleInterfaceStyle"], workspaceBase).Trim() == "Dark",
                "system appearance did not enter dark mode");
            string root = CreateFixtureRoot("d");
            string ready = Path.Combine(workspaceBase, "dark-ready.json");
            using AppSession app = Launch(root, null, ready);
            WaitReadyStatus(ready, "running", 15000);
            (IntPtr status, string label) = WaitStatusItem(app.Pid, "Fleet status: Running.", 10000);
            statusLabels.Add(label);
            Press(status);
            WaitPopoverWindow(app.Pid, 5000);
            Sleep(350);
            PopoverNode popover = InspectPopover(status, app.Pid);
            RequireVertex(popover, "Alder Workspace");
            CapturePopover(app.Pid, "after-popover-running-dark.png");
            Record("appearance.darkModePopoverCaptured=true");
            RestoreLightMode();
            Sleep(250);
        }

        private void ConfirmDisplayCaptureSize()
        {
            CGRect bounds = CgDisplayBounds(CgMainDisplayId());
            Require(
                Math.Abs(bounds.Width - 1024) < 1 && Math.Abs(bounds.Height - 768) < 1,
                "capture baseline display mode is not active");
        }

        private void CaptureNarrow()
        {
            SetDisplayMode(800, 600, 1600, 1200);
            string root = CreateFixtureRoot("n");
            string ready = Path.Combine(workspaceBase, "narrow-ready.json");
            using AppSession app = Launch(root, null, ready);
            WaitReadyStatus(ready, "running", 15000);
            (IntPtr status, string label) = WaitStatusItem(app.Pid, "Fleet status: Running.", 10000);
            statusLabels.Add(label);
            Press(status);
            WaitPopoverWindow(app.Pid, 5000);
            Sleep(350);
            PopoverNode popover = InspectPopover(status, app.Pid);
            RequireVertex(popover, "Alder Workspace");
            Require(popover.Buttons.Count == 2, "narrow popover actions missing");
            int popoverWidthPoints = (int)Math.Round(PopoverWindow(app.Pid)?.Bounds.Width ?? 0);
            CapturePopover(app.Pid, "after-popover-running-narrow.png");
            CaptureMenuBar(status, "after-menubar-running-narrow.png");
            Record("narrow.displayPoints=800x600");
            Record("narrow.captureScale=2x");
            Record("narrow.popoverWindowWidthPoints=" + popoverWidthPoints.ToString(CultureInfo.InvariantCulture));
            Require(popoverWidthPoints >= 320 && popoverWidthPoints <= 380,
                "narrow popover window width is unexpected: " + popoverWidthPoints.ToString(CultureInfo.InvariantCulture));
            SetDisplayMode(1024, 768, 2048, 1536);
        }

        private void CapturePaused()
        {
            string root = CreateFixtureRoot("p");
            string pauseDir = Path.Combine(root, ".fleet", "loop");
            Directory.CreateDirectory(pauseDir);
            File.WriteAllText(
                Path.Combine(pauseDir, "paused"),
                "{\"Paused\":true,\"Reason\":\"user requested\",\"PausedAt\":\"2026-12-31T12:00:00Z\"}");
            string ready = Path.Combine(workspaceBase, "paused-ready.json");
            using AppSession app = Launch(root, null, ready);
            WaitReadyStatus(ready, "paused", 15000);
            (IntPtr status, string label) = WaitStatusItem(app.Pid, "Fleet status: Paused.", 10000);
            statusLabels.Add(label);
            Require(label == "Fleet status: Paused. Opens Fleet popover.", "unexpected paused label: " + label);
            Press(status);
            WaitPopoverWindow(app.Pid, 5000);
            Sleep(300);
            PopoverNode popover = InspectPopover(status, app.Pid);
            RequireVertex(popover, "Paused");
            RequireVertex(popover, "Fleet loop paused by user. No ticks run while paused.");
            Require(!popover.Texts.Exists(text => text.Contains("Resume from the Board", StringComparison.Ordinal)),
                "paused popover still promises Resume from the Board");
            CapturePopover(app.Pid, "after-popover-paused.png");
            CaptureMenuBar(status, "after-menubar-paused.png");
        }

        private void CapturePausedScheduled()
        {
            string root = CreateFixtureRoot("s");
            File.WriteAllText(
                Path.Combine(root, ".fleet", "config.json"),
                """
                {
                  "peak_hour_auto_pause": {
                    "enabled": true,
                    "days": ["sun", "mon", "tue", "wed", "thu", "fri", "sat"],
                    "windows": [{ "start": "00:00", "end": "24:00" }]
                  }
                }
                """);
            string ready = Path.Combine(workspaceBase, "scheduled-ready.json");
            using AppSession app = Launch(root, null, ready);
            WaitReadyStatus(ready, "paused", 15000);
            (IntPtr status, string label) = WaitStatusItem(app.Pid, "Fleet status: Paused.", 10000);
            statusLabels.Add(label);
            Press(status);
            WaitPopoverWindow(app.Pid, 5000);
            Sleep(300);
            PopoverNode popover = InspectPopover(status, app.Pid);
            RequireVertex(popover, "Fleet loop paused for scheduled peak hours (00:00-24:00 UTC). No ticks run while paused.");
            CapturePopover(app.Pid, "after-popover-paused-scheduled.png");
        }

        private void CaptureEmpty()
        {
            string root = CreateFixtureRoot("e");
            string database = Path.Combine(root, ".fleet", "board.sqlite3");
            RunChecked(
                "/usr/bin/sqlite3",
                [database, "DELETE FROM tasks; DELETE FROM deps; DELETE FROM reviews;"],
                workspaceBase);
            string ready = Path.Combine(workspaceBase, "empty-ready.json");
            using AppSession app = Launch(root, null, ready);
            WaitReadyStatus(ready, "empty", 15000);
            (IntPtr status, string label) = WaitStatusItem(app.Pid, "Fleet status: Empty board.", 10000);
            statusLabels.Add(label);
            Require(label == "Fleet status: Empty board. Opens Fleet popover.", "unexpected empty label: " + label);
            Press(status);
            WaitPopoverWindow(app.Pid, 5000);
            Sleep(300);
            PopoverNode popover = InspectPopover(status, app.Pid);
            RequireVertex(popover, "No tasks yet");
            RequireVertex(popover, "This workspace has no tasks on its board. Open the board to see the empty workspace.");
            RequireVertex(popover, "Fleet loop not paused · 0 tasks");
            CapturePopover(app.Pid, "after-popover-empty.png");
            CaptureMenuBar(status, "after-menubar-empty.png");
        }

        private void CaptureLoading()
        {
            string root = CreateFixtureRoot("l");
            string database = Path.Combine(root, ".fleet", "board.sqlite3");
            RunChecked(
                "/usr/bin/sqlite3",
                [
                    database,
                    "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<9000) " +
                    "INSERT INTO tasks (id,title,body,status,priority,size,risk,review_count,verify_required,iteration," +
                    "acceptance,touches,tags_json,parent_id,owner,owner_session,lease_until,worktree,branch,head_sha," +
                    "checkpoint,attempts,blocked_reason,integrated_at,integration_sha,created_at,updated_at,completed_at) " +
                    "SELECT 'bulk-'||x, 'Bulk task '||x, body, status, priority, size, risk, review_count, " +
                    "verify_required, iteration, acceptance, touches, tags_json, parent_id, owner, owner_session, " +
                    "lease_until, worktree, branch, head_sha, checkpoint, attempts, blocked_reason, integrated_at, " +
                    "integration_sha, created_at, updated_at, completed_at FROM tasks CROSS JOIN n " +
                    "WHERE tasks.id='example-task-03';",
                ],
                workspaceBase);
            string ready = Path.Combine(workspaceBase, "loading-ready.json");
            using AppSession app = Launch(root, null, ready);
            (IntPtr status, string label) = WaitStatusItem(app.Pid, "Fleet status: Loading board snapshot.", 10000);
            statusLabels.Add(label);
            Require(label == "Fleet status: Loading board snapshot. Opens Fleet popover.", "unexpected loading label: " + label);
            WaitForBoardWindow(app.Pid);
            Press(status);
            WaitPopoverWindow(app.Pid, 5000);
            Sleep(350);
            PopoverNode popover = InspectPopover(status, app.Pid);
            RequireVertex(popover, "Reading the latest board snapshot…");
            CapturePopover(app.Pid, "after-popover-loading.png");
            CaptureMenuBar(status, "after-menubar-loading.png");
        }

        private void CaptureReadErrorWithLastGood()
        {
            string root = CreateFixtureRoot("er");
            string ready = Path.Combine(workspaceBase, "error-ready.json");
            using AppSession app = Launch(root, null, ready, "--refresh-ms", "150");
            WaitReadyStatus(ready, "running", 15000);
            _ = WaitStatusItem(app.Pid, "Fleet status: Running.", 10000);
            string database = Path.Combine(root, ".fleet", "board.sqlite3");
            File.Delete(database);
            WaitReadyStatus(ready, "error", 10000);
            (IntPtr status, string label) = WaitStatusItem(app.Pid, "Fleet status: Board read failed.", 5000);
            statusLabels.Add(label);
            Require(!File.Exists(database), "read error recreated the board file");
            Press(status);
            WaitPopoverWindow(app.Pid, 5000);
            Sleep(300);
            PopoverNode popover = InspectPopover(status, app.Pid);
            RequireVertex(popover, "Read error");
            RequireVertex(popover, "Board read failed");
            RequireVertex(popover, "Showing the last good snapshot. The board file could not be read.");
            Require(popover.Texts.Exists(text => text.StartsWith("Last good ", StringComparison.Ordinal)),
                "last-good error popover lacks a last-good timestamp");
            CapturePopover(app.Pid, "after-popover-read-error.png");
            CaptureMenuBar(status, "after-menubar-read-error.png");
            Record("errorWithLastGood.boardFileNotRecreated=true");
        }

        private void CaptureReadErrorWithoutSnapshot()
        {
            string root = CreateEmptyWorkspaceRoot("ew");
            string database = Path.Combine(root, ".fleet", "board.sqlite3");
            File.WriteAllBytes(database, []);
            string ready = Path.Combine(workspaceBase, "error-no-snapshot-ready.json");
            using AppSession app = Launch(root, null, ready);
            WaitReadyStatus(ready, "error", 15000);
            (IntPtr status, string label) = WaitStatusItem(app.Pid, "Fleet status: Board read failed.", 10000);
            statusLabels.Add(label);
            WaitForBoardWindow(app.Pid);
            Press(status);
            WaitPopoverWindow(app.Pid, 5000);
            Sleep(300);
            PopoverNode popover = InspectPopover(status, app.Pid);
            RequireVertex(popover, "Read error");
            RequireVertex(popover, "Board read failed");
            RequireVertex(popover, "No snapshot");
            RequireVertex(
                popover,
                "No previous snapshot is available. The board file could not be read; check that the workspace is available, then retry.");
            RequireVertex(popover, "No counts are shown until a snapshot is read. No files were modified.");
            CapturePopover(app.Pid, "after-popover-error-no-snapshot.png");
        }

        private void CaptureWelcomeAndRestore()
        {
            string emptyDirectory = CreateEmptyWorkspaceRoot("welcome");
            string welcomePreferences = Path.Combine(workspaceBase, "welcome-preferences.json");
            if (File.Exists(welcomePreferences))
            {
                File.Delete(welcomePreferences);
            }

            string welcomeReady = Path.Combine(workspaceBase, "welcome-ready.json");
            using (AppSession welcome = LaunchWithPreferences(
                null,
                emptyDirectory,
                welcomeReady,
                welcomePreferences))
            {
                WaitReadyPage(welcomeReady, "Welcome", 15000);
                WindowInfo window = WaitForWelcomeWindow(welcome.Pid);
                Sleep(300);
                Require(!FindStatusItem(welcome.Pid, out _),
                    "Welcome must not install a menu bar status item");
                CaptureWindow(window, "after-window-welcome.png");
                Record("welcome.noStatusItem=true");
            }

            string root = CreateFixtureRoot("rs");
            string restoredPreferences = Path.Combine(workspaceBase, "restored-preferences.json");
            File.WriteAllText(
                restoredPreferences,
                JsonSerializer.Serialize(new
                {
                    lastOpenedRoot = root,
                    recentRoots = new[] { root },
                }));
            string restoredReady = Path.Combine(workspaceBase, "restored-ready.json");
            using (AppSession restored = LaunchWithPreferences(
                null,
                null,
                restoredReady,
                restoredPreferences))
            {
                WaitReadyStatus(restoredReady, "running", 15000);
                (IntPtr status, string label) = WaitStatusItem(
                    restored.Pid,
                    "Fleet status: Running.",
                    10000);
                statusLabels.Add(label);
                Require(
                    label == "Fleet status: Running. 2 ready, 2 in progress, 1 in review, 2 blocked. Opens Fleet popover.",
                    "unexpected restored status label: " + label);
                WaitForBoardWindow(restored.Pid);
                Press(status);
                WaitPopoverWindow(restored.Pid, 5000);
                Sleep(300);
                PopoverNode popover = InspectPopover(status, restored.Pid);
                Require(popover.Buttons.Count == 2, "restored popover must expose two actions");
                Require(
                    popover.Buttons[0].Label == "Open Board" && popover.Buttons[1].Label == "Refresh",
                    "restored popover actions are not Open Board then Refresh");
                RequireVertex(popover, "Alder Workspace");
                RequireVertex(popover, "Running");
                RequireVertex(popover, "Ready");
                RequireVertex(popover, "In progress");
                RequireVertex(popover, "Review");
                RequireVertex(popover, "Blocked");
                CapturePopover(restored.Pid, "after-popover-restored.png");
                CaptureMenuBar(status, "after-menubar-restored.png");
                Record("restore.statusItemRunning=true");
                Record("restore.popoverActions=true");
            }
        }

        private static void Progress(string step)
        {
            Console.WriteLine("capture step: " + step);
            Console.Out.Flush();
        }

        private void WriteMetadata()
        {
            string dll = Path.Combine(appDirectory, "BoardPrototype.dll");
            string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll))).ToLowerInvariant();
            var metadata = new
            {
                harness = "RealBoardPrototypeAppCapture",
                source = "shipped BoardPrototype executable launched against fixture workspaces; observed through the live macOS accessibility tree, CGEvent keyboard input, CGWindowList, and screencapture",
                runId = Environment.GetEnvironmentVariable("OC_FLEET_UI_ISOLATION_RUN") ?? "unset",
                commit = Environment.GetEnvironmentVariable("OC_FLEET_CAPTURE_COMMIT") ?? "unset",
                tree = Environment.GetEnvironmentVariable("OC_FLEET_CAPTURE_TREE") ?? "unset",
                appExecutable = executable,
                appDllSha256 = hash,
                captures = captures.Select(capture => new
                {
                    file = capture.File,
                    bytes = capture.Bytes,
                    sha256 = capture.Sha256,
                }),
                statusLabels,
                checks = checks.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries),
            };
            File.WriteAllText(
                Path.Combine(captureDirectory, "capture-metadata.json"),
                JsonSerializer.Serialize(metadata, JsonOptions));
        }

        private void Record(string check) => checks.Append(check).Append('\n');

        private static void RequireVertex(PopoverNode popover, string expected)
        {
            Require(
                popover.Texts.Exists(text => string.Equals(text, expected, StringComparison.Ordinal)),
                "popover text missing: " + expected + " (found: " + string.Join(" | ", popover.Texts.Distinct()) + ")");
        }

        private static void WaitForBoardWindow(int pid)
        {
            WaitUntil(() => BoardWindow(pid) is not null, 5000, "board window did not become visible");
            Sleep(350);
        }

        private void CapturePopover(int pid, string fileName)
        {
            WindowInfo window = PopoverWindow(pid)
                ?? throw new InvalidOperationException("popover window is missing before capture: " + fileName);
            CaptureWindow(window, fileName);
        }

        private void CaptureWindow(WindowInfo window, string fileName)
        {
            string path = Path.Combine(captureDirectory, fileName);
            RunChecked(
                "/usr/sbin/screencapture",
                ["-x", "-o", "-l", window.Number.ToString(CultureInfo.InvariantCulture), path],
                workspaceBase);
            FinalizeCapture(fileName, path);
        }

        private void CaptureMenuBar(IntPtr status, string fileName)
        {
            StatusFrame frame = StatusItemFrame(status);
            int screenWidth = (int)Math.Round(CgDisplayBounds(CgMainDisplayId()).Width);
            if (screenWidth <= 0)
            {
                screenWidth = 1600;
            }

            int x = Math.Max(0, (int)Math.Floor(frame.Position.X) - 24);
            int width = Math.Min(screenWidth - x, (int)Math.Ceiling(frame.Size.Width) + 48);
            string path = Path.Combine(captureDirectory, fileName);
            RunChecked(
                "/usr/sbin/screencapture",
                ["-x", "-R", $"{x},0,{width},36", path],
                workspaceBase);
            FinalizeCapture(fileName, path);
        }

        private void FinalizeCapture(string fileName, string path)
        {
            if (!File.Exists(path))
            {
                throw new InvalidOperationException("screencapture did not write " + fileName);
            }

            RunChecked("/usr/bin/xattr", ["-c", path], workspaceBase);
            byte[] content = File.ReadAllBytes(path);
            Require(
                content.Length > 1000 &&
                content[0] == 0x89 &&
                content[1] == 0x50 &&
                content[2] == 0x4E &&
                content[3] == 0x47,
                "capture is not a valid PNG: " + fileName);
            captures.Add(new CaptureRecord(
                fileName,
                content.Length,
                Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant()));
        }

        private static PopoverNode InspectPopover(IntPtr status, int pid)
        {
            _ = BoardWindow(pid);
            var entries = new List<AxEntry>();
            Walk(status, 0, 7, entries);
            IntPtr popover = entries.Find(entry => entry.Role == "AXPopover")?.Element ?? IntPtr.Zero;
            if (popover == IntPtr.Zero)
            {
                throw new InvalidOperationException("the accessibility tree has no AXPopover");
            }

            List<string> texts = CollectTexts(entries);
            List<PopoverButton> buttons = CollectButtons(entries);
            return new PopoverNode(popover, texts, buttons);
        }

        private static List<string> CollectTexts(List<AxEntry> entries)
        {
            var texts = new List<string>();
            foreach (AxEntry entry in entries)
            {
                if (entry.Role is not ("AXStaticText" or "AXTextField" or "AXPopover"))
                {
                    continue;
                }

                AddText(texts, entry.Value);
                AddText(texts, entry.Description);
                AddText(texts, entry.Title);
            }

            return texts;
        }

        private static void AddText(List<string> texts, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && !texts.Contains(value, StringComparer.Ordinal))
            {
                texts.Add(value);
            }
        }

        private static List<PopoverButton> CollectButtons(List<AxEntry> entries)
        {
            var buttons = new List<PopoverButton>();
            foreach (AxEntry entry in entries)
            {
                if (entry.Role != "AXButton")
                {
                    continue;
                }

                string? label = entry.Description ?? entry.Title ?? entry.Value;
                if (!string.IsNullOrWhiteSpace(label))
                {
                    buttons.Add(new PopoverButton(entry.Element, label, IsFocused(entry.Element)));
                }
            }

            return buttons;
        }

        private static void Walk(IntPtr element, int depth, int maxDepth, List<AxEntry> entries)
        {
            if (element == IntPtr.Zero || depth > maxDepth)
            {
                return;
            }

            string role = ReadStringAttribute(element, "AXRole") ?? string.Empty;
            entries.Add(new AxEntry(
                element,
                role,
                ReadStringAttribute(element, "AXDescription"),
                ReadStringAttribute(element, "AXTitle"),
                ReadStringAttribute(element, "AXValue")));
            foreach (IntPtr child in CopyChildren(element))
            {
                Walk(child, depth + 1, maxDepth, entries);
            }
        }

        private static void WaitReadyStatus(string readyFile, string expected, int timeoutMs)
        {
            WaitReadyField(readyFile, "status", expected, timeoutMs);
        }

        private static void WaitReadyPage(string readyFile, string expected, int timeoutMs)
        {
            WaitReadyField(readyFile, "page", expected, timeoutMs);
        }

        private static void WaitReadyField(string readyFile, string field, string expected, int timeoutMs)
        {
            WaitUntil(
                () =>
                {
                    try
                    {
                        if (!File.Exists(readyFile))
                        {
                            return false;
                        }

                        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(readyFile));
                        return document.RootElement.TryGetProperty(field, out JsonElement value) &&
                            string.Equals(value.GetString(), expected, StringComparison.Ordinal);
                    }
                    catch (IOException)
                    {
                        return false;
                    }
                    catch (JsonException)
                    {
                        return false;
                    }
                },
                timeoutMs,
                "ready file did not report " + field + " " + expected + " in " + readyFile);
        }

        private static (IntPtr Status, string Label) WaitStatusItem(int pid, string prefix, int timeoutMs)
        {
            IntPtr found = IntPtr.Zero;
            string label = string.Empty;
            WaitUntil(
                () =>
                {
                    if (!FindStatusItem(pid, out found))
                    {
                        return false;
                    }

                    label = ReadStringAttribute(found, "AXDescription") ??
                        ReadStringAttribute(found, "AXTitle") ??
                        string.Empty;
                    return label.StartsWith(prefix, StringComparison.Ordinal);
                },
                timeoutMs,
                "status item did not expose label prefix " + prefix + " (last: " + label + ")");
            return (found, label);
        }

        private static bool FindStatusItem(int pid, out IntPtr status)
        {
            status = IntPtr.Zero;
            IntPtr app = AxCreateApplication(pid);
            try
            {
                IntPtr extras = CopyAttribute(app, "AXExtrasMenuBar");
                if (extras == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    foreach (IntPtr child in CopyChildren(extras))
                    {
                        string role = ReadStringAttribute(child, "AXRole") ?? string.Empty;
                        string subrole = ReadStringAttribute(child, "AXSubrole") ?? string.Empty;
                        if (role.Contains("Menu", StringComparison.Ordinal) ||
                            subrole.Contains("Menu", StringComparison.Ordinal))
                        {
                            status = child;
                            return true;
                        }
                    }

                    var entries = new List<AxEntry>();
                    Walk(extras, 0, 4, entries);
                    AxEntry? menuExtra = entries.Find(entry =>
                        entry.Role.Contains("Menu", StringComparison.Ordinal));
                    if (menuExtra is not null)
                    {
                        status = menuExtra.Element;
                        return true;
                    }

                    return false;
                }
                finally
                {
                    CfRelease(extras);
                }
            }
            finally
            {
                CfRelease(app);
            }
        }

        private static StatusFrame StatusItemFrame(IntPtr status)
        {
            IntPtr positionValue = CopyAttribute(status, "AXPosition");
            IntPtr sizeValue = CopyAttribute(status, "AXSize");
            try
            {
                Require(
                    positionValue != IntPtr.Zero && sizeValue != IntPtr.Zero,
                    "status item has no AXPosition/AXSize");
                Require(AxValueGetValue(positionValue, AxValueCgPoint, out CgPoint point) != 0, "cannot decode AXPosition");
                Require(AxValueGetValue(sizeValue, AxValueCgSize, out CgSize size) != 0, "cannot decode AXSize");
                return new StatusFrame(point, size);
            }
            finally
            {
                if (positionValue != IntPtr.Zero)
                {
                    CfRelease(positionValue);
                }

                if (sizeValue != IntPtr.Zero)
                {
                    CfRelease(sizeValue);
                }
            }
        }

        private static void CloseBoardWindow(int pid)
        {
            IntPtr app = AxCreateApplication(pid);
            try
            {
                IntPtr windows = CopyAttribute(app, "AXWindows");
                Require(windows != IntPtr.Zero, "application has no AXWindows");
                try
                {
                    var windowEntries = new List<IntPtr>();
                    nint count = CfArrayGetCount(windows);
                    for (nint index = 0; index < count; index++)
                    {
                        windowEntries.Add(CfRetain(CfArrayGetValueAtIndex(windows, index)));
                    }

                    Require(windowEntries.Count > 0, "application has no window to close");
                    IntPtr closeButton = IntPtr.Zero;
                    foreach (IntPtr window in windowEntries)
                    {
                        closeButton = FindCloseButton(window);
                        if (closeButton != IntPtr.Zero)
                        {
                            break;
                        }
                    }

                    Require(closeButton != IntPtr.Zero, "board window close button is missing");
                    Press(closeButton);
                }
                finally
                {
                    CfRelease(windows);
                }
            }
            finally
            {
                CfRelease(app);
            }
        }

        private static IntPtr FindCloseButton(IntPtr window)
        {
            IntPtr direct = CopyAttribute(window, "AXCloseButton");
            if (direct != IntPtr.Zero)
            {
                return direct;
            }

            var entries = new List<AxEntry>();
            Walk(window, 0, 5, entries);
            return entries.Find(entry =>
                string.Equals(entry.Role, "AXButton", StringComparison.Ordinal) &&
                string.Equals(ReadStringAttribute(entry.Element, "AXSubrole"), "AXCloseButton", StringComparison.Ordinal))?.Element
                ?? IntPtr.Zero;
        }

        private static void PressDockItem(string title, int appPid)
        {
            string dockPidText = RunChecked("/usr/bin/pgrep", ["-x", "Dock"], "/tmp").Trim();
            Require(int.TryParse(dockPidText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dockPid),
                "cannot resolve Dock pid");
            IntPtr dock = AxCreateApplication(dockPid);
            try
            {
                var entries = new List<AxEntry>();
                Walk(dock, 0, 7, entries);
                AxEntry? item = entries.Find(entry =>
                    entry.Role == "AXDockItem" &&
                    string.Equals(entry.Title, title, StringComparison.Ordinal));
                Require(item is not null, "Dock item not found: " + title + " for app " + appPid);
                Press(item!.Element);
            }
            finally
            {
                CfRelease(dock);
            }
        }

        private static void Press(IntPtr element)
        {
            IntPtr action = CfStringCreate("AXPress");
            try
            {
                int error = AxPerformAction(element, action);
                Require(error == 0, "AXPress failed with error " + error.ToString(CultureInfo.InvariantCulture));
            }
            finally
            {
                CfRelease(action);
            }
        }

        private static void SendKey(ushort keyCode)
        {
            IntPtr down = CgEventCreateKeyboardEvent(IntPtr.Zero, keyCode, true);
            IntPtr up = CgEventCreateKeyboardEvent(IntPtr.Zero, keyCode, false);
            Require(down != IntPtr.Zero && up != IntPtr.Zero, "keyboard event creation failed");
            try
            {
                CgEventPost(0, down);
                CgEventPost(0, up);
            }
            finally
            {
                CfRelease(down);
                CfRelease(up);
            }

            Sleep(120);
        }

        private static bool IsFocused(IntPtr element)
        {
            IntPtr value = CopyAttribute(element, "AXFocused");
            if (value == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                return CfGetTypeId(value) == CfBooleanGetTypeId() && CfBooleanGetValue(value) != 0;
            }
            finally
            {
                CfRelease(value);
            }
        }

        private static void WaitPopoverWindow(int pid, int timeoutMs)
        {
            WaitUntil(() => PopoverWindow(pid) is not null, timeoutMs, "popover window did not appear");
        }

        private static void WaitPopoverClosed(int pid, int timeoutMs)
        {
            WaitUntil(() => PopoverWindow(pid) is null, timeoutMs, "popover window did not close");
        }

        private static WindowInfo? PopoverWindow(int pid)
        {
            return FindWindow(pid, layer => layer > 0 && layer <= 30, info =>
                info.Bounds.Width >= 280 && info.Bounds.Width <= 520 &&
                info.Bounds.Height >= 150 && info.Bounds.Height <= 900);
        }

        private static WindowInfo? BoardWindow(int pid)
        {
            return FindWindow(pid, layer => layer == 0, info =>
                info.Bounds.Width >= 200 && info.Bounds.Height >= 150);
        }

        private static WindowInfo WaitForWelcomeWindow(int pid)
        {
            WindowInfo? window = null;
            WaitUntil(
                () =>
                {
                    window = BoardWindow(pid);
                    return window is not null &&
                        window.Bounds.Width >= 680 &&
                        window.Bounds.Width <= 720;
                },
                5000,
                "the 700px Welcome window did not become visible");
            return window!;
        }

        private static WindowInfo? FindWindow(int pid, Func<int, bool> layerFilter, Func<WindowInfo, bool> boundsFilter)
        {
            IntPtr list = CgWindowListCopyWindowInfo(17, 0);
            if (list == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                nint count = CfArrayGetCount(list);
                for (nint index = 0; index < count; index++)
                {
                    IntPtr dictionary = CfArrayGetValueAtIndex(list, index);
                    if (TryWindowInfo(dictionary, pid, layerFilter, boundsFilter, out WindowInfo? info))
                    {
                        return info;
                    }
                }

                return null;
            }
            finally
            {
                CfRelease(list);
            }
        }

        private static bool TryWindowInfo(
            IntPtr dictionary,
            int pid,
            Func<int, bool> layerFilter,
            Func<WindowInfo, bool> boundsFilter,
            out WindowInfo? result)
        {
            result = null;
            if (!TryWindowHeader(dictionary, out int owner, out int layer, out int number, out CGRect bounds))
            {
                return false;
            }

            if (owner != pid || !layerFilter(layer))
            {
                return false;
            }

            var info = new WindowInfo(
                number,
                layer,
                bounds,
                ReadCfString(DictValue(dictionary, "kCGWindowName")) ?? string.Empty);
            if (!boundsFilter(info))
            {
                return false;
            }

            result = info;
            return true;
        }

        private static bool TryWindowHeader(
            IntPtr dictionary,
            out int owner,
            out int layer,
            out int number,
            out CGRect bounds)
        {
            owner = 0;
            layer = 0;
            number = 0;
            bounds = default;
            IntPtr ownerValue = DictValue(dictionary, "kCGWindowOwnerPID");
            IntPtr layerValue = DictValue(dictionary, "kCGWindowLayer");
            IntPtr numberValue = DictValue(dictionary, "kCGWindowNumber");
            IntPtr boundsValue = DictValue(dictionary, "kCGWindowBounds");
            if (ownerValue == IntPtr.Zero || layerValue == IntPtr.Zero ||
                numberValue == IntPtr.Zero || boundsValue == IntPtr.Zero)
            {
                return false;
            }

            if (!TryInt(ownerValue, out owner) ||
                !TryInt(layerValue, out layer) ||
                !TryInt(numberValue, out number))
            {
                return false;
            }

            bounds = ReadWindowBounds(boundsValue);
            return true;
        }

        private static CGRect ReadWindowBounds(IntPtr bounds)
        {
            double Read(string key) => TryDouble(DictValue(bounds, key), out double value) ? value : 0;
            return new CGRect(Read("X"), Read("Y"), Read("Width"), Read("Height"));
        }

        private AppSession Launch(string? workspaceRoot, string? workingDirectory, string readyFile, params string[] extra) =>
            LaunchCore(workspaceRoot, workingDirectory, readyFile, null, extra);

        private AppSession LaunchWithPreferences(
            string? workspaceRoot,
            string? workingDirectory,
            string readyFile,
            string preferencesPath,
            params string[] extra) =>
            LaunchCore(workspaceRoot, workingDirectory, readyFile, preferencesPath, extra);

        private AppSession LaunchCore(
            string? workspaceRoot,
            string? workingDirectory,
            string readyFile,
            string? preferencesPath,
            string[] extra)
        {
            if (File.Exists(readyFile))
            {
                File.Delete(readyFile);
            }

            var argumentList = new List<string>();
            if (workspaceRoot is not null)
            {
                argumentList.Add("--root");
                argumentList.Add(workspaceRoot);
            }

            argumentList.AddRange(extra);
            argumentList.Add("--ready-file");
            argumentList.Add(readyFile);
            argumentList.Add("--exit-after-ms");
            argumentList.Add("30000");
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = workingDirectory ?? appDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (preferencesPath is not null)
            {
                start.Environment["BOARD_PROTOTYPE_PREFERENCES"] = preferencesPath;
            }

            foreach (string argument in argumentList)
            {
                start.ArgumentList.Add(argument);
            }

            var process = new Process { StartInfo = start };
            var log = new StringBuilder();
            process.OutputDataReceived += (_, eventArgs) =>
            {
                if (eventArgs.Data is not null)
                {
                    log.AppendLine(eventArgs.Data);
                }
            };
            process.ErrorDataReceived += (_, eventArgs) =>
            {
                if (eventArgs.Data is not null)
                {
                    log.AppendLine(eventArgs.Data);
                }
            };
            Require(process.Start(), "BoardPrototype process did not start");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return new AppSession(process, log);
        }

        private string CreateFixtureRoot(string name)
        {
            string root = CreateEmptyWorkspaceRoot(name);
            RunChecked("dotnet", [fixture, "--root", root], appDirectory);
            return root;
        }

        private string CreateEmptyWorkspaceRoot(string name)
        {
            string root = Path.Combine(workspaceBase, name, "Alder Workspace");
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }

            Directory.CreateDirectory(Path.Combine(root, ".fleet"));
            return root;
        }

        private void SetDisplayMode(int width, int height, int pixelWidth, int pixelHeight)
        {
            uint display = CgMainDisplayId();
            if (originalDisplayMode == IntPtr.Zero)
            {
                originalDisplayMode = CgDisplayCopyDisplayMode(display);
            }

            IntPtr modes = CopyDisplayModesIncludingHiDpi(display);
            if (modes == IntPtr.Zero)
            {
                throw new InvalidOperationException("cannot list display modes");
            }

            try
            {
                IntPtr target = IntPtr.Zero;
                nint count = CfArrayGetCount(modes);
                for (nint index = 0; index < count; index++)
                {
                    IntPtr mode = CfArrayGetValueAtIndex(modes, index);
                    int modeWidth = checked((int)CgDisplayModeGetWidth(mode));
                    int modeHeight = checked((int)CgDisplayModeGetHeight(mode));
                    int modePixelWidth = checked((int)CgDisplayModeGetPixelWidth(mode));
                    int modePixelHeight = checked((int)CgDisplayModeGetPixelHeight(mode));
                    if (modeWidth == width && modeHeight == height &&
                        modePixelWidth == pixelWidth && modePixelHeight == pixelHeight)
                    {
                        target = mode;
                        break;
                    }
                }

                Require(
                    target != IntPtr.Zero,
                    $"display mode {width}x{height} at {pixelWidth}x{pixelHeight} is unavailable");
                ApplyDisplayMode(display, target);
                displayChanged = true;
                Sleep(750);
            }
            finally
            {
                CfRelease(modes);
            }
        }

        private static IntPtr CopyDisplayModesIncludingHiDpi(uint display)
        {
            IntPtr coreFoundation = NativeLibrary.Load("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation");
            IntPtr coreGraphics = NativeLibrary.Load("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics");
            IntPtr key = Marshal.ReadIntPtr(
                NativeLibrary.GetExport(coreGraphics, "kCGDisplayShowDuplicateLowResolutionModes"));
            IntPtr value = Marshal.ReadIntPtr(NativeLibrary.GetExport(coreFoundation, "kCFBooleanTrue"));
            IntPtr keyCallbacks = NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryKeyCallBacks");
            IntPtr valueCallbacks = NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryValueCallBacks");
            IntPtr options = CfDictionaryCreate(IntPtr.Zero, [key], [value], 1, keyCallbacks, valueCallbacks);
            try
            {
                return CgDisplayCopyAllDisplayModes(display, options);
            }
            finally
            {
                CfRelease(options);
            }
        }

        private void RestoreDisplayMode()
        {
            if (!displayChanged)
            {
                return;
            }

            displayChanged = false;
            if (originalDisplayMode == IntPtr.Zero)
            {
                return;
            }

            try
            {
                ApplyDisplayMode(CgMainDisplayId(), originalDisplayMode);
                Sleep(500);
            }
            catch (InvalidOperationException exception)
            {
                Console.Error.WriteLine("display restore: " + exception.Message);
            }
        }

        private static void ApplyDisplayMode(uint display, IntPtr mode)
        {
            int begin = CgBeginDisplayConfiguration(out IntPtr config);
            Require(begin == 0, "CGBeginDisplayConfiguration failed with error " + begin.ToString(CultureInfo.InvariantCulture));
            int configure = CgConfigureDisplayWithDisplayMode(config, display, mode, IntPtr.Zero);
            int complete = CgCompleteDisplayConfiguration(config, 1);
            Require(configure == 0, "CGConfigureDisplayWithDisplayMode failed with error " + configure.ToString(CultureInfo.InvariantCulture));
            Require(complete == 0, "CGCompleteDisplayConfiguration failed with error " + complete.ToString(CultureInfo.InvariantCulture));
        }

        private void RestoreLightMode()
        {
            if (!darkModeChanged)
            {
                return;
            }

            darkModeChanged = false;
            try
            {
                RunChecked(
                    "/usr/bin/osascript",
                    ["-e", "tell application \"System Events\" to tell appearance preferences to set dark mode to false"],
                    workspaceBase);
            }
            catch (InvalidOperationException exception)
            {
                Console.Error.WriteLine("app process cleanup: " + exception.Message);
            }
        }

        private static void Sleep(int milliseconds) => Thread.Sleep(milliseconds);

        private static void WaitUntil(Func<bool> condition, int timeoutMs, string failure)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (!condition())
            {
                if (watch.ElapsedMilliseconds >= timeoutMs)
                {
                    throw new InvalidOperationException(failure);
                }

                Thread.Sleep(50);
            }
        }

        private static string RunChecked(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
        {
            var start = new ProcessStartInfo(fileName)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using Process? process = Process.Start(start);
            if (process is null)
            {
                throw new InvalidOperationException("failed to start " + fileName);
            }

            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(120000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                Task.WaitAll(stdout, stderr);
                throw new InvalidOperationException(fileName + " timed out");
            }

            Task.WaitAll(stdout, stderr);
            string output = stdout.Result + stderr.Result;
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"{fileName} exited {process.ExitCode}: {output}");
            }

            return output;
        }

        private static void Require(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        private static IntPtr CfStringCreate(string value) =>
            CfStringCreateWithCString(IntPtr.Zero, value, Utf8);

        private static IntPtr DictValue(IntPtr dictionary, string key)
        {
            IntPtr keyString = CfStringCreate(key);
            try
            {
                return CfDictionaryGetValue(dictionary, keyString);
            }
            finally
            {
                CfRelease(keyString);
            }
        }

        private static bool TryInt(IntPtr value, out int result)
        {
            if (value != IntPtr.Zero && CfGetTypeId(value) == CfNumberGetTypeId())
            {
                return CfNumberGetValueInt(value, CfNumberInt, out result) != 0;
            }

            result = 0;
            return false;
        }

        private static bool TryDouble(IntPtr value, out double result)
        {
            if (value != IntPtr.Zero && CfGetTypeId(value) == CfNumberGetTypeId())
            {
                return CfNumberGetValueDouble(value, CfNumberDouble, out result) != 0;
            }

            result = 0;
            return false;
        }

        private static string? ReadStringAttribute(IntPtr element, string attribute)
        {
            IntPtr value = CopyAttribute(element, attribute);
            if (value == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return ReadCfString(value);
            }
            finally
            {
                CfRelease(value);
            }
        }

        private static string? ReadCfString(IntPtr value)
        {
            if (value == IntPtr.Zero || CfGetTypeId(value) != CfStringGetTypeId())
            {
                return null;
            }

            int length = checked((int)CfStringGetLength(value));
            if (length <= 0)
            {
                return string.Empty;
            }

            var characters = new char[length];
            for (int index = 0; index < length; index++)
            {
                characters[index] = (char)CfStringGetCharacterAtIndex(value, index);
            }

            return new string(characters);
        }

        private static IntPtr CopyAttribute(IntPtr element, string attribute)
        {
            IntPtr key = CfStringCreate(attribute);
            try
            {
                int error = AxCopyAttributeValue(element, key, out IntPtr value);
                return error == 0 ? value : IntPtr.Zero;
            }
            finally
            {
                CfRelease(key);
            }
        }

        private static List<IntPtr> CopyChildren(IntPtr element)
        {
            IntPtr value = CopyAttribute(element, "AXChildren");
            if (value == IntPtr.Zero)
            {
                return [];
            }

            var children = new List<IntPtr>();
            try
            {
                if (CfGetTypeId(value) != CfArrayGetTypeId())
                {
                    return children;
                }

                nint count = CfArrayGetCount(value);
                for (nint index = 0; index < count; index++)
                {
                    children.Add(CfRetain(CfArrayGetValueAtIndex(value, index)));
                }

                return children;
            }
            finally
            {
                CfRelease(value);
            }
        }

    private sealed class AppSession(Process process, StringBuilder log) : IDisposable
    {
        public int Pid { get; } = process.Id;

        public StringBuilder Log { get; } = log;

        public void Dispose()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    _ = process.WaitForExit(3000);
                }
            }
            catch (InvalidOperationException exception)
            {
                Console.Error.WriteLine("appearance restore: " + exception.Message);
            }

            process.Dispose();
        }
    }

    private sealed record CaptureRecord(string File, long Bytes, string Sha256);

    private sealed record PopoverNode(IntPtr Element, List<string> Texts, List<PopoverButton> Buttons);

    private sealed record PopoverButton(IntPtr Element, string Label, bool Focused);

    private sealed record AxEntry(IntPtr Element, string Role, string? Description, string? Title, string? Value);

    private sealed record StatusFrame(CgPoint Position, CgSize Size);

    private sealed record WindowInfo(int Number, int Layer, CGRect Bounds, string Title);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct CgPoint(double X, double Y);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct CgSize(double Width, double Height);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct CGRect(double X, double Y, double Width, double Height);

    [DllImport("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices", EntryPoint = "AXIsProcessTrusted")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern byte AxIsProcessTrusted();

    [DllImport("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices", EntryPoint = "AXUIElementCreateApplication")]
    private static extern IntPtr AxCreateApplication(int pid);

    [DllImport("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices", EntryPoint = "AXUIElementCopyAttributeValue")]
    private static extern int AxCopyAttributeValue(IntPtr element, IntPtr attribute, out IntPtr value);

    [DllImport("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices", EntryPoint = "AXUIElementPerformAction")]
    private static extern int AxPerformAction(IntPtr element, IntPtr action);

    [DllImport("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices", EntryPoint = "AXValueGetValue")]
    private static extern byte AxValueGetValue(IntPtr value, int type, out CgPoint point);

    [DllImport("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices", EntryPoint = "AXValueGetValue")]
    private static extern byte AxValueGetValue(IntPtr value, int type, out CgSize size);

    [DllImport("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices", EntryPoint = "CGPreflightScreenCaptureAccess")]
    private static extern byte CgPreflightScreenCaptureAccess();

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true, EntryPoint = "CFStringCreateWithCString")]
    private static extern IntPtr CfStringCreateWithCString(IntPtr allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, uint encoding);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFRetain")]
    private static extern IntPtr CfRetain(IntPtr value);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFRelease")]
    private static extern void CfRelease(IntPtr value);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFGetTypeID")]
    private static extern nuint CfGetTypeId(IntPtr value);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFStringGetTypeID")]
    private static extern nuint CfStringGetTypeId();

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFArrayGetTypeID")]
    private static extern nuint CfArrayGetTypeId();

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFNumberGetTypeID")]
    private static extern nuint CfNumberGetTypeId();

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFBooleanGetTypeID")]
    private static extern nuint CfBooleanGetTypeId();

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFStringGetLength")]
    private static extern nint CfStringGetLength(IntPtr value);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFStringGetCharacterAtIndex")]
    private static extern ushort CfStringGetCharacterAtIndex(IntPtr value, nint index);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFArrayGetCount")]
    private static extern nint CfArrayGetCount(IntPtr value);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFArrayGetValueAtIndex")]
    private static extern IntPtr CfArrayGetValueAtIndex(IntPtr value, nint index);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFDictionaryGetValue")]
    private static extern IntPtr CfDictionaryGetValue(IntPtr dictionary, IntPtr key);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFBooleanGetValue")]
    private static extern byte CfBooleanGetValue(IntPtr value);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFNumberGetValue")]
    private static extern byte CfNumberGetValueInt(IntPtr value, int type, out int result);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFNumberGetValue")]
    private static extern byte CfNumberGetValueDouble(IntPtr value, int type, out double result);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGMainDisplayID")]
    private static extern uint CgMainDisplayId();

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGDisplayBounds")]
    private static extern CGRect CgDisplayBounds(uint display);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGDisplayCopyDisplayMode")]
    private static extern IntPtr CgDisplayCopyDisplayMode(uint display);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGDisplayCopyAllDisplayModes")]
    private static extern IntPtr CgDisplayCopyAllDisplayModes(uint display, IntPtr options);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGDisplayModeGetWidth")]
    private static extern nint CgDisplayModeGetWidth(IntPtr mode);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGDisplayModeGetHeight")]
    private static extern nint CgDisplayModeGetHeight(IntPtr mode);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGDisplayModeGetPixelWidth")]
    private static extern nint CgDisplayModeGetPixelWidth(IntPtr mode);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGDisplayModeGetPixelHeight")]
    private static extern nint CgDisplayModeGetPixelHeight(IntPtr mode);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGBeginDisplayConfiguration")]
    private static extern int CgBeginDisplayConfiguration(out IntPtr config);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGConfigureDisplayWithDisplayMode")]
    private static extern int CgConfigureDisplayWithDisplayMode(IntPtr config, uint display, IntPtr mode, IntPtr options);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGCompleteDisplayConfiguration")]
    private static extern int CgCompleteDisplayConfiguration(IntPtr config, int option);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFDictionaryCreate")]
    private static extern IntPtr CfDictionaryCreate(
        IntPtr allocator,
        IntPtr[] keys,
        IntPtr[] values,
        nint count,
        IntPtr keyCallbacks,
        IntPtr valueCallbacks);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGWindowListCopyWindowInfo")]
    private static extern IntPtr CgWindowListCopyWindowInfo(uint options, uint relativeToWindow);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventCreateKeyboardEvent")]
    private static extern IntPtr CgEventCreateKeyboardEvent(IntPtr source, ushort virtualKey, [MarshalAs(UnmanagedType.I1)] bool keyDown);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventPost")]
    private static extern void CgEventPost(uint tap, IntPtr eventRef);
    }
}
