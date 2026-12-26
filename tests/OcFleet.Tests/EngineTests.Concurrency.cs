using System.Collections.Concurrent;
using System.Text.Json;
using OcFleet.Core;
using OcFleet.Engine;

#pragma warning disable CA1707 // Test names use underscores as readable separators

namespace OcFleet.Tests;

/// <summary>
/// Collaboration tests for concurrent request service in the engine host. The
/// console, engine, and gate are fakes; slow requests are held on task
/// completion sources, never on sleeps.
/// </summary>
public sealed partial class EngineTests
{
    private static readonly TimeSpan ConcurrencyBudget = TimeSpan.FromSeconds(10);

    // Every classified query method, so a query added to the catalog is routed and checked.
    private static readonly string[] QueryMethodCatalog = [.. EngineMethods.QueryMethodNames.Order(StringComparer.Ordinal)];

    public static TheoryData<string, string> GateRouting()
    {
        var data = new TheoryData<string, string>();
        foreach (var method in QueryMethodCatalog)
        {
            data.Add(method, "query");
        }

        foreach (var method in new[] { "add", "tick", "claim", "submit", "sync_now", "not_a_method" })
        {
            data.Add(method, "command");
        }

        data.Add("restore", "exclusive");
        data.Add("import", "exclusive");
        return data;
    }

    private static TaskCompletionSource NewConcurrencySignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Records which admission entry point every request used.</summary>
    private sealed class RecordingGate : IRootGate, IDisposable
    {
        private readonly RootGate inner;

        public RecordingGate(TimeSpan wait)
        {
            inner = new RootGate(StringComparer.Ordinal, wait);
        }

        public ConcurrentQueue<(string Kind, string Method)> Entries { get; } = new();

        public TaskCompletionSource Rejected { get; } = NewConcurrencySignal();

        public Task<T> RunQueryAsync<T>(string root, string method, Action prepare, Func<T> work)
        {
            Entries.Enqueue(("query", method));
            return inner.RunQueryAsync(root, method, prepare, work);
        }

        public async Task<T> RunCommandAsync<T>(string root, string method, Func<T> work)
        {
            Entries.Enqueue(("command", method));
            try
            {
                return await inner.RunCommandAsync(root, method, work);
            }
            catch (FleetException)
            {
                Rejected.TrySetResult();
                throw;
            }
        }

        public Task<T> RunExclusiveAsync<T>(string root, string method, Func<T> work)
        {
            Entries.Enqueue(("exclusive", method));
            return inner.RunExclusiveAsync(root, method, work);
        }

        public void Dispose() => inner.Dispose();
    }

    private static RecordingGate NewRecordingGate(TimeSpan? wait = null) =>
        new(wait ?? TimeSpan.FromSeconds(30));

    [Theory]
    [MemberData(nameof(GateRouting))]
    public async Task Host_RoutesEachMethodThroughItsAdmissionEntryPoint(string method, string expected)
    {
        // Arrange
        var harness = new HostHarness();
        using RecordingGate gate = NewRecordingGate();
        harness.Gate = gate;
        harness.Console.Enqueue($"{{\"id\":\"x\",\"method\":\"{method}\"}}");

        // Act
        await harness.Run();

        // Assert
        Assert.Equal([(expected, method)], gate.Entries);
    }

    [Theory]
    [InlineData("fleet_status", "query", "status")]
    [InlineData("fleet_add", "command", "add")]
    [InlineData("fleet_restore", "exclusive", "restore")]
    [InlineData("other", "command", "tool")]
    public async Task Host_RoutesToolRequestsByTheWrappedMethod(string name, string expected, string logical)
    {
        // Arrange
        var harness = new HostHarness();
        using RecordingGate gate = NewRecordingGate();
        harness.Gate = gate;
        harness.Console.Enqueue($"{{\"id\":\"x\",\"method\":\"tool\",\"params\":{{\"name\":\"{name}\"}}}}");

        // Act
        await harness.Run();

        // Assert
        Assert.Equal([(expected, logical)], gate.Entries);
    }

    [Fact]
    public async Task Host_ServesParallelQueriesWhileASlowCommandRuns_AndAnswersEachRequestOnce()
    {
        // Arrange
        const int Queries = 8;
        var harness = new HostHarness();
        TaskCompletionSource started = NewConcurrencySignal();
        TaskCompletionSource release = NewConcurrencySignal();
        TaskCompletionSource queriesAnswered = NewConcurrencySignal();
        harness.Console.OnResponseWritten = count =>
        {
            // The warm-up reply plus every query reply, so the slow reply cannot overtake one.
            if (count == Queries + 1)
            {
                queriesAnswered.SetResult();
            }
        };
        harness.Factory.EngineFor("/cwd").Handler = (method, _) =>
        {
            if (method == "tick")
            {
                started.SetResult();
                release.Task.Wait(ConcurrencyBudget);
            }

            return new { method };
        };
        // The first read of a root prepares its board through the root lock, which the
        // slow command would hold. A plain (not opted-in) request is a barrier: it is
        // served alone and first, so the root is prepared before the slow command starts.
        harness.Console.Enqueue("{\"id\":\"warm\",\"method\":\"status\"}");
        harness.Console.Enqueue("{\"id\":\"slow\",\"method\":\"tick\",\"concurrent\":true}");
        for (var index = 0; index < Queries; index++)
        {
            harness.Console.Enqueue($"{{\"id\":\"q{index}\",\"method\":\"status\",\"concurrent\":true}}");
        }

        Task<int> run = Task.Run(() => harness.Run());

        // Act
        await started.Task.WaitAsync(ConcurrencyBudget);
        await queriesAnswered.Task.WaitAsync(ConcurrencyBudget);
        release.SetResult();
        await run.WaitAsync(ConcurrencyBudget);

        // Assert
        var ids = harness.Console.Responses().Select(item => item.GetProperty("id").GetString()).ToArray();
        Assert.Equal("slow", ids[^1]);
        Assert.Equal(
            Enumerable.Range(0, Queries).Select(index => $"q{index}").Append("warm").Order(),
            ids[..^1].Order());
    }

