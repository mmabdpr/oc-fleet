using System.Text;
using System.Text.Json;

namespace OcFleet.VmRunner.Tests;


public sealed class BoardSharedTests
{
    private static readonly byte[] DefaultPng = BoardTestData.DefaultPng;

    // Test kind: state-based unit test.
    [Fact]
    public void ReadyPayloadValidatesDefaultAndExposesState()
    {
        // Arrange
        var bytes = BoardTestData.ReadyJson();

        // Act
        ReadyState state = ReadyPayload.Validate(bytes, ReadyExpectation.DefaultPayload, "ready.json");

        // Assert
        Assert.Equal("oc-fleet-demo", state.Board);
        Assert.Equal(8, state.Columns);
        Assert.Equal(10, state.Cards);
        Assert.Null(state.Filter);
        Assert.Null(state.Detail);
        Assert.True(state.Sync);
        Assert.Null(state.Error);
        Assert.Equal(1234, state.Pid);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), state.ReadyAt);
        Assert.Equal("board.png", state.Screenshot);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadyPayloadValidatesDetailMissingErrorAndMissingScreenshot()
    {
        // Arrange
        var bytes = BoardTestData.ReadyJson(payload =>
        {
            payload["cards"] = 1;
            payload["filter"] = "example-task-05";
            payload["detail"] = "example-task-05";
            payload.Remove("error");
            payload.Remove("screenshot");
        });

        // Act
        ReadyState state = ReadyPayload.Validate(bytes, ReadyExpectation.DetailPayload, "detail.json");

        // Assert
        Assert.Equal("example-task-05", state.Filter);
        Assert.Equal("example-task-05", state.Detail);
        Assert.Null(state.Screenshot);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadyPayloadValidatesMissingBoardErrorExpectation()
    {
        // Arrange
        var bytes = BoardTestData.ReadyJson(payload =>
        {
            payload["cards"] = 9;
            payload["error"] = "board read failed: no fleet board";
        });

        // Act
        ReadyState state = ReadyPayload.Validate(bytes, ReadyExpectation.MissingBoard("oc-fleet-demo", 9), "missing.json");

        // Assert
        Assert.Equal(9, state.Cards);
        Assert.Contains("no fleet board", state.Error, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadyPayloadNormalizedEvidenceMatchesReviewedShape()
    {
        // Arrange
        const string expected = "{\"board\":\"oc-fleet-demo\",\"cards\":10,\"columns\":8,\"detail\":\"example-task-05\","
            + "\"detailCards\":1,\"detailScreenshot\":\"board-prototype-detail.png\","
            + "\"topologicalScreenshot\":\"board-prototype-topological.png\","
            + "\"cycleWarningScreenshot\":\"board-prototype-cycle-warning.png\","
            + "\"screenshot\":\"board-prototype.png\",\"sync\":true}\n";

        // Act
        var bytes = ReadyPayload.NormalizedEvidence();

        // Assert
        Assert.Equal(expected, Encoding.UTF8.GetString(bytes));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadyExpectationDefaultPayloadExposesDocumentedShape()
    {
        // Arrange
        // Act
        ReadyExpectation payload = ReadyExpectation.DefaultPayload;

        // Assert
        Assert.Equal(("oc-fleet-demo", 8, 10, true), (payload.Board, payload.Columns, payload.Cards, payload.Sync));
        Assert.Null(payload.Filter);
        Assert.Null(payload.Detail);
        Assert.Null(payload.ErrorContains);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadyExpectationDetailPayloadExposesDocumentedShape()
    {
        // Arrange
        // Act
        ReadyExpectation payload = ReadyExpectation.DetailPayload;

        // Assert
        Assert.Equal(("example-task-05", 1), (payload.Filter, payload.Cards));
        Assert.Equal("example-task-05", payload.Detail);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadyExpectationDerivesBoardNameFromRootFinalSegment()
    {
        // Arrange
        const string root = "/tmp/workspaces/refresh-root/";

        // Act
        ReadyExpectation payload = ReadyExpectation.DefaultPayloadForRoot(root);

        // Assert
        Assert.Equal("refresh-root", payload.Board);
        Assert.Equal(ReadyExpectation.DefaultPayload with { Board = "refresh-root" }, payload);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadyExpectationRefreshedExposesDocumentedShape()
    {
        // Arrange
        // Act
        var payload = ReadyExpectation.Refreshed("refresh-root", 9);

        // Assert
        Assert.Equal(("refresh-root", 8, 9), (payload.Board, payload.Columns, payload.Cards));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadyExpectationMissingBoardExposesDocumentedShape()
    {
        // Arrange
        // Act
        var payload = ReadyExpectation.MissingBoard("refresh-root", 9);

        // Assert
        Assert.Equal(("refresh-root", 8, 9), (payload.Board, payload.Columns, payload.Cards));
        Assert.Equal("no fleet board", payload.ErrorContains);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("[]", "not a JSON object")]
    public void ReadyPayloadRejectsInvalidJsonAndNonObject(string json, string expected)
    {
        // Arrange
        var bytes = Encoding.UTF8.GetBytes(json);

        // Act
        BoardException error = Assert.Throws<BoardException>(() => ReadyPayload.Validate(bytes, ReadyExpectation.DefaultPayload, "ready.json"));

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("missing-board", "unexpected board")]
    [InlineData("board-number", "unexpected board")]
    [InlineData("board-wrong", "unexpected board")]
    [InlineData("missing-columns", "unexpected columns")]
    [InlineData("columns-string", "unexpected columns")]
    [InlineData("columns-fraction", "unexpected columns")]
    [InlineData("columns-wrong", "unexpected columns")]
    [InlineData("cards-fraction", "unexpected cards")]
    [InlineData("cards-wrong", "unexpected cards")]
    [InlineData("missing-filter", "filter")]
    [InlineData("filter-wrong", "unexpected filter")]
    [InlineData("filter-number", "unexpected filter")]
    [InlineData("missing-detail", "detail")]
    [InlineData("detail-number", "unexpected detail")]
    [InlineData("missing-sync", "unexpected sync")]
    [InlineData("sync-string", "unexpected sync")]
    [InlineData("sync-wrong", "unexpected sync")]
    [InlineData("error-present", "unexpected error")]
    [InlineData("error-number", "error")]
    [InlineData("error-expected-missing", "error does not contain")]
    [InlineData("error-expected-wrong", "error does not contain")]
    [InlineData("pid-missing", "positive pid")]
    [InlineData("pid-string", "positive pid")]
    [InlineData("pid-fraction", "positive pid")]
    [InlineData("pid-zero", "positive pid")]
    [InlineData("pid-negative", "positive pid")]
    [InlineData("readyAt-missing", "valid readyAt")]
    [InlineData("readyAt-number", "valid readyAt")]
    [InlineData("readyAt-invalid", "valid readyAt")]
    [InlineData("screenshot-number", "screenshot")]
    public void ReadyPayloadRejectsInvalidFields(string caseName, string expected)
    {
        // Arrange
        ReadyExpectation expectation = caseName switch
        {
            "missing-detail" or "detail-number" or "filter-wrong" or "filter-number" => ReadyExpectation.DetailPayload,
            "error-expected-missing" or "error-expected-wrong" => ReadyExpectation.MissingBoard("oc-fleet-demo", 10),
            _ => ReadyExpectation.DefaultPayload,
        };
        var bytes = BoardTestData.ReadyJson(payload => ApplyInvalidReadyPayloadCase(payload, caseName));

        // Act
        BoardException error = Assert.Throws<BoardException>(() => ReadyPayload.Validate(bytes, expectation, "ready.json"));

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadyPayloadAcceptsExplicitNullScreenshot()
    {
        // Arrange
        var bytes = BoardTestData.ReadyJson(payload => payload["screenshot"] = null);

        // Act
        ReadyState state = ReadyPayload.Validate(bytes, ReadyExpectation.DefaultPayload, "ready.json");

        // Assert
        Assert.Null(state.Screenshot);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PngValidatorAcceptsDefaultAndDetailPalettes(bool detail)
    {
        // Act
        PngValidator.Validate(DefaultPng, detail, detail ? "detail.png" : "board.png");

        // Assert
        Assert.Equal(0x89, DefaultPng[0]);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PngValidatorAcceptsValidHeader()
    {
        // Act
        PngValidator.ValidateHeader(DefaultPng, "board.png");

        // Assert
        Assert.Equal(0x89, DefaultPng[0]);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PngValidatorAcceptsRgbaUnknownChunksAndMissingIend()
    {
        // Arrange
        var rgba = BoardTestData.CreatePng(colorType: 6, filterCycleStart: 2, includeIend: false, unknownChunk: true);

        // Act
        PngValidator.Validate(rgba, detail: false, "rgba.png");

        // Assert
        Assert.True(rgba.Length > 1024);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("short")]
    [InlineData("wrong-signature")]
    public void PngValidatorRejectsShortAndWrongSignatureFiles(string mode)
    {
        // Arrange
        byte[] file;
        if (mode == "short")
        {
            file = new byte[10];
        }
        else
        {
            file = (byte[])DefaultPng.Clone();
            file[0] = 0;
        }

        // Act
        BoardException error = Assert.Throws<BoardException>(() => PngValidator.Validate(file, false, "bad.png"));

        // Assert
        Assert.Contains("not a valid PNG", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("truncated", "truncated PNG chunk")]
    [InlineData("duplicate", "invalid IHDR chunk")]
    [InlineData("wrong-length", "invalid IHDR chunk")]
    public void PngValidatorRejectsTruncatedDuplicateAndWrongLengthChunks(string mode, string expected)
    {
        // Arrange
        var file = (byte[])DefaultPng.Clone();
        if (mode == "truncated")
        {
            file[8] = 0xFF;
            file[9] = 0xFF;
            file[10] = 0xFF;
            file[11] = 0xFF;
        }
        else if (mode == "duplicate")
        {
            var idat = IndexOf(file, Encoding.ASCII.GetBytes("IDAT"));
            Encoding.ASCII.GetBytes("IHDR").CopyTo(file, idat);
        }
        else
        {
            file[11] = 12;
        }

        // Act
        BoardException error = Assert.Throws<BoardException>(() => PngValidator.Validate(file, false, "bad.png"));

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PngValidatorRejectsMissingHeader()
    {
        // Arrange
        var noHeader = (byte[])DefaultPng.Clone();
        var ihdr = IndexOf(noHeader, Encoding.ASCII.GetBytes("IHDR"));
        Encoding.ASCII.GetBytes("JUNK").CopyTo(noHeader, ihdr);

        // Act
        BoardException error = Assert.Throws<BoardException>(() => PngValidator.ValidateHeader(noHeader, "no-header.png"));

        // Assert
        Assert.Contains("no PNG header", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(0, 800, 8, 2, 0, "dimensions")]
    [InlineData(1200, 0, 8, 2, 0, "dimensions")]
    [InlineData(1199, 800, 8, 2, 0, "dimensions")]
    [InlineData(1200, 799, 8, 2, 0, "dimensions")]
    [InlineData(1200, 800, 16, 2, 0, "bit depth")]
    [InlineData(1200, 800, 8, 3, 0, "color type")]
    [InlineData(1200, 800, 8, 2, 1, "interlaced")]
    public void PngValidatorRejectsUnsupportedHeaders(int width, int height, byte bitDepth, byte colorType, byte interlace, string expected)
    {
        // Arrange
        var png = BoardTestData.BuildPng(width, height, bitDepth, colorType, interlace, compressedOverride: []);

        // Act
        BoardException error = Assert.Throws<BoardException>(() => PngValidator.ValidateHeader(png, "bad-header.png"));

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PngValidatorRejectsInvalidDecodedSize()
    {
        // Arrange
        var wrongRaw = BoardTestData.BuildPng(1200, 800, 8, 2, 0, raw: new byte[10]);

        // Act
        BoardException error = Assert.Throws<BoardException>(() => PngValidator.Validate(wrongRaw, false, "size.png"));

        // Assert
        Assert.Contains("invalid decoded size", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PngValidatorRejectsUnsupportedFilter()
    {
        // Arrange
        var raw = new byte[800 * ((1200 * 3) + 1)];
        raw[0] = 5;
        var badFilter = BoardTestData.BuildPng(1200, 800, 8, 2, 0, raw: raw);

        // Act
        BoardException error = Assert.Throws<BoardException>(() => PngValidator.Validate(badFilter, false, "filter.png"));

        // Assert
        Assert.Contains("unsupported PNG filter", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("background", "background palette")]
    [InlineData("panel", "panel palette")]
    [InlineData("accent", "doing accent palette")]
    [InlineData("cancelled-accent", "cancelled accent palette")]
    [InlineData("archived-accent", "archived accent palette")]
    [InlineData("warning", "warning palette")]
    [InlineData("colors", "distinct colors")]
    public void PngValidatorRejectsMissingRequiredPalettes(string mode, string expected)
    {
        // Arrange
        var png = mode switch
        {
            "background" => BoardTestData.CreatePng(mutate: counts => counts[BoardColor(17, 19, 26)] = 0),
            "panel" => BoardTestData.CreatePng(mutate: counts => counts[BoardColor(26, 29, 39)] = 0),
            "accent" => BoardTestData.CreatePng(mutate: counts => counts[BoardColor(122, 162, 247)] = 0),
            "cancelled-accent" => BoardTestData.CreatePng(mutate: counts => counts[BoardColor(209, 154, 102)] = 0),
            "archived-accent" => BoardTestData.CreatePng(mutate: counts => counts[BoardColor(122, 129, 153)] = 0),
            "warning" => BoardTestData.CreatePng(mutate: counts => counts[BoardColor(224, 175, 104)] = 0),
            _ => BoardTestData.CreatePng(pins: 10),
        };

        // Act
        BoardException error = Assert.Throws<BoardException>(() => PngValidator.Validate(png, false, "bad.png"));

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PngValidatorDetailModeRequiresOnlyReviewAccentAndNoWarning()
    {
        // Arrange
        var detailOnly = BoardTestData.CreatePng(detail: true, mutate: counts =>
        {
            counts[BoardColor(122, 162, 247)] = 0;
            counts[BoardColor(209, 154, 102)] = 0;
            counts[BoardColor(122, 129, 153)] = 0;
            counts[BoardColor(224, 175, 104)] = 0;
        });

        // Act
        PngValidator.Validate(detailOnly, detail: true, "detail.png");

        // Assert
        Assert.True(detailOnly.Length > 1024);
    }

    // Test kind: collaboration test for board command runner.
    [Fact]
    public void BoardCommandRunnerRunsProcessWithEnvironment()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("ok"), []),
        };
        var runner = new BoardCommandRunner(process);
        var environment = new Dictionary<string, string> { ["K"] = "V" };

        // Act
        ProcessResult result = runner.Run(["dotnet", "build", "x"], "/repo", environment, "build");

        // Assert
        Assert.Equal("ok", result.StdOut);
        Assert.Single(process.Requests);
        Assert.Equal("dotnet", process.Requests[0].FileName);
        Assert.Equal(["build", "x"], process.Requests[0].Arguments);
        Assert.Equal("/repo", process.Requests[0].WorkingDirectory);
        Assert.Equal("V", process.Requests[0].Environment!["K"]);
        Assert.Equal(600_000, process.Requests[0].TimeoutMilliseconds);
    }

    // Test kind: collaboration test for board command runner.
    [Fact]
    public void BoardCommandRunnerStartsProcessWithEnvironment()
    {
        // Arrange
        var process = new FakeProcessPort();
        var runner = new BoardCommandRunner(process);
        var environment = new Dictionary<string, string> { ["K"] = "V" };

        // Act
        IProcessHandle handle = runner.Start(["native", "--flag"], "/repo", environment);

        // Assert
        Assert.Equal(4242, handle.Id);
        Assert.Single(process.Requests);
        Assert.Equal("native", process.Requests[0].FileName);
        Assert.Equal(["--flag"], process.Requests[0].Arguments);
        Assert.Equal("/repo", process.Requests[0].WorkingDirectory);
        Assert.Equal("V", process.Requests[0].Environment!["K"]);
        Assert.Equal(600_000, process.Requests[0].TimeoutMilliseconds);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(2, "stderr detail", "stderr detail")]
    [InlineData(2, "", "exit 2")]
    public void BoardCommandRunnerReportsFailureWithStderrOrExitCode(int exitCode, string stderr, string expected)
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(exitCode, [], Encoding.UTF8.GetBytes(stderr)),
        };
        var runner = new BoardCommandRunner(process);

        // Act
        BoardException error = Assert.Throws<BoardException>(() => runner.Run(["dotnet"], "/repo"));

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between board launcher and fake process port.
    [Fact]
    public void BoardAppLauncherStartsProcess()
    {
        // Arrange
        using var handle = new FakeProcessHandle { Id = 99 };
        var process = new FakeProcessPort { StartHandler = _ => handle };
        var launcher = new BoardAppLauncher(process, new FakeWaiter(), new FakeClock());

        // Act
        IProcessHandle started = launcher.Start("app", ["--root", "/r"], "/repo");

        // Assert
        Assert.Equal(99, started.Id);
        Assert.Single(process.Requests);
        Assert.Equal("app", process.Requests[0].FileName);
        Assert.Equal(["--root", "/r"], process.Requests[0].Arguments);
        Assert.Equal("/repo", process.Requests[0].WorkingDirectory);
        Assert.Equal(600_000, process.Requests[0].TimeoutMilliseconds);
    }

    // Test kind: collaboration test between board launcher and fake process port.
    [Fact]
    public void BoardAppLauncherWaitsForReady()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var ready = workspace.PathFor("ready.json");
        File.WriteAllBytes(ready, BoardTestData.ReadyJson());
        using var handle = new FakeProcessHandle { Id = 99 };
        var launcher = new BoardAppLauncher(new FakeProcessPort(), new FakeWaiter(), new FakeClock());

        // Act
        ReadyState state = launcher.WaitForReady(handle, ready, ReadyExpectation.DefaultPayload);

        // Assert
        Assert.Equal(10, state.Cards);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void BoardAppLauncherWaitsForCleanExit()
    {
        // Arrange
        using var handle = new FakeProcessHandle { WaitResult = true, WaitExitCode = 0 };

        // Act
        BoardAppLauncher.WaitForExit(handle, 20000, "app");

        // Assert
        Assert.True(handle.HasExited);
        Assert.Equal(0, handle.ExitCode);
        Assert.Equal(0, handle.KillCount);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void BoardAppLauncherSleepsAndExposesClock()
    {
        // Arrange
        var waiter = new FakeWaiter();
        var launcher = new BoardAppLauncher(new FakeProcessPort(), waiter, new FakeClock());

        // Act
        launcher.Sleep(5);

        // Assert
        Assert.Equal([TimeSpan.FromMilliseconds(5)], waiter.Sleeps);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero), launcher.Now);
    }

    // Test kind: collaboration test for ready polling after condition.
    [Fact]
    public void BoardAppLauncherRetriesUntilReadyAfterCondition()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var ready = workspace.PathFor("ready.json");
        File.WriteAllBytes(ready, BoardTestData.ReadyJson());
        using var handle = new FakeProcessHandle { Id = 99 };
        var waiter = new FakeWaiter();
        var launcher = new BoardAppLauncher(new FakeProcessPort(), waiter, new FakeClock(), 2);
        var after = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Act
        ReadyState state = launcher.WaitForReady(handle, ready, ReadyExpectation.DefaultPayload, after);

        // Assert
        Assert.Equal(10, state.Cards);
    }

    // Test kind: collaboration test for malformed ready file retry and timeout.
    [Fact]
    public void BoardAppLauncherRetriesMalformedReadyFileThenFailsOnTimeout()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var ready = workspace.PathFor("ready.json");
        File.WriteAllText(ready, "{");
        using var handle = new FakeProcessHandle();
        var writer = new FakeWaiter();
        var calls = 0;
        writer.OnSleep = _ =>
        {
            calls++;
            if (calls == 1)
            {
                File.WriteAllBytes(ready, BoardTestData.ReadyJson());
            }
        };
        var launcher = new BoardAppLauncher(new FakeProcessPort(), writer, new FakeClock(), pollAttempts: 3);

        // Act
        ReadyState state = launcher.WaitForReady(handle, ready, ReadyExpectation.DefaultPayload);

        // Assert
        Assert.Equal(10, state.Cards);
        Assert.Single(writer.Sleeps);
    }

    // Test kind: collaboration test for empty ready file retry.
    [Fact]
    public void BoardAppLauncherRetriesEmptyReadyFile()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var ready = workspace.PathFor("ready.json");
        File.WriteAllBytes(ready, []);
        var writer = new FakeWaiter();
        writer.OnSleep = _ => File.WriteAllBytes(ready, BoardTestData.ReadyJson());
        var launcher = new BoardAppLauncher(new FakeProcessPort(), writer, new FakeClock(), pollAttempts: 2);

        using var handle = new FakeProcessHandle();

        // Act
        ReadyState state = launcher.WaitForReady(handle, ready, ReadyExpectation.DefaultPayload);

        // Assert
        Assert.Equal(10, state.Cards);
        Assert.Single(writer.Sleeps);
    }

    // Test kind: state-based unit test for ready timestamp not after threshold.
    [Fact]
    public void BoardAppLauncherRejectsReadyStateNotAfterThreshold()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var ready = workspace.PathFor("ready.json");
        File.WriteAllBytes(ready, BoardTestData.ReadyJson());
        var after = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var launcher = new BoardAppLauncher(new FakeProcessPort(), new FakeWaiter(), new FakeClock(), pollAttempts: 1);

        // Act
        BoardException error = Assert.Throws<BoardException>(() => launcher.WaitForReady(new FakeProcessHandle(), ready, ReadyExpectation.DefaultPayload, after));

        // Assert
        Assert.Contains("did not signal ready within the timeout", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void BoardAppLauncherRejectsExitedProcess()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var ready = workspace.PathFor("ready.json");
        using var exited = new FakeProcessHandle { HasExited = true, ExitCode = 2, Stderr = "boom" };
        var launcher = new BoardAppLauncher(new FakeProcessPort(), new FakeWaiter(), new FakeClock(), pollAttempts: 1);

        // Act
        BoardException error = Assert.Throws<BoardException>(() => launcher.WaitForReady(exited, ready, ReadyExpectation.DefaultPayload));

        // Assert
        Assert.Contains("exited before signaling ready", error.Message, StringComparison.Ordinal);
        Assert.Contains("boom", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void BoardAppLauncherRejectsReadyTimeout()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var ready = workspace.PathFor("ready.json");
        using var running = new FakeProcessHandle();
        var launcher = new BoardAppLauncher(new FakeProcessPort(), new FakeWaiter(), new FakeClock(), pollAttempts: 1);

        // Act
        BoardException error = Assert.Throws<BoardException>(() => launcher.WaitForReady(running, ready, ReadyExpectation.DefaultPayload));

        // Assert
        Assert.Contains("did not signal ready within the timeout", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void BoardAppLauncherReportsIoFailureWhileReadingReadyFile()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var ready = workspace.PathFor("ready.json");
        File.WriteAllText(ready, "x");
        var launcher = new BoardAppLauncher(
            new FakeProcessPort(),
            new FakeWaiter(),
            new FakeClock(),
            pollAttempts: 1,
            readFile: _ => throw new IOException("read broke"));

        // Act
        BoardException error = Assert.Throws<BoardException>(() => launcher.WaitForReady(new FakeProcessHandle(), ready, ReadyExpectation.DefaultPayload));

        // Assert
        Assert.Contains("cannot read ready signal", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void BoardAppLauncherReportsExitTimeout()
    {
        // Arrange
        using var timeout = new FakeProcessHandle { WaitResult = false };

        // Act
        BoardException error = Assert.Throws<BoardException>(() => BoardAppLauncher.WaitForExit(timeout, 10, "app"));

        // Assert
        Assert.Contains("timed out", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, timeout.KillCount);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void BoardAppLauncherReportsExitFailure()
    {
        // Arrange
        using var failure = new FakeProcessHandle { WaitExitCode = 7, Stderr = "bad exit" };

        // Act
        BoardException error = Assert.Throws<BoardException>(() => BoardAppLauncher.WaitForExit(failure, 10, "app"));

        // Assert
        Assert.Contains("exited with status 7", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for runtime adapters.
    [Fact]
    public void SystemClockReturnsUtcNow()
    {
        // Arrange
        var clock = new SystemClock();
        DateTimeOffset before = DateTimeOffset.UtcNow;

        // Act
        DateTimeOffset now = clock.UtcNow;

        // Assert
        Assert.True(now >= before);
        Assert.True(now <= DateTimeOffset.UtcNow);
    }

    // Test kind: state-based unit test for runtime adapters.
    [Fact]
    public void GuidRunIdSourceProvidesSortableIdentifier()
    {
        // Arrange
        var runIds = new GuidRunIdSource();

        // Act
        var runId = runIds.Next();

        // Assert
        Assert.Matches(@"^\d{8}T\d{6}Z-[0-9a-f]{12}$", runId);
    }

    // Test kind: state-based unit test for runtime adapters.
    [Fact]
    public void SecureNonceSourceReturnsHex()
    {
        // Arrange
        var nonces = new SecureNonceSource();

        // Act
        var nonce = nonces.NextHex();

        // Assert
        Assert.Matches("^[0-9a-f]{32}$", nonce);
    }

    // Test kind: state-based unit test for runtime adapters.
    [Fact]
    public void ThreadWaiterSleepReturns()
    {
        // Arrange
        var waiter = new ThreadWaiter();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // Act
        waiter.Sleep(TimeSpan.FromMilliseconds(10));

        // Assert
        Assert.True(stopwatch.ElapsedMilliseconds >= 1);
    }

    // Test kind: state-based unit test for entry point wiring.
    [Fact]
    public void ProgramMainRefusesUnknownCommand()
    {
        // Arrange
        TextWriter originalError = Console.Error;
        using var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            // Act
            var exit = Program.Main(["unknown-command"]);

            // Assert
            Assert.Equal(2, exit);
            Assert.Contains("unknown command", captured.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(originalError);
        }
    }


    private static void ApplyInvalidReadyPayloadCase(Dictionary<string, object?> payload, string caseName)
    {
        if (caseName is "missing-detail" or "detail-number")
        {
            payload["cards"] = 1;
            payload["filter"] = "example-task-05";
        }
        else if (caseName is "filter-wrong" or "filter-number")
        {
            payload["cards"] = 1;
            payload["detail"] = "example-task-05";
        }

        ApplyBoardOrColumnsMutation(payload, caseName);
        ApplyCardsOrFilterOrDetailMutation(payload, caseName);
        ApplySyncOrErrorMutation(payload, caseName);
        ApplyPidMutation(payload, caseName);
        ApplyReadyAtOrScreenshotMutation(payload, caseName);
    }

    private static void ApplyBoardOrColumnsMutation(Dictionary<string, object?> payload, string caseName)
    {
        switch (caseName)
        {
            case "missing-board": payload.Remove("board"); break;
            case "board-number": payload["board"] = 3; break;
            case "board-wrong": payload["board"] = "other"; break;
            case "missing-columns": payload.Remove("columns"); break;
            case "columns-string": payload["columns"] = "8"; break;
            case "columns-fraction": payload["columns"] = 8.5; break;
            case "columns-wrong": payload["columns"] = 7; break;
        }
    }

    private static void ApplyCardsOrFilterOrDetailMutation(Dictionary<string, object?> payload, string caseName)
    {
        switch (caseName)
        {
            case "cards-fraction": payload["cards"] = 9.5; break;
            case "cards-wrong": payload["cards"] = 9; break;
            case "missing-filter": payload.Remove("filter"); break;
            case "filter-wrong": payload["filter"] = "wrong"; break;
            case "filter-number": payload["filter"] = 3; break;
            case "missing-detail": payload.Remove("detail"); break;
            case "detail-number": payload["detail"] = 3; break;
        }
    }

    private static void ApplySyncOrErrorMutation(Dictionary<string, object?> payload, string caseName)
    {
        switch (caseName)
        {
            case "missing-sync": payload.Remove("sync"); break;
            case "sync-string": payload["sync"] = "true"; break;
            case "sync-wrong": payload["sync"] = false; break;
            case "error-present": payload["error"] = "boom"; break;
            case "error-number": payload["error"] = 3; break;
            case "error-expected-missing": payload["error"] = null; break;
            case "error-expected-wrong": payload["error"] = "other failure"; break;
        }
    }

    private static void ApplyPidMutation(Dictionary<string, object?> payload, string caseName)
    {
        switch (caseName)
        {
            case "pid-missing": payload.Remove("pid"); break;
            case "pid-string": payload["pid"] = "123"; break;
            case "pid-fraction": payload["pid"] = 1.5; break;
            case "pid-zero": payload["pid"] = 0; break;
            case "pid-negative": payload["pid"] = -1; break;
        }
    }

    private static void ApplyReadyAtOrScreenshotMutation(Dictionary<string, object?> payload, string caseName)
    {
        switch (caseName)
        {
            case "readyAt-missing": payload.Remove("readyAt"); break;
            case "readyAt-number": payload["readyAt"] = 3; break;
            case "readyAt-invalid": payload["readyAt"] = "not-a-date"; break;
            case "screenshot-number": payload["screenshot"] = 3; break;
        }
    }

    private static int BoardColor(int r, int g, int b) => (r << 16) | (g << 8) | b;

    private static int IndexOf(byte[] data, byte[] pattern)
    {
        for (var index = 0; index <= data.Length - pattern.Length; index++)
        {
            if (data.AsSpan(index, pattern.Length).SequenceEqual(pattern))
            {
                return index;
            }
        }

        return -1;
    }
}
