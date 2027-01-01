using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace OcFleet.VmRunner.Tests;

public sealed class BoardLaunchCheckTests
{
    private sealed class LaunchFixture : IDisposable
    {
        public TestWorkspace Repo { get; } = new();
        public TestWorkspace Artifacts { get; } = new();
        public FakeProcessPort Process { get; } = new();
        public FakeWaiter Waiter { get; } = new();
        public FakeClock Clock { get; } = new();
        public FakeHostGuard Guard { get; set; } = new();
        public StringWriter Output { get; } = new();
        public List<string> Launches { get; } = [];
        public List<IReadOnlyDictionary<string, string>> LaunchEnvironments { get; } = [];
        public List<string> SeedRoots { get; } = [];
        public bool SeedRow { get; set; } = true;
        public bool PrepopulateCycle { get; set; }
        public bool SameScreenshot { get; set; }
        public bool RecreateDatabase { get; set; }
        public bool MutateReadyDuringSleep { get; set; }
        public bool MutatePreviewRoot { get; set; }
        public byte[]? PreviewScreenshotOverride { get; set; }
        public bool? IsMacOS { get; set; }
        public bool WriteValidReady { get; set; } = true;
        public string? RefreshBoardOverride { get; set; }
        public int StatusContractExitCode { get; set; }
        public string StatusContractOutput { get; set; } =
            "Passed!  - Failed:     0, Passed:    14, Skipped:     0, Total:    14, Duration: 2 s";
        public string RevisionOutput { get; set; } = "0123456789abcdef0123456789abcdef01234567\naabbccddeeff00112233445566778899aabbccdd\n";
        public DateTimeOffset ReadyAt { get; set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        private FakeProcessHandle? _refreshHandle;
        private string? _refreshReady;
        private string? _refreshRoot;
        private string? _refreshBoard;
        private int _refreshStage;

        public LaunchFixture()
        {
            var app = Path.Combine(Repo.Root, "apps", "board-prototype", "BoardPrototype.Avalonia", "bin", "Release", "net11.0", "BoardPrototype");
            Directory.CreateDirectory(Path.GetDirectoryName(app)!);
            File.WriteAllText(app, "native");
            Process.RunHandler = HandleRun;
            Process.StartHandler = HandleStart;
            Waiter.OnSleep = HandleSleep;
        }

        public BoardAppLauncher Launcher => new(Process, Waiter, Clock, pollAttempts: 4);

        public BoardLaunchCheck Build() => new(
            Repo.Root,
            new BoardCommandRunner(Process),
            Launcher,
            Guard,
            Output,
            IsMacOS);

        public string EvidenceDirectory => Path.Combine(Artifacts.Root, "evidence");

        private ProcessResult HandleRun(ProcessRequest request)
        {
            var args = request.Arguments.ToList();
            if (request.FileName == "git")
            {
                return HandleGitRun(args);
            }

            if (request.FileName == "dotnet" && args.Exists(arg => arg.EndsWith("BoardPrototype.Tests.csproj", StringComparison.Ordinal)))
            {
                return new ProcessResult(
                    StatusContractExitCode,
                    StatusContractExitCode == 0 ? Encoding.UTF8.GetBytes(StatusContractOutput) : [],
                    StatusContractExitCode == 0 ? [] : Encoding.UTF8.GetBytes("status item contract failed"));
            }

            if (request.FileName == "dotnet" && request.Arguments.Count >= 3 && request.Arguments[0].EndsWith("BoardFixture.dll", StringComparison.Ordinal))
            {
                SeedFixtureBoard(args);
            }

            return new ProcessResult(0, [], []);
        }

        private void SeedFixtureBoard(List<string> args)
        {
            var rootIndex = args.IndexOf("--root");
            var root = args[rootIndex + 1];
            SeedRoots.Add(root);
            var fleet = Path.Combine(root, ".fleet");
            Directory.CreateDirectory(fleet);
            using var connection = new SqliteConnection($"Data Source={Path.Combine(fleet, "board.sqlite3")}");
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE tasks (id TEXT PRIMARY KEY); CREATE TABLE deps (task_id TEXT, depends_on TEXT, PRIMARY KEY (task_id, depends_on))";
            command.ExecuteNonQuery();
            if (SeedRow)
            {
                command.CommandText = "INSERT INTO tasks (id) VALUES ('example-task-08'), ('example-task-09')";
                command.ExecuteNonQuery();
            }
            if (PrepopulateCycle && root.EndsWith("oc-fleet-cycle", StringComparison.Ordinal))
            {
                command.CommandText = "INSERT INTO deps (task_id, depends_on) VALUES ('example-task-01', 'example-task-02')";
                command.ExecuteNonQuery();
            }
        }

        private ProcessResult HandleGitRun(List<string> args)
        {
            string[] lines = RevisionOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string value = args.Contains("HEAD^{tree}") ? lines[1] : lines[0];
            return new ProcessResult(0, Encoding.UTF8.GetBytes(value + "\n"), []);
        }

        private FakeProcessHandle HandleStart(ProcessRequest request)
        {
            var args = request.Arguments.ToList();
            var environment = request.Environment ?? new Dictionary<string, string>();
            var ready = ArgumentValue(args, "--ready-file")!;
            var screenshot = ArgumentValue(args, "--screenshot");
            Launches.Add(string.Join(' ', args));
            LaunchEnvironments.Add(environment);
            var preferences = environment.TryGetValue("BOARD_PROTOTYPE_PREFERENCES", out var preferencePath)
                ? preferencePath
                : null;
            var lastRoot = preferences is not null && File.Exists(preferences)
                ? ReadLastRoot(preferences)
                : null;
            if (lastRoot is null || !File.Exists(Path.Combine(lastRoot, ".fleet", "board.sqlite3")))
            {
                return WritePreviewReady(args, ready, screenshot, lastRoot);
            }

            return WriteBoardReady(args, ready, screenshot, lastRoot);
        }

        private FakeProcessHandle WriteBoardReady(
            List<string> args,
            string ready,
            string? screenshot,
            string root)
        {
            var board = BoardFromRoot(root);
            var detail = args.Contains("--detail");
            var refresh = args.Contains("--refresh-ms");
            if (screenshot is not null)
            {
                File.WriteAllBytes(screenshot, ScreenshotBytes(args, detail, root));
            }

            if (refresh)
            {
                _refreshHandle = new FakeProcessHandle { Id = 77 };
                _refreshReady = ready;
                _refreshRoot = root;
                _refreshBoard = RefreshBoardOverride ?? board;
                _refreshStage = 0;
                WriteRefreshReady(10, null, ReadyAt);
                return _refreshHandle;
            }

            if (WriteValidReady)
            {
                if (detail)
                {
                    File.WriteAllBytes(ready, ReadyJson(board, 1, null, ReadyAt, detail: true));
                }
                else
                {
                    File.WriteAllBytes(ready, ReadyJson(board, 10, null, ReadyAt));
                }
            }

            return new FakeProcessHandle { Id = 55 };
        }

        private static string? ArgumentValue(List<string> args, string flag)
        {
            var index = args.IndexOf(flag);
            return index >= 0 ? args[index + 1] : null;
        }

        private FakeProcessHandle WritePreviewReady(
            List<string> args,
            string ready,
            string? screenshot,
            string? lastRoot)
        {
            var validation = lastRoot is not null;
            if (validation && MutatePreviewRoot)
            {
                File.WriteAllText(Path.Combine(lastRoot!, "written.txt"), "unexpected");
            }

            if (screenshot is not null)
            {
                byte[] previewBytes = PreviewScreenshotOverride
                    ?? (IsDarkAppearance(args)
                        ? BoardTestData.CreatePng(filterCycleStart: 3)
                        : BoardTestData.DefaultPng);
                File.WriteAllBytes(screenshot, previewBytes);
            }

            if (WriteValidReady)
            {
                var preview = ArgumentValue(args, "--preview");
                var page = PreviewPage(preview, validation);
                File.WriteAllBytes(ready, PreviewReadyJson(page, screenshot, ReadyAt));
            }

            return new FakeProcessHandle { Id = 66 };
        }

        private static bool IsDarkAppearance(List<string> args)
        {
            var index = args.IndexOf("--appearance");
            return index >= 0
                && index + 1 < args.Count
                && string.Equals(args[index + 1], "dark", StringComparison.Ordinal);
        }

        private static string PreviewPage(string? preview, bool validation) => preview switch
        {
            "import-confirm" => "ImportConfirm",
            "import-blocked" => "ImportBlocked",
            "importing" => "Importing",
            "import-success" => "ImportSuccess",
            "import-error" => "ImportError",
            "welcome-recents" => "Welcome",
            "opening" => "Opening",
            "verifying" => "Verifying",
            "read-only" => "ReadOnly",
            "board-read-failure" => "BoardReadFailure",
            _ => validation ? "FolderValidation" : "Welcome",
        };

        private static string? ReadLastRoot(string preferences)
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(preferences));
            return document.RootElement.GetProperty("lastOpenedRoot").GetString();
        }