    [Fact]
    public async Task Host_CreatesAFreshEnginePerQueryAndPreparesTheBoardOnce()
    {
        // Arrange
        var harness = new HostHarness();
        for (var index = 0; index < 3; index++)
        {
            harness.Console.Enqueue($"{{\"id\":\"q{index}\",\"method\":\"status\",\"concurrent\":true}}");
        }

        // Act
        await harness.Run();

        // Assert
        Assert.Equal(["/cwd", "/cwd", "/cwd"], harness.Factory.QueryCreated);
        Assert.Equal(1, harness.Factory.EngineFor("/cwd").Prepared);
    }

    [Fact]
    public async Task Host_WithoutOptIn_WaitsForRequestsInFlightBeforeServingTheNext()
    {
        // Arrange
        var harness = new HostHarness();
        TaskCompletionSource started = NewConcurrencySignal();
        TaskCompletionSource release = NewConcurrencySignal();
        harness.Factory.EngineFor("/cwd").Handler = (method, _) =>
        {
            if (method == "tick")
            {
                started.SetResult();
                release.Task.Wait(ConcurrencyBudget);
            }

            return new { method };
        };
        harness.Console.Enqueue("{\"id\":\"slow\",\"method\":\"tick\",\"concurrent\":true}");
        harness.Console.Enqueue("{\"id\":\"plain\",\"method\":\"status\"}");
        Task<int> run = Task.Run(() => harness.Run());
        await started.Task.WaitAsync(ConcurrencyBudget);
        Assert.True(SpinWait.SpinUntil(() => harness.Console.ReadCount >= 2, ConcurrencyBudget));
        var callsWhileWaiting = harness.Factory.EngineFor("/cwd").Calls.Count;
        var answeredWhileWaiting = harness.Console.Responses().Length;

        // Act
        release.SetResult();
        await run.WaitAsync(ConcurrencyBudget);

        // Assert
        Assert.Equal(1, callsWhileWaiting);
        Assert.Equal(0, answeredWhileWaiting);
        Assert.Equal(
            ["slow", "plain"],
            harness.Console.Responses().Select(item => item.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task Host_AtEndOfInput_FinishesRequestsInFlightBeforeReturning()
    {
        // Arrange
        var harness = new HostHarness();
        TaskCompletionSource started = NewConcurrencySignal();
        TaskCompletionSource release = NewConcurrencySignal();
        harness.Factory.EngineFor("/cwd").Handler = (_, _) =>
        {
            started.SetResult();
            release.Task.Wait(ConcurrencyBudget);
            return new { done = true };
        };
        harness.Console.Enqueue("{\"id\":\"slow\",\"method\":\"tick\",\"concurrent\":true}");
        Task<int> run = Task.Run(() => harness.Run());
        await started.Task.WaitAsync(ConcurrencyBudget);
        Assert.True(SpinWait.SpinUntil(() => harness.Console.ReadCount >= 2, ConcurrencyBudget));
        var finishedEarly = run.IsCompleted;

        // Act
        release.SetResult();
        var code = await run.WaitAsync(ConcurrencyBudget);

        // Assert
        Assert.False(finishedEarly);
        Assert.Equal(0, code);
        Assert.Equal("slow", Assert.Single(harness.Console.Responses()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task Host_WhenACommandStaysQueuedTooLong_AnswersBusyNamingTheRunningMethod()
    {
        // Arrange
        var harness = new HostHarness();
        using RecordingGate gate = NewRecordingGate(TimeSpan.FromMilliseconds(100));
        harness.Gate = gate;
        TaskCompletionSource release = NewConcurrencySignal();
        var firstMethod = string.Empty;
        var calls = 0;
        harness.Factory.EngineFor("/cwd").Handler = (method, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstMethod = method;
                release.Task.Wait(ConcurrencyBudget);
            }

            return new { done = true };
        };
        harness.Console.Enqueue("{\"id\":\"one\",\"method\":\"tick\",\"concurrent\":true}");
        harness.Console.Enqueue("{\"id\":\"two\",\"method\":\"add\",\"concurrent\":true}");
        Task<int> run = Task.Run(() => harness.Run());

        // Act
        await gate.Rejected.Task.WaitAsync(ConcurrencyBudget);
        release.SetResult();
        await run.WaitAsync(ConcurrencyBudget);

        // Assert
        JsonElement rejected = harness.Console.Responses().Single(item => item.TryGetProperty("error", out _));
        Assert.Equal("busy", rejected.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(
            $"engine busy running {firstMethod}",
            rejected.GetProperty("error").GetProperty("message").GetString());
    }

    // Test kind: contract test. Engine clients rely on the primary code first in
    // codes, followed by alternates, matching the CLI JSON error codes for the
    // same failure (the CLI test pins the identical literal list).
    [Fact]
    public async Task Host_DispatchFleetExceptionWithAlternates_ReturnsPrimaryThenAlternateCodes()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Factory.EngineFor("/cwd").Handler = (_, _) => throw FleetException.NotInProgress("T-0001");
        harness.Console.Enqueue("{\"id\":\"r\",\"method\":\"heartbeat\"}");

        // Act
        await harness.Run();

        // Assert
        JsonElement error = harness.Console.Responses().Single().GetProperty("error");
        Assert.Equal("not_in_progress", error.GetProperty("code").GetString());
        Assert.Equal(
            ["not_in_progress", "task_not_in_progress"],
            error.GetProperty("codes").EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray());
        Assert.Equal(FleetException.NotInProgress("T-0001").Message, error.GetProperty("message").GetString());
    }

    // Test kind: contract test. A failure without alternates still carries codes
    // holding exactly the primary code.
    [Fact]
    public async Task Host_DispatchFleetExceptionWithoutAlternates_ReturnsOnlyPrimaryInCodes()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Factory.EngineFor("/cwd").Handler = (_, _) => throw new FleetException("bad input", "invalid_params");
        harness.Console.Enqueue("{\"id\":\"r\",\"method\":\"add\"}");

        // Act
        await harness.Run();

        // Assert
        JsonElement error = harness.Console.Responses().Single().GetProperty("error");
        Assert.Equal("bad input", error.GetProperty("message").GetString());
        Assert.Equal("invalid_params", error.GetProperty("code").GetString());
        Assert.Equal(
            ["invalid_params"],
            error.GetProperty("codes").EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray());
    }

    // Test kind: contract test. The log-ingest catch site shares the payload
    // builder, so alternates reach log clients too.
    [Fact]
    public async Task Host_LogIngestFleetExceptionWithAlternates_ReturnsCodes()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        logging.IngestHandler = (_, _) => throw FleetException.NotInProgress("T-0001");
        harness.Console.Enqueue("{\"id\":\"l\",\"method\":\"log_ingest\",\"params\":{}}");

        // Act
        await harness.Run();

        // Assert
        JsonElement error = harness.Console.Responses().Single().GetProperty("error");
        Assert.Equal("not_in_progress", error.GetProperty("code").GetString());
        Assert.Equal(
            ["not_in_progress", "task_not_in_progress"],
            error.GetProperty("codes").EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray());
    }

    // Test kind: contract test. Generic and invalid-request payloads keep the
    // exact { message, code } shape, so the codes field stays specific to fleet errors.
    [Fact]
    public async Task Host_NonFleetErrors_KeepMessageAndCodeOnly()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Factory.EngineFor("/cwd").Handler = (method, _) => method == "add"
            ? throw new JsonException("bad payload")
            : throw new InvalidOperationException("kaput");
        harness.Console.Enqueue("{\"id\":\"a\",\"method\":\"add\"}");
        harness.Console.Enqueue("{\"id\":\"b\",\"method\":\"tick\"}");

        // Act
        await harness.Run();

        // Assert
        var shapes = harness.Console.Responses()
            .Select(item => item.GetProperty("error").EnumerateObject().Select(property => property.Name).ToArray())
            .ToArray();
        Assert.Equal(2, shapes.Length);
        Assert.All(shapes, names => Assert.Equal(["message", "code"], names));
    }

    [Fact]
    public async Task Host_WhenLoggingFailsWhileRejectingARequest_StillAnswersWithAnError()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        logging.Events.BareOperationFailure = new InvalidOperationException("log sink broke");
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"bad\"}");

        // Act
        await harness.Run();

        // Assert
        JsonElement response = Assert.Single(harness.Console.Responses());
        Assert.Equal("bad", response.GetProperty("id").GetString());
        Assert.Equal("engine_error", response.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("log sink broke", response.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task ResponseWriter_WithConcurrentWriters_WritesWholeLines()
    {
        // Arrange
        await using var output = new MemoryStream();
        using var writer = new ResponseWriter(output);
        var payload = new string('x', 5000);

        // Act
        await Task.WhenAll(Enumerable.Range(0, 20).Select(index =>
            Task.Run(() => writer.WriteAsync(new { id = $"w{index}", payload }))));

        // Assert
        var lines = System.Text.Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
            Enumerable.Range(0, 20).Select(index => $"w{index}").Order(),
            lines.Select(line => JsonElement.Parse(line).GetProperty("id").GetString()!).Order());
    }
}
