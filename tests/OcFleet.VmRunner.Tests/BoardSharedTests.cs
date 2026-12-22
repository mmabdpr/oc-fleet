using System.Text;
using System.Text.Json;

namespace OcFleet.VmRunner.Tests;

#pragma warning disable CA1416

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
        var state = ReadyPayload.Validate(bytes, ReadyExpectation.DefaultPayload, "ready.json");

        // Assert
        Assert.Equal("oc-fleet-demo", state.Board);
        Assert.Equal(6, state.Columns);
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
        var state = ReadyPayload.Validate(bytes, ReadyExpectation.DetailPayload, "detail.json");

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
        var state = ReadyPayload.Validate(bytes, ReadyExpectation.MissingBoard(9), "missing.json");

        // Assert
        Assert.Equal(9, state.Cards);
        Assert.Contains("no fleet board", state.Error, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadyPayloadNormalizedEvidenceMatchesReviewedShape()
    {
        // Arrange
        var expected = "{\"board\":\"oc-fleet-demo\",\"cards\":10,\"columns\":6,\"detail\":\"example-task-05\","
            + "\"detailCards\":1,\"detailScreenshot\":\"board-prototype-detail.png\","
            + "\"screenshot\":\"board-prototype.png\",\"sync\":true}\n";

        // Act
        var bytes = ReadyPayload.NormalizedEvidence();

        // Assert
        Assert.Equal(expected, Encoding.UTF8.GetString(bytes));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadyExpectationsExposeDocumentedShapes()
    {
        // Arrange
        // Act
        var defaultValue = ReadyExpectation.DefaultPayload;
        var detail = ReadyExpectation.DetailPayload;
        var refreshed = ReadyExpectation.Refreshed(9);
        var missing = ReadyExpectation.MissingBoard(9);

        // Assert
        Assert.Equal(("oc-fleet-demo", 6, 10, true), (defaultValue.Board, defaultValue.Columns, defaultValue.Cards, defaultValue.Sync));
        Assert.Null(defaultValue.Filter);
        Assert.Null(defaultValue.Detail);
        Assert.Null(defaultValue.ErrorContains);
        Assert.Equal(("example-task-05", 1), (detail.Filter, detail.Cards));
        Assert.Equal("example-task-05", detail.Detail);
        Assert.Equal(9, refreshed.Cards);
        Assert.Equal("no fleet board", missing.ErrorContains);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadyPayloadRejectsInvalidJsonAndNonObject()
    {
        // Arrange
        var invalidJson = Assert.Throws<BoardException>(() => ReadyPayload.Validate(Encoding.UTF8.GetBytes("not json"), ReadyExpectation.DefaultPayload, "ready.json"));
        var nonObject = Assert.Throws<BoardException>(() => ReadyPayload.Validate(Encoding.UTF8.GetBytes("[]"), ReadyExpectation.DefaultPayload, "ready.json"));

        // Assert
        Assert.Contains("not valid JSON", invalidJson.Message, StringComparison.Ordinal);
        Assert.Contains("not a JSON object", nonObject.Message, StringComparison.Ordinal);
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
        var expectation = caseName switch
        {
            "missing-detail" or "detail-number" or "filter-wrong" or "filter-number" => ReadyExpectation.DetailPayload,
            "error-expected-missing" or "error-expected-wrong" => ReadyExpectation.MissingBoard(10),
            _ => ReadyExpectation.DefaultPayload,
        };
        var bytes = BoardTestData.ReadyJson(payload =>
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

            switch (caseName)
            {
                case "missing-board": payload.Remove("board"); break;
                case "board-number": payload["board"] = 3; break;
                case "board-wrong": payload["board"] = "other"; break;
                case "missing-columns": payload.Remove("columns"); break;
                case "columns-string": payload["columns"] = "6"; break;
                case "columns-fraction": payload["columns"] = 6.5; break;
                case "columns-wrong": payload["columns"] = 5; break;
                case "cards-fraction": payload["cards"] = 9.5; break;
                case "cards-wrong": payload["cards"] = 9; break;
                case "missing-filter": payload.Remove("filter"); break;
                case "filter-wrong": payload["filter"] = "wrong"; break;
                case "filter-number": payload["filter"] = 3; break;
                case "missing-detail": payload.Remove("detail"); break;
                case "detail-number": payload["detail"] = 3; break;
                case "missing-sync": payload.Remove("sync"); break;
                case "sync-string": payload["sync"] = "true"; break;
                case "sync-wrong": payload["sync"] = false; break;
                case "error-present": payload["error"] = "boom"; break;
                case "error-number": payload["error"] = 3; break;
                case "error-expected-missing": payload["error"] = null; break;
                case "error-expected-wrong": payload["error"] = "other failure"; break;
                case "pid-missing": payload.Remove("pid"); break;
                case "pid-string": payload["pid"] = "123"; break;
                case "pid-fraction": payload["pid"] = 1.5; break;
                case "pid-zero": payload["pid"] = 0; break;
                case "pid-negative": payload["pid"] = -1; break;
                case "readyAt-missing": payload.Remove("readyAt"); break;
                case "readyAt-number": payload["readyAt"] = 3; break;
                case "readyAt-invalid": payload["readyAt"] = "not-a-date"; break;
                case "screenshot-number": payload["screenshot"] = 3; break;
            }
        });

        // Act
        var error = Assert.Throws<BoardException>(() => ReadyPayload.Validate(bytes, expectation, "ready.json"));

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
        var state = ReadyPayload.Validate(bytes, ReadyExpectation.DefaultPayload, "ready.json");

        // Assert
        Assert.Null(state.Screenshot);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PngValidatorAcceptsDefaultAndDetailPalettes()
    {
        // Act
        PngValidator.Validate(DefaultPng, detail: false, "board.png");
        PngValidator.Validate(DefaultPng, detail: true, "detail.png");
        PngValidator.ValidateHeader(DefaultPng, "board.png");

        // Assert
        Assert.Equal(0x89, DefaultPng[0]);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PngValidatorAcceptsRgbaUnknownChunksAndMissingIend()
    {
        // Arrange
        var rgba = BoardTestData.CreatePng(colorType: 6, filterCycleStart: 2, unknownChunk: true, includeIend: false);

        // Act
        PngValidator.Validate(rgba, detail: false, "rgba.png");

        // Assert
        Assert.True(rgba.Length > 1024);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PngValidatorRejectsShortAndWrongSignatureFiles()
    {
        // Arrange
        var shortFile = new byte[10];
        var wrongSignature = (byte[])DefaultPng.Clone();
        wrongSignature[0] = 0;

        // Act
        var shortError = Assert.Throws<BoardException>(() => PngValidator.Validate(shortFile, false, "short.png"));
        var signatureError = Assert.Throws<BoardException>(() => PngValidator.Validate(wrongSignature, false, "bad.png"));

        // Assert
        Assert.Contains("not a valid PNG", shortError.Message, StringComparison.Ordinal);
        Assert.Contains("not a valid PNG", signatureError.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PngValidatorRejectsTruncatedDuplicateAndWrongLengthChunks()
    {
        // Arrange
        var truncated = (byte[])DefaultPng.Clone();
        truncated[8] = 0xFF;
        truncated[9] = 0xFF;
        truncated[10] = 0xFF;
        truncated[11] = 0xFF;
        var duplicate = (byte[])DefaultPng.Clone();
        var idat = IndexOf(duplicate, Encoding.ASCII.GetBytes("IDAT"));
        Encoding.ASCII.GetBytes("IHDR").CopyTo(duplicate, idat);
        var wrongLength = (byte[])DefaultPng.Clone();
        wrongLength[11] = 12;

        // Act
        var truncatedError = Assert.Throws<BoardException>(() => PngValidator.Validate(truncated, false, "truncated.png"));
        var duplicateError = Assert.Throws<BoardException>(() => PngValidator.Validate(duplicate, false, "duplicate.png"));
        var lengthError = Assert.Throws<BoardException>(() => PngValidator.Validate(wrongLength, false, "length.png"));

        // Assert
        Assert.Contains("truncated PNG chunk", truncatedError.Message, StringComparison.Ordinal);
        Assert.Contains("invalid IHDR chunk", duplicateError.Message, StringComparison.Ordinal);
        Assert.Contains("invalid IHDR chunk", lengthError.Message, StringComparison.Ordinal);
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
        var error = Assert.Throws<BoardException>(() => PngValidator.ValidateHeader(noHeader, "no-header.png"));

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
        var error = Assert.Throws<BoardException>(() => PngValidator.ValidateHeader(png, "bad-header.png"));

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PngValidatorRejectsInvalidDecodedSizeAndFilter()
    {
        // Arrange
        var wrongRaw = BoardTestData.BuildPng(1200, 800, 8, 2, 0, raw: new byte[10]);
        var raw = new byte[800 * (1200 * 3 + 1)];
        raw[0] = 5;
        var badFilter = BoardTestData.BuildPng(1200, 800, 8, 2, 0, raw: raw);

        // Act
        var sizeError = Assert.Throws<BoardException>(() => PngValidator.Validate(wrongRaw, false, "size.png"));
        var filterError = Assert.Throws<BoardException>(() => PngValidator.Validate(badFilter, false, "filter.png"));

        // Assert
        Assert.Contains("invalid decoded size", sizeError.Message, StringComparison.Ordinal);
        Assert.Contains("unsupported PNG filter", filterError.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PngValidatorRejectsMissingRequiredPalettes()
    {
        // Arrange
        var missingBackground = BoardTestData.CreatePng(mutate: counts => counts[BoardColor(17, 19, 26)] = 0);
        var missingPanel = BoardTestData.CreatePng(mutate: counts => counts[BoardColor(26, 29, 39)] = 0);
        var missingAccent = BoardTestData.CreatePng(mutate: counts => counts[BoardColor(122, 162, 247)] = 0);
        var missingWarning = BoardTestData.CreatePng(mutate: counts => counts[BoardColor(224, 175, 104)] = 0);
        var tooFewColors = BoardTestData.CreatePng(pins: 10);

        // Act
        var backgroundError = Assert.Throws<BoardException>(() => PngValidator.Validate(missingBackground, false, "background.png"));
        var panelError = Assert.Throws<BoardException>(() => PngValidator.Validate(missingPanel, false, "panel.png"));
        var accentError = Assert.Throws<BoardException>(() => PngValidator.Validate(missingAccent, false, "accent.png"));
        var warningError = Assert.Throws<BoardException>(() => PngValidator.Validate(missingWarning, false, "warning.png"));
        var colorError = Assert.Throws<BoardException>(() => PngValidator.Validate(tooFewColors, false, "colors.png"));

        // Assert
        Assert.Contains("background palette", backgroundError.Message, StringComparison.Ordinal);
        Assert.Contains("panel palette", panelError.Message, StringComparison.Ordinal);
        Assert.Contains("doing accent palette", accentError.Message, StringComparison.Ordinal);
        Assert.Contains("warning palette", warningError.Message, StringComparison.Ordinal);
        Assert.Contains("distinct colors", colorError.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PngValidatorDetailModeRequiresOnlyReviewAccentAndNoWarning()
    {
        // Arrange
        var detailOnly = BoardTestData.CreatePng(detail: true, mutate: counts =>
        {
            counts[BoardColor(122, 162, 247)] = 0;
            counts[BoardColor(224, 175, 104)] = 0;
        });

        // Act
        PngValidator.Validate(detailOnly, detail: true, "detail.png");

        // Assert
        Assert.True(detailOnly.Length > 1024);
    }

    // Test kind: collaboration test for board command runner.
    [Fact]
    public void BoardCommandRunnerRunsAndStartsProcessesWithEnvironment()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("ok"), []),
        };
        var runner = new BoardCommandRunner(process);
        var environment = new Dictionary<string, string> { ["K"] = "V" };

        // Act
        var result = runner.Run(["dotnet", "build", "x"], "/repo", environment, "build");
        var handle = runner.Start(["native", "--flag"], "/repo", environment);

        // Assert
        Assert.Equal("ok", result.StdOut);
        Assert.Equal("dotnet", process.Requests[0].FileName);
        Assert.Equal(["build", "x"], process.Requests[0].Arguments);
        Assert.Equal("/repo", process.Requests[0].WorkingDirectory);
        Assert.Equal("V", process.Requests[0].Environment!["K"]);
        Assert.Equal("native", process.Requests[1].FileName);
        Assert.Equal(4242, handle.Id);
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
        var error = Assert.Throws<BoardException>(() => runner.Run(["dotnet"], "/repo"));

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between board launcher and fake process port.
    [Fact]
    public void BoardAppLauncherStartsAndWaitsForReadyAndCleanExit()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var ready = workspace.PathFor("ready.json");
        File.WriteAllBytes(ready, BoardTestData.ReadyJson());
        var handle = new FakeProcessHandle { Id = 99 };
        var process = new FakeProcessPort { StartHandler = _ => handle };
        var launcher = new BoardAppLauncher(process, new FakeWaiter(), new FakeClock());

        // Act
        using var started = launcher.Start("app", ["--root", "/r"], "/repo");
        var state = launcher.WaitForReady(started, ready, ReadyExpectation.DefaultPayload);
        BoardAppLauncher.WaitForExit(started, 20000, "app");
        var now = launcher.Now;
        launcher.Sleep(5);

        // Assert
        Assert.Equal(99, started.Id);
        Assert.Equal(10, state.Cards);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero), now);
    }

    // Test kind: collaboration test for ready polling after condition.
    [Fact]
    public void BoardAppLauncherRetriesUntilReadyAfterCondition()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var ready = workspace.PathFor("ready.json");
        File.WriteAllBytes(ready, BoardTestData.ReadyJson());
        var handle = new FakeProcessHandle { Id = 99 };
        var waiter = new FakeWaiter();
        var launcher = new BoardAppLauncher(new FakeProcessPort(), waiter, new FakeClock(), 2);
        var after = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Act
        var state = launcher.WaitForReady(handle, ready, ReadyExpectation.DefaultPayload, after);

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
        var handle = new FakeProcessHandle();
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
        var state = launcher.WaitForReady(handle, ready, ReadyExpectation.DefaultPayload);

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

        // Act
        var state = launcher.WaitForReady(new FakeProcessHandle(), ready, ReadyExpectation.DefaultPayload);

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
        var error = Assert.Throws<BoardException>(() => launcher.WaitForReady(new FakeProcessHandle(), ready, ReadyExpectation.DefaultPayload, after));

        // Assert
        Assert.Contains("did not signal ready within the timeout", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void BoardAppLauncherRejectsExitedProcessAndTimeout()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var ready = workspace.PathFor("ready.json");
        var exited = new FakeProcessHandle { HasExited = true, ExitCode = 2, Stderr = "boom" };
        var running = new FakeProcessHandle();
        var launcher = new BoardAppLauncher(new FakeProcessPort(), new FakeWaiter(), new FakeClock(), pollAttempts: 1);

        // Act
        var exitedError = Assert.Throws<BoardException>(() => launcher.WaitForReady(exited, ready, ReadyExpectation.DefaultPayload));
        var timeoutError = Assert.Throws<BoardException>(() => launcher.WaitForReady(running, ready, ReadyExpectation.DefaultPayload));

        // Assert
        Assert.Contains("exited before signaling ready", exitedError.Message, StringComparison.Ordinal);
        Assert.Contains("boom", exitedError.Message, StringComparison.Ordinal);
        Assert.Contains("did not signal ready within the timeout", timeoutError.Message, StringComparison.Ordinal);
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
        var error = Assert.Throws<BoardException>(() => launcher.WaitForReady(new FakeProcessHandle(), ready, ReadyExpectation.DefaultPayload));

        // Assert
        Assert.Contains("cannot read ready signal", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void BoardAppLauncherReportsExitTimeoutAndFailure()
    {
        // Arrange
        var launcher = new BoardAppLauncher(new FakeProcessPort(), new FakeWaiter(), new FakeClock());
        var timeout = new FakeProcessHandle { WaitResult = false };
        var failure = new FakeProcessHandle { WaitExitCode = 7, Stderr = "bad exit" };

        // Act
        var timeoutError = Assert.Throws<BoardException>(() => BoardAppLauncher.WaitForExit(timeout, 10, "app"));
        var failureError = Assert.Throws<BoardException>(() => BoardAppLauncher.WaitForExit(failure, 10, "app"));

        // Assert
        Assert.Contains("timed out", timeoutError.Message, StringComparison.Ordinal);
        Assert.Equal(1, timeout.KillCount);
        Assert.Contains("exited with status 7", failureError.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for runtime adapters.
    [Fact]
    public void RuntimeAdaptersProvideClockRunIdNonceAndSleep()
    {
        // Arrange
        var clock = new SystemClock();
        var runIds = new GuidRunIdSource();
        var nonces = new SecureNonceSource();
        var waiter = new ThreadWaiter();

        // Act
        var before = DateTimeOffset.UtcNow;
        var now = clock.UtcNow;
        var runId = runIds.Next();
        var nonce = nonces.NextHex();
        waiter.Sleep(TimeSpan.Zero);

        // Assert
        Assert.True(now >= before);
        Assert.Matches(@"^\d{8}T\d{6}Z-[0-9a-f]{12}$", runId);
        Assert.Matches(@"^[0-9a-f]{32}$", nonce);
    }

    // Test kind: state-based unit test for entry point wiring.
    [Fact]
    public void ProgramMainRefusesUnknownCommand()
    {
        // Arrange
        var originalError = Console.Error;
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
