using System.Globalization;
using System.Text;
using System.Text.Json;

namespace OcFleet.VmRunner.Tests;

public sealed class BoardMeasureTests
{
    private sealed class MeasureFixture : IDisposable
    {
        public TestWorkspace Workspace { get; } = new();
        public FakeProcessPort Process { get; } = new();
        public FakeWaiter Waiter { get; } = new();
        public FakeClock Clock { get; } = new();
        public FakeHostGuard Guard { get; } = new();
        public Dictionary<string, string?> Environment { get; } = [with(StringComparer.Ordinal)];
        public StringWriter Output { get; } = new();
        public List<string> PublishDestinations { get; } = [];
        public bool CreateApp { get; set; } = true;
        public bool InvalidSample { get; set; }
        public bool TimeoutProcess { get; set; }
        public string? ProcStat { get; set; }
        public bool WriteRuntimeConfig { get; set; } = true;
        public string RuntimeConfigContent { get; set; } =
            "{\"runtimeOptions\":{\"configProperties\":{\"System.GC.ConserveMemory\":2}}}";
        public int? FailProcAfterSuccesses { get; set; }
        private int _psCalls;
        private int _procCalls;

        public MeasureFixture()
        {
            Waiter.OnSleep = duration => Clock.UtcNow = Clock.UtcNow.Add(duration);
            Process.RunHandler = HandleRun;
            Process.StartHandler = HandleStart;
        }

        public BoardMeasure Build() => new(
            Workspace.Root,
            new BoardCommandRunner(Process),
            new BoardAppLauncher(Process, Waiter, Clock, pollAttempts: 3),
            Guard,
            Environment,
            Output);

        public string OutputPath => Path.Combine(Workspace.Root, "out", "measurements.json");

        public void Dispose() => Workspace.Dispose();

        private ProcessResult HandleRun(ProcessRequest request)
        {
            if (request.FileName == "cat")
            {
                return HandleCat();
            }

            if (request.FileName == "ps")
            {
                return HandlePs();
            }

            if (request.Arguments.Count > 0 && request.Arguments[0] == "publish")
            {
                HandlePublish(request);
            }

            return new ProcessResult(0, [], []);
        }

        private ProcessResult HandleCat()
        {
            _procCalls++;
            var fail = ProcStat is null
                || (FailProcAfterSuccesses is not null && _procCalls > FailProcAfterSuccesses);
            return fail
                ? new ProcessResult(1, [], Encoding.UTF8.GetBytes("cat: process stat unavailable"))
                : new ProcessResult(0, Encoding.UTF8.GetBytes(ProcStat!), []);
        }

        private ProcessResult HandlePs()
        {
            _psCalls++;
            if (InvalidSample)
            {
                return new ProcessResult(0, Encoding.UTF8.GetBytes("bad"), []);
            }

            var line = _psCalls == 1 ? "102400 1.0 00:00:01" : "204800 4.0 00:00:04";
            return new ProcessResult(0, Encoding.UTF8.GetBytes(line), []);
        }

        private void HandlePublish(ProcessRequest request)
        {
            var arguments = request.Arguments.ToList();
            var destinationIndex = arguments.IndexOf("-o");
            var destination = arguments[destinationIndex + 1];
            PublishDestinations.Add(destination);
            Directory.CreateDirectory(destination);
            if (CreateApp)
            {
                File.WriteAllBytes(Path.Combine(destination, "BoardPrototype"), [1, 2, 3]);
                File.WriteAllText(Path.Combine(destination, "extra.txt"), "extra");
            }

            if (WriteRuntimeConfig)
            {
                File.WriteAllText(
                    Path.Combine(destination, "BoardPrototype.runtimeconfig.json"),
                    RuntimeConfigContent);
            }
        }

        private FakeProcessHandle HandleStart(ProcessRequest request)
        {
            var args = request.Arguments.ToList();
            var readyIndex = args.IndexOf("--ready-file");
            var ready = args[readyIndex + 1];
            var rootIndex = args.IndexOf("--root");
            var board = Path.GetFileName(Path.TrimEndingDirectorySeparator(args[rootIndex + 1]));
            Clock.UtcNow = Clock.UtcNow.AddMilliseconds(100);
            File.WriteAllBytes(ready, BoardTestData.ReadyJson(payload => payload["board"] = board));
            return new FakeProcessHandle { Id = 4242, WaitResult = !TimeoutProcess };
        }
    }