        private static byte[] PreviewReadyJson(string page, string? screenshot, DateTimeOffset readyAt)
        {
            var payload = new Dictionary<string, object?>
            {
                ["board"] = page,
                ["columns"] = 0,
                ["cards"] = 0,
                ["filter"] = null,
                ["detail"] = null,
                ["sync"] = false,
                ["error"] = null,
                ["pid"] = 88,
                ["readyAt"] = readyAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["screenshot"] = screenshot is null ? null : Path.GetFileName(screenshot),
                ["page"] = page,
                ["heading"] = page == "Welcome" ? "Welcome to Fleet" : "Can’t open “non-fleet”",
                ["focus"] = "open-folder",
            };
            return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        }

        private byte[] ScreenshotBytes(List<string> args, bool detail, string root)
        {
            if (SameScreenshot)
            {
                return BoardTestData.DefaultPng;
            }

            if (detail)
            {
                return BoardTestData.DetailPng;
            }

            if (!args.Contains("topological"))
            {
                return BoardTestData.DefaultPng;
            }

            var rootIsCycle = root.EndsWith("oc-fleet-cycle", StringComparison.Ordinal);
            return BoardTestData.CreatePng(filterCycleStart: rootIsCycle ? (byte)2 : (byte)1);
        }

        private void HandleSleep(TimeSpan duration)
        {
            Clock.UtcNow = Clock.UtcNow.Add(duration);
            if (TryMutateReadyDuringSleep())
            {
                return;
            }

            if (_refreshReady is null || _refreshRoot is null || duration != TimeSpan.FromMilliseconds(50))
            {
                return;
            }

            RefreshReadyFromBoardDatabase();
        }

