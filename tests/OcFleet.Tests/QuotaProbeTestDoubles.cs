using OcFleet.Core;

namespace OcFleet.Tests;

internal static class QuotaProbeTestData
{
    public const string Root = "/repo";

    public static FleetConfig ConfiguredConfig() => new()
    {
        QuotaProbe = ["mock-probe"],
        ReviewModels = new ReviewModels
        {
            Primary = "primary-model",
            Secondary = "secondary-model",
            Fallback = "fallback-model",
        },
    };

    public static QuotaProbeExecution HealthyExecution() => new(
        Report(
            ("primary", new QuotaProbeModelSnapshot("ok", null, [])),
            ("secondary", new QuotaProbeModelSnapshot("ok", null, []))),
        null,
        false);

    public static QuotaProbeExecution TransientTimeoutExecution() => new(
        Report(
            ("primary", new QuotaProbeModelSnapshot("unknown", "claude_timeout", ["slow window"])),
            ("secondary", new QuotaProbeModelSnapshot("ok", null, []))),
        null,
        true);

    public static QuotaProbeExecution TimedOutExecution() =>
        new(null, "quota probe timed out", true);

    public static QuotaProbeExecution NonTransientFailureExecution() => new(
        Report(
            ("primary", new QuotaProbeModelSnapshot("unknown", "probe_auth_failed", [])),
            ("secondary", new QuotaProbeModelSnapshot("ok", null, []))),
        null,
        false);

    public static QuotaProbeExecution StatusKeyMisalignedExecution() => new(
        Report(
            ("alpha", new QuotaProbeModelSnapshot("ok", null, [])),
            ("beta", new QuotaProbeModelSnapshot("ok", null, []))),
        null,
        false);

    public static QuotaProbeExecution NoModelsExecution() =>
        new(Report(), "quota probe output has no models", false);

    public static QuotaProbeReport Report(
        params (string Key, QuotaProbeModelSnapshot Snapshot)[] models) =>
        new(
            models.ToDictionary(
                static item => item.Key,
                static item => item.Snapshot,
                StringComparer.Ordinal),
            []);
}

internal sealed class FakeQuotaConfigReader(FleetConfig config) : IQuotaConfigReader
{
    public List<string> Loads { get; } = [];

    public Action<string>? OnLoad { get; init; }

    public FleetConfig Load(string root)
    {
        Loads.Add(root);
        OnLoad?.Invoke(root);
        return config;
    }
}

internal sealed class FakeQuotaProbeSource(params QuotaProbeExecution[] executions) : IQuotaProbeSource
{
    private readonly Queue<QuotaProbeExecution> _executions = new(executions);

    public List<int> Timeouts { get; } = [];

    public List<IReadOnlyList<string>> Commands { get; } = [];

    public Action<int>? OnExecute { get; init; }

    public QuotaProbeExecution Execute(string root, IReadOnlyList<string> command, int timeoutMilliseconds)
    {
        Timeouts.Add(timeoutMilliseconds);
        Commands.Add(command);
        OnExecute?.Invoke(timeoutMilliseconds);
        return _executions.Count > 0
            ? _executions.Dequeue()
            : throw new InvalidOperationException("unexpected quota probe invocation");
    }
}

internal sealed class FakeQuotaPlanCacheReader(QuotaPlan? plan) : IQuotaPlanCacheReader
{
    public List<string> Reads { get; } = [];

    public Action<string>? OnRead { get; init; }

    public QuotaPlan? Read(string root)
    {
        Reads.Add(root);
        OnRead?.Invoke(root);
        return plan;
    }
}

internal sealed class FakeQuotaPlanCacheWriter : IQuotaPlanCacheWriter
{
    public List<QuotaPlan> Written { get; } = [];

    public void Write(string root, QuotaPlan plan) => Written.Add(plan);
}

internal sealed class FakeQuotaDiagnosticsLog : IQuotaDiagnosticsLog
{
    public List<string> Roots { get; } = [];

    public List<QuotaProbeDiagnostics> Entries { get; } = [];

    public void Record(string root, QuotaProbeDiagnostics diagnostics)
    {
        Roots.Add(root);
        Entries.Add(diagnostics);
    }
}