    // Test kind: collaboration test between measurement orchestration and owned process port.
    [Fact]
    public void MeasureRunsPublishStartupScenariosAndWritesReport()
    {
        // Arrange
        using var fixture = new MeasureFixture();
        BoardMeasure measure = fixture.Build();
        var artifactsRoot = Path.Combine(fixture.Workspace.Root, "apps", "board-prototype", "artifacts");

        // Act
        var exit = measure.Run(fixture.OutputPath, startupRuns: 2);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(
            [
                Path.Combine(artifactsRoot, "publish-framework-dependent"),
                Path.Combine(artifactsRoot, "publish-self-contained"),
            ],
            fixture.PublishDestinations);
        Assert.True(File.Exists(Path.Combine(artifactsRoot, "publish-framework-dependent", "BoardPrototype")));
        Assert.True(File.Exists(Path.Combine(artifactsRoot, "publish-self-contained", "BoardPrototype")));
        Assert.True(File.Exists(fixture.OutputPath));
        using var report = JsonDocument.Parse(File.ReadAllText(fixture.OutputPath));
        JsonElement root = report.RootElement;
        Assert.Equal("Release, framework-dependent native host", root.GetProperty("configuration").GetString());
        Assert.Equal(10, root.GetProperty("fixture").GetProperty("tasks").GetInt32());
        Assert.Equal(8, root.GetProperty("fixture").GetProperty("columns").GetInt32());
        Assert.Equal(2, root.GetProperty("startup").GetProperty("runs").GetInt32());
        Assert.Equal(2, root.GetProperty("startup").GetProperty("samplesMs").GetArrayLength());
        Assert.Equal(15, root.GetProperty("idle").GetProperty("samples").GetInt32());
        Assert.Equal(3000, root.GetProperty("idle").GetProperty("refreshMs").GetInt32());
        Assert.Equal(1000, root.GetProperty("activeRefresh").GetProperty("refreshMs").GetInt32());
        Assert.True(root.GetProperty("footprint").GetProperty("frameworkDependent").GetProperty("fileCount").GetInt32() >= 2);
        Assert.True(root.GetProperty("startup").GetProperty("medianMs").GetDouble() > 0);
        Assert.Equal("measure", fixture.Guard.Surface);
        Assert.Contains("board measurements written", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test for configured publish artifact directory.
    [Theory]
    [InlineData("relative")]
    [InlineData("rooted")]
    [InlineData("whitespace")]
    public void MeasureUsesConfiguredPublishArtifactDirectory(string mode)
    {
        // Arrange
        using var fixture = new MeasureFixture();
        var configured = mode switch
        {
            "relative" => "artifacts/configured",
            "rooted" => fixture.Workspace.PathFor("rooted-artifacts"),
            _ => "   ",
        };
        fixture.Environment["BOARD_PROTOTYPE_ARTIFACTS"] = configured;
        var expectedRoot = mode switch
        {
            "relative" => fixture.Workspace.PathFor("artifacts/configured"),
            "rooted" => fixture.Workspace.PathFor("rooted-artifacts"),
            _ => Path.Combine(fixture.Workspace.Root, "apps", "board-prototype", "artifacts"),
        };
        BoardMeasure measure = fixture.Build();

        // Act
        var exit = measure.Run(fixture.OutputPath, 1);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(
            [
                Path.Combine(expectedRoot, "publish-framework-dependent"),
                Path.Combine(expectedRoot, "publish-self-contained"),
            ],
            fixture.PublishDestinations);
        Assert.True(File.Exists(Path.Combine(expectedRoot, "publish-framework-dependent", "BoardPrototype")));
        Assert.True(File.Exists(Path.Combine(expectedRoot, "publish-self-contained", "BoardPrototype")));
    }

    // Test kind: collaboration test for stale publish output cleanup.
    [Fact]
    public void MeasureClearsStalePublishOutputsBeforePublishing()
    {
        // Arrange
        using var fixture = new MeasureFixture();
        var artifactsRoot = Path.Combine(fixture.Workspace.Root, "apps", "board-prototype", "artifacts");
        var frameworkDirectory = Path.Combine(artifactsRoot, "publish-framework-dependent");
        var selfContainedDirectory = Path.Combine(artifactsRoot, "publish-self-contained");
        Directory.CreateDirectory(frameworkDirectory);
        Directory.CreateDirectory(selfContainedDirectory);
        var frameworkMarker = Path.Combine(frameworkDirectory, "stale.txt");
        var selfContainedMarker = Path.Combine(selfContainedDirectory, "stale.txt");
        File.WriteAllText(frameworkMarker, "stale");
        File.WriteAllText(selfContainedMarker, "stale");
        BoardMeasure measure = fixture.Build();

        // Act
        var exit = measure.Run(fixture.OutputPath, 1);

        // Assert
        Assert.Equal(0, exit);
        Assert.False(File.Exists(frameworkMarker));
        Assert.False(File.Exists(selfContainedMarker));
        Assert.True(File.Exists(Path.Combine(frameworkDirectory, "BoardPrototype")));
        Assert.True(File.Exists(Path.Combine(selfContainedDirectory, "BoardPrototype")));
    }

    // Test kind: state-based unit test for guard refusal.
    [Fact]
    public void MeasureRefusesWhenHostGuardDenies()
    {
        // Arrange
        using var fixture = new MeasureFixture();
        fixture.Guard.Result = new GuardResult(3, null, "host refused");
        BoardMeasure measure = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => measure.Run(fixture.OutputPath, 1));

        // Assert
        Assert.Contains("host refused", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
    }

    // Test kind: state-based unit test for guard refusal without message.
    [Fact]
    public void MeasureUsesGenericMessageWhenGuardHasNoError()
    {
        // Arrange
        using var fixture = new MeasureFixture();
        fixture.Guard.Result = new GuardResult(3, null, null);
        BoardMeasure measure = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => measure.Run(fixture.OutputPath, 1));

        // Assert
        Assert.Contains("not isolated", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for missing native host executable.
    [Fact]
    public void MeasureFailsWhenPublishDoesNotProduceExecutable()
    {
        // Arrange
        using var fixture = new MeasureFixture { CreateApp = false };
        BoardMeasure measure = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => measure.Run(fixture.OutputPath, 1));

        // Assert
        Assert.Contains("was not produced", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for malformed ps output.
    [Fact]
    public void MeasureFailsWhenProcessSampleCannotBeParsed()
    {
        // Arrange
        using var fixture = new MeasureFixture { InvalidSample = true };
        BoardMeasure measure = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => measure.Run(fixture.OutputPath, 1));

        // Assert
        Assert.Contains("cannot parse process sample", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for native process timeout.
    [Fact]
    public void MeasureFailsWhenNativeHostDoesNotExit()
    {
        // Arrange
        using var fixture = new MeasureFixture { TimeoutProcess = true };
        BoardMeasure measure = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => measure.Run(fixture.OutputPath, 1));

        // Assert
        Assert.Contains("timed out waiting for the native host", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test for Linux process CPU sampling.
    [Fact]
    public void MeasureUsesLinuxProcStatCpuSecondsForSampling()
    {
        // Arrange
        using var fixture = new MeasureFixture
        {
            ProcStat = "4242 (BoardPrototype) S 1 2 3 4 5 6 7 8 9 10 150 0 0 0",
        };
        BoardMeasure measure = fixture.Build();

        // Act
        var exit = measure.Run(fixture.OutputPath, startupRuns: 1);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(32, fixture.Process.Requests.Count(request => request.FileName == "cat"));
        Assert.Equal(30, fixture.Process.Requests.Count(request => request.FileName == "ps"));
        using var report = JsonDocument.Parse(File.ReadAllText(fixture.OutputPath));
        Assert.Equal(0.0, report.RootElement.GetProperty("idle").GetProperty("cpuAveragePercent").GetDouble());
        Assert.Equal(0.0, report.RootElement.GetProperty("activeRefresh").GetProperty("cpuAveragePercent").GetDouble());
    }

    // Test kind: collaboration test for one process CPU source choice per scenario.
    [Fact]
    public void MeasureProbesProcStatOncePerScenarioWhenUnavailable()
    {
        // Arrange
        using var fixture = new MeasureFixture();
        BoardMeasure measure = fixture.Build();

        // Act
        var exit = measure.Run(fixture.OutputPath, startupRuns: 1);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(2, fixture.Process.Requests.Count(request => request.FileName == "cat"));
        Assert.Equal(30, fixture.Process.Requests.Count(request => request.FileName == "ps"));
    }

    // Test kind: collaboration test for failing closed when proc stat is lost after selection.
    [Fact]
    public void MeasureAbortsWhenProcStatFailsAfterSelection()
    {
        // Arrange
        using var fixture = new MeasureFixture
        {
            ProcStat = "4242 (BoardPrototype) S 1 2 3 4 5 6 7 8 9 10 150 0 0 0",
            FailProcAfterSuccesses = 1,
        };
        BoardMeasure measure = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => measure.Run(fixture.OutputPath, 1));

        // Assert
        Assert.Contains("sample process stat failed", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ps");
        Assert.False(File.Exists(fixture.OutputPath));
    }

    // Test kind: collaboration test for ambient GC conserve-memory override rejection.
    [Theory]
    [InlineData("DOTNET_GCConserveMemory")]
    [InlineData("dotnet_gcconservememory")]
    public void MeasureRejectsAmbientGCConserveMemoryOverride(string variable)
    {
        // Arrange
        using var fixture = new MeasureFixture();
        fixture.Environment[variable] = "2";
        BoardMeasure measure = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => measure.Run(fixture.OutputPath, 1));

        // Assert
        Assert.Contains("DOTNET_GCConserveMemory", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
    }

    // Test kind: collaboration test for published runtime config validation before launch.
    [Theory]
    [InlineData("missing", "was not produced")]
    [InlineData("malformed", "is not valid JSON")]
    [InlineData("missing-setting", "ConserveMemory to 2")]
    [InlineData("wrong-setting", "ConserveMemory to 2")]
    public void MeasureRejectsInvalidPublishedRuntimeConfig(string mode, string expected)
    {
        // Arrange
        using var fixture = new MeasureFixture();
        switch (mode)
        {
            case "missing":
                fixture.WriteRuntimeConfig = false;
                break;
            case "malformed":
                fixture.RuntimeConfigContent = "{";
                break;
            case "missing-setting":
                fixture.RuntimeConfigContent = "{\"runtimeOptions\":{\"configProperties\":{}}}";
                break;
            default:
                fixture.RuntimeConfigContent =
                    "{\"runtimeOptions\":{\"configProperties\":{\"System.GC.ConserveMemory\":3}}}";
                break;
        }

        BoardMeasure measure = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => measure.Run(fixture.OutputPath, 1));

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ps" || request.FileName == "cat");
        Assert.False(File.Exists(fixture.OutputPath));
    }

    // Test kind: collaboration test for process CPU sampling fallback.
    [Fact]
    public void MeasureFallsBackToPsCpuTimeWhenProcStatIsUnavailable()
    {
        // Arrange
        using var fixture = new MeasureFixture();
        BoardMeasure measure = fixture.Build();

        // Act
        var exit = measure.Run(fixture.OutputPath, startupRuns: 1);

        // Assert
        Assert.Equal(0, exit);
        using var report = JsonDocument.Parse(File.ReadAllText(fixture.OutputPath));
        Assert.Equal(100.0, report.RootElement.GetProperty("idle").GetProperty("cpuAveragePercent").GetDouble());
        Assert.Equal(0.0, report.RootElement.GetProperty("activeRefresh").GetProperty("cpuAveragePercent").GetDouble());
    }

    // Test kind: state-based unit test for malformed process stat input.
    [Fact]
    public void MeasureFailsWhenProcessStatCannotBeParsed()
    {
        // Arrange
        using var fixture = new MeasureFixture { ProcStat = "not a stat line" };
        BoardMeasure measure = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => measure.Run(fixture.OutputPath, 1));

        // Assert
        Assert.Contains("cannot parse process stat", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for CPU time parsing.
    [Theory]
    [InlineData("00:00:01", 1.0)]
    [InlineData("01:02", 62.0)]
    [InlineData("01:02:03", 3723.0)]
    [InlineData("1-02:03:04", 93784.0)]
    public void MeasureParsesCpuTimeFormats(string value, double expected)
    {
        // Act
        var parsed = BoardMeasure.ParseCpuSeconds(value);

        // Assert
        Assert.Equal(expected, parsed, 3);
    }

    // Test kind: state-based unit test for invalid CPU time formats.
    [Theory]
    [InlineData("x-00:01")]
    [InlineData("00:xx")]
    public void MeasureRejectsInvalidCpuTimeFormats(string value)
    {
        // Act
        BoardException error = Assert.Throws<BoardException>(() => BoardMeasure.ParseCpuSeconds(value));

        // Assert
        Assert.Contains("cannot parse CPU time", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for Linux process stat CPU time parsing.
    [Theory]
    [InlineData("4242 (BoardPrototype) S 1 2 3 4 5 6 7 8 9 10 45 22 0 0", 0.67)]
    [InlineData("7 (name (with) parens) R 1 2 3 4 5 6 7 8 9 10 1 2 100 200", 0.03)]
    public void MeasureParsesProcStatCpuTime(string stat, double expected)
    {
        // Act
        var parsed = BoardMeasure.ParseProcStatCpuSeconds(stat);

        // Assert
        Assert.Equal(expected, parsed, 3);
    }

    // Test kind: state-based unit test for invalid process stat formats.
    [Theory]
    [InlineData("42 no closing paren")]
    [InlineData("42 (x)")]
    [InlineData("42 (x) S 1 2")]
    [InlineData("42 (x) S 1 2 3 4 5 6 7 8 9 10 x 22")]
    [InlineData("42 (x) S 1 2 3 4 5 6 7 8 9 10 45 y")]
    public void MeasureRejectsInvalidProcStatCpuTime(string stat)
    {
        // Act
        BoardException error = Assert.Throws<BoardException>(() => BoardMeasure.ParseProcStatCpuSeconds(stat));

        // Assert
        Assert.Contains("cannot parse process stat", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for valid published runtime config.
    [Fact]
    public void MeasureAcceptsValidRuntimeConfig()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var path = workspace.PathFor("BoardPrototype.runtimeconfig.json");
        File.WriteAllText(path, "{\"runtimeOptions\":{\"configProperties\":{\"System.GC.ConserveMemory\":2}}}");

        // Act
        Exception? error = Record.Exception(() => BoardMeasure.ValidateRuntimeConfig(path));

        // Assert
        Assert.Null(error);
    }

    // Test kind: state-based unit test for missing published runtime config file.
    [Fact]
    public void MeasureRejectsMissingRuntimeConfigFile()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var path = workspace.PathFor("missing.runtimeconfig.json");

        // Act
        BoardException error = Assert.Throws<BoardException>(() => BoardMeasure.ValidateRuntimeConfig(path));

        // Assert
        Assert.Contains("was not produced", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for malformed published runtime config file.
    [Fact]
    public void MeasureRejectsMalformedRuntimeConfigFile()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var path = workspace.PathFor("BoardPrototype.runtimeconfig.json");
        File.WriteAllText(path, "{");

        // Act
        BoardException error = Assert.Throws<BoardException>(() => BoardMeasure.ValidateRuntimeConfig(path));

        // Assert
        Assert.Contains("is not valid JSON", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for structural runtime config validation.
    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"runtimeOptions\":[]}")]
    [InlineData("{\"runtimeOptions\":{}}")]
    [InlineData("{\"runtimeOptions\":{\"configProperties\":[]}}")]
    [InlineData("{\"runtimeOptions\":{\"configProperties\":{}}}")]
    [InlineData("{\"runtimeOptions\":{\"configProperties\":{\"System.GC.ConserveMemory\":\"2\"}}}")]
    [InlineData("{\"runtimeOptions\":{\"configProperties\":{\"System.GC.ConserveMemory\":99999999999999999999}}}")]
    [InlineData("{\"runtimeOptions\":{\"configProperties\":{\"System.GC.ConserveMemory\":3}}}")]
    public void MeasureRejectsRuntimeConfigWithoutConserveMemoryTwo(string content)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var path = workspace.PathFor("BoardPrototype.runtimeconfig.json");
        File.WriteAllText(path, content);

        // Act
        BoardException error = Assert.Throws<BoardException>(() => BoardMeasure.ValidateRuntimeConfig(path));

        // Assert
        Assert.Contains(
            "runtimeOptions.configProperties.System.GC.ConserveMemory to 2",
            error.Message,
            StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for process CPU source selection.
    [Fact]
    public void MeasureSelectsProcStatCpuSourceWhenProbeSucceeds()
    {
        // Act
        ProcessCpuSource source = BoardMeasure.SelectCpuSource(true);

        // Assert
        Assert.Equal(ProcessCpuSource.ProcStat, source);
    }

    // Test kind: state-based unit test for process CPU source fallback selection.
    [Fact]
    public void MeasureSelectsPsCpuSourceWhenProbeUnavailable()
    {
        // Act
        ProcessCpuSource source = BoardMeasure.SelectCpuSource(false);

        // Assert
        Assert.Equal(ProcessCpuSource.Ps, source);
    }

    // Test kind: state-based unit test for host runtime identifiers.
    [Theory]
    [InlineData("osx-arm64")]
    [InlineData("linux-x64")]
    [InlineData("win-x64")]
    public void MeasureResolvesSupportedHostRids(string rid)
    {
        // Act
        var resolved = BoardMeasure.ResolveHostRid(rid);

        // Assert
        Assert.Equal(rid, resolved);
    }

    // Test kind: state-based unit test for unsupported host runtime identifier.
    [Fact]
    public void MeasureRejectsUnsupportedHostRid()
    {
        // Act
        BoardException error = Assert.Throws<BoardException>(() => BoardMeasure.ResolveHostRid("freebsd-x64"));

        // Assert
        Assert.Contains("unsupported host runtime identifier", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for current host RID.
    [Fact]
    public void MeasureResolvesCurrentHostRid()
    {
        // Act
        var rid = BoardMeasure.HostRid();

        // Assert
        Assert.Contains("-", rid, StringComparison.Ordinal);
    }
}
