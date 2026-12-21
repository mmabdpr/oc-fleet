using System.Reflection;
using System.Text.RegularExpressions;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// CQRS and boundary guardrails for quota probing. Query handlers depend only
/// on read ports, probe commands reach state and diagnostics solely through
/// owned write ports, and direct process/JSON coupling stays inside the narrow
/// probe-result adapter.
/// </summary>
public sealed partial class QuotaBoundaryGuardrailTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-quota-boundary-{Guid.NewGuid():N}");

    public QuotaBoundaryGuardrailTests() => Directory.CreateDirectory(_root);

    // Test kind: state-based unit test of the query handler's declared reads.
    [Fact]
    public void QueryHandlerDependsOnlyOnReadPortsAndTheClock()
    {
        // Arrange
        var constructor = Assert.Single(typeof(FleetQuotaQuery).GetConstructors());

        // Act
        var dependencies = constructor.GetParameters().Select(item => item.ParameterType).ToArray();

        // Assert
        Assert.Equal(
            [typeof(IClock), typeof(IQuotaConfigReader), typeof(IQuotaPlanCacheReader)],
            dependencies);
        Assert.DoesNotContain(typeof(IProcessRunner), dependencies);
        Assert.DoesNotContain(typeof(IQuotaProbeSource), dependencies);
        Assert.DoesNotContain(typeof(IQuotaPlanCacheWriter), dependencies);
        Assert.DoesNotContain(typeof(IQuotaDiagnosticsLog), dependencies);
    }

    // Test kind: state-based unit test of the probe command's declared ports.
    [Fact]
    public void ProbeCommandDeclaresTheProbeReadAndOwnedWritePorts()
    {
        // Arrange
        var constructor = Assert.Single(typeof(FleetQuotaProbeCommand).GetConstructors());

        // Act
        var dependencies = constructor.GetParameters().Select(item => item.ParameterType).ToArray();

        // Assert
        Assert.Equal(
            [
                typeof(IClock),
                typeof(IMonotonicClock),
                typeof(IQuotaConfigReader),
                typeof(IQuotaProbeSource),
                typeof(IQuotaPlanCacheReader),
                typeof(IQuotaPlanCacheWriter),
                typeof(IQuotaDiagnosticsLog),
            ],
            dependencies);
        Assert.DoesNotContain(typeof(IProcessRunner), dependencies);
    }

    // Test kind: state-based unit test of the probe budget guardrail relative
    // to the engine tool deadline and bounded process cleanup.
    [Fact]
    public void ProbeBudgetStaysWithinTheEngineToolDeadline()
    {
        // Arrange
        const int total = FleetQuotaProbeCommand.TotalProbeBudgetMilliseconds;
        const int attemptBudget = FleetQuotaProbeCommand.AttemptBudgetMilliseconds;
        const int firstAttempt = FleetQuotaProbeCommand.FirstAttemptTimeoutMilliseconds;
        var cleanup = ProcessRunner.CleanupWaitMilliseconds + ProcessRunner.DrainWaitMilliseconds;

        // Act
        var worstCaseElapsed = attemptBudget + cleanup;
        var replyHeadroom = total - worstCaseElapsed;

        // Assert
        Assert.True(firstAttempt < attemptBudget);
        Assert.True(worstCaseElapsed < total);
        Assert.True(replyHeadroom >= 1_000);
    }

    // Test kind: state-based guardrail test over production source sections.
    [Fact]
    public void ProductionQuotaSourceKeepsProcessAndJsonCouplingInsideItsAdapters()
    {
        // Arrange
        var source = Path.Combine(RepositoryRoot(), "src", "OcFleet.Core", "FleetQuota.cs");
        var sections = QuotaSections(File.ReadLines(source));

        // Act
        var violations = QuotaBoundaryViolations(sections);

        // Assert
        Assert.Contains(sections, item => item.Section == "QuotaProbeProcessSource");
        Assert.Contains(sections, item => item.Section == "FleetQuotaQuery");
        Assert.Empty(violations);
    }

    // Test kind: state-based guardrail regression test with a negative fixture.
    [Fact]
    public void QuotaBoundaryGuardRejectsQueryWritesAndDirectProcessJsonCoupling()
    {
        // Arrange
        (string Section, string Source)[] fixture =
        [
            ("FleetQuotaQuery", "cacheWriter.Write(root, plan);"),
            ("FleetQuotaProbeCommand", "var result = processes.Run(command[0], [], root, 45_000);"),
            ("QuotaPlanBuilder", "using var document = JsonDocument.Parse(text);"),
        ];

        // Act
        var violations = QuotaBoundaryViolations(fixture);

        // Assert
        Assert.Equal(
            [
                "FleetQuotaQuery:Write(",
                "FleetQuotaProbeCommand:.Run(",
                "QuotaPlanBuilder:JsonDocument",
            ],
            violations);
    }

    // Test kind: collaboration test between the probe command and its owned
    // cache-write and diagnostics-log ports.
    [Fact]
    public void ProbeCommandWritesCacheAndDiagnosticsOnlyThroughOwnedPorts()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var config = ConfiguredConfig();
        var configs = new FakeConfigReader(config);
        var probe = new FakeProbe(HealthyExecution());
        var cacheReader = new FakeCacheReader(null);
        var cacheWriter = new FakeCacheWriter();
        var diagnostics = new FakeDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            probe,
            cacheReader,
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(_root, refresh: true);

        // Assert
        Assert.Single(configs.Loads);
        Assert.Empty(cacheReader.Reads);
        Assert.Equal([30_000], probe.Timeouts);
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(1, entry.Attempts);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
    }

    // Test kind: collaboration test between the probe command and the fresh
    // cache read path; no probe, write, or log port is touched.
    [Fact]
    public void ProbeCommandReturnsFreshCacheWithoutProbeWriteOrLogEffects()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeConfigReader(ConfiguredConfig());
        var cached = new QuotaPlan
        {
            GeneratedAt = "2026-12-07T23:59:50Z",
            Reason = "cached reason",
        };
        var probe = new FakeProbe();
        var cacheReader = new FakeCacheReader(cached);
        var cacheWriter = new FakeCacheWriter();
        var diagnostics = new FakeDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            probe,
            cacheReader,
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(_root);

        // Assert
        Assert.True(plan.Cached);
        Assert.Equal("cached reason", plan.Reason);
        Assert.Single(cacheReader.Reads);
        Assert.Empty(probe.Timeouts);
        Assert.Empty(cacheWriter.Written);
        Assert.Empty(diagnostics.Entries);
    }

    // Test kind: collaboration test proving unconfigured probes have no
    // cache or diagnostics side effects.
    [Fact]
    public void UnconfiguredProbeCommandDoesNotReachAnyStateOrLogPort()
    {
        // Arrange
        var configs = new FakeConfigReader(new FleetConfig());
        var probe = new FakeProbe();
        var cacheReader = new FakeCacheReader(null);
        var cacheWriter = new FakeCacheWriter();
        var diagnostics = new FakeDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            new TestMonotonicClock(),
            configs,
            probe,
            cacheReader,
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(_root, refresh: true);

        // Assert
        Assert.False(plan.ProbeOk);
        Assert.Equal("no review models are configured; copy config/fleet.example.json to .fleet/config.json and set review_models", plan.ProbeError);
        Assert.Empty(cacheReader.Reads);
        Assert.Empty(probe.Timeouts);
        Assert.Empty(cacheWriter.Written);
        Assert.Empty(diagnostics.Entries);
    }

    // Test kind: collaboration test between the query handler and its sole
    // cache read port.
    [Fact]
    public void QueryHandlerReadsCacheThroughItsReadPortOnly()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeConfigReader(ConfiguredConfig());
        var cached = new QuotaPlan
        {
            GeneratedAt = "2026-12-08T00:00:00Z",
            Reason = "cached probe diagnostic",
        };
        var cacheReader = new FakeCacheReader(cached);
        var query = new FleetQuotaQuery(clock, configs, cacheReader);

        // Act
        var plan = query.Execute(_root);

        // Assert
        Assert.True(plan.Cached);
        Assert.Equal("cached probe diagnostic", plan.Reason);
        Assert.Single(configs.Loads);
        Assert.Equal([_root], cacheReader.Reads);
    }

    // Test kind: collaboration test between the explicit engine composition
    // port and its injected probe command.
    [Fact]
    public void ExplicitEngineQuotaPortDelegatesProbeToTheComposedCommand()
    {
        // Arrange
        var configs = new FakeConfigReader(ConfiguredConfig());
        var cacheReader = new FakeCacheReader(null);
        var cacheWriter = new FakeCacheWriter();
        var diagnostics = new FakeDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            new TestMonotonicClock(),
            configs,
            new FakeProbe(HealthyExecution()),
            cacheReader,
            cacheWriter,
            diagnostics);
        var query = new FleetQuotaQuery(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            configs,
            cacheReader);
        var port = new FleetQuotaPort(command, query);

        // Act
        var plan = port.Probe(_root, refresh: true, maxAgeSeconds: 10);

        // Assert
        Assert.True(plan.ProbeOk);
        Assert.Single(cacheWriter.Written);
        Assert.Single(diagnostics.Entries);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
    }

    // Test kind: collaboration test between the explicit engine composition
    // port and its injected cached-plan query.
    [Fact]
    public void ExplicitEngineQuotaPortDelegatesCachedReadsToTheComposedQuery()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeConfigReader(ConfiguredConfig());
        var cached = new QuotaPlan
        {
            GeneratedAt = "2026-12-08T00:00:00Z",
            Reason = "cached diagnostic",
        };
        var cacheReader = new FakeCacheReader(cached);
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            new FakeProbe(),
            cacheReader,
            new FakeCacheWriter(),
            new FakeDiagnosticsLog());
        var port = new FleetQuotaPort(
            command,
            new FleetQuotaQuery(clock, configs, cacheReader));

        // Act
        var plan = port.Cached(_root);

        // Assert
        Assert.True(plan.Cached);
        Assert.Equal("cached diagnostic", plan.Reason);
        Assert.Equal([_root], cacheReader.Reads);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static FleetConfig ConfiguredConfig() => new()
    {
        QuotaProbe = ["mock-probe"],
        ReviewModels = new ReviewModels
        {
            Primary = "primary-model",
            Secondary = "secondary-model",
            Fallback = "fallback-model",
        },
    };

    private static QuotaProbeExecution HealthyExecution() => new(
        new QuotaProbeReport(
            new Dictionary<string, QuotaProbeModelSnapshot>(StringComparer.Ordinal)
            {
                ["primary"] = new("ok", null, []),
                ["secondary"] = new("ok", null, []),
            },
            []),
        null,
        false);

    private static (string Section, string Source)[] QuotaSections(IEnumerable<string> lines)
    {
        var sections = new List<(string Section, List<string> Lines)>();
        string? current = null;
        foreach (var line in lines)
        {
            var declaration = ClassDeclaration().Match(line);
            if (declaration.Success)
            {
                current = declaration.Groups[1].Value;
                sections.Add((current, [line]));
            }
            else if (current is not null)
            {
                sections[^1].Lines.Add(line);
            }
        }

        return sections
            .Select(item => (item.Section, string.Join('\n', item.Lines)))
            .ToArray();
    }

    private static string[] QuotaBoundaryViolations(IEnumerable<(string Section, string Source)> sections)
    {
        string[] queryForbidden =
        [
            "IQuotaProbeSource",
            "IQuotaPlanCacheWriter",
            "IQuotaDiagnosticsLog",
            "IProcessRunner",
            "JsonSerializer",
            ".Run(",
            "Write(",
            "Record(",
        ];
        string[] commandForbidden = ["IProcessRunner", "JsonSerializer", ".Run("];
        string[] builderForbidden =
        [
            "IQuotaProbeSource",
            "IQuotaPlanCacheWriter",
            "IQuotaDiagnosticsLog",
            "IProcessRunner",
            "JsonSerializer",
            ".Run(",
        ];
        string[] cacheForbidden =
        [
            "IQuotaProbeSource",
            "IProcessRunner",
            "IQuotaDiagnosticsLog",
            ".Run(",
        ];
        string[] configForbidden =
        [
            "IQuotaProbeSource",
            "IProcessRunner",
            "IQuotaDiagnosticsLog",
            "JsonDocument",
            "JsonSerializer",
        ];

        var violations = new List<string>();
        foreach (var (section, source) in sections)
        {
            if (section != "QuotaProbeProcessSource" && source.Contains("JsonDocument", StringComparison.Ordinal))
            {
                violations.Add($"{section}:JsonDocument");
            }

            var tokens = section switch
            {
                "FleetQuotaQuery" => queryForbidden,
                "FleetQuotaProbeCommand" => commandForbidden,
                "QuotaPlanBuilder" => builderForbidden,
                "QuotaPlanFileCache" => cacheForbidden,
                "FleetQuotaConfigReader" => configForbidden,
                _ => [],
            };
            foreach (var token in tokens)
            {
                if (source.Contains(token, StringComparison.Ordinal))
                {
                    violations.Add($"{section}:{token}");
                }
            }
        }

        return [.. violations];
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("cannot find the repository root");
    }

    [GeneratedRegex(@"^\s*(?:public|internal)\s+(?:(?:sealed|static)\s+)*class\s+([A-Za-z0-9_]+)")]
    private static partial Regex ClassDeclaration();

    private sealed class FakeConfigReader(FleetConfig config) : IQuotaConfigReader
    {
        public List<string> Loads { get; } = [];

        public FleetConfig Load(string root)
        {
            Loads.Add(root);
            return config;
        }
    }

    private sealed class FakeProbe(params QuotaProbeExecution[] executions) : IQuotaProbeSource
    {
        private readonly Queue<QuotaProbeExecution> _executions = new(executions);

        public List<int> Timeouts { get; } = [];

        public QuotaProbeExecution Execute(string root, IReadOnlyList<string> command, int timeoutMilliseconds)
        {
            Timeouts.Add(timeoutMilliseconds);
            return _executions.Count > 0 ? _executions.Dequeue() : HealthyExecution();
        }
    }

    private sealed class FakeCacheReader(QuotaPlan? plan) : IQuotaPlanCacheReader
    {
        public List<string> Reads { get; } = [];

        public QuotaPlan? Read(string root)
        {
            Reads.Add(root);
            return plan;
        }
    }

    private sealed class FakeCacheWriter : IQuotaPlanCacheWriter
    {
        public List<QuotaPlan> Written { get; } = [];

        public void Write(string root, QuotaPlan plan) => Written.Add(plan);
    }

    private sealed class FakeDiagnosticsLog : IQuotaDiagnosticsLog
    {
        public List<QuotaProbeDiagnostics> Entries { get; } = [];

        public void Record(string root, QuotaProbeDiagnostics diagnostics) => Entries.Add(diagnostics);
    }
}