        private bool TryMutateReadyDuringSleep()
        {
            if (!MutateReadyDuringSleep || _refreshReady is null || _refreshStage != 0)
            {
                return false;
            }

            _refreshStage = 1;
            File.WriteAllBytes(_refreshReady, ReadyJson(_refreshBoard!, 10, null, ReadyAt.AddSeconds(1)));
            return true;
        }

        private void RefreshReadyFromBoardDatabase()
        {
            var database = Path.Combine(_refreshRoot!, ".fleet", "board.sqlite3");
            if (File.Exists(database))
            {
                long count;
                using (var connection = new SqliteConnection($"Data Source={database}"))
                {
                    connection.Open();
                    using SqliteCommand command = connection.CreateCommand();
                    command.CommandText = "SELECT COUNT(*) FROM tasks";
                    count = (long)(command.ExecuteScalar() ?? 0L);
                }

                WriteRefreshReady(count == 1 ? 9 : 10, null, ReadyAt.AddSeconds(1));
            }
            else
            {
                if (RecreateDatabase)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(database)!);
                    File.WriteAllText(database, "recreated");
                }

                WriteRefreshReady(9, "board read failed: no fleet board", ReadyAt.AddSeconds(2));
            }
        }

        private void WriteRefreshReady(int cards, string? error, DateTimeOffset readyAt)
        {
            File.WriteAllBytes(_refreshReady!, ReadyJson(_refreshBoard!, cards, error, readyAt));
        }

        private static string BoardFromRoot(string root) =>
            Path.GetFileName(Path.TrimEndingDirectorySeparator(root));

        private static byte[] ReadyJson(string board, int cards, string? error, DateTimeOffset readyAt, bool detail = false)
        {
            var payload = new Dictionary<string, object?>
            {
                ["board"] = board,
                ["columns"] = 8,
                ["cards"] = cards,
                ["filter"] = detail ? "example-task-05" : null,
                ["detail"] = detail ? "example-task-05" : null,
                ["sync"] = true,
                ["error"] = error,
                ["pid"] = 88,
                ["readyAt"] = readyAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["screenshot"] = "board.png",
            };
            return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        }

        public void Dispose()
        {
            _refreshHandle?.Dispose();
            Repo.Dispose();
            Artifacts.Dispose();
        }
    }

    // Test kind: true external-boundary-shaped contract test with a fake native process port.
    [Fact]
    public void LaunchCheckVerifiesLaunchRefreshAndEvidence()
    {
        // Arrange
        using var fixture = new LaunchFixture();
        BoardLaunchCheck service = fixture.Build();

        // Act
        var exit = service.Run(fixture.EvidenceDirectory);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(18, fixture.Launches.Count);
        Assert.Equal(
            ["oc-fleet-demo", "oc-fleet-cycle", "refresh-root"],
            fixture.SeedRoots.Select(Path.GetFileName));
        Assert.All(
            fixture.Launches,
            launch => Assert.DoesNotContain("--root", launch, StringComparison.Ordinal));
        Assert.Equal(18, fixture.LaunchEnvironments.Count);
        Assert.All(
            fixture.LaunchEnvironments,
            environment =>
            {
                Assert.True(environment.ContainsKey("BOARD_PROTOTYPE_PREFERENCES"));
                Assert.Contains("preferences", environment["BOARD_PROTOTYPE_PREFERENCES"], StringComparison.Ordinal);
            });
        Assert.Contains("--screenshot", fixture.Launches[0], StringComparison.Ordinal);
        Assert.Contains("--screenshot", fixture.Launches[1], StringComparison.Ordinal);
        Assert.Contains("--sort topological", fixture.Launches[2], StringComparison.Ordinal);
        Assert.Contains("--sort topological", fixture.Launches[3], StringComparison.Ordinal);
        Assert.Contains("--refresh-ms", fixture.Launches[4], StringComparison.Ordinal);
        Assert.DoesNotContain("--filter", fixture.Launches[4], StringComparison.Ordinal);
        Assert.Contains("board launch check evidence verified", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("macOS status item contract: passed=14 skipped=0", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "board-prototype.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "board-prototype-detail.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "board-prototype-topological.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "board-prototype-cycle-warning.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "fleet-open-welcome.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "fleet-open-validation.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "fleet-open-import-confirm-dark.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "fleet-open-import-confirm-light.png")));
        Assert.False(File.Exists(Path.Combine(fixture.EvidenceDirectory, "fleet-open-import-confirm.png")));
        Assert.NotEqual(
            File.ReadAllBytes(Path.Combine(fixture.EvidenceDirectory, "fleet-open-import-confirm-dark.png")),
            File.ReadAllBytes(Path.Combine(fixture.EvidenceDirectory, "fleet-open-import-confirm-light.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "fleet-open-import-blocked.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "fleet-open-importing.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "fleet-open-import-success.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "fleet-open-import-error.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "fleet-open-welcome-recents.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "fleet-open-opening.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "fleet-open-read-only.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "fleet-open-board-read-failure.png")));
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "fleet-open-verifying.png")));
        Assert.Contains("--preview import-confirm --appearance dark", fixture.Launches[7], StringComparison.Ordinal);
        Assert.Contains("--preview import-confirm --appearance light", fixture.Launches[8], StringComparison.Ordinal);
        Assert.Contains("--preview welcome-recents", fixture.Launches[13], StringComparison.Ordinal);
        Assert.Contains("--preview opening", fixture.Launches[14], StringComparison.Ordinal);
        Assert.Contains("--preview read-only", fixture.Launches[15], StringComparison.Ordinal);
        Assert.Contains("--preview board-read-failure", fixture.Launches[16], StringComparison.Ordinal);
        Assert.Contains("--preview verifying", fixture.Launches[17], StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(fixture.EvidenceDirectory, "ready.json")));
        Assert.Equal("launch-check", fixture.Guard.Surface);
        Assert.Contains(
            fixture.Process.Requests,
            request => request.FileName == "dotnet" &&
                request.Arguments.Contains("test") &&
                request.Arguments.Any(argument => argument.Contains("RealAppKitContract", StringComparison.Ordinal)) &&
                request.Arguments.Any(argument => argument.Contains("ShippedBoardAppLaunches", StringComparison.Ordinal)) &&
                request.Arguments.Any(argument => argument.Contains("RealAppKitCaptureHarness", StringComparison.Ordinal)) &&
                request.Environment is not null &&
                request.Environment["OC_FLEET_UI_ISOLATION"] == "vm" &&
                request.Environment.ContainsKey("OC_FLEET_CAPTURE_DIR"));
    }

    // Test kind: collaboration test through the fake native process port for revision metadata.
    [Fact]
    public void LaunchCheckPassesStagedRevisionMetadataToTheCaptureHarness()
    {
        // Arrange
        using var fixture = new LaunchFixture();
        Directory.CreateDirectory(Path.Combine(fixture.Repo.Root, ".git"));
        BoardLaunchCheck service = fixture.Build();

        // Act
        var exit = service.Run(fixture.EvidenceDirectory);

        // Assert
        Assert.Equal(0, exit);
        ProcessRequest test = fixture.Process.Requests.Single(
            request => request.FileName == "dotnet" &&
                request.Arguments.Contains("test") &&
                request.Arguments.Any(argument => argument.Contains("RealAppKitContract", StringComparison.Ordinal)));
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", test.Environment!["OC_FLEET_CAPTURE_COMMIT"]);
        Assert.Equal("aabbccddeeff00112233445566778899aabbccdd", test.Environment["OC_FLEET_CAPTURE_TREE"]);
    }

    // Test kind: collaboration test through the fake native process port for contract output validation.
    [Fact]
    public void LaunchCheckFailsWhenTheStatusItemContractSummaryIsMissing()
    {
        // Arrange
        using var fixture = new LaunchFixture { StatusContractOutput = "no test summary" };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("status item contract summary", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test through the fake native process port without evidence capture.
    [Fact]
    public void LaunchCheckSucceedsWithoutEvidenceDirectoryAndSkipsCaptureHarness()
    {
        // Arrange
        using var fixture = new LaunchFixture();
        BoardLaunchCheck service = fixture.Build();

        // Act
        var exit = service.Run(null);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains(
            fixture.Process.Requests,
            request => request.FileName == "dotnet" &&
                request.Arguments.Contains("test") &&
                request.Environment is not null &&
                !request.Environment.ContainsKey("OC_FLEET_CAPTURE_DIR"));
    }

    // Test kind: collaboration test through the fake native process port for the macOS contract gate.
    [Fact]
    public void LaunchCheckFailsWhenTheStatusItemContractFails()
    {
        // Arrange
        using var fixture = new LaunchFixture { StatusContractExitCode = 1 };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("run macOS status item contract failed", error.Message, StringComparison.Ordinal);
        Assert.Contains("status item contract failed", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test through the fake native process port for non-macOS skip accounting.
    [Fact]
    public void LaunchCheckAllowsSkippedAppKitTestsOnNonMacOS()
    {
        // Arrange
        using var fixture = new LaunchFixture
        {
            IsMacOS = false,
            StatusContractOutput =
                "Passed!  - Failed:     0, Passed:     1, Skipped:     9, Total:    10, Duration: 2 s",
        };
        BoardLaunchCheck service = fixture.Build();

        // Act
        var exit = service.Run(null);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("macOS status item contract: passed=1 skipped=9", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test through the fake native process port for macOS zero-skip enforcement.
    [Fact]
    public void LaunchCheckRejectsSkippedAppKitTestsOnMacOS()
    {
        // Arrange
        using var fixture = new LaunchFixture
        {
            IsMacOS = true,
            StatusContractOutput =
                "Passed!  - Failed:     0, Passed:    10, Skipped:     1, Total:    11, Duration: 2 s",
        };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("skipped 1", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test through the fake native process port for macOS zero-pass enforcement.
    [Fact]
    public void LaunchCheckRejectsZeroPassingAppKitTestsOnMacOS()
    {
        // Arrange
        using var fixture = new LaunchFixture
        {
            IsMacOS = true,
            StatusContractOutput =
                "Passed!  - Failed:     0, Passed:     0, Skipped:     0, Total:     0, Duration: 1 s",
        };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("did not pass", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test through the fake native process port for strict board identity.
    [Fact]
    public void LaunchCheckRejectsWrongBoardIdentityInRefreshSmoke()
    {
        // Arrange
        using var fixture = new LaunchFixture { RefreshBoardOverride = "oc-fleet-demo" };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("unexpected board", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for idempotent evidence updates.
    [Fact]
    public void LaunchCheckLeavesUnchangedEvidenceBytesAlone()
    {
        // Arrange
        using var fixture = new LaunchFixture();
        BoardLaunchCheck service = fixture.Build();
        _ = service.Run(fixture.EvidenceDirectory);
        var readyPath = Path.Combine(fixture.EvidenceDirectory, "ready.json");
        DateTime firstWrite = File.GetLastWriteTimeUtc(readyPath);

        // Act
        var exit = service.Run(fixture.EvidenceDirectory);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(readyPath));
    }

    // Test kind: state-based unit test for fail-closed guard refusal.
    [Fact]
    public void LaunchCheckRefusesWhenHostGuardDenies()
    {
        // Arrange
        using var fixture = new LaunchFixture();
        fixture.Guard.Result = new GuardResult(3, null, "refused host");
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("refused host", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
    }

    // Test kind: state-based unit test for guard without error text.
    [Fact]
    public void LaunchCheckUsesGenericMessageWhenGuardHasNoError()
    {
        // Arrange
        using var fixture = new LaunchFixture();
        fixture.Guard.Result = new GuardResult(3, null, null);
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("not isolated", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for missing built executable.
    [Fact]
    public void LaunchCheckFailsWhenNativeHostIsNotBuilt()
    {
        // Arrange
        using var fixture = new LaunchFixture();
        var app = Path.Combine(fixture.Repo.Root, "apps", "board-prototype", "BoardPrototype.Avalonia", "bin", "Release", "net11.0", "BoardPrototype");
        File.Delete(app);
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("was not produced", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for identical screenshots refusal.
    [Fact]
    public void LaunchCheckRejectsIdenticalScreenshots()
    {
        // Arrange
        using var fixture = new LaunchFixture { SameScreenshot = true };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("identical", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for identical dark and light confirmation screenshots refusal.
    [Fact]
    public void LaunchCheckRejectsIdenticalDarkAndLightConfirmationScreenshots()
    {
        // Arrange
        using var fixture = new LaunchFixture { PreviewScreenshotOverride = BoardTestData.DefaultPng };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("import-confirm-dark", error.Message, StringComparison.Ordinal);
        Assert.Contains("import-confirm-light", error.Message, StringComparison.Ordinal);
        Assert.Contains("identical", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for unchanged ready payload drift.
    [Fact]
    public void LaunchCheckRejectsReadyChangeOnUnchangedBoard()
    {
        // Arrange
        using var fixture = new LaunchFixture { MutateReadyDuringSleep = true };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("changed on an unchanged board", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for missing cycle dependency insertion.
    [Fact]
    public void LaunchCheckFailsWhenCycleDependencyCannotBeAdded()
    {
        // Arrange
        using var fixture = new LaunchFixture { PrepopulateCycle = true };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("expected to add one cycle dependency", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for missing demo row deletion.
    [Fact]
    public void LaunchCheckFailsWhenDemoTaskCannotBeRemoved()
    {
        // Arrange
        using var fixture = new LaunchFixture { SeedRow = false };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("expected to remove one demo task", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for recreated database detection.
    [Fact]
    public void LaunchCheckFailsWhenMissingBoardDatabaseIsRecreated()
    {
        // Arrange
        using var fixture = new LaunchFixture { RecreateDatabase = true };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("recreated the missing database", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for invalid ready payload timeout.
    [Fact]
    public void LaunchCheckFailsWhenNativeHostNeverSignalsValidReady()
    {
        // Arrange
        using var fixture = new LaunchFixture { WriteValidReady = false };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("did not signal ready", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for invalid preview screenshot length.
    [Fact]
    public void LaunchCheckRejectsShortPreviewScreenshot()
    {
        // Arrange
        using var fixture = new LaunchFixture { PreviewScreenshotOverride = [1, 2, 3] };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("preview screenshot welcome.png is not a valid PNG artifact", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for invalid preview screenshot signature.
    [Fact]
    public void LaunchCheckRejectsInvalidPreviewScreenshotSignature()
    {
        // Arrange
        using var fixture = new LaunchFixture { PreviewScreenshotOverride = new byte[8] };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("preview screenshot welcome.png is not a valid PNG artifact", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for preview validation writes.
    [Fact]
    public void LaunchCheckRejectsPreviewValidationThatWritesIntoTheWorkspace()
    {
        // Arrange
        using var fixture = new LaunchFixture { MutatePreviewRoot = true };
        BoardLaunchCheck service = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => service.Run(null));

        // Assert
        Assert.Contains("preview validation wrote into the selected workspace", error.Message, StringComparison.Ordinal);
    }
}
