using System.ComponentModel;
using System.Text;
using System.Text.Json;
using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Engine;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Engine tests are split by kind:
/// - state-based unit/microtests exercise the stdin/stdout request loop and
///   command dispatch against in-memory fakes of the narrow ports;
/// - collaboration tests assert the arguments each command hands to its ports;
/// - contract tests cover the thin real adapters at the process boundary
///   (console, environment, git/filesystem, SQLite-backed board, sync, loop).
/// </summary>
public sealed partial class EngineTests
{
    private static readonly object ConsoleGate = new();

    /// <summary>
    /// Test composition helper: wires the read query handler the same way the
    /// engine composition root does so adapter tests construct the real graph.
    /// </summary>
    private static FleetBoardAdapter BoardAdapter(FleetBoard board) =>
        new(
            board,
            new BoardQueryHandler(new FleetBoardReadAdapter(board)),
            new BoardCommandHandler(new FleetBoardWriteAdapter(board)),
            new DeliveryCommandHandler(board),
            new DeliveryQueryHandler(new FleetDeliveries(board.Root, TestClocks.Real(), TestFiles.FileSystem)),
            new BoardTaskCommandHandler(new FleetBoardTaskCommandAdapter(board)),
            new BoardDetailQueryHandler(new FleetBoardDetailReadAdapter(board)));

    // ------------------------------------------------------------------
    // Engine host: argument parsing and the request/response loop
    // ------------------------------------------------------------------

    [Fact]
    public async Task HostNoInputUsesCurrentDirectoryAndReturnsZero()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Environment.CurrentDirectory = "/cwd";

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(["/cwd"], harness.Paths.Resolved);
        Assert.Equal(1, harness.Console.OpenCount);
        Assert.Empty(harness.Factory.Created);
        Assert.Empty(harness.Console.OutputText);
    }

    [Fact]
    public async Task HostParsesRootSeparateArgument()
    {
        // Arrange
        var harness = new HostHarness();

        // Act
        var code = await harness.Run("--root", "/a", "ignored");

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(["/a"], harness.Paths.Resolved);
    }

    [Fact]
    public async Task HostParsesRootEqualsArgument()
    {
        // Arrange
        var harness = new HostHarness();

        // Act
        var code = await harness.Run("--root=/b");

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(["/b"], harness.Paths.Resolved);
    }

    [Fact]
    public async Task HostRootFlagWithoutValueFallsBackToCurrentDirectory()
    {
        // Arrange
        var harness = new HostHarness();

        // Act
        var code = await harness.Run("--root");

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(["/cwd"], harness.Paths.Resolved);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public async Task HostHelpFlagsWriteUsageToError(string flag)
    {
        // Arrange
        var harness = new HostHarness();

        // Act
        var code = await harness.Run(flag);

        // Assert
        Assert.Equal(0, code);
        Assert.Equal("oc-fleet-engine [--root PATH]", harness.Console.Errors.Single());
        Assert.Empty(harness.Paths.Resolved);
        Assert.Equal(0, harness.Console.OpenCount);
    }

    // Test kind: collaboration test.
    [Fact]
    public void HostDisposeWithInjectedGateLeavesGateCallerOwned()
    {
        // Arrange
        var harness = new HostHarness();
        using TrackingGate gate = new();
        var host = new EngineHost(
            harness.Console,
            harness.Environment,
            harness.Paths,
            harness.Factory,
            harness.Logging,
            gate);

        // Act
        host.Dispose();

        // Assert
        Assert.False(gate.Disposed);
    }

    // Test kind: collaboration test.
    [Fact]
    public void HostDisposeWithOwnedGateDisposesGate()
    {
        // Arrange
        var harness = new HostHarness();
        using TrackingGate gate = new();
        var host = new EngineHost(
            harness.Console,
            harness.Environment,
            harness.Paths,
            harness.Factory,
            harness.Logging,
            gate,
            ownedGate: gate);

        // Act
        host.Dispose();

        // Assert
        Assert.True(gate.Disposed);
    }

    // Test kind: collaboration test. A startup failure before the output is
    // opened still stops the injected logging facade exactly once.
    [Fact]
    public async Task HostRequestLoopFailureBeforeOutputOpenedStopsLogging()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Paths.Resolver = _ => throw new InvalidOperationException("bad root");

        // Act
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Run("--root", "/bad"));

        // Assert
        Assert.Equal("bad root", error.Message);
        Assert.Equal(0, harness.Console.OpenCount);
        (int Protocol, TimeSpan Uptime) stop = Assert.Single(logging.Stops);
        Assert.Equal(12, stop.Protocol);
    }

    [Fact]
    public async Task HostRoutesEachRequestToItsRootEngineAndCachesPerRoot()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Console.Enqueue("{\"id\":\"a\",\"method\":\"ping\"}");
        harness.Console.Enqueue("   ");
        harness.Console.Enqueue("{\"id\":\"b\",\"method\":\"ping\",\"params\":{\"root\":\"/one\"}}");
        harness.Console.Enqueue("{\"id\":\"c\",\"method\":\"ping\",\"root\":\"/two\"}");
        harness.Console.Enqueue("{\"id\":\"d\",\"method\":\"ping\",\"params\":{\"root\":\"/one\"}}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(["/cwd", "/one", "/two"], harness.Factory.Created);
        JsonElement[] responses = harness.Console.Responses();
        Assert.Equal(4, responses.Length);
        Assert.Equal(["a", "b", "c", "d"], responses.Select(item => item.GetProperty("id").GetString()));
        Assert.All(responses, item => Assert.True(item.GetProperty("result").GetProperty("ok").GetBoolean()));
        Assert.Equal(["/cwd", "/one", "/two"], harness.Factory.Engines.Select(item => item.Root));
    }

    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(30);

    private sealed class GatedHost
    {
        private int _calls;

        public GatedHost()
        {
            Harness.Console.Enqueue("{\"id\":\"first\",\"method\":\"ping\"}");
            Harness.Console.Enqueue("{\"id\":\"second\",\"method\":\"ping\"}");
            Engine.Handler = (_, _) =>
            {
                var call = Interlocked.Increment(ref _calls);
                ReadsAtCall.Enqueue(Harness.Console.ReadCount);
                if (call == 1)
                {
                    Entered.Set();
                    if (!Gate.Wait(GateTimeout))
                    {
                        throw new TimeoutException("gate was never released");
                    }
                }

                return new { ok = true, call };
            };
        }

        public HostHarness Harness { get; } = new();

        public FakeEngine Engine => Harness.Factory.EngineFor("/cwd");

        public ManualResetEventSlim Entered { get; } = new(false);

        public ManualResetEventSlim Gate { get; } = new(false);

        public System.Collections.Concurrent.ConcurrentQueue<int> ReadsAtCall { get; } = new();

        public Task<int> Start()
        {
            Task<int> run = Task.Run(() => Harness.Run());
            Assert.True(Entered.Wait(GateTimeout), "engine never received the first request");
            return run;
        }
    }

    [Fact]
    public async Task HostWhileFirstRequestIsInFlightDoesNotReadOrServeASecondRequest()
    {
        // Arrange
        var host = new GatedHost();
        Task<int>? run = null;
        try
        {
            // Act
            run = host.Start();

            // Assert
            Assert.Equal(1, host.Harness.Console.ReadCount);
            Assert.Single(host.Engine.Calls);
            Assert.Equal(0, host.Harness.Console.Output.Length);
        }
        finally
        {
            host.Gate.Set();
            if (run is not null)
            {
                await run.WaitAsync(GateTimeout);
            }
        }
    }

    [Fact]
    public async Task HostAfterFirstRequestReturnsWritesItsResponseBeforeReadingTheSecond()
    {
        // Arrange
        var host = new GatedHost();
        Task<int>? run = null;
        var code = -1;
        try
        {
            run = host.Start();

            // Act
            host.Gate.Set();
            code = await run.WaitAsync(GateTimeout);
        }
        finally
        {
            host.Gate.Set();
        }

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(
            ["first", "second"],
            host.Harness.Console.Responses().Select(item => item.GetProperty("id").GetString()));
        Assert.Equal([1, 2], host.ReadsAtCall);
        Assert.Equal(0, host.Harness.Console.OutputLengthsAtRead[0]);
        Assert.True(host.Harness.Console.OutputLengthsAtRead[1] > 0);
    }

    [Fact]
    public async Task HostRoutesStatusAndBoardTasksToTheirOwnRootEngines()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Console.Enqueue("{\"id\":\"s\",\"method\":\"status\",\"params\":{\"root\":\"/one\"}}");
        harness.Console.Enqueue("{\"id\":\"b\",\"method\":\"board_tasks\",\"params\":{\"root\":\"/two\"}}");
        harness.Factory.EngineFor("/one").Handler = (_, _) => new { root = "/one", backlog = 1 };
        harness.Factory.EngineFor("/two").Handler = (_, _) => new[] { new { title = "beta-only task" } };

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(["/one", "/two"], harness.Factory.Created);
        JsonElement[] responses = harness.Console.Responses();
        Assert.Equal("/one", responses[0].GetProperty("result").GetProperty("root").GetString());
        Assert.Equal(1, responses[0].GetProperty("result").GetProperty("backlog").GetInt32());
        Assert.Equal(
            "beta-only task",
            responses[1].GetProperty("result")[0].GetProperty("title").GetString());
        Assert.Equal("status", harness.Factory.EngineFor("/one").Calls.Single().Method);
        Assert.Equal("board_tasks", harness.Factory.EngineFor("/two").Calls.Single().Method);
    }

    [Fact]
    public async Task HostParamsRootWinsAndWhitespaceOrNonStringRootsFallBack()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Console.Enqueue("{\"method\":\"ping\",\"root\":\"/top\",\"params\":{\"root\":\"/params\"}}");
        harness.Console.Enqueue("{\"method\":\"ping\",\"params\":{\"root\":\"  \"}}");
        harness.Console.Enqueue("{\"method\":\"ping\",\"root\":\" /top \",\"params\":{\"root\":7}}");
        harness.Console.Enqueue("{\"method\":\"ping\",\"params\":5}");
        harness.Console.Enqueue("{\"method\":\"ping\",\"root\":\"  \"}");
        harness.Console.Enqueue("{\"method\":\"ping\",\"params\":5,\"root\":\"/request\"}");

        // Act
        var code = await harness.Run("--root", "/default");

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(["/params", "/default", "/top", "/request"], harness.Factory.Created);
    }

    [Fact]
    public async Task HostReadsStringIdsOnly()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Console.Enqueue("{\"id\":\"named\",\"method\":\"ping\"}");
        harness.Console.Enqueue("{\"id\":7,\"method\":\"ping\"}");
        harness.Console.Enqueue("{\"method\":\"ping\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        JsonElement[] responses = harness.Console.Responses();
        Assert.Equal("named", responses[0].GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, responses[1].GetProperty("id").ValueKind);
        Assert.Equal(JsonValueKind.Null, responses[2].GetProperty("id").ValueKind);
    }

    [Fact]
    public async Task HostInvalidJsonThrowsInvalidRequest()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Console.Enqueue("not json");

        // Act
        Exception exception = await Record.ExceptionAsync(() => harness.Run());

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("request must be a JSON object", fleetException.Message);
        Assert.Equal("invalid_request", fleetException.Code);
        Assert.Empty(harness.Console.Responses());
    }

    [Theory]
    [InlineData("{\"id\":\"x\"}")]
    [InlineData("{\"id\":\"x\",\"method\":7}")]
    public async Task HostMissingOrNonStringMethodReturnsInvalidRequest(string line)
    {
        // Arrange
        var harness = new HostHarness();
        harness.Console.Enqueue(line);

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        JsonElement error = harness.Console.Responses().Single().GetProperty("error");
        Assert.Equal("missing method", error.GetProperty("message").GetString());
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task HostFleetExceptionReturnsStructuredError()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"ping\"}");
        harness.Factory.EngineFor("/cwd").Handler = (_, _) =>
            throw new FleetException("broken", "broken_code");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        JsonElement error = harness.Console.Responses().Single().GetProperty("error");
        Assert.Equal("broken", error.GetProperty("message").GetString());
        Assert.Equal("broken_code", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task HostJsonExceptionReturnsInvalidRequest()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"ping\"}");
        harness.Factory.EngineFor("/cwd").Handler = (_, _) => throw new JsonException("bad payload");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        JsonElement error = harness.Console.Responses().Single().GetProperty("error");
        Assert.Equal("invalid request: bad payload", error.GetProperty("message").GetString());
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task HostUnexpectedExceptionReturnsEngineError()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"ping\"}");
        harness.Factory.EngineFor("/cwd").Handler = (_, _) => throw new InvalidOperationException("kaput");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        JsonElement error = harness.Console.Responses().Single().GetProperty("error");
        Assert.Equal("kaput", error.GetProperty("message").GetString());
        Assert.Equal("engine_error", error.GetProperty("code").GetString());
    }

    // Test kind: collaboration test. The host drives the injected logging
    // facade through exactly one start and one stop per request loop.
    [Fact]
    public async Task HostStartAndStopReportLifecycle()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        Assert.Equal([12], logging.StartProtocols);
        (int Protocol, TimeSpan Uptime) stop = Assert.Single(logging.Stops);
        Assert.Equal(12, stop.Protocol);
        Assert.True(stop.Uptime >= TimeSpan.Zero);
        Assert.Equal(
            ["pipeline.start", "host.start", "host.stop", "pipeline.stop"],
            logging.Events.Events.Select(call => call.Event).ToArray());
    }

    // Test kind: collaboration test. A scalar command request is observed as
    // one command dispatch plus one user action, never as a query.
    [Fact]
    public async Task HostCommandRequestReportsCommandDispatchAndUserAction()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"add\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        EngineLogCall dispatch = Assert.Single(logging.Events.Events, call => call.Event == "command");
        Assert.Equal("add", dispatch.Method);
        Assert.Equal(LogOutcome.Ok, dispatch.Outcome);
        EngineLogCall action = Assert.Single(logging.Events.Events, call => call.Event == "user");
        Assert.Equal("add", action.Method);
        Assert.Equal(LogOutcome.Ok, action.Outcome);
        Assert.Same(dispatch.Operation, action.Operation);
        Assert.DoesNotContain(logging.Events.Events, call => call.Event == "query");
    }

    // Test kind: collaboration test. A read-only request is observed as one
    // query dispatch and never as a command or user action.
    [Fact]
    public async Task HostQueryRequestReportsOnlyQueryDispatch()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"list\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        EngineLogCall dispatch = Assert.Single(logging.Events.Events, call => call.Event == "query");
        Assert.Equal("list", dispatch.Method);
        Assert.Equal(LogOutcome.Ok, dispatch.Outcome);
        Assert.DoesNotContain(logging.Events.Events, call => call.Event is "command" or "user");
    }

    // Test kind: collaboration test. A domain failure is a command error and a
    // failed user action, not a request-shape rejection.
    [Fact]
    public async Task HostFailedCommandReportsErrorAndUserActionWithoutRejection()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"add\"}");
        harness.Factory.EngineFor("/cwd").Handler = (_, _) =>
            throw new FleetException("broken", "invalid_task");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        EngineLogCall dispatch = Assert.Single(logging.Events.Events, call => call.Event == "command");
        Assert.Equal(LogOutcome.Error, dispatch.Outcome);
        Assert.Equal("invalid_task", dispatch.Detail);
        EngineLogCall action = Assert.Single(logging.Events.Events, call => call.Event == "user");
        Assert.Equal(LogOutcome.Error, action.Outcome);
        Assert.DoesNotContain(logging.Events.Events, call => call.Event == "rejected");
    }

    // Test kind: collaboration test. An invalid query parameter is a
    // request-shape rejection in addition to the error dispatch.
    [Fact]
    public async Task HostFailedQueryReportsQueryDispatchAndRejection()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"list\"}");
        harness.Factory.EngineFor("/cwd").Handler = (_, _) =>
            throw new FleetException("broken", "invalid_params");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        EngineLogCall dispatch = Assert.Single(logging.Events.Events, call => call.Event == "query");
        Assert.Equal(LogOutcome.Error, dispatch.Outcome);
        Assert.Equal("invalid_params", dispatch.Detail);
        Assert.DoesNotContain(logging.Events.Events, call => call.Event == "user");
        EngineLogCall rejected = Assert.Single(logging.Events.Events, call => call.Event == "rejected");
        Assert.Equal("invalid_params", rejected.Detail);
    }

    // Test kind: collaboration test. Invalid JSON is rejected before a request
    // is parsed, and shutdown still runs its stop sequence.
    [Fact]
    public async Task HostInvalidJsonReportsRejectionBeforeThrowing()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("not json");

        // Act
        Exception exception = await Record.ExceptionAsync(() => harness.Run());

        // Assert
        Assert.IsType<FleetException>(exception);
        EngineLogCall rejected = Assert.Single(logging.Events.Events, call => call.Event == "rejected");
        Assert.Null(rejected.Method);
        Assert.Equal("invalid_request", rejected.Detail);
        Assert.Single(logging.Stops);
    }

    // Test kind: collaboration test. A missing method is rejected without any
    // dispatch, command, or user-action event.
    [Fact]
    public async Task HostMissingMethodReportsRejectionWithoutADispatch()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"x\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        EngineLogCall rejected = Assert.Single(logging.Events.Events, call => call.Event == "rejected");
        Assert.Null(rejected.Method);
        Assert.Equal("invalid_request", rejected.Detail);
        Assert.DoesNotContain(
            logging.Events.Events,
            call => call.Event is "command" or "query" or "user");
    }

    // Test kind: collaboration test. An unexpected failure is an internal
    // dispatch error, not a request-shape rejection.
    [Fact]
    public async Task HostUnexpectedExceptionReportsInternalError()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"ping\"}");
        harness.Factory.EngineFor("/cwd").Handler = (_, _) =>
            throw new InvalidOperationException("kaput");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        EngineLogCall dispatch = Assert.Single(logging.Events.Events, call => call.Event == "query");
        Assert.Equal("internal_error", dispatch.Detail);
        Assert.DoesNotContain(logging.Events.Events, call => call.Event == "rejected");
    }

    // Test kind: collaboration test. A JSON payload failure raised while
    // dispatching is a request-shape rejection.
    [Fact]
    public async Task HostJsonExceptionFromDispatchReportsInvalidRequest()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"add\"}");
        harness.Factory.EngineFor("/cwd").Handler = (_, _) => throw new JsonException("bad payload");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        EngineLogCall dispatch = Assert.Single(logging.Events.Events, call => call.Event == "command");
        Assert.Equal("invalid_request", dispatch.Detail);
        EngineLogCall rejected = Assert.Single(logging.Events.Events, call => call.Event == "rejected");
        Assert.Equal("invalid_request", rejected.Detail);
    }

    // Test kind: collaboration test. A root-resolution failure raised while
    // shaping the request still records its rejection and response with a
    // fresh operation context.
    [Fact]
    public async Task HostPathResolutionJsonExceptionReportsInvalidRequestWithFreshOperation()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Paths.Resolver = root =>
            root == "/bad" ? throw new JsonException("bad root") : root;
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"ping\",\"root\":\"/bad\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        JsonElement error = harness.Console.Responses().Single().GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        EngineLogCall dispatch = Assert.Single(logging.Events.Events, call => call.Event == "query");
        Assert.Equal("invalid_request", dispatch.Detail);
        Assert.Single(logging.Events.Events, call => call.Event == "rejected");
    }

    // Test kind: collaboration test. An unexpected root-resolution failure is
    // contained as an internal error with a fresh operation context.
    [Fact]
    public async Task HostPathResolutionFailureReportsInternalErrorWithFreshOperation()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Paths.Resolver = root =>
            root == "/bad" ? throw new InvalidOperationException("bad root") : root;
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"ping\",\"root\":\"/bad\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        JsonElement error = harness.Console.Responses().Single().GetProperty("error");
        Assert.Equal("engine_error", error.GetProperty("code").GetString());
        EngineLogCall dispatch = Assert.Single(logging.Events.Events, call => call.Event == "query");
        Assert.Equal("internal_error", dispatch.Detail);
        Assert.DoesNotContain(logging.Events.Events, call => call.Event == "rejected");
    }

    // Test kind: collaboration test. The generic tool wrapper is labeled by
    // its wrapped fleet_* command, so a tool-wrapped mutation still produces a
    // command dispatch and a user action under the inner method token.
    [Fact]
    public async Task HostToolWrappedCommandReportsInnerCommandAndUserAction()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue(
            "{\"id\":\"x\",\"method\":\"tool\",\"params\":{\"name\":\"fleet_add\","
            + "\"input\":{\"title\":\"New\"}}}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        EngineLogCall dispatch = Assert.Single(logging.Events.Events, call => call.Event == "command");
        Assert.Equal("add", dispatch.Method);
        Assert.Equal(LogOutcome.Ok, dispatch.Outcome);
        EngineLogCall action = Assert.Single(logging.Events.Events, call => call.Event == "user");
        Assert.Equal("add", action.Method);
        Assert.Same(dispatch.Operation, action.Operation);
        Assert.DoesNotContain(logging.Events.Events, call => call.Event == "query");
        Assert.Equal("tool", harness.Factory.EngineFor("/cwd").Calls.Single().Method);
    }

    // Test kind: collaboration test. A tool-wrapped read is labeled by its
    // wrapped fleet_* query and never emits a command or user action.
    [Fact]
    public async Task HostToolWrappedQueryReportsInnerQueryDispatch()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue(
            "{\"id\":\"x\",\"method\":\"tool\",\"params\":{\"name\":\"fleet_list\"}}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        EngineLogCall dispatch = Assert.Single(logging.Events.Events, call => call.Event == "query");
        Assert.Equal("list", dispatch.Method);
        Assert.DoesNotContain(logging.Events.Events, call => call.Event is "command" or "user");
    }

    // Test kind: collaboration test. An escaped unpaired surrogate in the
    // wrapped tool name fails during classification; the error path still
    // labels the dispatch with the fallback wrapper method and returns a
    // single engine error response.
    [Fact]
    public async Task HostToolNameWithEscapedUnpairedSurrogateReportsToolDispatchAndEngineError()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue(
            "{\"id\":\"x\",\"method\":\"tool\",\"params\":{\"name\":\"\\ud800\"}}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        JsonElement error = harness.Console.Responses().Single().GetProperty("error");
        Assert.Equal("engine_error", error.GetProperty("code").GetString());
        EngineLogCall dispatch = Assert.Single(logging.Events.Events, call => call.Event == "command");
        Assert.Equal("tool", dispatch.Method);
        Assert.Equal("internal_error", dispatch.Detail);
    }

    // Test kind: collaboration test. When the persistent store is unavailable,
    // the host reports the closed fallback reason to stderr so logging cannot
    // be silently disabled.
    [Theory]
    [InlineData("store_busy")]
    [InlineData("store_unavailable")]
    public async Task HostFallbackReasonWritesAClosedNoticeToStdErr(string reason)
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging { FallbackReason = reason };
        harness.Logging = logging;

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(
            [$"oc-fleet-engine: structured logging disabled ({reason})"],
            harness.Console.Errors);
    }

    // Test kind: collaboration test. A failed startup probe is announced on
    // stderr so non-persisting logging is never silent.
    [Fact]
    public async Task HostStartupProbeFailureWritesALoudNoticeToStdErr()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Logging = new RecordingEngineLogging { StartupProbeFailure = "absent from the store" };

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(
            ["oc-fleet-engine: logging not writing (absent from the store)"],
            harness.Console.Errors);
    }

    // Test kind: collaboration test. A long-running request loop reports new
    // drop totals after every completed request, not only at shutdown.
    [Fact]
    public async Task HostReportsDropsAfterEachRequest()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"ping\"}");
        harness.Console.Enqueue("{\"id\":\"y\",\"method\":\"ping\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(2, logging.DropReports);
    }

    // Test kind: collaboration test. The write-only log_ingest command is
    // acknowledged with counters before dispatch classification and emits no
    // command, user-action, or rejection events.
    [Fact]
    public async Task HostLogIngestReturnsCountersWithoutDispatchNoise()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue(
            "{\"id\":\"l\",\"method\":\"log_ingest\",\"params\":"
            + "{\"root\":\"/params\",\"origin\":\"plugin\",\"records\":[]}}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        JsonElement response = harness.Console.Responses().Single();
        Assert.Equal("l", response.GetProperty("id").GetString());
        JsonElement result = response.GetProperty("result");
        Assert.Equal(1, result.GetProperty("accepted").GetInt32());
        Assert.Equal(0, result.GetProperty("filtered").GetInt32());
        Assert.Equal(0, result.GetProperty("dropped").GetInt32());
        Assert.True(result.GetProperty("stored").GetBoolean());
        Assert.Equal("debug", result.GetProperty("min_level").GetString());
        (JsonElement Parameters, string WorkspaceRoot, EngineLogIngressResult Result) ingest = Assert.Single(logging.Ingests);
        Assert.Equal("/params", ingest.WorkspaceRoot);
        Assert.Equal("plugin", ingest.Parameters.GetProperty("origin").GetString());
        Assert.Empty(harness.Factory.Created);
        Assert.Equal(
            ["pipeline.start", "host.start", "host.stop", "pipeline.stop"],
            logging.Events.Events.Select(call => call.Event).ToArray());
    }

    // Test kind: state-based unit test. A log_ingest request without params
    // still reaches the ingress with an undefined parameter element and the
    // resolved default root.
    [Fact]
    public async Task HostLogIngestMissingParamsUsesUndefinedElementAndDefaultRoot()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        logging.IngestHandler = (_, _) => new EngineLogIngressResult(0, 2, 3, false, "fatal");
        harness.Console.Enqueue("{\"id\":\"l\",\"method\":\"log_ingest\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        JsonElement result = harness.Console.Responses().Single().GetProperty("result");
        Assert.Equal(0, result.GetProperty("accepted").GetInt32());
        Assert.Equal(2, result.GetProperty("filtered").GetInt32());
        Assert.Equal(3, result.GetProperty("dropped").GetInt32());
        Assert.False(result.GetProperty("stored").GetBoolean());
        Assert.Equal("fatal", result.GetProperty("min_level").GetString());
        (JsonElement Parameters, string WorkspaceRoot, EngineLogIngressResult Result) ingest = Assert.Single(logging.Ingests);
        Assert.Equal(JsonValueKind.Undefined, ingest.Parameters.ValueKind);
        Assert.Equal("/cwd", ingest.WorkspaceRoot);
        Assert.Equal(
            ["pipeline.start", "host.start", "host.stop", "pipeline.stop"],
            logging.Events.Events.Select(call => call.Event).ToArray());
    }

    // Test kind: collaboration test. A successful request logs received,
    // started, finished in order under one operation.
    [Fact]
    public async Task HostOkRequestLogsLifecycleInOrder()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"add\"}");

        // Act
        await harness.Run();

        // Assert
        Assert.Equal(
            ["received:r1:add", "started:r1:add::", "finished:r1:add:wait:Ok:"],
            logging.Events.Lifecycle);
        Assert.Single(logging.Events.LifecycleOperations.Distinct());
    }

    // Test kind: collaboration test. A domain failure still finishes once.
    [Fact]
    public async Task HostFleetExceptionLogsOneErrorFinish()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"add\"}");
        harness.Factory.EngineFor("/cwd").Handler = (_, _) =>
            throw new FleetException("broken", "invalid_task");

        // Act
        await harness.Run();

        // Assert
        Assert.Equal(
            ["received:r1:add", "started:r1:add::", "finished:r1:add:wait:Error:invalid_task"],
            logging.Events.Lifecycle);
    }

    // Test kind: collaboration test. A JSON failure during dispatch finishes once.
    [Fact]
    public async Task HostJsonExceptionLogsOneErrorFinish()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"add\"}");
        harness.Factory.EngineFor("/cwd").Handler = (_, _) => throw new JsonException("bad payload");

        // Act
        await harness.Run();

        // Assert
        Assert.Equal(
            ["received:r1:add", "started:r1:add::", "finished:r1:add:wait:Error:invalid_request"],
            logging.Events.Lifecycle);
    }

    // Test kind: collaboration test. A request rejected before it starts still
    // reports received then finished, with no started event or method.
    [Fact]
    public async Task HostMissingMethodLogsReceivedAndFinishedWithoutStart()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"x\"}");

        // Act
        await harness.Run();

        // Assert
        Assert.Equal(
            ["received:r1:", "finished:r1::none:Error:invalid_request"],
            logging.Events.Lifecycle);
    }

    // Test kind: collaboration test. Log ingest is excluded from the lifecycle.
    [Fact]
    public async Task HostLogIngestIsExcludedFromTheLifecycle()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"l\",\"method\":\"log_ingest\",\"params\":{}}");

        // Act
        await harness.Run();

        // Assert
        Assert.Empty(logging.Events.Lifecycle);
    }

    // Test kind: collaboration test. A second request gets a new id.
    [Fact]
    public async Task HostTwoRequestsGetDistinctRequestIds()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"a\",\"method\":\"add\"}");
        harness.Console.Enqueue("{\"id\":\"b\",\"method\":\"add\"}");

        // Act
        await harness.Run();

        // Assert
        Assert.Equal(
            ["r1", "r2"],
            logging.Events.Lifecycle.Where(e => e.StartsWith("finished", StringComparison.Ordinal))
                .Select(e => e.Split(':')[1])
                .ToArray());
    }

    // Test kind: collaboration test. A rejected log_ingest batch surfaces its
    // structured error without dispatch, user-action, or rejection records.
    [Fact]
    public async Task HostLogIngestFleetExceptionReturnsErrorWithoutNoise()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        logging.IngestHandler = (_, _) => throw new FleetException("bad batch", "invalid_params");
        harness.Console.Enqueue("{\"id\":\"l\",\"method\":\"log_ingest\",\"params\":{}}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        JsonElement error = harness.Console.Responses().Single().GetProperty("error");
        Assert.Equal("bad batch", error.GetProperty("message").GetString());
        Assert.Equal("invalid_params", error.GetProperty("code").GetString());
        Assert.Empty(logging.Ingests);
        Assert.Equal(
            ["pipeline.start", "host.start", "host.stop", "pipeline.stop"],
            logging.Events.Events.Select(call => call.Event).ToArray());
    }

    // Test kind: collaboration test. An unexpected ingress failure surfaces
    // as an engine error without logging self-noise.
    [Fact]
    public async Task HostLogIngestUnexpectedExceptionReturnsEngineErrorWithoutNoise()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        logging.IngestHandler = (_, _) => throw new InvalidOperationException("kaput");
        harness.Console.Enqueue("{\"id\":\"l\",\"method\":\"log_ingest\",\"params\":{}}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        JsonElement error = harness.Console.Responses().Single().GetProperty("error");
        Assert.Equal("kaput", error.GetProperty("message").GetString());
        Assert.Equal("engine_error", error.GetProperty("code").GetString());
        Assert.Empty(logging.Ingests);
        Assert.Equal(
            ["pipeline.start", "host.start", "host.stop", "pipeline.stop"],
            logging.Events.Events.Select(call => call.Event).ToArray());
    }

    // Test kind: collaboration test. Each request gets its own correlation
    // context, shared by every event the host records for that request.
    [Fact]
    public async Task HostRequestsUseIndependentCorrelations()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"ping\"}");
        harness.Console.Enqueue("{\"id\":\"y\",\"method\":\"ping\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(2, logging.Events.Operations.Count);
        Assert.NotEqual(
            logging.Events.Operations[0].CorrelationId,
            logging.Events.Operations[1].CorrelationId);
        EngineLogCall[] queries = logging.Events.Events.Where(call => call.Event == "query").ToArray();
        Assert.Same(logging.Events.Operations[0], queries[0].Operation);
        Assert.Same(logging.Events.Operations[1], queries[1].Operation);
    }

    // Test kind: collaboration test. The host forwards the validated request
    // context to one operation shared by every event for that request.
    [Fact]
    public async Task HostRequestContextPropagatesCorrelationAndRawIdentifiers()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        const string correlation = "0123456789abcdef0123456789abcdef";
        harness.Console.Enqueue(
            "{\"id\":\"x\",\"correlation_id\":\"" + correlation
            + "\",\"method\":\"show\",\"params\":{\"root\":\"/workspace\","
            + "\"id\":\"task-raw\",\"session\":\"session-raw\"}}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        (string? CorrelationId, string? Workspace, string? TaskId, string? SessionId) request = Assert.Single(logging.Events.OperationRequests);
        Assert.Equal((correlation, "/workspace", "task-raw", "session-raw"), request);
        OperationContext operation = Assert.Single(logging.Events.Operations);
        Assert.Equal(correlation, operation.CorrelationId);
        EngineLogCall dispatch = Assert.Single(logging.Events.Events, call => call.Event == "query");
        Assert.Same(operation, dispatch.Operation);
    }

    // Test kind: collaboration test. A tool wrapper unwraps the nested input
    // for the task identifier while accepting a session inside the input.
    [Fact]
    public async Task HostToolRequestUsesNestedInputTaskAndSession()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        const string correlation = "fedcba9876543210fedcba9876543210";
        harness.Console.Enqueue(
            "{\"id\":\"x\",\"correlation_id\":\"" + correlation
            + "\",\"method\":\"tool\",\"params\":{\"root\":\"/workspace\","
            + "\"session\":\"top-session\",\"name\":\"fleet_show\","
            + "\"input\":{\"id\":\"task-tool\",\"session\":\"input-session\"}}}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        (string? CorrelationId, string? Workspace, string? TaskId, string? SessionId) request = Assert.Single(logging.Events.OperationRequests);
        Assert.Equal(
            (correlation, "/workspace", "task-tool", "input-session"),
            request);
    }

    // Test kind: collaboration test. A tool wrapper uses the top-level session
    // parameter when the nested input does not carry one, and assumes task_id
    // names the task for fleet_assume.
    [Fact]
    public async Task HostToolRequestFallsBackToTopLevelSessionAndTaskIdName()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue(
            "{\"id\":\"x\",\"method\":\"tool\",\"params\":{\"root\":\"/workspace\","
            + "\"session\":\"top-session\",\"name\":\"fleet_assume\","
            + "\"input\":{\"task_id\":\"task-assume\"}}}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        (string? CorrelationId, string? Workspace, string? TaskId, string? SessionId) request = Assert.Single(logging.Events.OperationRequests);
        Assert.Equal((null, "/workspace", "task-assume", "top-session"), request);
    }

    // Test kind: collaboration test. A null or blank correlation_id is treated
    // as absent and receives a fresh generated correlation.
    [Theory]
    [InlineData("\"correlation_id\":null,")]
    [InlineData("\"correlation_id\":\"   \",")]
    public async Task HostNullOrBlankCorrelationUsesAFreshCorrelation(string field)
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue(
            "{\"id\":\"x\"," + field + "\"method\":\"ping\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        (string? CorrelationId, string? Workspace, string? TaskId, string? SessionId) request = Assert.Single(logging.Events.OperationRequests);
        Assert.Null(request.CorrelationId);
        OperationContext operation = Assert.Single(logging.Events.Operations);
        Assert.Matches("^[0-9a-f]{32}$", operation.CorrelationId);
        Assert.NotEqual(new string('0', 32), operation.CorrelationId);
    }

    // Test kind: collaboration test. A malformed inbound correlation_id is a
    // request-shape rejection and never reaches an engine dispatch.
    [Theory]
    [InlineData("\"correlation_id\":7,")]
    [InlineData("\"correlation_id\":\"not-hex\",")]
    [InlineData("\"correlation_id\":\"00000000000000000000000000000000\",")]
    public async Task HostInvalidCorrelationIsRejectedBeforeDispatch(string field)
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue(
            "{\"id\":\"x\"," + field + "\"method\":\"ping\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        EngineLogCall rejected = Assert.Single(logging.Events.Events, call => call.Event == "rejected");
        Assert.Null(rejected.Method);
        Assert.Equal("invalid_request", rejected.Detail);
        Assert.DoesNotContain(
            logging.Events.Events,
            call => call.Event is "command" or "query" or "user");
    }

    [Fact]
    public async Task HostNonWindowsDictionaryIsCaseSensitive()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Environment.IsWindows = false;
        harness.Console.Enqueue("{\"method\":\"ping\",\"params\":{\"root\":\"/A\"}}");
        harness.Console.Enqueue("{\"method\":\"ping\",\"params\":{\"root\":\"/a\"}}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(["/A", "/a"], harness.Factory.Created);
    }

    [Fact]
    public async Task HostWindowsDictionaryIsCaseInsensitive()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Environment.IsWindows = true;
        harness.Console.Enqueue("{\"method\":\"ping\",\"params\":{\"root\":\"/A\"}}");
        harness.Console.Enqueue("{\"method\":\"ping\",\"params\":{\"root\":\"/a\"}}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        Assert.Single(harness.Factory.Created);
    }

    [Fact]
    public async Task HostWritesCompactSingleLineResponses()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"ping\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        var text = harness.Console.OutputText;
        Assert.EndsWith("\n", text, StringComparison.Ordinal);
        Assert.Single(harness.Console.Responses());
        Assert.DoesNotContain("\n  ", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostDispatchesToEngineWithMethodAndParams()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"tool\",\"params\":{\"name\":\"fleet_ping\"}}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        FakeEngine engine = Assert.Single(harness.Factory.Engines);
        (string Method, JsonElement Parameters) call = Assert.Single(engine.Calls);
        Assert.Equal("tool", call.Method);
        Assert.Equal("fleet_ping", call.Parameters.GetProperty("name").GetString());
    }

    [Fact]
    public async Task HostMissingParamsUsesUndefinedElement()
    {
        // Arrange
        var harness = new HostHarness();
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"ping\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        (string Method, JsonElement Parameters) call = Assert.Single(Assert.Single(harness.Factory.Engines).Calls);
        Assert.Equal(JsonValueKind.Undefined, call.Parameters.ValueKind);
    }

    // ------------------------------------------------------------------
    // Program composition root
    // ------------------------------------------------------------------

    [Fact]
    public void ProgramMainHelpWritesUsageToStandardError()
    {
        // Arrange
        var args = new[] { "--help" };

        // Act
        (int Code, string Error) run = RunMain(args);

        // Assert
        Assert.Equal(0, run.Code);
        Assert.Equal("oc-fleet-engine [--root PATH]" + Environment.NewLine, run.Error);
    }

    [Fact]
    public void ProgramMainNoInputReturnsZero()
    {
        // Arrange
        var args = Array.Empty<string>();

        // Act
        (int Code, string Error) run = RunMain(args);

        // Assert
        Assert.Equal(0, run.Code);
    }

    [Fact]
    public void ProgramMainExplicitRootWithoutInputReturnsZero()
    {
        // Arrange
        var args = new[] { "--root=" + Path.GetTempPath() };

        // Act
        (int Code, string Error) run = RunMain(args);

        // Assert
        Assert.Equal(0, run.Code);
    }


    // ------------------------------------------------------------------
    // Real adapters at the process boundary
    // ------------------------------------------------------------------

    [Fact]
    public void ConsoleAdapterReadLineReturnsNextLine()
    {
        // Arrange
        lock (ConsoleGate)
        {
            TextReader originalInput = Console.In;
            using var input = new StringReader("first\n");
            try
            {
                Console.SetIn(input);
                var console = new SystemEngineConsole();

                // Act
                var line = console.ReadLine();

                // Assert
                Assert.Equal("first", line);
            }
            finally
            {
                Console.SetIn(originalInput);
            }
        }
    }

    [Fact]
    public void ConsoleAdapterReadLineReturnsNullAtEndOfInput()
    {
        // Arrange
        lock (ConsoleGate)
        {
            TextReader originalInput = Console.In;
            using var input = new StringReader(string.Empty);
            try
            {
                Console.SetIn(input);
                var console = new SystemEngineConsole();

                // Act
                var line = console.ReadLine();

                // Assert
                Assert.Null(line);
            }
            finally
            {
                Console.SetIn(originalInput);
            }
        }
    }

    [Fact]
    public void ConsoleAdapterWriteErrorLineWritesLineToStandardError()
    {
        // Arrange
        lock (ConsoleGate)
        {
            TextWriter originalError = Console.Error;
            using var error = new StringWriter();
            try
            {
                Console.SetError(error);
                var console = new SystemEngineConsole();

                // Act
                console.WriteErrorLine("warning");

                // Assert
                Assert.Equal("warning" + Environment.NewLine, error.ToString());
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
    }

    [Fact]
    public void ConsoleAdapterOpenOutputReturnsStandardOutput()
    {
        // Arrange
        var console = new SystemEngineConsole();

        // Act
        Stream output = console.OpenOutput();

        // Assert
        Assert.NotNull(output);
    }

    [Fact]
    public void EnvironmentAdapterCurrentDirectoryMatchesProcess()
    {
        // Arrange
        var environment = new SystemEngineEnvironment();

        // Act
        var currentDirectory = environment.CurrentDirectory;

        // Assert
        Assert.Equal(Environment.CurrentDirectory, currentDirectory);
    }

    [Fact]
    public void EnvironmentAdapterProcessIdMatchesProcess()
    {
        // Arrange
        var environment = new SystemEngineEnvironment();

        // Act
        var processId = environment.ProcessId;

        // Assert
        Assert.Equal(Environment.ProcessId, processId);
    }

    [Fact]
    public void EnvironmentAdapterIsWindowsMatchesOperatingSystem()
    {
        // Arrange
        var environment = new SystemEngineEnvironment();

        // Act
        var isWindows = environment.IsWindows;

        // Assert
        Assert.Equal(OperatingSystem.IsWindows(), isWindows);
    }

    [Fact]
    public void PathsAdapterResolveTrimsTrailingSeparatorAndMakesAbsolute()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var paths = new FleetRootPaths(TestFiles.FileSystem);

        // Act
        var resolved = paths.Resolve(repo.Root + Path.DirectorySeparatorChar);

        // Assert
        Assert.Equal(repo.Root, resolved);
    }

    [Fact]
    public void PathsAdapterHasBoardIsFalseBeforeInitialization()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var paths = new FleetRootPaths(TestFiles.FileSystem);

        // Act
        var hasBoard = paths.HasBoard(repo.Root);

        // Assert
        Assert.False(hasBoard);
    }

    [Fact]
    public void PathsAdapterHasBoardIsTrueAfterInitialization()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var paths = new FleetRootPaths(TestFiles.FileSystem);
        _ = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);

        // Act
        var hasBoard = paths.HasBoard(repo.Root);

        // Assert
        Assert.True(hasBoard);
    }

    [Fact]
    public void PathsAdapterBoardPathPointsAtBoardDatabase()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var paths = new FleetRootPaths(TestFiles.FileSystem);

        // Act
        var boardPath = paths.BoardPath(repo.Root);

        // Assert
        Assert.EndsWith("board.sqlite3", boardPath, StringComparison.Ordinal);
    }

    [Fact]
    public void PathsAdapterPausePathPointsAtPausedMarker()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var paths = new FleetRootPaths(TestFiles.FileSystem);

        // Act
        var pausePath = paths.PausePath(repo.Root);

        // Assert
        Assert.EndsWith("paused", pausePath, StringComparison.Ordinal);
    }

    [Fact]
    public void PathsAdapterFileExistsReportsWrittenFile()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var paths = new FleetRootPaths(TestFiles.FileSystem);
        var markerDirectory = Path.Combine(repo.Root, FleetRoot.FleetDir);
        Directory.CreateDirectory(markerDirectory);
        var markerPath = Path.Combine(markerDirectory, "marker.txt");
        File.WriteAllText(markerPath, "present");

        // Act
        var exists = paths.FileExists(markerPath);

        // Assert
        Assert.True(exists);
    }

    [Fact]
    public void GitAdapterOutReturnsCurrentBranchInsideWorkTree()
    {
        // Arrange
        using var repo = new TempRepo();
        var git = new FleetGitRunner(new SystemGitProbe());

        // Act
        var branch = git.Out(repo.Root, ["branch", "--show-current"]);

        // Assert
        Assert.Equal("main", branch);
    }

    [Fact]
    public void GitAdapterOutReturnsEmptyOutsideWorkTree()
    {
        // Arrange
        var plain = NewTempDirectory();
        try
        {
            var git = new FleetGitRunner(new SystemGitProbe());

            // Act
            var branch = git.Out(plain, ["branch", "--show-current"]);

            // Assert
            Assert.Equal(string.Empty, branch);
        }
        finally
        {
            Directory.Delete(plain, recursive: true);
        }
    }

    [Fact]
    public void GitAdapterListPathsReturnsTrackedSample()
    {
        // Arrange
        using var repo = new TempRepo();
        var git = new FleetGitRunner(new SystemGitProbe());

        // Act
        PathListing listing = git.ListPaths(repo.Root, 10);

        // Assert
        Assert.True(listing.Count >= 1);
        Assert.Contains(listing.Sample, item => item.EndsWith("README.md", StringComparison.Ordinal));
    }

    [Fact]
    public void GitAdapterIsInsideWorkTreeIsTrueForRepository()
    {
        // Arrange
        using var repo = new TempRepo();
        var git = new FleetGitRunner(new SystemGitProbe());

        // Act
        var inside = git.IsInsideWorkTree(repo.Root);

        // Assert
        Assert.True(inside);
    }

    [Fact]
    public void GitAdapterIsInsideWorkTreeIsFalseForPlainDirectory()
    {
        // Arrange
        var plain = NewTempDirectory();
        try
        {
            var git = new FleetGitRunner(new SystemGitProbe());

            // Act
            var inside = git.IsInsideWorkTree(plain);

            // Assert
            Assert.False(inside);
        }
        finally
        {
            Directory.Delete(plain, recursive: true);
        }
    }

    [Fact]
    public void BoardSourceOpenReturnsNullWithoutBoard()
    {
        // Arrange
        using var plain = new TempRepo(initialize: false);
        var source = new FleetBoardSource(new FleetRootPaths(TestFiles.FileSystem), TestBoards.Source(new SystemGitProbe()), TestClocks.Real(), TestFiles.FileSystem, new SystemGitProbe());

        // Act
        IEngineBoard? board = source.Open(plain.Root);

        // Assert
        Assert.Null(board);
    }

    [Fact]
    public void BoardSourceOpenReturnsBoardAfterInitialization()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var source = new FleetBoardSource(new FleetRootPaths(TestFiles.FileSystem), TestBoards.Source(new SystemGitProbe()), TestClocks.Real(), TestFiles.FileSystem, new SystemGitProbe());
        _ = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);

        // Act
        IEngineBoard? board = source.Open(repo.Root);

        // Assert
        Assert.NotNull(board);
    }

    [Fact]
    public void BoardAdapterAddTaskReturnsCreatedTask()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "First" });

        // Assert
        Assert.Equal("First", task.Title);
    }

    [Fact]
    public void BoardAdapterRefineReturnsRefinedTask()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));
        _ = board.AddTask(new AddTaskRequest { Title = "First" });

        // Act
        FleetTask task = board.Refine(
            "T-0001",
            ready: false,
            actor: "tester",
            new UpdateTaskRequest { Body = "changed" });

        // Assert
        Assert.Equal("T-0001", task.Id);
    }

    [Fact]
    public void BoardAdapterRefineUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(
            () => board.Refine("T-9999", ready: false, actor: "tester", new UpdateTaskRequest()));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterAddDependencyReturnsTask()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));
        _ = board.AddTask(new AddTaskRequest { Title = "First" });
        _ = board.AddTask(new AddTaskRequest { Title = "Second" });

        // Act
        FleetTask task = board.AddDependency("T-0001", "T-0002");

        // Assert
        Assert.Equal("T-0001", task.Id);
    }

    [Fact]
    public void BoardAdapterAddDependencyUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(() => board.AddDependency("T-9999", "T-0001"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterListTasksReturnsAllTasks()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));
        _ = board.AddTask(new AddTaskRequest { Title = "First" });
        _ = board.AddTask(new AddTaskRequest { Title = "Second" });

        // Act
        IReadOnlyList<FleetTask> tasks = board.ListTasks(
            status: null,
            ready: false,
            limit: null,
            includeArchived: false,
            offset: null);

        // Assert
        Assert.Equal(2, tasks.Count);
    }

    [Fact]
    public void BoardAdapterListTasksAppliesFilters()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));
        _ = board.AddTask(new AddTaskRequest { Title = "First" });
        _ = board.AddTask(new AddTaskRequest { Title = "Second" });

        // Act
        IReadOnlyList<FleetTask> tasks = board.ListTasks(
            status: null,
            ready: false,
            limit: 1,
            includeArchived: true,
            offset: 1);

        // Assert
        Assert.Single(tasks);
    }

    [Fact]
    public void BoardAdapterGetTaskReturnsTask()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));
        _ = board.AddTask(new AddTaskRequest { Title = "First" });

        // Act
        FleetTask task = board.GetTask("T-0001", includeReviews: true, includeAttachments: false);

        // Assert
        Assert.Equal("T-0001", task.Id);
    }

    [Fact]
    public void BoardAdapterGetTaskUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(() => board.GetTask("T-9999", includeReviews: false, includeAttachments: false));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterStatusSummaryReturnsStatus()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        BoardStatus status = board.StatusSummary();

        // Assert
        Assert.NotNull(status);
    }

    [Fact]
    public void BoardAdapterBoardTasksReturnsTasks()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));
        _ = board.AddTask(new AddTaskRequest { Title = "First" });

        // Act
        IReadOnlyList<BoardTask> tasks = board.BoardTasks();

        // Assert
        Assert.NotEmpty(tasks);
    }

    [Fact]
    public void BoardAdapterClaimNextReturnsNullWhenNoTaskIsReady()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        FleetTask? task = board.ClaimNext("worker", session: null, leaseMinutes: null);

        // Assert
        Assert.Null(task);
    }

    [Fact]
    public void BoardAdapterClaimTaskUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(
            () => board.ClaimTask("T-9999", "worker", session: null, leaseMinutes: null));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterAttachSessionUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(() => board.AttachSession("T-9999", "session"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterHeartbeatUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(() => board.Heartbeat("T-9999", minutes: null));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterCheckpointUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(
            () => board.Checkpoint("T-9999", "note", string.Empty, "worker", extendLease: true));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterHandoffUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(() => board.Handoff("T-9999", "note", "next"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterSubmitUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(
            () => board.Submit("T-9999", string.Empty, head: null, string.Empty, []));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterRecordReviewUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(
            () => board.RecordReview(
                "T-9999",
                "primary",
                ReviewVerdict.Approve,
                model: null,
                summary: string.Empty,
                findings: string.Empty,
                session: null));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterRecordVerificationUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(
            () => board.RecordVerification("T-9999", VerificationStatus.Pass, string.Empty, session: null));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterFinishUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(
            () => board.Finish("T-9999", string.Empty, degradedReview: null, force: false));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterDeliverUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(() => board.Deliver("T-9999", "tester"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterRefreshDeliveryUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(() => board.RefreshDelivery("T-9999", "tester"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterRecordDeliveryReviewUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(
            () => board.RecordDeliveryReview(
                "T-9999",
                ReviewVerdict.Approve,
                "reviewer",
                string.Empty,
                "tester"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterMergeDeliveryUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(() => board.MergeDelivery("T-9999", "tester"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterIntegrateReportsNothingToIntegrate()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        IntegrationResult result = board.Integrate(
            tasks: null,
            auto: false,
            test: null,
            promote: null,
            createConflictTasks: true,
            actor: "tester");

        // Assert
        Assert.Equal("nothing to integrate", result.Message);
    }

    [Fact]
    public void BoardAdapterGarbageCollectReturnsResult()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        GcResult result = board.GarbageCollect(force: false, dryRun: true, actor: "tester");

        // Assert
        Assert.NotNull(result);
    }

    [Fact]
    public void BoardAdapterBlockTaskUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(() => board.BlockTask("T-9999", "reason", "tester"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterCancelTaskUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(() => board.CancelTask("T-9999", "reason", "tester"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterUnblockUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(() => board.Unblock("T-9999", "tester"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterRetryUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(() => board.Retry("T-9999", "tester"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterRecoverReturnsEmpty()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        IReadOnlyList<RecoveredTask> recovered = board.Recover("tester");

        // Assert
        Assert.Empty(recovered);
    }

    [Fact]
    public void BoardAdapterRecoverDeadOwnersReturnsEmptyWithoutInProgressTasks()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        IReadOnlyList<RecoveredTask> recovered = board.RecoverDeadOwners(SessionLivenessMap.Empty, "tester");

        // Assert
        Assert.Empty(recovered);
    }

    [Fact]
    public void BoardAdapterAttachSessionReplacesTheClaimOwnerWithTheWorkerSession()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard core = TestBoards.Open(repo.Root);
        FleetTask added = core.AddTask(new AddTaskRequest
        {
            Title = "spawned task",
            Acceptance = "done",
            Size = TaskSize.Xs,
            Ready = true,
        });
        FleetBoardAdapter board = BoardAdapter(core);
        FleetTask claimed = board.ClaimTask(added.Id, "fleet-worker", "ses_parent", leaseMinutes: null);

        // Act
        FleetTask attached = board.AttachSession(claimed.Id, "ses_child");

        // Assert
        Assert.Equal("ses_child", attached.OwnerSession);
        Assert.Equal("fleet-worker", attached.Owner);
        Assert.Contains(
            board.GetTask(added.Id, includeReviews: true, includeAttachments: false).Events!,
            item => item.Kind == "session_attached");
    }

    [Fact]
    public void BoardAdapterRecoverDeadOwnersReclaimsTaskAfterChildBindAndRemoval()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard core = TestBoards.Open(repo.Root);
        FleetTask added = core.AddTask(new AddTaskRequest
        {
            Title = "prompt failure",
            Acceptance = "done",
            Size = TaskSize.Xs,
            Ready = true,
        });
        FleetBoardAdapter board = BoardAdapter(core);
        _ = board.ClaimTask(added.Id, "fleet-worker", "ses_parent", leaseMinutes: null);
        FleetTask attached = board.AttachSession(added.Id, "ses_child");
        var liveness = new SessionLivenessMap(new Dictionary<string, SessionLiveness>
        {
            [added.Id] = SessionLiveness.Missing with
            {
                Claim = new ObservedClaim(attached.OwnerSession, attached.LeaseUntil, attached.Attempts),
            },
        });

        // Act
        IReadOnlyList<RecoveredTask> recovered = board.RecoverDeadOwners(liveness, "fleet");

        // Assert
        RecoveredTask entry = Assert.Single(recovered);
        Assert.Equal(added.Id, entry.Id);
        Assert.Equal(TaskStatus.Ready, entry.Status);
        Assert.Equal("dead_owner_requeued", entry.Cause);
        FleetTask state = board.GetTask(added.Id, includeReviews: false, includeAttachments: false);
        Assert.Equal(TaskStatus.Ready, state.Status);
        Assert.Null(state.Owner);
        Assert.Null(state.OwnerSession);
    }

    [Fact]
    public void BoardAdapterListAssumptionsReturnsEmpty()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        IReadOnlyList<AssumptionRecord> assumptions = board.ListAssumptions();

        // Assert
        Assert.Empty(assumptions);
    }

    [Fact]
    public void BoardAdapterRecordTddStoresTheRecordThroughTheTaskCommandPort()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard core = TestBoards.Open(repo.Root);
        FleetTask added = core.AddTask(new AddTaskRequest { Title = "work", Acceptance = "done", Ready = true });
        _ = core.ClaimTask(added.Id);
        FleetBoardAdapter board = BoardAdapter(core);

        // Act
        FleetTask task = board.RecordTdd(added.Id, new TddRecordRequest { Kind = TddKind.Skip, Reason = "docs" });

        // Assert
        Assert.Equal("skipped", task.TddPhase);
    }

    [Fact]
    public void BoardAdapterAddAssumptionReturnsRecord()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        AssumptionRecord assumption = board.AddAssumption("text", string.Empty, taskId: null, reversible: true, actor: "tester");

        // Assert
        Assert.Equal("text", assumption.Text);
    }

    [Fact]
    public void BoardAdapterArchiveTaskUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(() => board.ArchiveTask("T-9999", "reason", "tester"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterRestoreTaskUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(() => board.RestoreTask("T-9999", "tester"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void BoardAdapterStatsReturnsStats()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        StatsResult stats = board.Stats();

        // Assert
        Assert.NotNull(stats);
    }

    [Fact]
    public void BoardAdapterRenderTextIsNotEmpty()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        var text = board.Render("text");

        // Assert
        Assert.False(string.IsNullOrWhiteSpace(text));
    }

    [Fact]
    public void BoardAdapterRenderMarkdownIsNotEmpty()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoardAdapter board = BoardAdapter(TestBoards.Open(repo.Root));

        // Act
        var text = board.Render("markdown");

        // Assert
        Assert.False(string.IsNullOrWhiteSpace(text));
    }

    [Fact]
    public void TaskCommandAdapterAddAttachmentWritesBytesThroughTheBoard()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "Attachment host" });
        var adapter = new FleetBoardTaskCommandAdapter(board);

        // Act
        FleetAttachment attachment = adapter.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "notes.txt",
            MediaType = "text/plain",
            Content = "hello"u8.ToArray(),
        });

        // Assert
        Assert.Equal(task.Id, attachment.TaskId);
        Assert.Equal("notes.txt", attachment.OriginalFileName);
        Assert.Equal("hello"u8.ToArray(), board.OpenAttachment(task.Id, attachment.Id));
    }

    [Fact]
    public void TaskCommandAdapterRemoveAttachmentRemovesBytesThroughTheBoard()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "Attachment host" });
        FleetAttachment attachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "notes.txt",
            MediaType = "text/plain",
            Content = "hello"u8.ToArray(),
        });
        var adapter = new FleetBoardTaskCommandAdapter(board);

        // Act
        adapter.RemoveAttachment(task.Id, attachment.Id, "tester");

        // Assert
        Assert.Empty(board.ListAttachments(task.Id));
    }

    [Fact]
    public void DetailReadAdapterReadAttachmentsReturnsTaskAttachments()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "Attachment host" });
        FleetAttachment attachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "notes.txt",
            MediaType = "text/plain",
            Content = "hello"u8.ToArray(),
        });
        var adapter = new FleetBoardDetailReadAdapter(board);

        // Act
        IReadOnlyList<FleetAttachment> attachments = adapter.ReadAttachments(task.Id);

        // Assert
        Assert.Equal(attachment.Id, Assert.Single(attachments).Id);
    }

    [Fact]
    public void DetailReadAdapterReadAttachmentReturnsMetadata()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "Attachment host" });
        FleetAttachment attachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "notes.txt",
            MediaType = "text/plain",
            Content = "hello"u8.ToArray(),
        });
        var adapter = new FleetBoardDetailReadAdapter(board);

        // Act
        FleetAttachment loaded = adapter.ReadAttachment(task.Id, attachment.Id);

        // Assert
        Assert.Equal(attachment.Id, loaded.Id);
        Assert.Equal("notes.txt", loaded.OriginalFileName);
    }

    [Fact]
    public void DetailReadAdapterReadAttachmentContentReturnsStoredBytes()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "Attachment host" });
        FleetAttachment attachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "notes.txt",
            MediaType = "text/plain",
            Content = "hello"u8.ToArray(),
        });
        var adapter = new FleetBoardDetailReadAdapter(board);

        // Act
        var content = adapter.ReadAttachmentContent(task.Id, attachment.Id);

        // Assert
        Assert.Equal("hello"u8.ToArray(), content);
    }

    [Fact]
    public void RulesAdapterListReturnsEmptyForNewBoard()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var rules = new FleetRulesPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        IReadOnlyList<ProjectRule> list = rules.List(includeInactive: false, touches: null);

        // Assert
        Assert.Empty(list);
    }

    [Fact]
    public void RulesAdapterRenderMarkdownRendersHeader()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var rules = new FleetRulesPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        var markdown = rules.RenderMarkdown([]);

        // Assert
        Assert.Contains("# Fleet project rules", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void RulesAdapterAddReturnsRule()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var rules = new FleetRulesPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        ProjectRule added = rules.Add(
            "Rule",
            "Text",
            "requirement",
            "must",
            "review",
            check: "dotnet test",
            scope: ["src"],
            source: "user",
            sourceTask: "T-0001",
            preventionTask: "T-0002");

        // Assert
        Assert.Equal("R-0001", added.Id);
    }

    [Fact]
    public void RulesAdapterGetReturnsRule()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var rules = new FleetRulesPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        _ = rules.Add(
            "Rule",
            "Text",
            "requirement",
            "must",
            "review",
            check: null,
            scope: [],
            source: "user",
            sourceTask: null,
            preventionTask: null);

        // Act
        ProjectRule rule = rules.Get("R-0001");

        // Assert
        Assert.Equal("R-0001", rule.Id);
    }

    [Fact]
    public void RulesAdapterListAppliesTouchScope()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var rules = new FleetRulesPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        _ = rules.Add(
            "Rule",
            "Text",
            "requirement",
            "must",
            "review",
            check: null,
            scope: ["src"],
            source: "user",
            sourceTask: null,
            preventionTask: null);

        // Act
        IReadOnlyList<ProjectRule> list = rules.List(includeInactive: false, touches: ["src"]);

        // Assert
        Assert.Single(list);
    }

    [Fact]
    public void RulesAdapterUpdateReturnsUpdatedRule()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var rules = new FleetRulesPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        _ = rules.Add(
            "Rule",
            "Text",
            "requirement",
            "must",
            "review",
            check: null,
            scope: [],
            source: "user",
            sourceTask: null,
            preventionTask: null);

        // Act
        ProjectRule updated = rules.Update("R-0001", new RuleUpdate { Title = "updated" });

        // Assert
        Assert.Equal("updated", updated.Title);
    }

    [Fact]
    public void RulesAdapterArchiveDeactivatesRule()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var rules = new FleetRulesPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        _ = rules.Add(
            "Rule",
            "Text",
            "requirement",
            "must",
            "review",
            check: null,
            scope: [],
            source: "user",
            sourceTask: null,
            preventionTask: null);

        // Act
        ProjectRule archived = rules.Archive("R-0001");

        // Assert
        Assert.False(archived.Active);
    }

    [Fact]
    public void PostmortemsAdapterListReturnsEmptyForNewBoard()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var postmortems = new FleetPostmortemsPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        IReadOnlyList<Postmortem> list = postmortems.List(includeClosed: false);

        // Assert
        Assert.Empty(list);
    }

    [Fact]
    public void PostmortemsAdapterAddReturnsPostmortem()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var postmortems = new FleetPostmortemsPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        Postmortem added = postmortems.Add(new PostmortemInput
        {
            Title = "Outage",
            RootCause = "cause",
            Resolution = "fixed",
        });

        // Assert
        Assert.Equal("PM-0001", added.Id);
    }

    [Fact]
    public void PostmortemsAdapterGetReturnsPostmortem()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var postmortems = new FleetPostmortemsPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        _ = postmortems.Add(new PostmortemInput
        {
            Title = "Outage",
            RootCause = "cause",
            Resolution = "fixed",
        });

        // Act
        Postmortem postmortem = postmortems.Get("PM-0001");

        // Assert
        Assert.Equal("PM-0001", postmortem.Id);
    }

    [Fact]
    public void PostmortemsAdapterListIncludesClosedWhenRequested()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var postmortems = new FleetPostmortemsPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        _ = postmortems.Add(new PostmortemInput
        {
            Title = "Outage",
            RootCause = "cause",
            Resolution = "fixed",
        });

        // Act
        IReadOnlyList<Postmortem> list = postmortems.List(includeClosed: true);

        // Assert
        Assert.Single(list);
    }

    [Fact]
    public void PostmortemsAdapterRenderMarkdownIncludesTitle()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var postmortems = new FleetPostmortemsPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        Postmortem added = postmortems.Add(new PostmortemInput
        {
            Title = "Outage",
            RootCause = "cause",
            Resolution = "fixed",
        });

        // Act
        var markdown = postmortems.RenderMarkdown([added]);

        // Assert
        Assert.Contains("Outage", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void PostmortemsAdapterUpdateReturnsUpdatedPostmortem()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var postmortems = new FleetPostmortemsPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        _ = postmortems.Add(new PostmortemInput
        {
            Title = "Outage",
            RootCause = "cause",
            Resolution = "fixed",
        });

        // Act
        Postmortem updated = postmortems.Update("PM-0001", new PostmortemUpdate { Status = "closed" });

        // Assert
        Assert.Equal("closed", updated.Status);
    }

    [Fact]
    public void RuleReviewsAdapterStatusReportsNotDue()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var reviews = new FleetRuleReviewsPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        RuleReviewStatus status = reviews.Status();

        // Assert
        Assert.False(status.Due);
    }

    [Fact]
    public void RuleReviewsAdapterSetTaskReturnsLinkedTask()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var reviews = new FleetRuleReviewsPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        RuleReviewStatus status = reviews.SetTask("T-0001");

        // Assert
        Assert.Equal("T-0001", status.TaskId);
    }

    [Fact]
    public void RuleReviewsAdapterMarkReviewedReturnsStatus()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var reviews = new FleetRuleReviewsPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        _ = reviews.SetTask("T-0001");

        // Act
        RuleReviewStatus status = reviews.MarkReviewed(3);

        // Assert
        Assert.NotNull(status);
    }

    [Fact]
    public void BoardReviewsAdapterStatusReportsNotDue()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var reviews = new FleetBoardReviewsPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem, new SqliteBoardTaskProbe(TestFiles.FileSystem, TestClocks.Real()));

        // Act
        BoardReviewStatus status = reviews.Status(false);

        // Assert
        Assert.False(status.Due);
    }

    [Fact]
    public void BoardReviewsAdapterSetTaskReturnsLinkedTask()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var reviews = new FleetBoardReviewsPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem, new SqliteBoardTaskProbe(TestFiles.FileSystem, TestClocks.Real()));

        // Act
        BoardReviewStatus status = reviews.SetTask("T-0002", hasTasks: true);

        // Assert
        Assert.Equal("T-0002", status.TaskId);
    }

    [Fact]
    public void BoardReviewsAdapterMarkReviewedReturnsStatus()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var reviews = new FleetBoardReviewsPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem, new SqliteBoardTaskProbe(TestFiles.FileSystem, TestClocks.Real()));
        _ = reviews.SetTask("T-0002", hasTasks: true);

        // Act
        BoardReviewStatus status = reviews.MarkReviewed(4);

        // Assert
        Assert.NotNull(status);
    }

    [Fact]
    public void LoopAdapterPausedIsFalseInitially()
    {
        // Arrange
        using var repo = new TempRepo();
        var loop = new FleetLoopPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        var paused = loop.Paused();

        // Assert
        Assert.False(paused);
    }

    [Fact]
    public void LoopAdapterPauseReturnsTrue()
    {
        // Arrange
        using var repo = new TempRepo();
        var loop = new FleetLoopPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        var paused = loop.Pause();

        // Assert
        Assert.True(paused);
    }

    [Fact]
    public void LoopAdapterStatusReturnsStatus()
    {
        // Arrange
        using var repo = new TempRepo();
        var loop = new FleetLoopPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        BoardStatus status = loop.Status(force: false, new StubLoopBoardReads());

        // Assert
        Assert.NotNull(status);
    }

    [Fact]
    public void LoopAdapterDecideReturnsDecision()
    {
        // Arrange
        using var repo = new TempRepo();
        var loop = new FleetLoopPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        LoopDecision decision = loop.Decide(new LoopObservation(), new LoopPauseState(), new StubLoopBoardReads());

        // Assert
        Assert.NotNull(decision);
    }

    [Fact]
    public void LoopAdapterRecordTickReturnsStatusInfo()
    {
        // Arrange
        using var repo = new TempRepo();
        var loop = new FleetLoopPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        LoopStatusInfo info = loop.RecordTick(success: true, waitingForUser: false, contextError: false, error: null, new StubLoopBoardReads());

        // Assert
        Assert.NotNull(info);
    }

    [Fact]
    public void LoopAdapterStatusInfoReturnsStatusInfo()
    {
        // Arrange
        using var repo = new TempRepo();
        var loop = new FleetLoopPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        LoopStatusInfo info = loop.StatusInfo(new LoopObservation());

        // Assert
        Assert.NotNull(info);
    }

    [Fact]
    public void LoopAdapterResetReturnsStatusInfo()
    {
        // Arrange
        using var repo = new TempRepo();
        var loop = new FleetLoopPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        LoopStatusInfo info = loop.Reset();

        // Assert
        Assert.NotNull(info);
    }

    [Fact]
    public void LoopAdapterResumeReturnsTrue()
    {
        // Arrange
        using var repo = new TempRepo();
        var loop = new FleetLoopPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        _ = loop.Pause();

        // Act
        var resumed = loop.Resume();

        // Assert
        Assert.True(resumed);
    }

    [Fact]
    public void TickerAdapterClaimReturnsTrue()
    {
        // Arrange
        using var repo = new TempRepo();
        var ticker = new FleetTickerPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        var claimed = ticker.Claim("worker", 123);

        // Assert
        Assert.True(claimed);
    }

    [Fact]
    public void TickerAdapterReleaseReturnsTrue()
    {
        // Arrange
        using var repo = new TempRepo();
        var ticker = new FleetTickerPort(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        _ = ticker.Claim("worker", 123);

        // Act
        var released = ticker.Release("worker");

        // Assert
        Assert.True(released);
    }

    [Fact]
    public void SyncAdapterPlanReturnsDisabledPlan()
    {
        // Arrange
        using var repo = new TempRepo();
        var sync = new FleetSyncPort(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestProcesses.Runner(), TestFiles.FileSystem);

        // Act
        SyncPlan plan = sync.Plan(null, TestBoards.Source(new SystemGitProbe()));

        // Assert
        Assert.False(plan.Enabled);
    }

    [Fact]
    public void SyncAdapterStatusReturnsDisabledConfig()
    {
        // Arrange
        using var repo = new TempRepo();
        var sync = new FleetSyncPort(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestProcesses.Runner(), TestFiles.FileSystem);

        // Act
        SyncStatus status = sync.Status();

        // Assert
        Assert.False(status.Config.Enabled);
    }

    [Fact]
    public void SyncAdapterEnableReturnsEnabledConfig()
    {
        // Arrange
        using var repo = new TempRepo();
        var sync = new FleetSyncPort(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestProcesses.Runner(), TestFiles.FileSystem);

        // Act
        SyncStatus status = sync.Enable(new FleetSyncConfig { Provider = "github", Mode = "plan" }, confirmed: true);

        // Assert
        Assert.True(status.Config.Enabled);
    }

    [Fact]
    public void SyncAdapterDisableReturnsDisabledConfig()
    {
        // Arrange
        using var repo = new TempRepo();
        var sync = new FleetSyncPort(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestProcesses.Runner(), TestFiles.FileSystem);
        _ = sync.Enable(new FleetSyncConfig { Provider = "github", Mode = "plan" }, confirmed: true);

        // Act
        SyncStatus status = sync.Disable();

        // Assert
        Assert.False(status.Config.Enabled);
    }

    [Fact]
    public void SyncAdapterNowThrowsWhenDisabled()
    {
        // Arrange
        using var repo = new TempRepo();
        var sync = new FleetSyncPort(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestProcesses.Runner(), TestFiles.FileSystem);

        // Act
        Exception exception = Record.Exception(() => sync.Now(dryRun: true, TestBoards.Source(new SystemGitProbe())));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("sync_disabled", fleetException.Code);
    }

    [Fact]
    public void InitializerAdapterInitializeCreatesBoard()
    {
        // Arrange
        using var repo = new TempRepo(initialize: false);
        var initializer = new FleetInitializerPort(new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real());

        // Act
        InitResult result = initializer.Initialize(repo.Root, "main", 1, force: false);

        // Assert
        Assert.True(File.Exists(result.Board));
    }

    [Fact]
    public void CapacityAdapterPlanReturnsPlan()
    {
        // Arrange
        using var repo = new TempRepo();
        var capacity = new FleetCapacityProbe(new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real());

        // Act
        CapacityPlan plan = capacity.Plan(repo.Root, new FleetConfig());

        // Assert
        Assert.NotNull(plan);
    }

    [Fact]
    public void ConfigAdapterLoadReturnsConfig()
    {
        // Arrange
        using var repo = new TempRepo();
        var configs = new FleetConfigLoader(TestFiles.FileSystem);

        // Act
        FleetConfig config = configs.Load(repo.Root);

        // Assert
        Assert.NotNull(config);
    }

    [Fact]
    public void ClockAdapterUtcNowReturnsIsoTimestamp()
    {
        // Arrange
        var clock = new SystemClock();

        // Act
        var now = FleetTime.Format(clock.UtcNow);
        clock.Sleep(TimeSpan.Zero);

        // Assert
        Assert.Matches("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$", now);
    }

    [Fact]
    public void QuotaAdapterProbeReportsUnavailableWithoutCli()
    {
        // Arrange
        var plain = NewTempDirectory();
        try
        {
            var quota = new FleetQuotaPort(TestProcesses.Runner(), new SystemClock(), TestFiles.FileSystem);

            // Act
            QuotaPlan plan = quota.Probe(plain, refresh: false, maxAgeSeconds: null);

            // Assert
            Assert.False(plan.ProbeOk);
        }
        finally
        {
            Directory.Delete(plain, recursive: true);
        }
    }

    [Fact]
    public void QuotaAdapterCachedReportsUnavailableWithoutCli()
    {
        // Arrange
        var plain = NewTempDirectory();
        try
        {
            var quota = new FleetQuotaPort(TestProcesses.Runner(), new SystemClock(), TestFiles.FileSystem);

            // Act
            QuotaPlan plan = quota.Cached(plain);

            // Assert
            Assert.False(plan.ProbeOk);
        }
        finally
        {
            Directory.Delete(plain, recursive: true);
        }
    }

    [Fact]
    public void QuotaAdapterPickReviewersReturnsChoices()
    {
        // Arrange
        var plain = NewTempDirectory();
        try
        {
            var quota = new FleetQuotaPort(TestProcesses.Runner(), new SystemClock(), TestFiles.FileSystem);
            QuotaPlan plan = quota.Probe(plain, refresh: false, maxAgeSeconds: null);

            // Act
            IReadOnlyList<ReviewerChoice> choices = quota.PickReviewers(plan, 1);

            // Assert
            Assert.NotNull(choices);
        }
        finally
        {
            Directory.Delete(plain, recursive: true);
        }
    }

    [Fact]
    public void ProcessAdapterRunExecutesProcess()
    {
        // Arrange
        using var repo = new TempRepo();
        var processes = new SystemEngineProcesses(TestProcesses.Runner());

        // Act
        ProcessResult result = processes.Run("git", ["--version"], repo.Root, 30_000);

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("git version", result.StdOut, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FactoryCreatesEngineThatDispatches()
    {
        // Arrange
        using var repo = new TempRepo();
        var git = new SystemGitProbe();
        IProcessRunner runner = TestProcesses.Runner();
        var clock = new SystemClock();
        var factory = new FleetEngineFactory(
            new FleetRootPaths(TestFiles.FileSystem),
            new FleetGitRunner(git),
            new SystemEngineProcesses(runner),
            new SystemEngineEnvironment(),
            new FleetCapacityProbe(git, TestFiles.FileSystem, clock),
            new FleetConfigLoader(TestFiles.FileSystem),
            clock,
            runner,
            new SystemDeliveryProcess(runner, git),
            git,
            git,
            TestFiles.FileSystem);
        IEngine engine = factory.Create(repo.Root);

        // Act
        JsonElement result = Json(engine.Dispatch("ping", default));

        // Assert
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal(repo.Root, result.GetProperty("root").GetString());
        Assert.True(result.GetProperty("initialized").GetBoolean());
    }


    [Fact]
    public void BoardRebindsPolicyOnlyWhenTheConfigRevisionChanges()
    {
        // Arrange
        var harness = new EngineHarness();
        FleetEngine engine = harness.CreateEngine();
        engine.Dispatch("board_tasks", default);
        var edited = new FleetConfig { MaxAttempts = 9 };
        harness.Configs.Config = edited;
        harness.Configs.Revision = 2;

        // Act
        engine.Dispatch("board_tasks", default);

        // Assert
        Assert.Same(edited, Assert.Single(harness.Board.BoundConfigs));
        Assert.Equal(["/root"], harness.Boards.Opened);
    }

    [Fact]
    public void BoardKeepsItsPolicyWhenTheConfigRevisionIsUnchanged()
    {
        // Arrange
        var harness = new EngineHarness();
        FleetEngine engine = harness.CreateEngine();
        engine.Dispatch("board_tasks", default);

        // Act
        engine.Dispatch("board_tasks", default);

        // Assert
        Assert.Empty(harness.Board.BoundConfigs);
        Assert.Equal(["/root"], harness.Boards.Opened);
    }

    // ----- Engine command tests -----

    // -- ping / init / status / board_tasks --

    [Fact]
    public void DispatchPingReportsUninitializedRootAndProtocol()
    {
        // Arrange
        var harness = new EngineHarness { Root = "/repo" };
        harness.Paths.BoardExists = false;

        // Act
        JsonElement result = Json(harness.Dispatch("ping"));

        // Assert
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal("/repo", result.GetProperty("root").GetString());
        Assert.False(result.GetProperty("initialized").GetBoolean());
        Assert.Equal("0.8.1", result.GetProperty("version").GetString());
        Assert.Equal(12, result.GetProperty("protocol").GetInt32());
        Assert.Equal(
            ["log_ingest", "task_tags", "concurrent_requests"],
            result.GetProperty("capabilities").EnumerateArray().Select(item => item.GetString()!).ToArray());
    }

    [Fact]
    public void DispatchPingReportsInitializedBoard()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Paths.BoardExists = true;

        // Act
        JsonElement result = Json(harness.Dispatch("ping"));

        // Assert
        Assert.True(result.GetProperty("initialized").GetBoolean());
    }

    [Fact]
    public void DispatchInitForwardsArguments()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("init", Parse("{\"base_branch\":\"main\",\"wip\":3,\"force\":true}")));

        // Assert
        Assert.Equal("main", harness.Initializer.LastBaseBranch);
        Assert.Equal(3, harness.Initializer.LastWip);
        Assert.True(harness.Initializer.LastForce);
        Assert.Equal(harness.Root, harness.Initializer.LastRoot);
        Assert.Equal("/root", result.GetProperty("root").GetString());
    }

    [Fact]
    public void DispatchInitUsesDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("init");

        // Assert
        Assert.Null(harness.Initializer.LastBaseBranch);
        Assert.Null(harness.Initializer.LastWip);
        Assert.False(harness.Initializer.LastForce);
    }

    [Fact]
    public void DispatchStatusAddsQuotaAndEngineFields()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Status = MakeStatus(reasons: ["ready task waiting"]);
        var selected = new ReviewerChoice
        {
            Family = "primary",
            Model = "review-model",
            Status = "healthy",
            Rank = 1,
        };
        harness.Quota.CachedResult = MakeQuota([selected]);

        // Act
        JsonElement result = Json(harness.Dispatch("status"));

        // Assert
        Assert.Equal("0.8.1", result.GetProperty("engine_version").GetString());
        Assert.Equal(12, result.GetProperty("engine_protocol").GetInt32());
        Assert.False(result.GetProperty("paused").GetBoolean());
        Assert.Equal("primary", result.GetProperty("quota").GetProperty("selected")[0].GetProperty("family").GetString());
        Assert.Equal("ready task waiting", result.GetProperty("reasons")[0].GetString());
    }

    [Fact]
    public void DispatchStatusReportsBoardCountsFromItsOwnRoot()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Status = MakeStatus(new StatusCounts { Backlog = 1 });

        // Act
        JsonElement result = Json(harness.Dispatch("status"));

        // Assert
        Assert.Equal("/root", result.GetProperty("root").GetString());
        Assert.Equal(1, result.GetProperty("counts").GetProperty("backlog").GetInt32());
        Assert.Equal(["/root"], harness.Boards.Opened);
    }

    [Fact]
    public void DispatchStatusPausedOverridesTickState()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Status = MakeStatus(needsTick: true, reasons: ["ready"]);
        harness.Paths.ExistingFiles.Add(Path.Combine(harness.Root, "pause"));

        // Act
        JsonElement result = Json(harness.Dispatch("status"));

        // Assert
        Assert.True(result.GetProperty("paused").GetBoolean());
        Assert.False(result.GetProperty("needs_tick").GetBoolean());
        Assert.Equal("paused", result.GetProperty("reasons")[0].GetString());
    }

    [Fact]
    public void DispatchStatusQuotaFailureDegradesWithoutFailing()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Quota.CachedError = new InvalidOperationException("probe down");
        harness.Clock.UtcNow = new DateTimeOffset(2026, 2, 3, 4, 5, 6, TimeSpan.Zero);

        // Act
        JsonElement quota = Json(harness.Dispatch("status")).GetProperty("quota");

        // Assert
        Assert.True(quota.GetProperty("degraded").GetBoolean());
        Assert.False(quota.GetProperty("probe_ok").GetBoolean());
        Assert.Equal("quota probe failed", quota.GetProperty("reason").GetString());
        Assert.Equal("probe down", quota.GetProperty("probe_error").GetString());
        Assert.False(quota.GetProperty("cached").GetBoolean());
        Assert.Equal("2026-02-03T04:05:06Z", quota.GetProperty("generated_at").GetString());
    }

    [Fact]
    public void DispatchStatusQuotaOutOfMemoryPropagates()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Quota.CachedError = new InsufficientMemoryException("out of memory");

        // Act
        Exception exception = Record.Exception(() => harness.Dispatch("status"));

        // Assert
        Assert.IsType<InsufficientMemoryException>(exception);
    }

    [Fact]
    public void DispatchStatusRequiresInitializedBoard()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Boards.Board = null;

        // Act
        Exception exception = Record.Exception(() => harness.Dispatch("status"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("not_initialized", fleetException.Code);
        Assert.Contains("fleet is not initialized at /root", fleetException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DispatchBoardTasksReturnsBoardTasks()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.BoardTaskList =
        [
            new BoardTask(
                "T-0001",
                "First task",
                TaskStatus.Doing,
                TaskSize.S,
                TaskRisk.Standard,
                100,
                1,
                1,
                [],
                null,
                false,
                null,
                "worker",
                "2026-01-02T00:00:00Z",
                CreatedAt: "2026-01-01T00:00:00Z",
                CompletedAt: null,
                StartedAt: "2026-01-01T12:00:00Z"),
        ];

        // Act
        JsonElement result = Json(harness.Dispatch("board_tasks"));

        // Assert
        Assert.Equal("T-0001", result[0].GetProperty("id").GetString());
        Assert.Equal("First task", result[0].GetProperty("title").GetString());
        Assert.Equal("doing", result[0].GetProperty("status").GetString());
        Assert.Equal("2026-01-01T00:00:00Z", result[0].GetProperty("created_at").GetString());
        Assert.Equal(JsonValueKind.Null, result[0].GetProperty("completed_at").ValueKind);
        Assert.Equal("2026-01-01T12:00:00Z", result[0].GetProperty("started_at").GetString());
        Assert.Equal(["/root"], harness.Boards.Opened);
        Assert.Equal(["board_tasks"], harness.Board.Calls);
    }

    [Fact]
    public void BoardTasksProjectsCreatedCompletedAndEarliestStartedTimestamps()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask created = board.AddTask(new AddTaskRequest
        {
            Title = "Timestamped",
            Acceptance = "done",
            Size = TaskSize.S,
            Touches = ["src/timestamped.cs"],
            Ready = true,
        });
        FleetTask claimed = board.ClaimTask(created.Id, owner: "worker");
        using (FleetDbContext database = board.NewContext())
        {
            TaskEntity entity = database.Tasks.Single(item => item.Id == created.Id);
            entity.CompletedAt = "2026-02-03T04:05:06Z";
            database.SaveChanges();
        }

        // Act
        IReadOnlyList<BoardTask> rows = board.BoardTasks();

        // Assert
        BoardTask row = Assert.Single(rows);
        Assert.Equal(created.CreatedAt, row.CreatedAt);
        Assert.Equal("2026-02-03T04:05:06Z", row.CompletedAt);
        Assert.NotNull(claimed.StartedAt);
        Assert.Equal(claimed.StartedAt, row.StartedAt);
    }

    [Fact]
    public void BoardTasksKeepsEarliestStartedAtWhenTaskIsClaimedAgain()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask created = board.AddTask(new AddTaskRequest
        {
            Title = "Claimed twice",
            Acceptance = "done",
            Size = TaskSize.S,
            Touches = ["src/claimed-twice.cs"],
            Ready = true,
        });
        FleetTask firstClaim = board.ClaimTask(created.Id, owner: "worker");
        using (FleetDbContext database = board.NewContext())
        {
            database.Events.Add(new EventEntity
            {
                TaskId = created.Id,
                At = "2999-01-01T00:00:00Z",
                Kind = "claimed",
                Actor = "second-worker",
                DataJson = "{}",
            });
            database.SaveChanges();
        }

        // Act
        IReadOnlyList<BoardTask> rows = board.BoardTasks();

        // Assert
        BoardTask row = Assert.Single(rows);
        Assert.NotNull(firstClaim.StartedAt);
        Assert.Equal(firstClaim.StartedAt, row.StartedAt);
        Assert.NotEqual("2999-01-01T00:00:00Z", row.StartedAt);
    }

    // -- context --

    [Fact]
    public void DispatchContextUninitializedReportsUnknownFacts()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("context"));

        // Assert
        Assert.False(result.GetProperty("initialized").GetBoolean());
        Assert.False(result.TryGetProperty("goal", out _));
        Assert.Equal(JsonValueKind.Null, result.GetProperty("board").ValueKind);
        Assert.Equal(0, result.GetProperty("rule_count").GetInt32());
        Assert.Equal(0, result.GetProperty("postmortem_count").GetInt32());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("rule_review").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("board_review").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("git").GetProperty("branch").ValueKind);
        Assert.Empty(result.GetProperty("git").GetProperty("recent_commits").EnumerateArray());
        Assert.Equal(0, result.GetProperty("repo").GetProperty("tracked_files").GetInt32());
        var text = result.GetProperty("text").GetString()!;
        Assert.Contains("Board: not initialized (no fleet record)", text, StringComparison.Ordinal);
        Assert.Contains("Branch: unknown @ unknown", text, StringComparison.Ordinal);
        Assert.Contains("Last commit: none", text, StringComparison.Ordinal);
        Assert.Contains("Working tree:\nclean", text, StringComparison.Ordinal);
        Assert.Contains("Diff stat:\nnone", text, StringComparison.Ordinal);
        Assert.Contains("Recent commits:\nnone", text, StringComparison.Ordinal);
        Assert.Contains("Tracked files: 0", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Goal:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void DispatchContextWithoutGoalFileOmitsGoal()
    {
        // Arrange
        using var repo = new TempRepo();
        var git = new SystemGitProbe();
        IProcessRunner runner = TestProcesses.Runner();
        var clock = new SystemClock();
        var factory = new FleetEngineFactory(
            new FleetRootPaths(TestFiles.FileSystem),
            new FleetGitRunner(git),
            new SystemEngineProcesses(runner),
            new SystemEngineEnvironment(),
            new FleetCapacityProbe(git, TestFiles.FileSystem, clock),
            new FleetConfigLoader(TestFiles.FileSystem),
            clock,
            runner,
            new SystemDeliveryProcess(runner, git),
            git,
            git,
            TestFiles.FileSystem);
        IEngine engine = factory.Create(repo.Root);

        // Act
        JsonElement result = Json(engine.Dispatch("context", default));

        // Assert
        Assert.False(File.Exists(Path.Combine(repo.Root, FleetRoot.FleetDir, "GOAL.md")));
        Assert.True(result.GetProperty("initialized").GetBoolean());
        Assert.Equal("main", result.GetProperty("git").GetProperty("branch").GetString());
        Assert.False(result.TryGetProperty("goal", out _));
        var text = result.GetProperty("text").GetString()!;
        Assert.Contains("Board:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Goal:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void DispatchContextInitializedCollectsFactsAndTruncates()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Paths.BoardExists = true;
        harness.Board.Status = MakeStatus(
            new StatusCounts { Backlog = 2, Ready = 1 },
            capacityReason: "tight");
        harness.Rules.Rules = [MakeRule()];
        harness.Postmortems.Items = [MakePostmortem()];
        harness.RuleReviews.StatusResult = MakeRuleReviewStatus(due: false);
        harness.BoardReviews.StatusResult = MakeBoardReviewStatus(due: false);
        harness.Git.OutQueue.Enqueue(_ => "main");
        harness.Git.OutQueue.Enqueue(_ => "abc123");
        harness.Git.OutQueue.Enqueue(_ => " M file.cs");
        harness.Git.OutQueue.Enqueue(_ => "one\ntwo");
        harness.Git.OutQueue.Enqueue(_ => "abc123\tauthor\tnow\tmessage");
        harness.Git.OutQueue.Enqueue(_ => new string('d', 5_000));
        harness.Git.ListPathsHandler = (_, _) => new PathListing(3, ["a.cs", "b.cs"]);

        // Act
        JsonElement result = Json(harness.Dispatch("context"));

        // Assert
        Assert.True(result.GetProperty("initialized").GetBoolean());
        Assert.False(result.TryGetProperty("goal", out _));
        Assert.Equal(2, result.GetProperty("board").GetProperty("counts").GetProperty("backlog").GetInt32());
        Assert.Equal("main", result.GetProperty("git").GetProperty("branch").GetString());
        Assert.Equal("abc123", result.GetProperty("git").GetProperty("head").GetString());
        Assert.Equal(2, result.GetProperty("git").GetProperty("recent_commits").GetArrayLength());
        Assert.Equal(3, result.GetProperty("repo").GetProperty("tracked_files").GetInt32());
        Assert.Equal(1, result.GetProperty("rule_count").GetInt32());
        Assert.Equal("Rule", result.GetProperty("rules")[0].GetProperty("title").GetString());
        Assert.Equal(1, result.GetProperty("postmortem_count").GetInt32());
        Assert.Equal("Outage", result.GetProperty("postmortems")[0].GetProperty("title").GetString());
        Assert.False(result.GetProperty("rule_review").GetProperty("due").GetBoolean());

        var text = result.GetProperty("text").GetString()!;
        Assert.Contains("Board: backlog 2 · ready 1", text, StringComparison.Ordinal);
        Assert.Contains("Capacity: tight", text, StringComparison.Ordinal);
        Assert.Contains("Tracked files: 3", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Goal:", text, StringComparison.Ordinal);
        Assert.Contains(new string('d', 4_000) + "\n…", text, StringComparison.Ordinal);
    }

    [Fact]
    public void DispatchContextInitializedEmptyBoardUsesEmptyLine()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Paths.BoardExists = true;
        harness.Board.Status = MakeStatus(capacityReason: string.Empty);

        // Act
        var text = Json(harness.Dispatch("context")).GetProperty("text").GetString()!;

        // Assert
        Assert.Contains("Board: empty board", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Capacity:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void DispatchContextStatusWithoutCapacityOmitsCapacityLine()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Paths.BoardExists = true;
        harness.Board.Status = MakeStatus();

        // Act
        var text = Json(harness.Dispatch("context")).GetProperty("text").GetString()!;

        // Assert
        Assert.DoesNotContain("Capacity:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void DispatchContextSwapsGitAndPathFailuresForEmptyFacts()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Git.OutQueue.Enqueue(_ => throw new FleetException("git failed", "git"));
        harness.Git.OutQueue.Enqueue(_ => throw new InvalidOperationException("git crashed"));
        harness.Git.OutQueue.Enqueue(_ => " M file.cs");
        harness.Git.OutQueue.Enqueue(_ => "one");
        harness.Git.OutQueue.Enqueue(_ => "last");
        harness.Git.OutQueue.Enqueue(_ => "diff");
        harness.Git.ListPathsHandler = (_, _) => throw new InvalidOperationException("listing failed");

        // Act
        JsonElement result = Json(harness.Dispatch("context"));

        // Assert
        Assert.Equal(JsonValueKind.Null, result.GetProperty("git").GetProperty("branch").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("git").GetProperty("head").ValueKind);
        Assert.Equal("M file.cs", result.GetProperty("git").GetProperty("status").GetString());
        Assert.Equal("one", result.GetProperty("git").GetProperty("recent_commits")[0].GetString());
        Assert.Equal(0, result.GetProperty("repo").GetProperty("tracked_files").GetInt32());
        Assert.Contains("Working tree:\nM file.cs", result.GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DispatchContextDoesNotSwallowUnexpectedGitFailures()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Git.OutQueue.Enqueue(_ => throw new ArgumentException("unexpected"));

        // Act
        Exception exception = Record.Exception(() => harness.Dispatch("context"));

        // Assert
        ArgumentException argumentException = Assert.IsType<ArgumentException>(exception);
        Assert.Equal("unexpected", argumentException.Message);
    }

    // -- needs_tick / loop --

    [Fact]
    public void DispatchNeedsTickForwardsForceAndReportsPaused()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Loop.StatusResult = MakeStatus(
            needsTick: true,
            reasons: ["ready"],
            paused: true,
            pausedReason: "maintenance");

        // Act
        JsonElement result = Json(harness.Dispatch("needs_tick", Parse("{\"force\":true}")));

        // Assert
        Assert.True(harness.Loop.LastForce);
        Assert.True(result.GetProperty("needs_tick").GetBoolean());
        Assert.True(result.GetProperty("paused").GetBoolean());
        Assert.Equal("maintenance", result.GetProperty("paused_reason").GetString());
        Assert.Equal("ready", result.GetProperty("reasons")[0].GetString());
    }

    [Fact]
    public void DispatchNeedsTickDefaultsForceToFalse()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("needs_tick");

        // Assert
        Assert.False(harness.Loop.LastForce);
    }

    [Fact]
    public void DispatchLoopDecisionParsesFullObservation()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch(
            "loop_decision",
            Parse("""
            {
              "force": true,
              "context_tokens": 123,
              "compaction_failed": true,
              "session": {
                "exists": false,
                "busy": 9007199254740991,
                "idle": 5,
                "pending_forms": 2,
                "form_title": "Pick one",
                "last_message_type": "assistant",
                "last_message_text": "done"
              }
            }
            """)));

        // Assert
        Assert.Equal("tick", result.GetProperty("action").GetString());
        LoopObservation observation = harness.Loop.LastObservation!;
        Assert.True(observation.Force);
        Assert.Equal(123, observation.ContextTokens);
        Assert.True(observation.CompactionFailed);
        Assert.False(observation.SessionExists);
        Assert.Equal(9_007_199_254_740_991, observation.SessionBusyAt);
        Assert.Equal(5, observation.SessionIdleAt);
        Assert.Equal(2, observation.PendingForms);
        Assert.Equal("Pick one", observation.FormTitle);
        Assert.Equal("assistant", observation.LastMessageType);
        Assert.Equal("done", observation.LastMessageText);
    }

    [Fact]
    public void DispatchLoopDecisionDefaultsObservation()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("loop_decision");

        // Assert
        LoopObservation observation = harness.Loop.LastObservation!;
        Assert.False(observation.Force);
        Assert.Null(observation.ContextTokens);
        Assert.False(observation.CompactionFailed);
        Assert.True(observation.SessionExists);
        Assert.Null(observation.SessionBusyAt);
        Assert.Null(observation.SessionIdleAt);
        Assert.Equal(0, observation.PendingForms);
        Assert.Null(observation.FormTitle);
        Assert.Null(observation.LastMessageType);
        Assert.Null(observation.LastMessageText);
    }

    [Fact]
    public void DispatchLoopDecisionNonObjectSessionUsesDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("loop_decision", Parse("{\"session\":5}"));

        // Assert
        LoopObservation observation = harness.Loop.LastObservation!;
        Assert.True(observation.SessionExists);
        Assert.Equal(0, observation.PendingForms);
    }

    [Fact]
    public void DispatchLoopDecisionInvalidBusyTimestampIsRejected()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("loop_decision", Parse("{\"session\":{\"busy\":\"soon\"}}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("busy must be an integer", fleetException.Message);
        Assert.Equal("invalid_params", fleetException.Code);
    }

    [Fact]
    public void DispatchLoopTickDefaultsFromObservation()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("loop_tick", Parse("{\"session\":{\"pending_forms\":1}}"));

        // Assert
        Assert.False(harness.Loop.LastSuccess);
        Assert.True(harness.Loop.LastWaiting);
        Assert.False(harness.Loop.LastContextError);
        Assert.Null(harness.Loop.LastError);
    }

    [Fact]
    public void DispatchLoopTickExplicitFlagsWinAndParseContextError()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "loop_tick",
            Parse("{\"success\":true,\"waiting_for_user\":false,\"context_error\":false,\"error\":\"boom\"}"));

        // Assert
        Assert.True(harness.Loop.LastSuccess);
        Assert.False(harness.Loop.LastWaiting);
        Assert.False(harness.Loop.LastContextError);
        Assert.Equal("boom", harness.Loop.LastError);
    }

    [Theory]
    [InlineData("context overflow")]
    [InlineData("TOKEN limit")]
    [InlineData("too long")]
    [InlineData("maximum")]
    [InlineData("compact")]
    [InlineData("overflow")]
    [InlineData("length")]
    public void DispatchLoopTickDetectsContextErrors(string error)
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("loop_tick", Parse($"{{\"error\":\"{error}\"}}"));

        // Assert
        Assert.True(harness.Loop.LastContextError);
    }

    [Fact]
    public void DispatchLoopTickTreatsBenignErrorAsNotContextRelated()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("loop_tick", Parse("{\"error\":\"network down\"}"));

        // Assert
        Assert.False(harness.Loop.LastContextError);
    }

    [Fact]
    public void DispatchLoopTickTreatsBlankErrorAsNotContextRelated()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("loop_tick", Parse("{\"error\":\"   \"}"));

        // Assert
        Assert.False(harness.Loop.LastContextError);
    }

    [Fact]
    public void DispatchLoopStatusForwardsObservation()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("loop_status", Parse("{\"context_tokens\":10}")));

        // Assert
        Assert.Equal(10, harness.Loop.LastObservation!.ContextTokens);
        Assert.Equal(1, result.GetProperty("ticks").GetInt32());
    }

    [Fact]
    public void DispatchLoopResetReturnsStatusInfo()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("loop_reset"));

        // Assert
        Assert.Equal(1, result.GetProperty("ticks").GetInt32());
    }

    [Fact]
    public void DispatchLoopPreflightReportsInitializationAndPause()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Paths.BoardExists = true;
        harness.Loop.PausedResult = true;

        // Act
        JsonElement preflight = Json(harness.Dispatch("loop_preflight"));

        // Assert
        Assert.True(preflight.GetProperty("initialized").GetBoolean());
        Assert.True(preflight.GetProperty("paused").GetBoolean());
    }

    [Fact]
    public void DispatchLoopPauseReportsPaused()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("loop_pause"));

        // Assert
        Assert.True(result.GetProperty("paused").GetBoolean());
    }

    [Fact]
    public void DispatchLoopResumeReportsActive()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("loop_resume"));

        // Assert
        Assert.False(result.GetProperty("paused").GetBoolean());
    }

    [Fact]
    public void DispatchLoopTickerClaimWithoutBoardReturnsFalse()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        var claimed = (bool)harness.Dispatch("loop_ticker", Parse("{\"action\":\"claim\"}"));

        // Assert
        Assert.False(claimed);
        Assert.Null(harness.Ticker.LastOwner);
    }

    [Fact]
    public void DispatchLoopTickerClaimWithoutOwnerThrows()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Paths.BoardExists = true;

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("loop_ticker", Parse("{\"action\":\"claim\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("missing owner", fleetException.Message);
    }

    [Fact]
    public void DispatchLoopTickerClaimUsesExplicitPid()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Paths.BoardExists = true;
        harness.Ticker.ClaimResult = true;

        // Act
        var claimed = (bool)harness.Dispatch(
            "loop_ticker",
            Parse("{\"action\":\"claim\",\"owner\":\"worker\",\"pid\":99}"));

        // Assert
        Assert.True(claimed);
        Assert.Equal("worker", harness.Ticker.LastOwner);
        Assert.Equal(99, harness.Ticker.LastPid);
    }

    [Fact]
    public void DispatchLoopTickerClaimUsesEnvironmentPid()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Paths.BoardExists = true;
        harness.Ticker.ClaimResult = true;

        // Act
        _ = harness.Dispatch("loop_ticker", Parse("{\"action\":\"claim\",\"owner\":\"worker\"}"));

        // Assert
        Assert.Equal(harness.Environment.ProcessId, harness.Ticker.LastPid);
    }

    [Fact]
    public void DispatchLoopTickerReleaseForwardsOwner()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Paths.BoardExists = true;
        harness.Ticker.ReleaseResult = true;

        // Act
        var released = (bool)harness.Dispatch(
            "loop_ticker",
            Parse("{\"action\":\"release\",\"owner\":\"worker\"}"));

        // Assert
        Assert.True(released);
        Assert.Equal("worker", harness.Ticker.LastOwner);
    }

    [Fact]
    public void DispatchLoopTickerRejectsInvalidAction()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Paths.BoardExists = true;

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("loop_ticker", Parse("{\"action\":\"steal\",\"owner\":\"worker\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("invalid_params", fleetException.Code);
        Assert.Equal("ticker action must be claim or release", fleetException.Message);
    }

    // -- sync --

    [Fact]
    public void DispatchSyncPlanDefaultDoesNotBuildConfig()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("sync_plan"));

        // Assert
        Assert.True(harness.Sync.PlanCalled);
        Assert.Null(harness.Sync.LastPlanConfig);
        Assert.Equal("github", result.GetProperty("provider").GetString());
    }

    [Theory]
    [InlineData("sync_plan")]
    [InlineData("sync_now")]
    public void DispatchSyncRoutesReceiveABoardSourceThatResolvesToTheBoundBoardLazily(string method)
    {
        // Arrange
        var harness = new EngineHarness();
        _ = harness.Dispatch(method, Parse("{}"));
        IBoardSource deferred = harness.Sync.LastBoards!;
        var beforeResolve = harness.Board.Recorder.Opens;

        // Act
        Exception error = Record.Exception(() => deferred.Open("root"));

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(0, beforeResolve);
        Assert.Equal(1, harness.Board.Recorder.Opens);
    }

    [Fact]
    public void DispatchSyncPlanExplicitFlatConfigIsNormalized()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "sync_plan",
            Parse("""
            {
              "provider": " GitHub ",
              "mode": " pull ",
              "board": {"owner": "o", "repo": "r", "number": 7, "name": "n", "url": "u"},
              "mapping": {" Ready ": "To Do", "": "skip", "Review": null},
              "import_new": false,
              "export_new": true,
              "close_remote_on_done": true,
              "conflict_policy": "block",
              "enabled": true
            }
            """));

        // Assert
        FleetSyncConfig config = harness.Sync.LastPlanConfig!;
        Assert.Equal("github", config.Provider);
        Assert.Equal("import", config.Mode);
        Assert.Equal("o", config.Board.Owner);
        Assert.Equal("r", config.Board.Repo);
        Assert.Equal(7, config.Board.Number);
        Assert.Equal("n", config.Board.Name);
        Assert.Equal("u", config.Board.Url);
        Assert.Equal("To Do", config.Mapping["ready"]);
        Assert.Null(config.Mapping["review"]);
        Assert.False(config.Mapping.ContainsKey(""));
        Assert.False(config.ImportNew);
        Assert.True(config.ExportNew);
        Assert.True(config.CloseRemoteOnDone);
        Assert.Equal("block", config.ConflictPolicy);
        Assert.True(config.Enabled);
    }

    [Fact]
    public void DispatchSyncPlanNestedMappingNormalizesKeysAndValues()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "sync_plan",
            Parse("{\"config\":{\"mapping\":{\" Ready \":\"To Do\",\" \":\"skip\",\"Review\":null}}}"));

        // Assert
        FleetSyncConfig config = harness.Sync.LastPlanConfig!;
        Assert.Equal("To Do", config.Mapping["ready"]);
        Assert.False(config.Mapping.ContainsKey(""));
        Assert.Equal(string.Empty, config.Mapping["review"]);
    }

    [Fact]
    public void DispatchSyncPlanFlatFieldsOverrideNestedConfig()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "sync_plan",
            Parse("""
            {
              "config": {
                "provider": "github",
                "mode": "plan",
                "board": {"owner": "nested", "repo": "repo"},
                "mapping": {"ready": "Nested"}
              },
              "provider": "gitlab",
              "mode": "push",
              "board": {"owner": "flat"},
              "mapping": {"doing": "Working"}
            }
            """));

        // Assert
        FleetSyncConfig config = harness.Sync.LastPlanConfig!;
        Assert.Equal("gitlab", config.Provider);
        Assert.Equal("export", config.Mode);
        Assert.Equal("flat", config.Board.Owner);
        Assert.Equal("repo", config.Board.Repo);
        Assert.Equal("Nested", config.Mapping["ready"]);
        Assert.Equal("Working", config.Mapping["doing"]);
    }

    [Fact]
    public void DispatchSyncPlanNestedConfigWithNullBoardAndMapping()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "sync_plan",
            Parse("{\"config\":{\"board\":null,\"mapping\":null},\"board\":{\"repo\":\"only\"}}"));

        // Assert
        FleetSyncConfig config = harness.Sync.LastPlanConfig!;
        Assert.Equal("only", config.Board.Repo);
        Assert.Null(config.Board.Owner);
        Assert.Empty(config.Mapping);
    }

    [Theory]
    [InlineData("{\"provider\":\"\"}", "github")]
    [InlineData("{\"provider\":\"gitlab\"}", "gitlab")]
    public void DispatchSyncPlanNormalizesProviders(string parameters, string expected)
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("sync_plan", Parse(parameters));

        // Assert
        Assert.Equal(expected, harness.Sync.LastPlanConfig!.Provider);
    }

    [Fact]
    public void DispatchSyncPlanRejectsUnsupportedProvider()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("sync_plan", Parse("{\"provider\":\"jira\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("sync_unsupported", fleetException.Code);
        Assert.Contains("unsupported kanban provider 'jira'", fleetException.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "bidirectional")]
    [InlineData("plan", "bidirectional")]
    [InlineData("bidirectional", "bidirectional")]
    [InlineData("pull", "import")]
    [InlineData("import", "import")]
    [InlineData("push", "export")]
    [InlineData("export", "export")]
    public void DispatchSyncPlanNormalizesModes(string mode, string expected)
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("sync_plan", Parse($"{{\"mode\":\"{mode}\"}}"));

        // Assert
        Assert.Equal(expected, harness.Sync.LastPlanConfig!.Mode);
    }

    [Fact]
    public void DispatchSyncPlanRejectsInvalidMode()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("sync_plan", Parse("{\"mode\":\"sideways\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("invalid_params", fleetException.Code);
        Assert.Equal("sync mode must be plan, pull, push, or bidirectional", fleetException.Message);
    }

    [Theory]
    [InlineData("{\"config\":{\"mapping\":5}}")]
    [InlineData("{\"enabled\":{\"nested\":true}}")]
    public void DispatchSyncPlanInvalidConfigurationIsRejected(string parameters)
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("sync_plan", Parse(parameters)));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("invalid_params", fleetException.Code);
        Assert.Equal("invalid sync configuration", fleetException.Message);
    }

    [Fact]
    public void DispatchSyncEnableDefaultsConfirmationToFalse()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("sync_enable", Parse("{\"provider\":\"github\"}"));

        // Assert
        Assert.False(harness.Sync.LastConfirmed);
        Assert.Equal("github", harness.Sync.LastEnableConfig!.Provider);
    }

    [Fact]
    public void DispatchSyncEnableForwardsConfigurationAndConfirmation()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "sync_enable",
            Parse("{\"confirmed\":true,\"provider\":\"gitlab\",\"mode\":\"pull\"}"));

        // Assert
        Assert.True(harness.Sync.LastConfirmed);
        Assert.Equal("gitlab", harness.Sync.LastEnableConfig!.Provider);
        Assert.Equal("import", harness.Sync.LastEnableConfig!.Mode);
    }

    [Fact]
    public void DispatchSyncStatusReturnsStatus()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("sync_status"));

        // Assert
        Assert.Equal("github", result.GetProperty("config").GetProperty("provider").GetString());
    }

    [Fact]
    public void DispatchSyncNowDefaultsDryRunToFalse()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("sync_now");

        // Assert
        Assert.False(harness.Sync.LastDryRun);
    }

    [Fact]
    public void DispatchSyncNowForwardsDryRun()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("sync_now", Parse("{\"dry_run\":true}"));

        // Assert
        Assert.True(harness.Sync.LastDryRun);
    }

    [Fact]
    public void DispatchSyncDisableReturnsStatus()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("sync_disable"));

        // Assert
        Assert.Equal("github", result.GetProperty("config").GetProperty("provider").GetString());
    }

    // -- tool / board / list / show / add / refine / dep --

    [Fact]
    public void DispatchToolBoardReturnsRenderedContentDirectly()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("tool", Parse("{\"name\":\"fleet_board\"}")));

        // Assert
        Assert.Equal("board text", result.GetProperty("content").GetString());
        Assert.Equal("markdown", harness.Board.LastFormat);
    }

    [Fact]
    public void DispatchToolForwardsInputAndReturnsSerializedContent()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Tasks = [MakeTask()];

        // Act
        JsonElement result = Json(harness.Dispatch(
            "tool",
            Parse("{\"name\":\"fleet_list\",\"input\":{\"limit\":1}}")));

        // Assert
        var content = result.GetProperty("content").GetString()!;
        var tasks = JsonElement.Parse(content);
        Assert.Equal(1, tasks.GetArrayLength());
        Assert.Equal(1, harness.Board.LastLimit);
    }

    [Fact]
    public void DispatchToolMergesSessionWhenInputHasNone()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "tool",
            Parse("{\"name\":\"fleet_claim\",\"session\":\"session-1\",\"input\":{\"id\":\"T-0001\"}}"));

        // Assert
        Assert.Equal("session-1", harness.Board.LastSession);
    }

    [Fact]
    public void DispatchToolKeepsInputSessionWhenProvided()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "tool",
            Parse("{\"name\":\"fleet_claim\",\"session\":\"session-1\",\"input\":{\"id\":\"T-0001\",\"session\":\"session-2\"}}"));

        // Assert
        Assert.Equal("session-2", harness.Board.LastSession);
    }

    [Fact]
    public void DispatchToolNonObjectInputUsesEmptyInput()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch(
            "tool",
            Parse("{\"name\":\"fleet_ping\",\"input\":5,\"session\":\"session-1\"}")));

        // Assert
        Assert.Contains("\"ok\": true", result.GetProperty("content").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DispatchToolRejectsMissingName()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(() => harness.Dispatch("tool"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("missing name", fleetException.Message);
    }

    [Fact]
    public void DispatchToolRejectsWrongPrefix()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("tool", Parse("{\"name\":\"board\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("invalid_params", fleetException.Code);
        Assert.Equal("tool name must start with fleet_", fleetException.Message);
    }

    [Fact]
    public void DispatchToolUnknownToolSurfacesUnknownMethod()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("tool", Parse("{\"name\":\"fleet_nope\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_method", fleetException.Code);
    }

    [Fact]
    public void DispatchBoardDefaultsToMarkdown()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("board"));

        // Assert
        Assert.Equal("markdown", result.GetProperty("format").GetString());
        Assert.Equal("board text", result.GetProperty("text").GetString());
        Assert.Equal("markdown", harness.Board.LastFormat);
    }

    [Fact]
    public void DispatchBoardAcceptsTextFormat()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("board", Parse("{\"format\":\"text\"}")));

        // Assert
        Assert.Equal("text", result.GetProperty("format").GetString());
        Assert.Equal("text", harness.Board.LastFormat);
    }

    [Fact]
    public void DispatchListForwardsDefaults()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Tasks = [MakeTask()];

        // Act
        JsonElement result = Json(harness.Dispatch("list"));

        // Assert
        Assert.Null(harness.Board.LastStatusFilter);
        Assert.False(harness.Board.LastReadyFilter);
        Assert.Null(harness.Board.LastLimit);
        Assert.False(harness.Board.LastIncludeArchived);
        Assert.Null(harness.Board.LastOffset);
        Assert.Equal("T-0001", result[0].GetProperty("id").GetString());
    }

    [Fact]
    public void DispatchListForwardsFilters()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Tasks = [MakeTask()];

        // Act
        _ = harness.Dispatch(
            "list",
            Parse("{\"status\":\"doing\",\"ready\":true,\"limit\":5,\"include_archived\":true,\"offset\":2}"));

        // Assert
        Assert.Equal(TaskStatus.Doing, harness.Board.LastStatusFilter);
        Assert.True(harness.Board.LastReadyFilter);
        Assert.Equal(5, harness.Board.LastLimit);
        Assert.True(harness.Board.LastIncludeArchived);
        Assert.Equal(2, harness.Board.LastOffset);
    }

    [Fact]
    public void DispatchListRejectsUnknownStatus()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("list", Parse("{\"status\":\"nope\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("invalid_task", fleetException.Code);
    }

    [Fact]
    public void DispatchListRejectsNonNumericLimit()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("list", Parse("{\"limit\":\"many\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("limit must be an integer", fleetException.Message);
    }

    [Fact]
    public void DispatchListForwardsTagFilter()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("list", Parse("{\"tag\":\"web\"}"));

        // Assert
        Assert.Equal("web", harness.Board.LastTag);
    }

    [Theory]
    [InlineData("{\"tag\":null}")]
    [InlineData("{\"tag\":true}")]
    [InlineData("{\"tag\":5}")]
    [InlineData("{\"tag\":[\"a\"]}")]
    public void DispatchListRejectsNonStringTagBeforeAnyBoardCall(string parameters)
    {
        var harness = new EngineHarness();

        Exception exception = Record.Exception(() => harness.Dispatch("list", Parse(parameters)));

        Assert.Equal("invalid_params", Assert.IsType<FleetException>(exception).Code);
        Assert.Empty(harness.Board.Calls);
    }

    [Fact]
    public void DispatchAddForwardsTags()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("add", Parse("{\"title\":\"T\",\"tags\":[\"a\",\"b\"]}"));

        // Assert
        Assert.Equal(["a", "b"], harness.Board.LastAdd!.Tags!);
    }

    [Fact]
    public void DispatchRefineForwardsEmptyTagsAsClear()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("refine", Parse("{\"id\":\"T-0001\",\"tags\":[]}"));

        // Assert
        Assert.Empty(harness.Board.LastUpdate!.Tags!);
    }

    [Theory]
    [InlineData("{\"id\":\"T-0001\",\"title\":\"x\",\"tags\":null}")]
    [InlineData("{\"id\":\"T-0001\",\"title\":\"x\",\"tags\":\"web\"}")]
    [InlineData("{\"id\":\"T-0001\",\"title\":\"x\",\"tags\":[1]}")]
    public void DispatchRefineRejectsMalformedTagsBeforeAnyBoardCall(string parameters)
    {
        var harness = new EngineHarness();

        Exception exception = Record.Exception(() => harness.Dispatch("refine", Parse(parameters)));

        Assert.Equal("invalid_params", Assert.IsType<FleetException>(exception).Code);
        Assert.Empty(harness.Board.Calls);
        Assert.Null(harness.Board.LastUpdate);
    }

    [Fact]
    public void DispatchAddRejectsNullTagsBeforeAnyBoardCall()
    {
        var harness = new EngineHarness();

        Exception exception = Record.Exception(() => harness.Dispatch("add", Parse("{\"title\":\"T\",\"tags\":null}")));

        Assert.Equal("invalid_params", Assert.IsType<FleetException>(exception).Code);
        Assert.Empty(harness.Board.Calls);
    }

    [Theory]
    [InlineData("{\"title\":\"T\",\"tags\":\"web\"}")]
    [InlineData("{\"title\":\"T\",\"tags\":[1]}")]
    public void DispatchAddRejectsMalformedTags(string parameters)
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(() => harness.Dispatch("add", Parse(parameters)));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("invalid_params", fleetException.Code);
        Assert.Null(harness.Board.LastAdd);
    }

    [Fact]
    public void DispatchShowForwardsIdAndDefaultsReviewsToFalse()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("show", Parse("{\"id\":\"T-0001\"}")));

        // Assert
        Assert.Equal("T-0001", result.GetProperty("id").GetString());
        Assert.False(harness.Board.LastIncludeReviews);
    }

    [Fact]
    public void DispatchShowForwardsReviewsFlag()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("show", Parse("{\"id\":\"T-0002\",\"reviews\":true}"));

        // Assert
        Assert.Equal("T-0002", harness.Board.LastId);
        Assert.True(harness.Board.LastIncludeReviews);
    }

    [Fact]
    public void DispatchShowRejectsMissingId()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(() => harness.Dispatch("show"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("missing id", fleetException.Message);
    }

    [Fact]
    public void DispatchAddDefaultsRequestFields()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("add", Parse("{\"title\":\"New task\"}"));

        // Assert
        AddTaskRequest request = harness.Board.LastAdd!;
        Assert.Equal("New task", request.Title);
        Assert.Equal(string.Empty, request.Body);
        Assert.Equal(string.Empty, request.Acceptance);
        Assert.Null(request.Touches);
        Assert.Equal(TaskSize.S, request.Size);
        Assert.Equal(TaskRisk.Standard, request.Risk);
        Assert.Equal(50, request.Priority);
        Assert.Null(request.Iteration);
        Assert.Null(request.ParentId);
        Assert.Null(request.DependsOn);
        Assert.Null(request.ReviewCount);
        Assert.Null(request.VerifyRequired);
        Assert.False(request.Ready);
        Assert.Equal("opencode", request.Actor);
    }

    [Fact]
    public void DispatchAddForwardsEveryField()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "add",
            Parse("""
            {
              "title": "New task",
              "body": 5,
              "acceptance": true,
              "touches": "src/a, src/b",
              "size": "m",
              "risk": "risky",
              "priority": 100,
              "iteration": 2,
              "parent_id": "T-0000",
              "depends_on": ["T-0001", "", "T-0002"],
              "review_count": 3,
              "verify_required": true,
              "ready": true,
              "actor": "worker"
            }
            """));

        // Assert
        AddTaskRequest request = harness.Board.LastAdd!;
        Assert.Equal("5", request.Body);
        Assert.Equal("true", request.Acceptance);
        Assert.Equal(["src/a", "src/b"], request.Touches!);
        Assert.Equal(TaskSize.M, request.Size);
        Assert.Equal(TaskRisk.Risky, request.Risk);
        Assert.Equal(100, request.Priority);
        Assert.Equal(2, request.Iteration);
        Assert.Equal("T-0000", request.ParentId);
        Assert.Equal(["T-0001", "T-0002"], request.DependsOn!);
        Assert.Equal(3, request.ReviewCount);
        Assert.True(request.VerifyRequired);
        Assert.True(request.Ready);
        Assert.Equal("worker", request.Actor);
    }

    [Fact]
    public void DispatchAddArrayTouchesAndRawJsonBody()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "add",
            Parse("{\"title\":\"T\",\"touches\":[\" a \",\"\",\"b\"],\"body\":{\"a\":1}}"));

        // Assert
        Assert.Equal(["a", "b"], harness.Board.LastAdd!.Touches!);
        Assert.Equal("{\"a\":1}", harness.Board.LastAdd!.Body);
    }

    [Theory]
    [InlineData("{\"title\":\"T\",\"size\":\"huge\"}")]
    [InlineData("{\"title\":\"T\",\"risk\":\"wild\"}")]
    [InlineData("{\"title\":\"T\",\"priority\":\"high\"}")]
    public void DispatchAddRejectsInvalidFields(string parameters)
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("add", Parse(parameters)));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.NotNull(fleetException.Code);
    }

    [Fact]
    public void DispatchRefineForwardsDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("refine", Parse("{\"id\":\"T-0001\"}"));

        // Assert
        Assert.True(harness.Board.LastReady);
        Assert.Equal("opencode", harness.Board.LastActor);
        Assert.Null(harness.Board.LastUpdate!.Title);
        Assert.Null(harness.Board.LastUpdate!.Touches);
    }

    [Fact]
    public void DispatchRefineForwardsChanges()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "refine",
            Parse("""
            {
              "id": "T-0001",
              "ready": false,
              "title": "Better title",
              "acceptance": "accept",
              "touches": "src/a,src/b",
              "size": "l",
              "risk": "trivial",
              "priority": 5,
              "iteration": 4,
              "review_count": 2,
              "verify_required": false,
              "body": "body",
              "actor": "worker"
            }
            """));

        // Assert
        UpdateTaskRequest changes = harness.Board.LastUpdate!;
        Assert.False(harness.Board.LastReady);
        Assert.Equal("worker", harness.Board.LastActor);
        Assert.Equal("Better title", changes.Title);
        Assert.Equal("accept", changes.Acceptance);
        Assert.Equal(["src/a", "src/b"], changes.Touches!);
        Assert.Equal(TaskSize.L, changes.Size);
        Assert.Equal(TaskRisk.Trivial, changes.Risk);
        Assert.Equal(5, changes.Priority);
        Assert.Equal(4, changes.Iteration);
        Assert.Equal(2, changes.ReviewCount);
        Assert.False(changes.VerifyRequired);
        Assert.Equal("body", changes.Body);
        Assert.Equal("worker", changes.Actor);
    }

    [Fact]
    public void DispatchRefineRejectsMissingId()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(() => harness.Dispatch("refine"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("missing id", fleetException.Message);
    }

    [Fact]
    public void DispatchRefineRejectsInvalidSize()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("refine", Parse("{\"id\":\"T-1\",\"size\":\"huge\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.NotNull(fleetException.Code);
    }

    [Fact]
    public void DispatchDependencyForwardsIds()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("dep", Parse("{\"id\":\"T-0001\",\"depends_on\":\"T-0002\"}"));

        // Assert
        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal("T-0002", harness.Board.LastDependsOn);
    }

    [Fact]
    public void DispatchDependencyRejectsMissingTarget()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("dep", Parse("{\"id\":\"T-0001\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("missing depends_on", fleetException.Message);
    }


    // -- claim / task lifecycle --

    [Fact]
    public void DispatchClaimNextReportsNoEligibleTask()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("claim_next"));

        // Assert
        Assert.Equal(JsonValueKind.Null, result.GetProperty("task").ValueKind);
        Assert.Equal("no eligible ready task", result.GetProperty("reason").GetString());
        Assert.Equal("fleet-worker", harness.Board.LastOwner);
        Assert.Null(harness.Board.LastSession);
        Assert.Null(harness.Board.LastLease);
    }

    [Fact]
    public void DispatchClaimNextForwardsOptionsAndReturnsTask()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.ClaimNextResult = MakeTask();

        // Act
        JsonElement result = Json(harness.Dispatch(
            "claim_next",
            Parse("{\"owner\":\"worker\",\"session\":\"session-1\",\"lease_minutes\":30}")));

        // Assert
        Assert.Equal("T-0001", result.GetProperty("task").GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("reason").ValueKind);
        Assert.Equal("worker", harness.Board.LastOwner);
        Assert.Equal("session-1", harness.Board.LastSession);
        Assert.Equal(30, harness.Board.LastLease);
    }

    [Fact]
    public void DispatchClaimForwardsDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("claim", Parse("{\"id\":\"T-0001\"}"));

        // Assert
        Assert.Equal("fleet-worker", harness.Board.LastOwner);
        Assert.Null(harness.Board.LastSession);
        Assert.Null(harness.Board.LastLease);
    }

    [Fact]
    public void DispatchClaimForwardsExplicitValues()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "claim",
            Parse("{\"id\":\"T-0002\",\"owner\":\"worker\",\"session\":\"s\",\"lease_minutes\":5}"));

        // Assert
        Assert.Equal("T-0002", harness.Board.LastId);
        Assert.Equal("worker", harness.Board.LastOwner);
        Assert.Equal("s", harness.Board.LastSession);
        Assert.Equal(5, harness.Board.LastLease);
    }

    [Fact]
    public void DispatchAttachForwardsSession()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("attach", Parse("{\"id\":\"T-0001\",\"session\":\"session-1\"}"));

        // Assert
        Assert.Equal("session-1", harness.Board.LastSession);
    }

    [Fact]
    public void DispatchAttachRejectsMissingSession()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("attach", Parse("{\"id\":\"T-1\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("missing session", fleetException.Message);
    }

    [Fact]
    public void DispatchAttachFileForwardsDecodedContentAndMetadata()
    {
        // Arrange
        var harness = new EngineHarness();
        var content = Convert.ToBase64String(Encoding.UTF8.GetBytes("hello"));

        // Act
        JsonElement result = Json(harness.Dispatch(
            "attach_file",
            Parse($$"""
            {"id":"T-0001","file_name":"notes.txt","media_type":"text/plain","content":"{{content}}"}
            """)));

        // Assert
        AddAttachmentRequest request = harness.Board.LastAttachmentRequest!;
        Assert.Equal("T-0001", request.TaskId);
        Assert.Equal("notes.txt", request.FileName);
        Assert.Equal("text/plain", request.MediaType);
        Assert.Equal("hello"u8.ToArray(), request.Content);
        Assert.Equal("opencode", request.Actor);
        Assert.Equal("A-1", result.GetProperty("id").GetString());
        Assert.Equal("T-0001", result.GetProperty("task_id").GetString());
        Assert.Equal("notes.txt", result.GetProperty("original_file_name").GetString());
        Assert.Equal("text/plain", result.GetProperty("media_type").GetString());
        Assert.Equal(6, result.GetProperty("byte_size").GetInt64());
    }

    [Fact]
    public void DispatchAttachFileWithPathReadsWorktreeFileAndDefaultsName()
    {
        // Arrange
        var harness = new EngineHarness();
        var root = Directory.CreateTempSubdirectory("oc-fleet-attach-").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(root, "shot.png"), [1, 2, 3]);
            harness.Board.WorktreeRoot = root;

            // Act
            _ = harness.Dispatch(
                "attach_file",
                Parse("""{"id":"T-0001","media_type":"image/png","path":"shot.png"}"""));

            // Assert
            AddAttachmentRequest request = harness.Board.LastAttachmentRequest!;
            Assert.Equal("shot.png", request.FileName);
            Assert.Equal(new byte[] { 1, 2, 3 }, request.Content);
            Assert.Equal(1, harness.Board.Calls.Count(call => call == "attach_file"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DispatchAttachFileWithPathAndLabelUsesLabelAsName()
    {
        // Arrange
        var harness = new EngineHarness();
        var root = Directory.CreateTempSubdirectory("oc-fleet-attach-").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(root, "shot.png"), [4]);
            harness.Board.WorktreeRoot = root;

            // Act
            _ = harness.Dispatch(
                "attach_file",
                Parse("""{"id":"T-0001","media_type":"image/png","path":"shot.png","label":"after.png"}"""));

            // Assert
            Assert.Equal("after.png", harness.Board.LastAttachmentRequest!.FileName);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DispatchAttachFileWithPathEscapeNeverAddsAttachment()
    {
        // Arrange
        var harness = new EngineHarness();
        var root = Directory.CreateTempSubdirectory("oc-fleet-attach-").FullName;
        try
        {
            harness.Board.WorktreeRoot = root;

            // Act
            FleetException exception = Assert.Throws<FleetException>(() => harness.Dispatch(
                "attach_file",
                Parse("""{"id":"T-0001","media_type":"image/png","path":"../x.png"}""")));

            // Assert
            Assert.Equal("invalid_attachment_path", exception.Code);
            Assert.DoesNotContain("attach_file", harness.Board.Calls);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("""{"id":"T-0001","file_name":"a.txt","media_type":"text/plain","content":"aGk=","path":"a.txt"}""")]
    [InlineData("""{"id":"T-0001","file_name":"a.txt","media_type":"text/plain"}""")]
    public void DispatchAttachFileNeedsExactlyOneSource(string json)
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        FleetException exception = Assert.Throws<FleetException>(() => harness.Dispatch("attach_file", Parse(json)));

        // Assert
        Assert.Equal("invalid_params", exception.Code);
        Assert.DoesNotContain("attach_file", harness.Board.Calls);
    }

    [Fact]
    public void DispatchAttachFileWithContentAndNoNameIsRejected()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        FleetException exception = Assert.Throws<FleetException>(() => harness.Dispatch(
            "attach_file",
            Parse("""{"id":"T-0001","media_type":"text/plain","content":"aGk="}""")));

        // Assert
        Assert.Equal("invalid_params", exception.Code);
    }

    [Fact]
    public void DispatchAttachFileWithInvalidBase64IsRejected()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        FleetException exception = Assert.Throws<FleetException>(() => harness.Dispatch(
            "attach_file",
            Parse("""{"id":"T-0001","file_name":"a.txt","media_type":"text/plain","content":"!!"}""")));

        // Assert
        Assert.Equal("content must be base64", exception.Message);
    }

    [Fact]
    public void DispatchAttachmentsForwardsTaskIdAndReturnsMetadata()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.AttachmentList = [MakeAttachment()];

        // Act
        JsonElement result = Json(harness.Dispatch("attachments", Parse("{\"id\":\"T-0001\"}")));

        // Assert
        Assert.Equal(["attachments"], harness.Board.Calls);
        Assert.Equal("T-0001", harness.Board.LastId);
        JsonElement item = Assert.Single(result.EnumerateArray());
        Assert.Equal("notes.txt", item.GetProperty("original_file_name").GetString());
        Assert.Equal("text/plain", item.GetProperty("media_type").GetString());
    }

    [Fact]
    public void DispatchOpenAttachmentForwardsIdsAndReturnsBase64Content()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.AttachmentContent = "hello"u8.ToArray();

        // Act
        JsonElement result = Json(harness.Dispatch(
            "open_attachment",
            Parse("{\"id\":\"T-0001\",\"attachment_id\":\"A-1\"}")));

        // Assert
        Assert.Equal(["get_attachment", "open_attachment"], harness.Board.Calls);
        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal("A-1", harness.Board.LastAttachmentId);
        Assert.Equal("A-1", result.GetProperty("attachment").GetProperty("id").GetString());
        Assert.Equal(
            "hello",
            Encoding.UTF8.GetString(Convert.FromBase64String(
                result.GetProperty("content_base64").GetString()!)));
    }

    [Fact]
    public void DispatchRemoveAttachmentForwardsIdsAndActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch(
            "remove_attachment",
            Parse("{\"id\":\"T-0001\",\"attachment_id\":\"A-1\"}")));

        // Assert
        Assert.Equal(["remove_attachment"], harness.Board.Calls);
        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal("A-1", harness.Board.LastAttachmentId);
        Assert.Equal("opencode", harness.Board.LastActor);
        Assert.True(result.GetProperty("removed").GetBoolean());
        Assert.Equal("A-1", result.GetProperty("attachment_id").GetString());
    }

    [Fact]
    public void DispatchAttachFileRejectsMalformedBase64()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch(
                "attach_file",
                Parse("""
                {"id":"T-0001","file_name":"notes.txt","media_type":"text/plain","content":"not base64!"}
                """)));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("invalid_params", fleetException.Code);
        Assert.Equal("content must be base64", fleetException.Message);
        Assert.Empty(harness.Board.Calls);
    }

    [Fact]
    public void DispatchShowIncludesForwardedAttachmentMetadata()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Task = MakeTask() with
        {
            Attachments = [MakeAttachment()],
            AttachmentCount = 1,
        };

        // Act
        JsonElement result = Json(harness.Dispatch("show", Parse("{\"id\":\"T-0001\"}")));

        // Assert
        Assert.True(harness.Board.LastIncludeAttachments);
        Assert.Equal(1, result.GetProperty("attachment_count").GetInt32());
        Assert.Equal(1, result.GetProperty("attachments").GetArrayLength());
        Assert.Equal(
            "notes.txt",
            result.GetProperty("attachments")[0].GetProperty("display_name").GetString());
    }

    [Fact]
    public void DispatchShowReportsZeroAttachmentsForATaskWithoutAny()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Task = MakeTask() with
        {
            Attachments = [],
            AttachmentCount = 0,
        };

        // Act
        JsonElement result = Json(harness.Dispatch("show", Parse("{\"id\":\"T-0001\"}")));

        // Assert
        Assert.Equal(0, result.GetProperty("attachment_count").GetInt32());
        Assert.Equal(0, result.GetProperty("attachments").GetArrayLength());
    }

    [Fact]
    public void DispatchHeartbeatDefaultsMinutesToNull()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("heartbeat", Parse("{\"id\":\"T-0001\"}"));

        // Assert
        Assert.Null(harness.Board.LastMinutes);
    }

    [Fact]
    public void DispatchHeartbeatForwardsMinutes()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("heartbeat", Parse("{\"id\":\"T-0001\",\"minutes\":10}"));

        // Assert
        Assert.Equal(10, harness.Board.LastMinutes);
    }

    [Theory]
    [InlineData("red", TddKind.Red)]
    [InlineData("green", TddKind.Green)]
    [InlineData("tdd_map", TddKind.Map)]
    [InlineData("tdd_revert", TddKind.Revert)]
    [InlineData("tdd_skip", TddKind.Skip)]
    public void DispatchTddRecordsForwardPayloadToTheBoard(string method, TddKind kind)
    {
        // Arrange
        var harness = new EngineHarness();
        JsonElement parameters = Parse(
            "{\"id\":\"T-0001\",\"command\":\"dotnet test\",\"tests\":[\"A.B\"],\"reason\":\"why\",\"actor\":\"w2\"}");

        // Act
        _ = harness.Dispatch(method, parameters);

        // Assert
        TddRecordRequest recorded = harness.Board.LastTdd!;
        Assert.Equal(kind, recorded.Kind);
        Assert.Equal("dotnet test", recorded.Command);
        Assert.Equal(["A.B"], recorded.Tests);
        Assert.Equal("why", recorded.Reason);
        Assert.Equal("w2", recorded.Actor);
    }

    [Fact]
    public void DispatchTddRecordDefaultsOptionalFields()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("tdd_skip", Parse("{\"id\":\"T-0001\"}"));

        // Assert
        TddRecordRequest recorded = harness.Board.LastTdd!;
        Assert.Equal(string.Empty, recorded.Command);
        Assert.Empty(recorded.Tests);
        Assert.Equal("worker", recorded.Actor);
    }

    [Fact]
    public void DispatchCheckpointForwardsDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("checkpoint", Parse("{\"id\":\"T-0001\",\"note\":\"note\"}"));

        // Assert
        Assert.Equal(string.Empty, harness.Board.LastNext);
        Assert.Equal("worker", harness.Board.LastActor);
        Assert.True(harness.Board.LastExtendLease);
    }

    [Fact]
    public void DispatchCheckpointForwardsOptions()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "checkpoint",
            Parse("{\"id\":\"T-0001\",\"note\":\"note\",\"next\":\"next\",\"actor\":\"a\",\"extend_lease\":false}"));

        // Assert
        Assert.Equal("next", harness.Board.LastNext);
        Assert.Equal("a", harness.Board.LastActor);
        Assert.False(harness.Board.LastExtendLease);
    }

    [Fact]
    public void DispatchCheckpointRejectsMissingNote()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("checkpoint", Parse("{\"id\":\"T-1\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("missing note", fleetException.Message);
    }

    [Fact]
    public void DispatchCheckpointRejectsInvalidArchitectDecisionWithoutBoardCalls()
    {
        // Arrange
        var harness = new EngineHarness();
        JsonElement parameters = Parse(JsonSerializer.Serialize(new
        {
            id = "T-0001",
            note = "ARCHITECT DECIDED tok\nDECISION: MAYBE\nWHY: x\nSTATUS: DONE",
        }));

        // Act
        Exception exception = Record.Exception(() => harness.Dispatch("checkpoint", parameters));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal(
            "architect decision rejected: DECISION must be exactly one of DESIGN, NO_DESIGN_NEEDED, SPLIT, NEEDS_DECISION; got 'MAYBE'",
            fleetException.Message);
        Assert.Empty(harness.Board.Calls);
    }

    [Fact]
    public void DispatchCheckpointRecordsValidArchitectDecision()
    {
        // Arrange
        var harness = new EngineHarness();
        const string note = "ARCHITECT DECIDED tok\n" + ArchitectReplyValidatorTests.ValidDesign;
        JsonElement parameters = Parse(JsonSerializer.Serialize(new { id = "T-0001", note }));

        // Act
        _ = harness.Dispatch("checkpoint", parameters);

        // Assert
        Assert.Equal(note, harness.Board.LastNote);
    }

    [Fact]
    public void DispatchCheckpointLeavesOrdinaryNotesUnvalidated()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("checkpoint", Parse("{\"id\":\"T-0001\",\"note\":\"ARCHITECT RUNNING tok\"}"));

        // Assert
        Assert.Equal("ARCHITECT RUNNING tok", harness.Board.LastNote);
    }

    [Fact]
    public void DispatchHandoffForwardsNoteAndNext()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "handoff",
            Parse("{\"id\":\"T-0001\",\"note\":\"state\",\"next\":\"step\"}"));

        // Assert
        Assert.Equal("state", harness.Board.LastNote);
        Assert.Equal("step", harness.Board.LastNext);
    }

    [Fact]
    public void DispatchHandoffRejectsMissingNext()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("handoff", Parse("{\"id\":\"T-1\",\"note\":\"n\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("missing next", fleetException.Message);
    }

    [Fact]
    public void DispatchSubmitForwardsDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("submit", Parse("{\"id\":\"T-0001\"}"));

        // Assert
        Assert.Equal(string.Empty, harness.Board.LastSummary);
        Assert.Null(harness.Board.LastHead);
        Assert.Equal(string.Empty, harness.Board.LastEvidence);
        Assert.Empty(harness.Board.LastTests!);
    }

    [Fact]
    public void DispatchSubmitForwardsEvidence()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "submit",
            Parse("""
            {
              "id": "T-0001",
              "summary": "done",
              "head": "abc123",
              "evidence": "proof",
              "tests": ["dotnet test", "", "format"]
            }
            """));

        // Assert
        Assert.Equal("done", harness.Board.LastSummary);
        Assert.Equal("abc123", harness.Board.LastHead);
        Assert.Equal("proof", harness.Board.LastEvidence);
        Assert.Equal(["dotnet test", "format"], harness.Board.LastTests!);
    }

    [Fact]
    public void DispatchReviewForwardsDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("review", Parse("{\"id\":\"T-0001\",\"family\":\"primary\",\"verdict\":\"approve\"}"));

        // Assert
        Assert.Equal("primary", harness.Board.LastFamily);
        Assert.Equal(ReviewVerdict.Approve, harness.Board.LastVerdict);
        Assert.Null(harness.Board.LastModel);
        Assert.Equal(string.Empty, harness.Board.LastSummary);
        Assert.Equal(string.Empty, harness.Board.LastFindings);
        Assert.Null(harness.Board.LastSession);
    }

    [Fact]
    public void DispatchReviewForwardsEveryField()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "review",
            Parse("""
            {
              "id": "T-0001",
              "family": "secondary",
              "verdict": "block",
              "model": "review-model",
              "summary": "summary",
              "findings": "findings",
              "session": "session-1"
            }
            """));

        // Assert
        Assert.Equal("secondary", harness.Board.LastFamily);
        Assert.Equal(ReviewVerdict.Block, harness.Board.LastVerdict);
        Assert.Equal("review-model", harness.Board.LastModel);
        Assert.Equal("summary", harness.Board.LastSummary);
        Assert.Equal("findings", harness.Board.LastFindings);
        Assert.Equal("session-1", harness.Board.LastSession);
    }

    [Fact]
    public void DispatchVerifyForwardsDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("verify", Parse("{\"id\":\"T-0001\",\"status\":\"pass\"}"));

        // Assert
        Assert.Equal(VerificationStatus.Pass, harness.Board.LastVerification);
        Assert.Equal(string.Empty, harness.Board.LastEvidence);
        Assert.Null(harness.Board.LastSession);
    }

    [Fact]
    public void DispatchVerifyForwardsEvidence()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "verify",
            Parse("{\"id\":\"T-0001\",\"status\":\"fail\",\"evidence\":\"broken\",\"session\":\"s\"}"));

        // Assert
        Assert.Equal(VerificationStatus.Fail, harness.Board.LastVerification);
        Assert.Equal("broken", harness.Board.LastEvidence);
        Assert.Equal("s", harness.Board.LastSession);
    }

    [Fact]
    public void DispatchFinishForwardsDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("finish", Parse("{\"id\":\"T-0001\"}"));

        // Assert
        Assert.Equal(string.Empty, harness.Board.LastSummary);
        Assert.Null(harness.Board.LastDegradedReview);
        Assert.False(harness.Board.LastFinishForce);
    }

    [Fact]
    public void DispatchFinishForwardsOptions()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "finish",
            Parse("{\"id\":\"T-0001\",\"summary\":\"done\",\"degraded_review\":\"no reviewer\",\"force\":true}"));

        // Assert
        Assert.Equal("done", harness.Board.LastSummary);
        Assert.Equal("no reviewer", harness.Board.LastDegradedReview);
        Assert.True(harness.Board.LastFinishForce);
    }

    // Test kind: collaboration through the recording command port.
    [Fact]
    public void DispatchDeliverForwardsBaseBranch()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("deliver", Parse("{\"id\":\"T-0001\",\"base_branch\":\"main\"}"));

        // Assert
        Assert.Equal("main", harness.Board.LastDeliverBase);
    }

    [Fact]
    public void DispatchDeliverDefaultsActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("deliver", Parse("{\"id\":\"T-0001\"}"));

        // Assert
        Assert.Equal("opencode", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchDeliveryDefaultsActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("delivery", Parse("{\"id\":\"T-0001\"}"));

        // Assert
        Assert.Equal("opencode", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchDeliveryForwardsActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("delivery", Parse("{\"id\":\"T-0001\",\"actor\":\"worker\"}"));

        // Assert
        Assert.Equal("worker", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchDeliveryStatusForwardsTaskId()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        var result = harness.Dispatch("delivery_status", Parse("{\"id\":\"T-0001\"}"));

        // Assert
        DeliveryStatusReadModel model = Assert.IsType<DeliveryStatusReadModel>(result);
        Assert.Equal("T-0001", model.Delivery?.TaskId);
        Assert.Contains("delivery_status", harness.Board.Calls);
        Assert.Equal("T-0001", harness.Board.LastId);
    }

    [Fact]
    public void DispatchDeliveryListReturnsDeliveryList()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        var result = harness.Dispatch("delivery_list", Parse("{}"));

        // Assert
        DeliveryListReadModel model = Assert.IsType<DeliveryListReadModel>(result);
        Assert.Single(model.Deliveries);
        Assert.Contains("delivery_list", harness.Board.Calls);
    }

    [Fact]
    public void DispatchDeliveryReviewForwardsFields()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "delivery_review",
            Parse("{\"id\":\"T-0001\",\"verdict\":\"approve_with_notes\",\"reviewer\":\"reviewer\"}"));

        // Assert
        Assert.Equal(ReviewVerdict.ApproveWithNotes, harness.Board.LastVerdict);
        Assert.Equal("reviewer", harness.Board.LastReviewer);
        Assert.Equal(string.Empty, harness.Board.LastSummary);
        Assert.Equal("opencode", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchDeliveryReviewForwardsActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "delivery_review",
            Parse("{\"id\":\"T-0001\",\"verdict\":\"approve\",\"reviewer\":\"r\",\"actor\":\"worker\"}"));

        // Assert
        Assert.Equal("worker", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchMergePrDefaultsActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("merge_pr", Parse("{\"id\":\"T-0001\"}"));

        // Assert
        Assert.Equal("opencode", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchMergePrForwardsActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("merge_pr", Parse("{\"id\":\"T-0001\",\"actor\":\"worker\"}"));

        // Assert
        Assert.Equal("worker", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchIntegrateForwardsDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("integrate");

        // Assert
        Assert.Null(harness.Board.LastIntegrateTasks);
        Assert.False(harness.Board.LastAuto);
        Assert.Null(harness.Board.LastTest);
        Assert.Null(harness.Board.LastPromote);
        Assert.True(harness.Board.LastConflictTasks);
        Assert.Equal("opencode", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchIntegrateForwardsOptions()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "integrate",
            Parse("""
            {
              "tasks": ["T-0001", ""],
              "auto": true,
              "test": "dotnet test",
              "promote": false,
              "create_conflict_tasks": false,
              "actor": "worker"
            }
            """));

        // Assert
        Assert.Equal(["T-0001"], harness.Board.LastIntegrateTasks!);
        Assert.True(harness.Board.LastAuto);
        Assert.Equal("dotnet test", harness.Board.LastTest);
        Assert.False(harness.Board.LastPromote);
        Assert.False(harness.Board.LastConflictTasks);
        Assert.Equal("worker", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchGcForwardsDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("gc");

        // Assert
        Assert.False(harness.Board.LastGcForce);
        Assert.False(harness.Board.LastDryRun);
        Assert.Equal("opencode", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchGcForwardsOptions()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("gc", Parse("{\"force\":true,\"dry_run\":true,\"actor\":\"worker\"}"));

        // Assert
        Assert.True(harness.Board.LastGcForce);
        Assert.True(harness.Board.LastDryRun);
        Assert.Equal("worker", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchBlockForwardsReason()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("block", Parse("{\"id\":\"T-0001\",\"reason\":\"reason\"}"));

        // Assert
        Assert.Equal("reason", harness.Board.LastReason);
        Assert.Equal("opencode", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchBlockForwardsActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("block", Parse("{\"id\":\"T-0001\",\"reason\":\"r\",\"actor\":\"worker\"}"));

        // Assert
        Assert.Equal("worker", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchCancelDefaultsActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("cancel", Parse("{\"id\":\"T-0001\",\"reason\":\"obsolete\"}"));

        // Assert
        Assert.Equal("obsolete", harness.Board.LastReason);
        Assert.Equal("opencode", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchCancelForwardsActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("cancel", Parse("{\"id\":\"T-0001\",\"reason\":\"obsolete\",\"actor\":\"worker\"}"));

        // Assert
        Assert.Equal("worker", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchUnblockDefaultsActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("unblock", Parse("{\"id\":\"T-0001\"}"));

        // Assert
        Assert.Equal("opencode", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchRetryDefaultsActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("retry", Parse("{\"id\":\"T-0001\"}"));

        // Assert
        Assert.Equal("opencode", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchRecoverWithOwnerLivenessAlsoRecoversDeadOwners()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Recovered = [new RecoveredTask { Id = "T-1", Status = TaskStatus.Ready }];
        harness.Board.DeadRecovered =
            [new RecoveredTask { Id = "T-2", Status = TaskStatus.Ready, Cause = "dead_owner_requeued" }];
        JsonElement parameters = Parse("""{ "owner_liveness": { "T-2": { "state": "missing" } } }""");

        // Act
        JsonElement result = Json(harness.Dispatch("recover", parameters));

        // Assert
        Assert.Equal(2, result.GetArrayLength());
        Assert.Equal("dead_owner_requeued", result[1].GetProperty("cause").GetString());
        Assert.Equal(SessionLivenessState.Missing, harness.Board.LastLiveness!.Read("T-2").State);
    }

    [Fact]
    public void DispatchStatusWithOwnerLivenessAnnotatesInFlightTasks()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Status = MakeStatus() with
        {
            InFlight = [new InFlightTask { Id = "T-1", Title = "a", Size = TaskSize.Xs, OwnerSession = "s1", LeaseUntil = "L", Attempts = 1 }],
        };
        JsonElement parameters = Parse("""{ "owner_liveness": { "T-1": { "state": "alive", "owner_session": "s1", "lease_until": "L", "attempts": 1 } } }""");

        // Act
        JsonElement result = Json(harness.Dispatch("status", parameters));

        // Assert
        Assert.Equal("alive", result.GetProperty("in_flight")[0].GetProperty("owner_liveness").GetString());
    }

    [Fact]
    public void DispatchRecoverDefaultsActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("recover");

        // Assert
        Assert.Equal("opencode", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchQuotaWaitForwardsRoleStageAndReason()
    {
        // Arrange
        var harness = new EngineHarness();
        JsonElement parameters = Parse("""{"id":"T-0001","role":"reviewer","stage":"review","reason":"exhausted"}""");

        // Act
        _ = harness.Dispatch("quota_wait", parameters);

        // Assert
        Assert.Equal(("T-0001", "reviewer", "review", "exhausted"),
            (harness.Board.LastId, harness.Board.LastQuotaRole, harness.Board.LastQuotaStage, harness.Board.LastQuotaReason));
    }

    [Fact]
    public void DispatchQuotaWaitDefaultsReasonToEmpty()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("quota_wait", Parse("""{"id":"T-0001","role":"reviewer","stage":"review"}"""));

        // Assert
        Assert.Equal(string.Empty, harness.Board.LastQuotaReason);
    }

    [Fact]
    public void DispatchRecoverWithoutWaitingTasksDoesNotProbeQuota()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("recover");

        // Assert
        Assert.Equal(0, harness.Quota.ProbeCalls);
    }

    // Test kind: collaboration test. Guardrail for the read/write split: read
    // dispatch exposes waiting tasks but never probes quota or resumes them.
    [Theory]
    [InlineData("status")]
    [InlineData("list")]
    [InlineData("show")]
    [InlineData("board_tasks")]
    public void DispatchReadMethodsWithWaitingTasksNeverProbeQuotaOrResume(string method)
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Waiting.Add(MakeWaiting("T-1"));
        harness.Quota.Picked = [new ReviewerChoice { Family = "primary", Model = "m", Status = "ok" }];

        // Act
        _ = harness.Dispatch(method, Parse("""{"id":"T-0001"}"""));

        // Assert
        Assert.Equal((0, 0), (harness.Quota.ProbeCalls, harness.Board.Resumed.Count));
    }

    [Fact]
    public void DispatchRecoverWithQuotaBackResumesEveryWaitingTaskOnce()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Waiting.AddRange([MakeWaiting("T-1"), MakeWaiting("T-2")]);
        harness.Quota.Picked = [new ReviewerChoice { Family = "primary", Model = "m", Status = "ok" }];

        // Act
        _ = harness.Dispatch("recover");

        // Assert
        Assert.Equal(["T-1", "T-2"], harness.Board.Resumed);
        Assert.Equal(1, harness.Quota.ProbeCalls);
    }

    [Fact]
    public void DispatchRecoverWhenOnlyOneRoleHasCandidatesResumesOnlyThatRole()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Waiting.AddRange(
        [
            MakeWaiting("T-1") with { Role = "architect", Since = "2026-01-01T00:00:00Z" },
            MakeWaiting("T-2") with { Role = "reviewer", Since = "2026-01-02T00:00:00Z" },
            MakeWaiting("T-3") with { Role = "reviewer", Since = "2026-01-03T00:00:00Z" },
        ]);
        harness.Quota.PickedQueue.Enqueue([]);
        harness.Quota.PickedQueue.Enqueue([new ReviewerChoice { Family = "primary", Model = "m", Status = "ok" }]);

        // Act
        _ = harness.Dispatch("recover");

        // Assert
        Assert.Equal(["T-2", "T-3"], harness.Board.Resumed);
    }

    [Fact]
    public void DispatchRecoverWithQuotaStillExhaustedKeepsTasksWaiting()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Waiting.Add(MakeWaiting("T-1"));
        harness.Quota.Picked = [];

        // Act
        _ = harness.Dispatch("recover");

        // Assert
        Assert.Empty(harness.Board.Resumed);
    }

    [Fact]
    public void DispatchRecoverWhenProbeFailsKeepsTasksWaiting()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Waiting.Add(MakeWaiting("T-1"));
        harness.Quota.ProbeError = new InvalidOperationException("probe down");

        // Act
        _ = harness.Dispatch("recover");

        // Assert
        Assert.Empty(harness.Board.Resumed);
    }

    [Fact]
    public void DispatchRecoverWhenProbeRunsOutOfMemoryPropagates()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Waiting.Add(MakeWaiting("T-1"));
        harness.Quota.ProbeError = new InsufficientMemoryException("oom");

        // Act
        Exception exception = Record.Exception(() => harness.Dispatch("recover"));

        // Assert
        Assert.IsType<InsufficientMemoryException>(exception);
    }

    private static QuotaWaitingTask MakeWaiting(string id) => new()
    {
        Id = id,
        Title = "t",
        Stage = "review",
        Role = "reviewer",
        Since = "2026-01-01T00:00:00Z",
    };

    [Fact]
    public void DispatchArchiveForwardsReasonAndActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("archive", Parse("{\"id\":\"T-0001\",\"reason\":\"done\"}"));

        // Assert
        Assert.Equal("done", harness.Board.LastReason);
        Assert.Equal("fleet", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchRestoreDefaultsActor()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("restore", Parse("{\"id\":\"T-0001\"}"));

        // Assert
        Assert.Equal("fleet", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchAssumeListsAssumptions()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.Assumptions = [new AssumptionRecord { Id = 1, At = "2026-01-01T00:00:00Z", Text = "assumption" }];

        // Act
        JsonElement result = Json(harness.Dispatch("assume", Parse("{\"list\":true}")));

        // Assert
        Assert.Equal("assumption", result[0].GetProperty("text").GetString());
    }

    [Fact]
    public void DispatchAssumeAddsWithDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("assume", Parse("{\"text\":\"claim\"}"));

        // Assert
        Assert.Equal("claim", harness.Board.LastText);
        Assert.Equal(string.Empty, harness.Board.LastWhy);
        Assert.Null(harness.Board.LastTaskId);
        Assert.True(harness.Board.LastReversible);
        Assert.Equal("opencode", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchAssumeForwardsOptions()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "assume",
            Parse("{\"text\":\"claim\",\"why\":\"reason\",\"task_id\":\"T-0001\",\"reversible\":false,\"actor\":\"worker\"}"));

        // Assert
        Assert.Equal("reason", harness.Board.LastWhy);
        Assert.Equal("T-0001", harness.Board.LastTaskId);
        Assert.False(harness.Board.LastReversible);
        Assert.Equal("worker", harness.Board.LastActor);
    }

    [Fact]
    public void DispatchAssumeRejectsMissingText()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(() => harness.Dispatch("assume"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("missing text", fleetException.Message);
    }

    [Fact]
    public void DispatchStatsReturnsBoardStats()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Board.StatsValue = new StatsResult
        {
            Counts = new StatusCounts { Doing = 2 },
            Total = 5,
        };

        // Act
        JsonElement result = Json(harness.Dispatch("stats"));

        // Assert
        Assert.Equal(5, result.GetProperty("total").GetInt32());
        Assert.Equal(2, result.GetProperty("counts").GetProperty("doing").GetInt32());
    }

    [Theory]
    [InlineData("true", "true")]
    [InlineData("false", "false")]
    [InlineData("42", "42")]
    [InlineData("{\"a\":1}", "{\"a\":1}")]
    public void DispatchParamKindsMapToText(string body, string expected)
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("add", Parse($"{{\"title\":\"T\",\"body\":{body}}}"));

        // Assert
        Assert.Equal(expected, harness.Board.LastAdd!.Body);
    }

    [Fact]
    public void DispatchParamKindsMapNullToEmptyText()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("add", Parse("{\"title\":\"T\",\"body\":null}"));

        // Assert
        Assert.Equal(string.Empty, harness.Board.LastAdd!.Body);
    }

    [Fact]
    public void DispatchParamKindsMapWhitespacePriorityToDefault()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("add", Parse("{\"title\":\"T\",\"priority\":\"  \"}"));

        // Assert
        Assert.Equal(50, harness.Board.LastAdd!.Priority);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("\"true\"")]
    [InlineData("\"yes\"")]
    [InlineData("true")]
    public void DispatchParamBoolAcceptsTrue(string value)
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("add", Parse($"{{\"title\":\"T\",\"ready\":{value}}}"));

        // Assert
        Assert.True(harness.Board.LastAdd!.Ready);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("\"false\"")]
    [InlineData("\"no\"")]
    [InlineData("false")]
    public void DispatchParamBoolAcceptsFalse(string value)
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("add", Parse($"{{\"title\":\"T\",\"ready\":{value}}}"));

        // Assert
        Assert.False(harness.Board.LastAdd!.Ready);
    }

    [Fact]
    public void DispatchParamBoolRejectsUnknownValue()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception invalid = Record.Exception(
            () => harness.Dispatch("add", Parse("{\"title\":\"T\",\"ready\":\"maybe\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(invalid);
        Assert.Equal("ready must be a boolean", fleetException.Message);
    }

    // -- rules --

    [Fact]
    public void DispatchRulesListsAndRendersDefaults()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Rules.Rules = [MakeRule()];

        // Act
        JsonElement result = Json(harness.Dispatch("rules"));

        // Assert
        Assert.Equal(1, result.GetProperty("count").GetInt32());
        Assert.Equal("R-0001", result.GetProperty("rules")[0].GetProperty("id").GetString());
        Assert.Equal("rules-markdown", result.GetProperty("markdown").GetString());
        Assert.False(harness.Rules.LastIncludeInactive);
        Assert.Null(harness.Rules.LastTouches);
        Assert.Single(harness.Rules.LastRendered!);
    }

    [Fact]
    public void DispatchRulesForwardsFilters()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "rules",
            Parse("{\"include_inactive\":true,\"touches\":\"src/a, src/b\"}"));

        // Assert
        Assert.True(harness.Rules.LastIncludeInactive);
        Assert.Equal(["src/a", "src/b"], harness.Rules.LastTouches!);
    }

    [Fact]
    public void DispatchRuleShowForwardsId()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("rule_show", Parse("{\"id\":\"R-0001\"}"));

        // Assert
        Assert.Equal("R-0001", harness.Rules.LastId);
    }

    [Fact]
    public void DispatchRuleShowRejectsMissingId()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(() => harness.Dispatch("rule_show"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("missing id", fleetException.Message);
    }

    [Fact]
    public void DispatchRuleAddForwardsDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("rule_add", Parse("{\"title\":\"T\",\"text\":\"X\"}"));

        // Assert
        Assert.Equal("requirement", harness.Rules.LastKind);
        Assert.Equal("must", harness.Rules.LastSeverity);
        Assert.Equal("review", harness.Rules.LastEnforcement);
        Assert.Null(harness.Rules.LastCheck);
        Assert.Empty(harness.Rules.LastScope!);
        Assert.Equal("user", harness.Rules.LastSource);
        Assert.Null(harness.Rules.LastSourceTask);
        Assert.Null(harness.Rules.LastPreventionTask);
    }

    [Fact]
    public void DispatchRuleAddForwardsEveryField()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "rule_add",
            Parse("""
            {
              "title": "T",
              "text": "X",
              "kind": "convention",
              "severity": "should",
              "enforcement": "command",
              "check": "dotnet test",
              "scope": ["src", "", 5],
              "source": "agent",
              "source_task": "T-0001",
              "prevention_task": "T-0002"
            }
            """));

        // Assert
        Assert.Equal("convention", harness.Rules.LastKind);
        Assert.Equal("should", harness.Rules.LastSeverity);
        Assert.Equal("command", harness.Rules.LastEnforcement);
        Assert.Equal("dotnet test", harness.Rules.LastCheck);
        Assert.Equal(["src"], harness.Rules.LastScope!);
        Assert.Equal("agent", harness.Rules.LastSource);
        Assert.Equal("T-0001", harness.Rules.LastSourceTask);
        Assert.Equal("T-0002", harness.Rules.LastPreventionTask);
    }

    [Fact]
    public void DispatchRuleUpdateForwardsDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("rule_update", Parse("{\"id\":\"R-0001\"}"));

        // Assert
        Assert.Equal("R-0001", harness.Rules.LastId);
        Assert.Null(harness.Rules.LastUpdate!.Title);
        Assert.Null(harness.Rules.LastUpdate!.Check);
        Assert.Null(harness.Rules.LastUpdate!.Scope);
        Assert.Null(harness.Rules.LastUpdate!.PreventionTask);
        Assert.Null(harness.Rules.LastUpdate!.Active);
    }

    [Fact]
    public void DispatchRuleUpdateForwardsEveryField()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "rule_update",
            Parse("""
            {
              "id": "R-0001",
              "title": "T",
              "text": "X",
              "kind": "policy",
              "severity": "must",
              "enforcement": "review",
              "check": null,
              "scope": null,
              "prevention_task": null,
              "active": false
            }
            """));

        // Assert
        RuleUpdate update = harness.Rules.LastUpdate!;
        Assert.Equal("T", update.Title);
        Assert.Equal("X", update.Text);
        Assert.Equal("policy", update.Kind);
        Assert.Equal("must", update.Severity);
        Assert.Equal("review", update.Enforcement);
        Assert.Equal(string.Empty, update.Check);
        Assert.Empty(update.Scope!);
        Assert.Equal(string.Empty, update.PreventionTask);
        Assert.False(update.Active);
    }

    [Fact]
    public void DispatchRuleUpdateRejectsMissingId()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(() => harness.Dispatch("rule_update"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("missing id", fleetException.Message);
    }

    [Fact]
    public void DispatchRuleArchiveForwardsId()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("rule_archive", Parse("{\"id\":\"R-0001\"}"));

        // Assert
        Assert.Equal("R-0001", harness.Rules.LastId);
    }

    // -- postmortems --

    [Fact]
    public void DispatchPostmortemsListsIncludingClosedByDefault()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Postmortems.Items = [MakePostmortem()];

        // Act
        JsonElement result = Json(harness.Dispatch("postmortems"));

        // Assert
        Assert.Equal(1, result.GetProperty("count").GetInt32());
        Assert.Equal("postmortems-markdown", result.GetProperty("markdown").GetString());
        Assert.True(harness.Postmortems.LastIncludeClosed);
    }

    [Fact]
    public void DispatchPostmortemsHonorsIncludeClosedFalse()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("postmortems", Parse("{\"include_closed\":false}"));

        // Assert
        Assert.False(harness.Postmortems.LastIncludeClosed);
    }

    [Fact]
    public void DispatchPostmortemShowForwardsId()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("postmortem_show", Parse("{\"id\":\"PM-0001\"}"));

        // Assert
        Assert.Equal("PM-0001", harness.Postmortems.LastId);
    }

    [Fact]
    public void DispatchPostmortemShowRejectsMissingId()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(() => harness.Dispatch("postmortem_show"));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("missing id", fleetException.Message);
    }

    [Fact]
    public void DispatchPostmortemAddForwardsDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "postmortem_add",
            Parse("{\"title\":\"Outage\",\"root_cause\":\"cause\",\"resolution\":\"fixed\"}"));

        // Assert
        PostmortemInput input = harness.Postmortems.LastInput!;
        Assert.Equal(string.Empty, input.Summary);
        Assert.Equal(string.Empty, input.Impact);
        Assert.Equal(string.Empty, input.Detection);
        Assert.Equal(string.Empty, input.Prevention);
        Assert.Equal("major", input.Severity);
        Assert.Equal("open", input.Status);
        Assert.Null(input.SourceTask);
        Assert.Empty(input.RuleIds);
        Assert.Empty(input.GateTaskIds);
    }

    [Fact]
    public void DispatchPostmortemAddForwardsEveryField()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "postmortem_add",
            Parse("""
            {
              "title": "Outage",
              "summary": "summary",
              "impact": "impact",
              "root_cause": "cause",
              "detection": "detection",
              "resolution": "fixed",
              "prevention": "prevention",
              "severity": "critical",
              "status": "closed",
              "source_task": "T-0001",
              "rule_ids": ["R-0001", "", 5],
              "gate_task_ids": ["T-0002"]
            }
            """));

        // Assert
        PostmortemInput input = harness.Postmortems.LastInput!;
        Assert.Equal("summary", input.Summary);
        Assert.Equal("impact", input.Impact);
        Assert.Equal("detection", input.Detection);
        Assert.Equal("prevention", input.Prevention);
        Assert.Equal("critical", input.Severity);
        Assert.Equal("closed", input.Status);
        Assert.Equal("T-0001", input.SourceTask);
        Assert.Equal(["R-0001"], input.RuleIds);
        Assert.Equal(["T-0002"], input.GateTaskIds);
    }

    [Fact]
    public void DispatchPostmortemUpdateForwardsDefaults()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("postmortem_update", Parse("{\"id\":\"PM-0001\"}"));

        // Assert
        Assert.Null(harness.Postmortems.LastUpdate!.Title);
        Assert.Null(harness.Postmortems.LastUpdate!.RuleIds);
    }

    [Fact]
    public void DispatchPostmortemUpdateForwardsEveryField()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "postmortem_update",
            Parse("""
            {
              "id": "PM-0001",
              "title": "T",
              "summary": "s",
              "impact": "i",
              "root_cause": "rc",
              "detection": "d",
              "resolution": "r",
              "prevention": "p",
              "severity": "critical",
              "status": "closed",
              "source_task": "T-0001",
              "rule_ids": ["R-0001"],
              "gate_task_ids": ["T-0002"]
            }
            """));

        // Assert
        PostmortemUpdate update = harness.Postmortems.LastUpdate!;
        Assert.Equal("T", update.Title);
        Assert.Equal("s", update.Summary);
        Assert.Equal("i", update.Impact);
        Assert.Equal("rc", update.RootCause);
        Assert.Equal("d", update.Detection);
        Assert.Equal("r", update.Resolution);
        Assert.Equal("p", update.Prevention);
        Assert.Equal("critical", update.Severity);
        Assert.Equal("closed", update.Status);
        Assert.Equal("T-0001", update.SourceTask);
        Assert.Equal(["R-0001"], update.RuleIds!);
        Assert.Equal(["T-0002"], update.GateTaskIds!);
    }

    [Fact]
    public void DispatchPostmortemCloseForwardsClosedStatus()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("postmortem_close", Parse("{\"id\":\"PM-0001\"}"));

        // Assert
        Assert.Equal("closed", harness.Postmortems.LastUpdate!.Status);
    }

    // -- rule and board reviews --

    [Fact]
    public void DispatchRuleReviewNotDueReportsStatus()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.RuleReviews.StatusResult = MakeRuleReviewStatus(due: false, taskId: "T-0001");

        // Act
        JsonElement result = Json(harness.Dispatch("rules_review"));

        // Assert
        Assert.False(result.GetProperty("due").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("task_id").ValueKind);
        Assert.False(result.GetProperty("created").GetBoolean());
    }

    [Fact]
    public void DispatchRuleReviewDueCreatesTaskAndLinksIt()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.RuleReviews.Statuses.Enqueue(MakeRuleReviewStatus(due: true));
        harness.RuleReviews.Statuses.Enqueue(MakeRuleReviewStatus(due: true, taskId: "T-0001"));

        // Act
        JsonElement result = Json(harness.Dispatch("rules_review"));

        // Assert
        Assert.True(result.GetProperty("created").GetBoolean());
        Assert.Equal("T-0001", result.GetProperty("task_id").GetString());
        Assert.Equal("Review project rules and post-mortems", harness.Board.LastAdd!.Title);
        Assert.Equal("T-0001", harness.RuleReviews.LastTaskId);
    }

    [Theory]
    [InlineData(TaskStatus.Ready)]
    [InlineData(TaskStatus.Doing)]
    public void DispatchRuleReviewReusesActiveLinkedTask(TaskStatus status)
    {
        // Arrange
        var harness = new EngineHarness();
        harness.RuleReviews.StatusResult = MakeRuleReviewStatus(due: true, taskId: "T-0001");
        harness.Board.Task = MakeTask(status: status);

        // Act
        JsonElement result = Json(harness.Dispatch("rules_review"));

        // Assert
        Assert.False(result.GetProperty("created").GetBoolean());
        Assert.Equal("T-0001", result.GetProperty("task_id").GetString());
    }

    [Theory]
    [InlineData(TaskStatus.Done)]
    [InlineData(TaskStatus.Cancelled)]
    public void DispatchRuleReviewReplacesClosedLinkedTask(TaskStatus status)
    {
        // Arrange
        var harness = new EngineHarness();
        harness.RuleReviews.StatusResult = MakeRuleReviewStatus(due: true, taskId: "T-0001");
        harness.Board.Task = MakeTask(status: status);

        // Act
        JsonElement result = Json(harness.Dispatch("rules_review"));

        // Assert
        Assert.True(result.GetProperty("created").GetBoolean());
    }

    [Fact]
    public void DispatchRuleReviewMissingLinkedTaskIsRecreated()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.RuleReviews.StatusResult = MakeRuleReviewStatus(due: true, taskId: "T-9999");
        harness.Board.GetTaskError = new FleetException("gone", "unknown_task");

        // Act
        JsonElement result = Json(harness.Dispatch("rules_review"));

        // Assert
        Assert.True(result.GetProperty("created").GetBoolean());
        Assert.Equal("T-0001", result.GetProperty("task_id").GetString());
    }

    [Fact]
    public void DispatchRuleReviewStatusReturnsStatus()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("rules_review_status"));

        // Assert
        Assert.Equal("2026-02-01T00:00:00Z", result.GetProperty("next_review_at").GetString());
    }

    [Fact]
    public void DispatchRuleReviewCompleteDefaultsIntervalToNull()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("rules_review_complete");

        // Assert
        Assert.Null(harness.RuleReviews.LastIntervalDays);
    }

    [Fact]
    public void DispatchRuleReviewCompleteForwardsInterval()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("rules_review_complete", Parse("{\"interval_days\":14}"));

        // Assert
        Assert.Equal(14, harness.RuleReviews.LastIntervalDays);
    }

    [Fact]
    public void DispatchBoardReviewNotDueReportsStatus()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.BoardReviews.StatusResult = MakeBoardReviewStatus(due: false, taskId: "T-0001");

        // Act
        JsonElement result = Json(harness.Dispatch("board_review"));

        // Assert
        Assert.False(result.GetProperty("due").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("task_id").ValueKind);
        Assert.False(result.GetProperty("created").GetBoolean());
    }

    [Fact]
    public void DispatchBoardReviewDueCreatesTaskAndLinksIt()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.BoardReviews.Statuses.Enqueue(MakeBoardReviewStatus(due: true));
        harness.BoardReviews.Statuses.Enqueue(MakeBoardReviewStatus(due: true, taskId: "T-0002"));

        // Act
        JsonElement result = Json(harness.Dispatch("board_review"));

        // Assert
        Assert.True(result.GetProperty("created").GetBoolean());
        Assert.Equal("T-0001", result.GetProperty("task_id").GetString());
        Assert.Equal("Review and prune the fleet board", harness.Board.LastAdd!.Title);
        Assert.Equal("T-0001", harness.BoardReviews.LastTaskId);
    }

    [Fact]
    public void DispatchBoardReviewReusesActiveLinkedTask()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.BoardReviews.StatusResult = MakeBoardReviewStatus(due: true, taskId: "T-0002");
        harness.Board.Task = MakeTask(status: TaskStatus.Ready);

        // Act
        JsonElement result = Json(harness.Dispatch("board_review"));

        // Assert
        Assert.False(result.GetProperty("created").GetBoolean());
    }

    [Fact]
    public void DispatchBoardReviewReplacesClosedLinkedTask()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.BoardReviews.StatusResult = MakeBoardReviewStatus(due: true, taskId: "T-0002");
        harness.Board.Task = MakeTask(status: TaskStatus.Done);

        // Act
        JsonElement result = Json(harness.Dispatch("board_review"));

        // Assert
        Assert.True(result.GetProperty("created").GetBoolean());
    }

    [Fact]
    public void DispatchBoardReviewMissingLinkedTaskIsRecreated()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.BoardReviews.StatusResult = MakeBoardReviewStatus(due: true, taskId: "T-9999");
        harness.Board.GetTaskError = new FleetException("gone", "unknown_task");

        // Act
        JsonElement result = Json(harness.Dispatch("board_review"));

        // Assert
        Assert.True(result.GetProperty("created").GetBoolean());
    }

    [Fact]
    public void DispatchBoardReviewStatusReturnsStatus()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("board_review_status"));

        // Assert
        Assert.Equal("2026-02-01T00:00:00Z", result.GetProperty("next_review_at").GetString());
    }

    [Fact]
    public void DispatchBoardReviewCompleteDefaultsIntervalToNull()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("board_review_complete");

        // Assert
        Assert.Null(harness.BoardReviews.LastIntervalDays);
    }

    [Fact]
    public void DispatchBoardReviewCompleteForwardsInterval()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("board_review_complete", Parse("{\"interval_days\":14}"));

        // Assert
        Assert.Equal(14, harness.BoardReviews.LastIntervalDays);
    }

    // -- quota --

    [Fact]
    public void DispatchQuotaProbesWithDefaults()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Quota.ProbeResult = MakeQuota();

        // Act
        JsonElement result = Json(harness.Dispatch("quota"));

        // Assert
        Assert.False(harness.Quota.LastRefresh);
        Assert.Null(harness.Quota.LastMaxAge);
        Assert.Null(harness.Quota.LastCount);
        Assert.False(result.TryGetProperty("selected", out _));
    }

    [Fact]
    public void DispatchQuotaReturnsRoleSelectionsFromThePort()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Quota.ProbeResult = MakeQuota();
        harness.Quota.RoleSelectionsResult = [new RoleSelection("architect", "primary", "m", "usable")];

        // Act
        JsonElement result = Json(harness.Dispatch("quota"));

        // Assert
        JsonElement selection = result.GetProperty("role_selections")[0];
        Assert.Equal(("architect", "m", "usable"), (selection.GetProperty("role").GetString(), selection.GetProperty("model").GetString(), selection.GetProperty("reason").GetString()));
    }

    [Fact]
    public void DispatchQuotaForwardsRefreshAgeAndReviewerSelection()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Quota.ProbeResult = MakeQuota();
        harness.Quota.Picked =
        [
            new ReviewerChoice { Family = "primary", Model = "review-model", Status = "healthy" },
        ];

        // Act
        JsonElement result = Json(harness.Dispatch(
            "quota",
            Parse("{\"refresh\":true,\"max_age\":60,\"for_review\":2}")));

        // Assert
        Assert.True(harness.Quota.LastRefresh);
        Assert.Equal(60, harness.Quota.LastMaxAge);
        Assert.Equal(2, harness.Quota.LastCount);
        Assert.Equal("primary", result.GetProperty("selected")[0].GetProperty("family").GetString());
    }

    [Fact]
    public void DispatchQuotaWithTaskAppliesEffortVariantAndLogsDecision()
    {
        // Arrange
        var harness = new EngineHarness();
        var log = new RecordingEffortLog();
        harness.EffortLog = log;
        harness.EffortSupport = new AnyEffortVariantSupport();
        harness.Quota.Picked =
        [
            new ReviewerChoice { Family = "secondary", Model = "p/m#low", Status = "ok" },
        ];

        // Act
        JsonElement result = Json(harness.Dispatch(
            "quota",
            Parse("{\"for_review\":1,\"task\":\"T-0001\",\"diff_lines\":900}")));

        // Assert
        JsonElement selected = result.GetProperty("selected")[0];
        Assert.Equal("p/m#medium", selected.GetProperty("model").GetString());
        Assert.Equal("review_secondary", selected.GetProperty("effort").GetProperty("role").GetString());
        Assert.Equal(("T-0001", "medium"), (log.Entries[0].Task, log.Entries[0].Decision.Level));
    }

    [Fact]
    public void DispatchQuotaArchitectRoleUsesArchitectPinWithDefaultSupportAndNoLog()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Configs.Config = new FleetConfig { EffortPins = new EffortPins { Architect = "high" } };
        harness.Quota.Picked =
        [
            new ReviewerChoice { Family = "primary", Model = "p/m", Status = "ok" },
        ];

        // Act
        JsonElement result = Json(harness.Dispatch(
            "quota",
            Parse("{\"for_review\":1,\"task\":\"T-0001\",\"role\":\"architect\"}")));

        // Assert
        JsonElement selected = result.GetProperty("selected")[0];
        Assert.Equal("p/m#high", selected.GetProperty("model").GetString());
        Assert.Equal("pinned", selected.GetProperty("effort").GetProperty("reason").GetString());
    }

    [Fact]
    public void DispatchShowAttachesArchitectEffort()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("show", Parse("{\"id\":\"T-0001\"}")));

        // Assert
        JsonElement effort = result.GetProperty("effort");
        Assert.Equal("architect", effort.GetProperty("role").GetString());
        Assert.Equal("low", effort.GetProperty("level").GetString());
    }

    [Fact]
    public void DispatchStatusExposesEffortRangeAndPins()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Configs.Config = new FleetConfig { EffortPins = new EffortPins { ReviewPrimary = "low" } };

        // Act
        JsonElement result = Json(harness.Dispatch("status"));

        // Assert
        JsonElement effort = result.GetProperty("effort");
        Assert.Equal(3, effort.GetProperty("levels").GetArrayLength());
        Assert.Equal("low", effort.GetProperty("pins").GetProperty("review_primary").GetString());
    }

    private sealed class RecordingEffortLog : IEffortDecisionLog
    {
        public List<(string? Task, EffortDecision Decision)> Entries { get; } = [];

        public void Record(string root, string? taskId, EffortDecision decision) =>
            Entries.Add((taskId, decision));
    }

    [Fact]
    public void DispatchQuotaRejectsInvalidForReview()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        Exception exception = Record.Exception(
            () => harness.Dispatch("quota", Parse("{\"for_review\":\"many\"}")));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("for_review must be an integer", fleetException.Message);
    }

    // -- agent model overrides --

    private sealed class FakeOverrideReader(OpenCodeOverrideScan scan) : IOpenCodeOverrideReader
    {
        public OpenCodeOverrideScan Read(string projectRoot) => scan;
    }

    private sealed class InvalidConfigs : IEngineConfigPort
    {
        public FleetConfig Load(string root) =>
            throw new FleetException("agent_models.worker must be a provider/model reference", "invalid_config");

        public ConfigSnapshot Snapshot(string root) => throw new NotSupportedException();

        public IDisposable Pin(string root) => new NoPin();

        private sealed class NoPin : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private static OpenCodeOverrideScan Pinned(string role, string model) =>
        new([new AgentModelPin(role, model, "/cfg/opencode.json")], []);

    [Fact]
    public void DispatchDoctorReportsEffectiveModelAndConflictingPin()
    {
        // Arrange
        var harness = new EngineHarness { Overrides = new FakeOverrideReader(Pinned("worker", "other/model")) };
        harness.Paths.BoardExists = true;
        harness.Git.InsideWorkTree = true;
        harness.Capacity.Result = MakeCapacity();
        harness.Configs.Config = new FleetConfig { AgentModels = new AgentModels { Worker = "a/b" } };

        // Act
        JsonElement result = Json(harness.Dispatch("doctor"));

        // Assert
        Assert.False(result.GetProperty("ok").GetBoolean());
        JsonElement conflict = result.GetProperty("conflicts")[0];
        Assert.Equal("/cfg/opencode.json", conflict.GetProperty("source_path").GetString());
        Assert.Equal("other/model", conflict.GetProperty("model").GetString());
        JsonElement worker = result.GetProperty("roles").EnumerateArray()
            .Single(role => role.GetProperty("role").GetString() == "worker");
        Assert.Equal("a/b", worker.GetProperty("effective").GetString());
    }

    [Fact]
    public void DispatchDoctorCleanOverridesPassTheCheck()
    {
        // Arrange
        var harness = new EngineHarness { Overrides = new FakeOverrideReader(new([], [])) };
        harness.Git.InsideWorkTree = true;
        harness.Paths.BoardExists = true;
        harness.Capacity.Result = MakeCapacity();

        // Act
        JsonElement result = Json(harness.Dispatch("doctor"));

        // Assert
        JsonElement check = result.GetProperty("checks").EnumerateArray()
            .Single(item => item.GetProperty("check").GetString() == "agent_model_overrides");
        Assert.True(check.GetProperty("ok").GetBoolean());
        Assert.Equal(0, result.GetProperty("conflicts").GetArrayLength());
    }

    [Fact]
    public void DispatchDoctorInvalidAgentModelsFailsClosed()
    {
        // Arrange
        var harness = new EngineHarness { Overrides = new FakeOverrideReader(new([], [])) };
        harness.Git.InsideWorkTree = true;
        var engine = new FleetEngine(
            harness.Root,
            harness.CreateEngineWith(new InvalidConfigs()),
            new AttachmentSourceResolver(HostAttachmentFileSystem.CreateDefault()));

        // Act
        JsonElement result = Json(engine.Dispatch("doctor", default));

        // Assert
        JsonElement check = result.GetProperty("checks").EnumerateArray()
            .Single(item => item.GetProperty("check").GetString() == "agent_model_overrides");
        Assert.False(check.GetProperty("ok").GetBoolean());
        Assert.Contains("invalid fleet config", check.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DispatchQuotaReportsUnreadableOverrideAsConfigError()
    {
        // Arrange
        var scan = new OpenCodeOverrideScan([], [new UnreadableOverrideFile("/cfg/opencode.json", "bad json")]);
        var harness = new EngineHarness { Overrides = new FakeOverrideReader(scan) };

        // Act
        JsonElement result = Json(harness.Dispatch("quota"));

        // Assert
        Assert.True(result.GetProperty("degraded").GetBoolean());
        Assert.Contains(
            "/cfg/opencode.json is unreadable: bad json",
            result.GetProperty("config_errors").EnumerateArray().Select(item => item.GetString()));
    }

    [Fact]
    public void DispatchQuotaReportsConflictingPinWithFleetConfigWinning()
    {
        // Arrange
        var harness = new EngineHarness { Overrides = new FakeOverrideReader(Pinned("fleet", "x/y")) };
        harness.Configs.Config = new FleetConfig { AgentModels = new AgentModels { Fleet = "a/b" } };

        // Act
        JsonElement result = Json(harness.Dispatch("quota"));

        // Assert
        Assert.Contains(
            "/cfg/opencode.json pins fleet to x/y; fleet config wins",
            result.GetProperty("config_errors").EnumerateArray().Select(item => item.GetString()));
    }

    [Fact]
    public void DispatchQuotaCleanOverridesLeavePlanUntouched()
    {
        // Arrange
        var harness = new EngineHarness { Overrides = new FakeOverrideReader(new([], [])) };

        // Act
        JsonElement result = Json(harness.Dispatch("quota"));

        // Assert
        Assert.Equal(0, result.GetProperty("config_errors").GetArrayLength());
    }

    [Fact]
    public void DispatchQuotaInvalidAgentModelsLeavesPlanUntouched()
    {
        // Arrange
        var harness = new EngineHarness { Overrides = new FakeOverrideReader(new([], [])) };
        var engine = new FleetEngine(
            harness.Root,
            harness.CreateEngineWith(new InvalidConfigs()),
            new AttachmentSourceResolver(HostAttachmentFileSystem.CreateDefault()));

        // Act
        JsonElement result = Json(engine.Dispatch("quota", default));

        // Assert
        Assert.Equal(0, result.GetProperty("config_errors").GetArrayLength());
    }

    // -- doctor --

    private sealed class FakeLoggingHealth(LogWriteProbeResult result) : IEngineLoggingHealth
    {
        public LogWriteProbeResult Probe() => result;
    }

    // Test kind: collaboration test. The doctor relays the live logging probe
    // and fails overall with a loud message when events are not persisted.
    [Fact]
    public void DispatchDoctorLoggingProbeFailureFailsWithLoudMessage()
    {
        // Arrange
        var harness = new EngineHarness
        {
            LoggingHealth = new FakeLoggingHealth(
                new LogWriteProbeResult(LogWriteProbeStatus.NotPersisted, "absent from the store")),
        };

        // Act
        JsonElement result = Json(harness.Dispatch("doctor"));

        // Assert
        JsonElement logging = result.GetProperty("checks").EnumerateArray()
            .Single(check => check.GetProperty("check").GetString() == "logging");
        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.False(logging.GetProperty("ok").GetBoolean());
        Assert.Equal("logging not writing: absent from the store", logging.GetProperty("detail").GetString());
    }

    [Fact]
    public void DispatchDoctorLoggingProbeOkPassesTheCheck()
    {
        // Arrange
        var harness = new EngineHarness
        {
            LoggingHealth = new FakeLoggingHealth(
                new LogWriteProbeResult(LogWriteProbeStatus.Ok, "written and read back")),
        };

        // Act
        JsonElement result = Json(harness.Dispatch("doctor"));

        // Assert
        JsonElement logging = result.GetProperty("checks").EnumerateArray()
            .Single(check => check.GetProperty("check").GetString() == "logging");
        Assert.True(logging.GetProperty("ok").GetBoolean());
        Assert.Equal("written and read back", logging.GetProperty("detail").GetString());
    }

    [Fact]
    public void DispatchDoctorHealthyBoardIncludesCapacityAndServices()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Paths.BoardExists = true;
        harness.Git.InsideWorkTree = true;
        harness.Capacity.Result = MakeCapacity();

        // Act
        JsonElement result = Json(harness.Dispatch("doctor"));

        // Assert
        Assert.True(result.GetProperty("ok").GetBoolean());
        JsonElement checks = result.GetProperty("checks");
        Assert.Equal(6, checks.GetArrayLength());
        Assert.Equal("capacity", checks[3].GetProperty("check").GetString());
        Assert.True(checks[3].GetProperty("ok").GetBoolean());
        Assert.Equal(
            "no opencode serve --service process detected",
            checks[4].GetProperty("detail").GetString());
        Assert.Equal(["/bin/ps"], harness.Processes.Calls.Select(call => call.FileName));
    }

    [Fact]
    public void DispatchDoctorUninitializedBoardSkipsCapacity()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Git.InsideWorkTree = false;

        // Act
        JsonElement result = Json(harness.Dispatch("doctor"));

        // Assert
        Assert.False(result.GetProperty("ok").GetBoolean());
        JsonElement checks = result.GetProperty("checks");
        Assert.Equal(5, checks.GetArrayLength());
        Assert.False(checks[0].GetProperty("ok").GetBoolean());
        Assert.False(checks[1].GetProperty("ok").GetBoolean());
        Assert.DoesNotContain(
            checks.EnumerateArray(),
            check => check.GetProperty("check").GetString() == "capacity");
    }

    [Fact]
    public void DispatchDoctorHardBlockedCapacityFailsOverall()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Paths.BoardExists = true;
        harness.Git.InsideWorkTree = true;
        harness.Capacity.Result = MakeCapacity(hardBlock: true, reason: "no memory");

        // Act
        JsonElement result = Json(harness.Dispatch("doctor"));

        // Assert
        Assert.False(result.GetProperty("ok").GetBoolean());
        JsonElement capacity = result.GetProperty("checks")[3];
        Assert.False(capacity.GetProperty("ok").GetBoolean());
        Assert.Equal("no memory", capacity.GetProperty("detail").GetString());
    }

    [Fact]
    public void DispatchDoctorCountsAndTruncatesServiceLines()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Git.InsideWorkTree = true;
        harness.Processes.Result = new ProcessResult(
            0,
            "  1 opencode serve --service a\n2 unrelated\n3 opencode serve --service b\n",
            string.Empty);

        // Act
        JsonElement result = Json(harness.Dispatch("doctor"));

        // Assert
        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.Contains(
            "2 service process(es):",
            result.GetProperty("checks")[3].GetProperty("detail").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void DispatchDoctorTruncatesLongServiceLines()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Git.InsideWorkTree = true;
        harness.Processes.Result = new ProcessResult(
            0,
            "1 " + new string('x', 400) + " opencode serve --service\n",
            string.Empty);

        // Act
        JsonElement result = Json(harness.Dispatch("doctor"));

        // Assert
        var detail = result.GetProperty("checks")[3].GetProperty("detail").GetString()!;
        Assert.EndsWith("…", detail, StringComparison.Ordinal);
        Assert.Equal("1 service process(es): ".Length + 301, detail.Length);
    }

    [Fact]
    public void DispatchDoctorIgnoresNonZeroProcessExit()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Git.InsideWorkTree = true;
        harness.Processes.Result = new ProcessResult(2, "opencode serve --service", string.Empty);

        // Act
        JsonElement result = Json(harness.Dispatch("doctor"));

        // Assert
        Assert.Equal(
            "no opencode serve --service process detected",
            result.GetProperty("checks")[3].GetProperty("detail").GetString());
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(Win32Exception))]
    public void DispatchDoctorSwallowsProcessStartFailures(Type exceptionType)
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Paths.BoardExists = true;
        harness.Git.InsideWorkTree = true;
        harness.Processes.Error = (Exception)Activator.CreateInstance(exceptionType)!;

        // Act
        JsonElement result = Json(harness.Dispatch("doctor"));

        // Assert
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal(
            "no opencode serve --service process detected",
            result.GetProperty("checks")[4].GetProperty("detail").GetString());
    }

    [Fact]
    public void DispatchDoctorDoesNotSwallowUnexpectedProcessFailures()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Processes.Error = new ArgumentException("bad argv");

        // Act
        Exception exception = Record.Exception(() => harness.Dispatch("doctor"));

        // Assert
        ArgumentException argumentException = Assert.IsType<ArgumentException>(exception);
        Assert.Equal("bad argv", argumentException.Message);
    }

    [Fact]
    public void DispatchDoctorSkipsProcessProbeOnWindows()
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Paths.BoardExists = true;
        harness.Git.InsideWorkTree = true;
        harness.Environment.IsWindows = true;

        // Act
        JsonElement result = Json(harness.Dispatch("doctor"));

        // Assert
        Assert.Empty(harness.Processes.Calls);
        Assert.True(result.GetProperty("ok").GetBoolean());
    }


    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static JsonElement Parse(string json) => JsonElement.Parse(json);

    private static (int Code, string Error) RunMain(params string[] args)
    {
        lock (ConsoleGate)
        {
            TextReader originalInput = Console.In;
            TextWriter originalError = Console.Error;
            TextWriter originalOutput = Console.Out;
            using var input = new StringReader(string.Empty);
            using var error = new StringWriter();
            using var output = new StringWriter();
            try
            {
                Console.SetIn(input);
                Console.SetError(error);
                Console.SetOut(output);
                var code = Program.Main(args);
                return (code, error.ToString());
            }
            finally
            {
                Console.SetIn(originalInput);
                Console.SetError(originalError);
                Console.SetOut(originalOutput);
            }
        }
    }

    private static JsonElement Json(object value) =>
        JsonElement.Parse(JsonSerializer.Serialize(value, FleetJson.Options));

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "oc-fleet-engine-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static FleetTask MakeTask(
        string id = "T-0001",
        string title = "Test task",
        TaskStatus status = TaskStatus.Ready) => new()
        {
            Id = id,
            Title = title,
            Status = status,
            Priority = 50,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            ReviewCount = 1,
            VerifyRequired = false,
            Iteration = 1,
            Acceptance = "acceptance",
            Touches = [],
            CreatedAt = "2026-01-01T00:00:00Z",
            UpdatedAt = "2026-01-01T00:00:00Z",
        };

    private static FleetAttachment MakeAttachment(
        string id = "A-1",
        string taskId = "T-0001") => new()
        {
            Id = id,
            TaskId = taskId,
            OriginalFileName = "notes.txt",
            DisplayName = "notes.txt",
            MediaType = "text/plain",
            ByteSize = 6,
            Sha256 = "abc",
            CreatedAt = "2026-01-01T00:00:00Z",
            StoragePath = $".fleet/attachments/{taskId}/{id}",
        };

    private static BoardStatus MakeStatus(
        StatusCounts? counts = null,
        string? capacityReason = null,
        bool needsTick = false,
        IReadOnlyList<string>? reasons = null,
        bool paused = false,
        string? pausedReason = null) => new()
        {
            Root = "/root",
            Counts = counts ?? new StatusCounts(),
            Wip = new WipStatus(),
            Capacity = capacityReason is null
                ? null
                : new CapacityStatus { Mode = "auto", Reason = capacityReason },
            NeedsTick = needsTick,
            Reasons = reasons ?? [],
            Paused = paused,
            PausedReason = pausedReason,
            GeneratedAt = "2026-01-01T00:00:00Z",
        };

    private static DeliveryRecord MakeDelivery() => new()
    {
        TaskId = "T-0001",
        Branch = "fleet/T-0001",
        Provider = "github",
    };

    private static ProjectRule MakeRule(string id = "R-0001") => new()
    {
        Id = id,
        Title = "Rule",
        Text = "Text",
        Kind = "requirement",
        Severity = "must",
        Enforcement = "review",
        Check = "check",
        Scope = ["src"],
        Source = "user",
        SourceTask = "T-0001",
        PreventionTask = "T-0002",
        CreatedAt = "2026-01-01T00:00:00Z",
        UpdatedAt = "2026-01-01T00:00:00Z",
    };

    private static Postmortem MakePostmortem(string id = "PM-0001") => new()
    {
        Id = id,
        Title = "Outage",
        Severity = "major",
        Status = "open",
        RootCause = "cause",
        Prevention = "prevent",
        SourceTask = "T-0001",
        RuleIds = ["R-0001"],
        GateTaskIds = ["T-0002"],
        CreatedAt = "2026-01-01T00:00:00Z",
        UpdatedAt = "2026-01-01T00:00:00Z",
    };

    private static RuleReviewStatus MakeRuleReviewStatus(bool due, string? taskId = null) => new()
    {
        Due = due,
        IntervalDays = 30,
        TaskId = taskId,
        LastReviewedAt = "2026-01-01T00:00:00Z",
        NextReviewAt = "2026-02-01T00:00:00Z",
    };

    private static BoardReviewStatus MakeBoardReviewStatus(bool due, string? taskId = null) => new()
    {
        Due = due,
        IntervalDays = 7,
        TaskId = taskId,
        LastReviewedAt = "2026-01-01T00:00:00Z",
        NextReviewAt = "2026-02-01T00:00:00Z",
    };

    private static SyncPlan MakeSyncPlan() => new()
    {
        Provider = "github",
        Board = new RemoteBoard { Provider = "github", Exists = true },
        Mode = "plan",
    };

    private static SyncStatus MakeSyncStatus() => new()
    {
        Config = new FleetSyncConfig(),
        State = new SyncState(),
    };

    private static SyncRunResult MakeSyncRun() => new()
    {
        Provider = "github",
        Imported = 1,
    };

    private static InitResult MakeInit() => new()
    {
        Root = "/root",
        Board = "/root/.fleet/board.sqlite3",
        BaseBranch = "main",
        WipDoing = 1,
    };

    private static QuotaPlan MakeQuota(IReadOnlyList<ReviewerChoice>? selected = null) => new()
    {
        GeneratedAt = "2026-01-01T00:00:00Z",
        Selected = selected,
    };

    private static CapacityPlan MakeCapacity(bool hardBlock = false, string reason = "ok") => new()
    {
        Mode = "auto",
        MaxTasks = 2,
        MaxLoad = 4,
        Load = 0,
        HardBlock = hardBlock,
        Reason = reason,
        Snapshot = new CapacitySnapshot
        {
            ProcessorCount = 4,
            MemoryBytes = 1,
            FreeDiskBytes = 1,
            TrackedFiles = 0,
        },
    };

    private static LoopDecision MakeLoopDecision() => new()
    {
        Action = "tick",
        Reason = "ready",
        Paused = false,
        NeedsTick = true,
        ContextLimit = 350_000,
        Phase = "idle",
    };

    private static LoopStatusInfo MakeLoopStatusInfo() => new()
    {
        Ticks = 1,
        ContextLimit = 350_000,
        NoProgressBackoffSeconds = 60,
        Paused = false,
    };

    private sealed class HostHarness
    {
        public FakeConsole Console { get; } = new();

        public FakeEnvironment Environment { get; } = new();

        public FakePaths Paths { get; } = new();

        public FakeEngineFactory Factory { get; } = new();

        public IRootGate Gate { get; set; } =
            new RootGate(StringComparer.Ordinal, TimeSpan.FromSeconds(30));

        public EngineHost Host => new(Console, Environment, Paths, Factory, Logging, Gate);

        public IEngineLogging Logging { get; set; } = new NullEngineLogging();

        public Task<int> Run(params string[] args) => Host.RunAsync(args);
    }

    private sealed class FakeConsole : IEngineConsole
    {
        private readonly Queue<string> _lines = new();

        public MemoryStream Output { get; } = new();

        public List<string> Errors { get; } = [];

        public int OpenCount { get; private set; }

        public string OutputText => Encoding.UTF8.GetString(Output.ToArray());

        public void Enqueue(string line) => _lines.Enqueue(line);

        private int _readCount;

        public int ReadCount => Volatile.Read(ref _readCount);

        public List<long> OutputLengthsAtRead { get; } = [];

        public string? ReadLine()
        {
            OutputLengthsAtRead.Add(Output.Length);
            Interlocked.Increment(ref _readCount);
            return _lines.Count == 0 ? null : _lines.Dequeue();
        }

        /// <summary>Receives the number of whole response lines on the output each time a new line completes; a no-op by default.</summary>
        public Action<int> OnResponseWritten { get; set; } = static _ => { };

        public Stream OpenOutput()
        {
            OpenCount++;
            return new FlushNotifyingStream(Output, this);
        }

        public void WriteErrorLine(string text) => Errors.Add(text);

        private int _responseCount;

        /// <summary>Forwards to the shared output and reports each completed flush.</summary>
        private sealed class FlushNotifyingStream(MemoryStream inner, FakeConsole console) : Stream
        {
            public override bool CanRead => false;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => inner.Length;

            public override long Position
            {
                get => inner.Position;
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

            public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);

            public override void WriteByte(byte value) => inner.WriteByte(value);

            public override void Flush() => inner.Flush();

            public override async Task FlushAsync(CancellationToken cancellationToken)
            {
                await inner.FlushAsync(cancellationToken);

                // A flush can also occur mid-line, so count completed lines rather than flushes.
                var lines = inner.GetBuffer().AsSpan(0, (int)inner.Length).Count((byte)'\n');
                if (lines > console._responseCount)
                {
                    console._responseCount = lines;
                    console.OnResponseWritten(lines);
                }
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }

        public JsonElement[] Responses() =>
            OutputText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonElement.Parse(line))
                .ToArray();
    }

    private sealed class FakeEnvironment : IEngineEnvironment
    {
        public string CurrentDirectory { get; set; } = "/cwd";

        public int ProcessId { get; set; } = 4242;

        public bool IsWindows { get; set; }
    }

    private sealed class TrackingGate : IRootGate, IDisposable
    {
        public bool Disposed { get; private set; }

        public Task<T> RunQueryAsync<T>(string root, string method, Action prepare, Func<T> work) =>
            throw new NotSupportedException();

        public Task<T> RunCommandAsync<T>(string root, string method, Func<T> work) =>
            throw new NotSupportedException();

        public Task<T> RunExclusiveAsync<T>(string root, string method, Func<T> work) =>
            throw new NotSupportedException();

        public void Dispose() => Disposed = true;
    }

    private sealed class FakePaths : IEnginePaths
    {
        public bool BoardExists { get; set; }

        public HashSet<string> ExistingFiles { get; } = [with(StringComparer.Ordinal)];

        public List<string> Resolved { get; } = [];

        public Func<string, string>? Resolver { get; set; }

        public string Resolve(string root)
        {
            Resolved.Add(root);
            return Resolver?.Invoke(root) ?? root;
        }

        public bool HasBoard(string root) => BoardExists;

        public bool FileExists(string path) => ExistingFiles.Contains(path);

        public string PausePath(string root) => Path.Combine(root, "pause");

        public string BoardPath(string root) => Path.Combine(root, "board.sqlite3");
    }

    private sealed class FakeEngineFactory : IEngineFactory
    {
        private readonly Dictionary<string, FakeEngine> _engines = [with(StringComparer.Ordinal)];

        public List<string> Created { get; } = [];

        public List<FakeEngine> Engines { get; } = [];

        public System.Collections.Concurrent.ConcurrentQueue<string> QueryCreated { get; } = new();

        public IEngine CreateQuery(string root)
        {
            QueryCreated.Enqueue(root);
            return EngineFor(root);
        }

        public FakeEngine EngineFor(string root)
        {
            if (!_engines.TryGetValue(root, out FakeEngine? engine))
            {
                engine = new FakeEngine(root);
                _engines[root] = engine;
            }

            return engine;
        }

        public IEngine Create(string root)
        {
            Created.Add(root);
            FakeEngine engine = EngineFor(root);
            Engines.Add(engine);
            return engine;
        }
    }

    private sealed class FakeEngine(string root) : IEngine
    {
        public string Root { get; } = root;

        public Func<string, JsonElement, object>? Handler { get; set; }

        public Func<PeakHourObservation?>? Peak { get; set; }

        public PeakHourObservation? ObservePeakHours() => Peak?.Invoke();

        public Func<LoopStallLogEntry?>? Stall { get; set; }

        public LoopStallLogEntry? ObserveLoopStall() => Stall?.Invoke();

        public List<(string Method, JsonElement Parameters)> Calls { get; } = [];

        public int Prepared;

        public void PrepareBoard() => Interlocked.Increment(ref Prepared);

        public object Dispatch(string method, JsonElement parameters)
        {
            lock (Calls)
            {
                Calls.Add((method, parameters.ValueKind == JsonValueKind.Undefined ? default : parameters.Clone()));
            }

            return Handler?.Invoke(method, parameters) ?? new { ok = true, root = Root };
        }
    }

    private sealed class FakeBoardSource : IEngineBoardSource
    {
        public IEngineBoard? Board { get; set; } = new FakeBoard();

        public List<string> Opened { get; } = [];

        public List<int> CallsAtOpen { get; } = [];

        public IEngineBoard? Open(string root)
        {
            Opened.Add(root);
            CallsAtOpen.Add((Board as FakeBoard)?.Calls.Count ?? 0);
            return Board;
        }
    }

    private sealed class RecordingBoardSource : IBoardSource
    {
        public int Opens { get; private set; }

        public FleetBoard Open(string root)
        {
            Opens++;
            throw new InvalidOperationException("recorded");
        }
    }

    private sealed class FakeBoard : IEngineBoard
    {
        public List<string> Calls { get; } = [];

        public List<FleetConfig> BoundConfigs { get; } = [];

        public RecordingBoardSource Recorder { get; } = new();

        public IBoardSource Source => Recorder;

        public void BindConfig(FleetConfig config) => BoundConfigs.Add(config);

        public FleetTask Task { get; set; } = MakeTask();

        public Exception? GetTaskError { get; set; }

        public FleetTask? ClaimNextResult { get; set; }

        public IReadOnlyList<FleetTask> Tasks { get; set; } = [];

        public BoardStatus Status { get; set; } = MakeStatus();

        public IReadOnlyList<BoardTask> BoardTaskList { get; set; } = [];

        public IntegrationResult Integration { get; set; } = new();

        public GcResult Gc { get; set; } = new();

        public IReadOnlyList<RecoveredTask> Recovered { get; set; } = [];
        public IReadOnlyList<RecoveredTask> DeadRecovered { get; set; } = [];

        public ISessionLiveness? LastLiveness { get; private set; }

        public IReadOnlyList<AssumptionRecord> Assumptions { get; set; } = [];

        public AssumptionRecord Assumption { get; set; } = new()
        {
            Id = 1,
            At = "2026-01-01T00:00:00Z",
            Text = "assumption",
        };

        public StatsResult StatsValue { get; set; } = new() { Counts = new StatusCounts() };

        public string Rendered { get; set; } = "board text";

        public AddTaskRequest? LastAdd { get; private set; }

        public string? LastId { get; private set; }

        public bool? LastReady { get; private set; }

        public string? LastActor { get; private set; }

        public UpdateTaskRequest? LastUpdate { get; private set; }

        public string? LastDependsOn { get; private set; }

        public TaskStatus? LastStatusFilter { get; private set; }

        public bool? LastReadyFilter { get; private set; }

        public int? LastLimit { get; private set; }

        public bool? LastIncludeArchived { get; private set; }

        public int? LastOffset { get; private set; }
        public string? LastTag { get; private set; }

        public bool? LastIncludeReviews { get; private set; }

        public bool? LastIncludeAttachments { get; private set; }

        public AddAttachmentRequest? LastAttachmentRequest { get; private set; }

        public string? LastAttachmentId { get; private set; }

        public FleetAttachment Attachment { get; set; } = MakeAttachment();

        public IReadOnlyList<FleetAttachment> AttachmentList { get; set; } = [];

        public byte[] AttachmentContent { get; set; } = [];

        public string? LastOwner { get; private set; }

        public string? LastSession { get; private set; }

        public int? LastLease { get; private set; }

        public int? LastMinutes { get; private set; }

        public string? LastNote { get; private set; }

        public string? LastNext { get; private set; }

        public bool? LastExtendLease { get; private set; }

        public string? LastSummary { get; private set; }

        public string? LastHead { get; private set; }

        public string? LastEvidence { get; private set; }

        public IReadOnlyList<string>? LastTests { get; private set; }

        public string? LastFamily { get; private set; }

        public ReviewVerdict? LastVerdict { get; private set; }

        public string? LastModel { get; private set; }

        public string? LastFindings { get; private set; }

        public VerificationStatus? LastVerification { get; private set; }

        public string? LastDegradedReview { get; private set; }

        public bool? LastFinishForce { get; private set; }

        public IReadOnlyList<string>? LastIntegrateTasks { get; private set; }

        public bool? LastAuto { get; private set; }

        public string? LastTest { get; private set; }

        public bool? LastPromote { get; private set; }

        public bool? LastConflictTasks { get; private set; }

        public bool? LastGcForce { get; private set; }

        public bool? LastDryRun { get; private set; }

        public string? LastReason { get; private set; }

        public string? LastText { get; private set; }

        public string? LastWhy { get; private set; }

        public string? LastTaskId { get; private set; }

        public bool? LastReversible { get; private set; }

        public string? LastFormat { get; private set; }

        public string? LastReviewer { get; private set; }

        public FleetTask AddTask(AddTaskRequest request)
        {
            Calls.Add("add");
            LastAdd = request;
            return Task;
        }

        public FleetTask Refine(string id, bool ready, string actor, UpdateTaskRequest changes)
        {
            Calls.Add("refine");
            LastId = id;
            LastReady = ready;
            LastActor = actor;
            LastUpdate = changes;
            return Task;
        }

        public FleetTask AddDependency(string id, string dependsOn)
        {
            Calls.Add("dep");
            LastId = id;
            LastDependsOn = dependsOn;
            return Task;
        }

        public IReadOnlyList<FleetTask> ListTasks(
            TaskStatus? status,
            bool ready,
            int? limit,
            bool includeArchived,
            int? offset,
            string? tag = null)
        {
            Calls.Add("list");
            LastTag = tag;
            LastStatusFilter = status;
            LastReadyFilter = ready;
            LastLimit = limit;
            LastIncludeArchived = includeArchived;
            LastOffset = offset;
            return Tasks;
        }

        public FleetTask GetTask(string id, bool includeReviews, bool includeAttachments)
        {
            Calls.Add("show");
            LastId = id;
            LastIncludeReviews = includeReviews;
            LastIncludeAttachments = includeAttachments;
            if (GetTaskError is not null)
            {
                throw GetTaskError;
            }

            return Task;
        }

        public BoardStatus StatusSummary()
        {
            Calls.Add("status");
            return Status;
        }

        public IReadOnlyList<BoardTask> BoardTasks()
        {
            Calls.Add("board_tasks");
            return BoardTaskList;
        }

        public FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes)
        {
            Calls.Add("claim_next");
            LastOwner = owner;
            LastSession = session;
            LastLease = leaseMinutes;
            return ClaimNextResult;
        }

        public FleetTask ClaimTask(string id, string owner, string? session, int? leaseMinutes)
        {
            Calls.Add("claim");
            LastId = id;
            LastOwner = owner;
            LastSession = session;
            LastLease = leaseMinutes;
            return Task;
        }

        public FleetTask AttachSession(string id, string session)
        {
            Calls.Add("attach");
            LastId = id;
            LastSession = session;
            return Task;
        }

        public string WorktreeRoot { get; set; } = "/unused";

        public string WorktreePath(string id)
        {
            Calls.Add("worktree_path");
            return WorktreeRoot;
        }

        public FleetAttachment AddAttachment(AddAttachmentRequest request)
        {
            Calls.Add("attach_file");
            LastId = request.TaskId;
            LastAttachmentRequest = request;
            return Attachment;
        }

        public IReadOnlyList<FleetAttachment> ListAttachments(string id)
        {
            Calls.Add("attachments");
            LastId = id;
            return AttachmentList;
        }

        public FleetAttachment GetAttachment(string id, string attachmentId)
        {
            Calls.Add("get_attachment");
            LastId = id;
            LastAttachmentId = attachmentId;
            return Attachment;
        }

        public byte[] OpenAttachment(string id, string attachmentId)
        {
            Calls.Add("open_attachment");
            LastId = id;
            LastAttachmentId = attachmentId;
            return AttachmentContent;
        }

        public void RemoveAttachment(string id, string attachmentId, string actor)
        {
            Calls.Add("remove_attachment");
            LastId = id;
            LastAttachmentId = attachmentId;
            LastActor = actor;
        }

        public TddRecordRequest? LastTdd { get; private set; }

        public FleetTask RecordTdd(string id, TddRecordRequest request)
        {
            Calls.Add("tdd_" + request.Kind);
            LastId = id;
            LastTdd = request;
            return Task;
        }

        public FleetTask Heartbeat(string id, int? minutes)
        {
            Calls.Add("heartbeat");
            LastId = id;
            LastMinutes = minutes;
            return Task;
        }

        public List<QuotaWaitingTask> Waiting { get; } = [];

        public string? LastQuotaRole { get; private set; }

        public string? LastQuotaStage { get; private set; }

        public string? LastQuotaReason { get; private set; }

        public List<string> Resumed { get; } = [];

        public FleetTask WaitForQuota(string id, string role, string stage, string reason, string actor)
        {
            Calls.Add("quota_wait");
            LastId = id;
            LastQuotaRole = role;
            LastQuotaStage = stage;
            LastQuotaReason = reason;
            return Task;
        }

        public FleetTask ResumeFromQuota(string id, string actor)
        {
            Calls.Add("quota_resume");
            Resumed.Add(id);
            return Task;
        }

        public IReadOnlyList<QuotaWaitingTask> QuotaWaiting()
        {
            Calls.Add("quota_waiting");
            return Waiting;
        }

        public FleetTask Checkpoint(string id, string note, string next, string actor, bool extendLease)
        {
            Calls.Add("checkpoint");
            LastId = id;
            LastNote = note;
            LastNext = next;
            LastActor = actor;
            LastExtendLease = extendLease;
            return Task;
        }

        public FleetTask Handoff(string id, string note, string next)
        {
            Calls.Add("handoff");
            LastId = id;
            LastNote = note;
            LastNext = next;
            return Task;
        }

        public FleetTask Submit(
            string id,
            string summary,
            string? head,
            string evidence,
            IReadOnlyList<string> tests)
        {
            Calls.Add("submit");
            LastId = id;
            LastSummary = summary;
            LastHead = head;
            LastEvidence = evidence;
            LastTests = tests;
            return Task;
        }

        public FleetTask RecordReview(
            string id,
            string family,
            ReviewVerdict verdict,
            string? model,
            string summary,
            string findings,
            string? session)
        {
            Calls.Add("review");
            LastId = id;
            LastFamily = family;
            LastVerdict = verdict;
            LastModel = model;
            LastSummary = summary;
            LastFindings = findings;
            LastSession = session;
            return Task;
        }

        public FleetTask RecordVerification(
            string id,
            VerificationStatus status,
            string evidence,
            string? session)
        {
            Calls.Add("verify");
            LastId = id;
            LastVerification = status;
            LastEvidence = evidence;
            LastSession = session;
            return Task;
        }

        public FleetTask Finish(string id, string summary, string? degradedReview, bool force)
        {
            Calls.Add("finish");
            LastId = id;
            LastSummary = summary;
            LastDegradedReview = degradedReview;
            LastFinishForce = force;
            return Task;
        }

        public string? LastDeliverBase { get; private set; }

        public DeliveryRecord Deliver(string id, string actor, string? body = null, string? baseBranchOverride = null)
        {
            Calls.Add("deliver");
            LastDeliverBase = baseBranchOverride;
            LastId = id;
            LastActor = actor;
            return MakeDelivery();
        }

        public DeliveryRecord RefreshDelivery(string id, string actor)
        {
            Calls.Add("delivery");
            LastId = id;
            LastActor = actor;
            return MakeDelivery();
        }

        public DeliveryStatusReadModel DeliveryStatus(string id)
        {
            Calls.Add("delivery_status");
            LastId = id;
            return new DeliveryStatusReadModel(MakeDelivery());
        }

        public DeliveryListReadModel DeliveryList()
        {
            Calls.Add("delivery_list");
            return new DeliveryListReadModel([MakeDelivery()]);
        }

        public DeliveryRecord RecordDeliveryReview(
            string id,
            ReviewVerdict verdict,
            string reviewer,
            string summary,
            string actor)
        {
            Calls.Add("delivery_review");
            LastId = id;
            LastVerdict = verdict;
            LastReviewer = reviewer;
            LastSummary = summary;
            LastActor = actor;
            return MakeDelivery();
        }

        public FleetTask MergeDelivery(string id, string actor)
        {
            Calls.Add("merge_pr");
            LastId = id;
            LastActor = actor;
            return Task;
        }

        public IntegrationResult Integrate(
            IReadOnlyList<string>? tasks,
            bool auto,
            string? test,
            bool? promote,
            bool createConflictTasks,
            string actor)
        {
            Calls.Add("integrate");
            LastIntegrateTasks = tasks;
            LastAuto = auto;
            LastTest = test;
            LastPromote = promote;
            LastConflictTasks = createConflictTasks;
            LastActor = actor;
            return Integration;
        }

        public GcResult GarbageCollect(bool force, bool dryRun, string actor)
        {
            Calls.Add("gc");
            LastGcForce = force;
            LastDryRun = dryRun;
            LastActor = actor;
            return Gc;
        }

        public FleetTask BlockTask(string id, string reason, string actor)
        {
            Calls.Add("block");
            LastId = id;
            LastReason = reason;
            LastActor = actor;
            return Task;
        }

        public FleetTask CancelTask(string id, string reason, string actor)
        {
            Calls.Add("cancel");
            LastId = id;
            LastReason = reason;
            LastActor = actor;
            return Task;
        }

        public FleetTask Unblock(string id, string actor)
        {
            Calls.Add("unblock");
            LastId = id;
            LastActor = actor;
            return Task;
        }

        public FleetTask Retry(string id, string actor)
        {
            Calls.Add("retry");
            LastId = id;
            LastActor = actor;
            return Task;
        }

        public IReadOnlyList<RecoveredTask> Recover(string actor)
        {
            Calls.Add("recover");
            LastActor = actor;
            return Recovered;
        }

        public IReadOnlyList<RecoveredTask> RecoverDeadOwners(ISessionLiveness liveness, string actor)
        {
            Calls.Add("recover-dead-owners");
            LastActor = actor;
            LastLiveness = liveness;
            return DeadRecovered;
        }

        public IReadOnlyList<AssumptionRecord> ListAssumptions()
        {
            Calls.Add("assume-list");
            return Assumptions;
        }

        public AssumptionRecord AddAssumption(
            string text,
            string why,
            string? taskId,
            bool reversible,
            string actor)
        {
            Calls.Add("assume-add");
            LastText = text;
            LastWhy = why;
            LastTaskId = taskId;
            LastReversible = reversible;
            LastActor = actor;
            return Assumption;
        }

        public FleetTask ArchiveTask(string id, string reason, string actor)
        {
            Calls.Add("archive");
            LastId = id;
            LastReason = reason;
            LastActor = actor;
            return Task;
        }

        public FleetTask RestoreTask(string id, string actor)
        {
            Calls.Add("restore");
            LastId = id;
            LastActor = actor;
            return Task;
        }

        public StatsResult Stats()
        {
            Calls.Add("stats");
            return StatsValue;
        }

        public string Render(string format)
        {
            Calls.Add("render");
            LastFormat = format;
            return Rendered;
        }
    }

    private sealed class FakeRules : IEngineRulesPort
    {
        public List<ProjectRule> Rules { get; set; } = [];

        public ProjectRule Rule { get; set; } = MakeRule();

        public bool? LastIncludeInactive { get; private set; }

        public IReadOnlyList<string>? LastTouches { get; private set; }

        public List<ProjectRule>? LastRendered { get; private set; }

        public string? LastId { get; private set; }

        public string? LastTitle { get; private set; }

        public string? LastText { get; private set; }

        public string? LastKind { get; private set; }

        public string? LastSeverity { get; private set; }

        public string? LastEnforcement { get; private set; }

        public string? LastCheck { get; private set; }

        public IReadOnlyList<string>? LastScope { get; private set; }

        public string? LastSource { get; private set; }

        public string? LastSourceTask { get; private set; }

        public string? LastPreventionTask { get; private set; }

        public RuleUpdate? LastUpdate { get; private set; }

        public IReadOnlyList<ProjectRule> List(bool includeInactive, IReadOnlyList<string>? touches)
        {
            LastIncludeInactive = includeInactive;
            LastTouches = touches;
            return Rules;
        }

        public string RenderMarkdown(IReadOnlyList<ProjectRule> rules)
        {
            LastRendered = [.. rules];
            return "rules-markdown";
        }

        public ProjectRule Get(string id)
        {
            LastId = id;
            return Rule;
        }

        public ProjectRule Add(
            string title,
            string text,
            string kind,
            string severity,
            string enforcement,
            string? check,
            IReadOnlyList<string> scope,
            string source,
            string? sourceTask,
            string? preventionTask)
        {
            LastTitle = title;
            LastText = text;
            LastKind = kind;
            LastSeverity = severity;
            LastEnforcement = enforcement;
            LastCheck = check;
            LastScope = scope;
            LastSource = source;
            LastSourceTask = sourceTask;
            LastPreventionTask = preventionTask;
            return Rule;
        }

        public ProjectRule Update(string id, RuleUpdate update)
        {
            LastId = id;
            LastUpdate = update;
            return Rule;
        }

        public ProjectRule Archive(string id)
        {
            LastId = id;
            ProjectRule archived = Rule;
            return archived;
        }
    }

    private sealed class FakePostmortems : IEnginePostmortemsPort
    {
        public List<Postmortem> Items { get; set; } = [];

        public Postmortem Item { get; set; } = MakePostmortem();

        public bool? LastIncludeClosed { get; private set; }

        public List<Postmortem>? LastRendered { get; private set; }

        public string? LastId { get; private set; }

        public PostmortemInput? LastInput { get; private set; }

        public PostmortemUpdate? LastUpdate { get; private set; }

        public IReadOnlyList<Postmortem> List(bool includeClosed)
        {
            LastIncludeClosed = includeClosed;
            return Items;
        }

        public string RenderMarkdown(IReadOnlyList<Postmortem> items)
        {
            LastRendered = [.. items];
            return "postmortems-markdown";
        }

        public Postmortem Get(string id)
        {
            LastId = id;
            return Item;
        }

        public Postmortem Add(PostmortemInput input)
        {
            LastInput = input;
            return Item;
        }

        public Postmortem Update(string id, PostmortemUpdate update)
        {
            LastId = id;
            LastUpdate = update;
            return Item;
        }
    }

    private sealed class FakeGlossary : IEngineGlossaryPort
    {
        public static GlossaryTerm Term { get; } = new()
        {
            Term = "Order",
            Definition = "A purchase",
            CreatedAt = "2026-01-01T00:00:00Z",
            UpdatedAt = "2026-01-01T00:00:00Z",
        };

        public bool? LastIncludeArchived { get; private set; }

        public IReadOnlyList<string>? LastTouches { get; private set; }

        public string? LastTerm { get; private set; }

        public IReadOnlyList<string>? LastAliases { get; private set; }

        public IReadOnlyList<string>? LastScope { get; private set; }

        public GlossaryUpdate? LastUpdate { get; private set; }

        public IReadOnlyList<GlossaryTerm> List(bool includeArchived, IReadOnlyList<string>? touches)
        {
            LastIncludeArchived = includeArchived;
            LastTouches = touches;
            return [Term];
        }

        public string Brief(IReadOnlyList<string>? touches)
        {
            LastTouches = touches;
            return "GLOSSARY: fake";
        }

        public GlossaryTerm Get(string term)
        {
            LastTerm = term;
            return Term;
        }

        public GlossaryTerm Add(string term, string definition, IReadOnlyList<string> aliases, IReadOnlyList<string> scope)
        {
            LastTerm = term;
            LastAliases = aliases;
            LastScope = scope;
            return Term;
        }

        public GlossaryTerm Update(string term, GlossaryUpdate update)
        {
            LastTerm = term;
            LastUpdate = update;
            return Term;
        }

        public GlossaryTerm Archive(string term)
        {
            LastTerm = term;
            GlossaryTerm archived = Term;
            return archived;
        }
    }

    private sealed class FakeRuleReviews : IEngineRuleReviewsPort
    {
        public Queue<RuleReviewStatus> Statuses { get; } = new();

        public RuleReviewStatus StatusResult { get; set; } = MakeRuleReviewStatus(due: false);

        public string? LastTaskId { get; private set; }

        public int? LastIntervalDays { get; private set; }

        public RuleReviewStatus Status() =>
            Statuses.Count > 0 ? Statuses.Dequeue() : StatusResult;

        public RuleReviewStatus SetTask(string taskId)
        {
            LastTaskId = taskId;
            return StatusResult;
        }

        public RuleReviewStatus MarkReviewed(int? intervalDays)
        {
            LastIntervalDays = intervalDays;
            return StatusResult;
        }
    }

    private sealed class FakeBoardReviews : IEngineBoardReviewsPort
    {
        public Queue<BoardReviewStatus> Statuses { get; } = new();

        public BoardReviewStatus StatusResult { get; set; } = MakeBoardReviewStatus(due: false);

        public string? LastTaskId { get; private set; }

        public int? LastIntervalDays { get; private set; }

        public bool? LastHasTasks { get; private set; }

        public bool? LastSetTaskHasTasks { get; private set; }

        public BoardReviewStatus Status(bool hasTasks)
        {
            LastHasTasks = hasTasks;
            return Statuses.Count > 0 ? Statuses.Dequeue() : StatusResult;
        }

        public BoardReviewStatus SetTask(string taskId, bool hasTasks)
        {
            LastTaskId = taskId;
            LastSetTaskHasTasks = hasTasks;
            return StatusResult;
        }

        public BoardReviewStatus MarkReviewed(int? intervalDays)
        {
            LastIntervalDays = intervalDays;
            return StatusResult;
        }
    }

    private sealed class StubLoopBoardReads : ILoopBoardReads
    {
        public BoardStatus StatusSummary() => MakeStatus();

        public bool HasTasks() => false;
    }

    private sealed class FakeLoop : IEngineLoopPort
    {
        public bool PausedResult { get; set; }

        public BoardStatus StatusResult { get; set; } = MakeStatus();

        public LoopDecision Decision { get; set; } = MakeLoopDecision();

        public LoopStatusInfo StatusInfoResult { get; set; } = MakeLoopStatusInfo();

        public LoopObservation? LastObservation { get; private set; }

        public bool? LastForce { get; private set; }

        public bool? LastSuccess { get; private set; }

        public bool? LastWaiting { get; private set; }

        public bool? LastContextError { get; private set; }

        public string? LastError { get; private set; }

        public bool PauseResult { get; set; } = true;

        public bool ResumeResult { get; set; } = true;

        public bool Paused() => PausedResult;

        public BoardStatus Status(bool force, ILoopBoardReads board)
        {
            LastForce = force;
            return StatusResult;
        }

        public LoopDecision Decide(LoopObservation observation, LoopPauseState pause, ILoopBoardReads board)
        {
            LastObservation = observation;
            return Decision;
        }

        public LoopStatusInfo RecordTick(
            bool success,
            bool waitingForUser,
            bool contextError,
            string? error,
            ILoopBoardReads board)
        {
            LastSuccess = success;
            LastWaiting = waitingForUser;
            LastContextError = contextError;
            LastError = error;
            return StatusInfoResult;
        }

        public int ClaimAttempts { get; private set; }

        public void RecordClaimAttempt() => ClaimAttempts++;

        public LoopStatusInfo StatusInfo(LoopObservation observation)
        {
            LastObservation = observation;
            return StatusInfoResult;
        }

        public LoopStatusInfo Reset() => StatusInfoResult;

        public bool Pause() => PauseResult;

        public bool Resume() => ResumeResult;
    }

    private sealed class FakeTicker : IEngineTickerPort
    {
        public bool ClaimResult { get; set; }

        public bool ReleaseResult { get; set; }

        public string? LastOwner { get; private set; }

        public int? LastPid { get; private set; }

        public bool Claim(string owner, int pid)
        {
            LastOwner = owner;
            LastPid = pid;
            return ClaimResult;
        }

        public bool Release(string owner)
        {
            LastOwner = owner;
            return ReleaseResult;
        }
    }

    private sealed class FakeSync : IEngineSyncPort
    {
        public SyncPlan PlanResult { get; set; } = MakeSyncPlan();

        public SyncStatus StatusResult { get; set; } = MakeSyncStatus();

        public SyncRunResult RunResult { get; set; } = MakeSyncRun();

        public FleetSyncConfig? LastPlanConfig { get; private set; }

        public bool PlanCalled { get; private set; }

        public FleetSyncConfig? LastEnableConfig { get; private set; }

        public bool? LastConfirmed { get; private set; }

        public bool? LastDryRun { get; private set; }

        public IBoardSource? LastBoards { get; private set; }

        public SyncPlan Plan(FleetSyncConfig? config, IBoardSource boards)
        {
            LastBoards = boards;
            PlanCalled = true;
            LastPlanConfig = config;
            return PlanResult;
        }

        public SyncStatus Enable(FleetSyncConfig config, bool confirmed)
        {
            LastEnableConfig = config;
            LastConfirmed = confirmed;
            return StatusResult;
        }

        public SyncStatus Status() => StatusResult;

        public SyncRunResult Now(bool dryRun, IBoardSource boards)
        {
            LastBoards = boards;
            LastDryRun = dryRun;
            return RunResult;
        }

        public SyncStatus Disable() => StatusResult;
    }

    private sealed class FakeInitializer : IEngineInitializerPort
    {
        public InitResult Result { get; set; } = MakeInit();

        public string? LastRoot { get; private set; }

        public string? LastBaseBranch { get; private set; }

        public int? LastWip { get; private set; }

        public bool? LastForce { get; private set; }

        public InitResult Initialize(string root, string? baseBranch, int? wipDoing, bool force)
        {
            LastRoot = root;
            LastBaseBranch = baseBranch;
            LastWip = wipDoing;
            LastForce = force;
            return Result;
        }
    }

    private sealed class FakeQuota : IEngineQuotaPort
    {
        public QuotaPlan CachedResult { get; set; } = MakeQuota();

        public QuotaPlan ProbeResult { get; set; } = MakeQuota();

        public IReadOnlyList<ReviewerChoice> Picked { get; set; } = [];

        public Queue<IReadOnlyList<ReviewerChoice>> PickedQueue { get; } = new();

        public Exception? CachedError { get; set; }

        public Exception? ProbeError { get; set; }

        public int ProbeCalls { get; private set; }

        public bool? LastRefresh { get; private set; }

        public int? LastMaxAge { get; private set; }

        public int? LastCount { get; private set; }

        public QuotaPlan Cached(string root)
        {
            if (CachedError is not null)
            {
                throw CachedError;
            }

            return CachedResult;
        }

        public QuotaPlan Probe(string root, bool refresh, int? maxAgeSeconds)
        {
            LastRefresh = refresh;
            LastMaxAge = maxAgeSeconds;
            ProbeCalls++;
            if (ProbeError is not null)
            {
                throw ProbeError;
            }

            return ProbeResult;
        }

        public IReadOnlyList<RoleSelection> RoleSelectionsResult { get; set; } = [];

        public IReadOnlyList<RoleSelection> SelectRoles(string root, QuotaPlan plan, FleetConfig config) =>
            RoleSelectionsResult;

        public IReadOnlyList<ReviewerChoice> PickReviewers(QuotaPlan plan, int count)
        {
            LastCount = count;
            return PickedQueue.Count > 0 ? PickedQueue.Dequeue() : Picked;
        }
    }

    private sealed class FakeGit : IEngineGitPort
    {
        public Queue<Func<string[], string>> OutQueue { get; } = new();

        public Func<string, int, PathListing>? ListPathsHandler { get; set; }

        public bool InsideWorkTree { get; set; }

        public List<string[]> Calls { get; } = [];

        public string Out(string root, string[] arguments)
        {
            Calls.Add(arguments);
            return OutQueue.Count > 0 ? OutQueue.Dequeue()(arguments) : string.Empty;
        }

        public PathListing ListPaths(string root, int sampleLimit) =>
            ListPathsHandler?.Invoke(root, sampleLimit) ?? new PathListing(0, []);

        public bool IsInsideWorkTree(string root) => InsideWorkTree;
    }

    private sealed class FakeProcesses : IEngineProcessPort
    {
        public ProcessResult Result { get; set; } = new(0, string.Empty, string.Empty);

        public Exception? Error { get; set; }

        public List<(string FileName, string[] Arguments, string WorkingDirectory, int Timeout)> Calls { get; } = [];

        public ProcessResult Run(
            string fileName,
            string[] arguments,
            string workingDirectory,
            int timeoutMilliseconds)
        {
            Calls.Add((fileName, arguments, workingDirectory, timeoutMilliseconds));
            if (Error is not null)
            {
                throw Error;
            }

            return Result;
        }
    }

    private sealed class FakeCapacity : IEngineCapacityPort
    {
        public CapacityPlan Result { get; set; } = MakeCapacity();

        public string? LastRoot { get; private set; }

        public FleetConfig? LastConfig { get; private set; }

        public CapacityPlan Plan(string root, FleetConfig config)
        {
            LastRoot = root;
            LastConfig = config;
            return Result;
        }
    }

    private sealed class FakeConfigs : IEngineConfigPort
    {
        public FleetConfig Config { get; set; } = new();

        public string? LastRoot { get; private set; }

        public FleetConfig Load(string root)
        {
            LastRoot = root;
            return Config;
        }

        public int Revision { get; set; } = 1;

        public ConfigSnapshot Snapshot(string root) => new(Revision, Load(root), null);

        public IDisposable Pin(string root) => new NullScope();

        private sealed class NullScope : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public void Sleep(TimeSpan duration)
        {
        }
    }

    private sealed class EngineHarness
    {
        public string Root { get; set; } = "/root";

        public FakeBoardSource Boards { get; } = new();

        public FakePaths Paths { get; } = new();

        public FakeEnvironment Environment { get; } = new();

        public FakeGit Git { get; } = new();

        public FakeProcesses Processes { get; } = new();

        public FakeCapacity Capacity { get; } = new();

        public FakeConfigs Configs { get; } = new();

        public FakeClock Clock { get; } = new();

        public FakeLoop Loop { get; } = new();

        public FakeTicker Ticker { get; } = new();

        public FakeSync Sync { get; } = new();

        public FakeRules Rules { get; } = new();

        public FakePostmortems Postmortems { get; } = new();

        public FakeGlossary Glossary { get; } = new();

        public FakeRuleReviews RuleReviews { get; } = new();

        public FakeBoardReviews BoardReviews { get; } = new();

        public FakeInitializer Initializer { get; } = new();

        public FakeQuota Quota { get; } = new();

        public IEffortVariantSupport? EffortSupport { get; set; }

        public IEffortDecisionLog? EffortLog { get; set; }

        public FakeBoard Board => (FakeBoard)Boards.Board!;

        public EnginePorts CreateEngineWith(IEngineConfigPort configs) => CreatePorts() with { Configs = configs };

        private EnginePorts CreatePorts() =>
            new(
                Boards,
                Paths,
                Environment,
                Git,
                Processes,
                Capacity,
                Configs,
                Clock,
                Loop,
                Ticker,
                Sync,
                Rules,
                Postmortems,
                Glossary,
                RuleReviews,
                BoardReviews,
                Initializer,
                Quota,
                new SpawnTarget(new SystemGitProbe(), TestFiles.FileSystem),
                EffortSupport: EffortSupport,
                EffortLog: EffortLog,
                Overrides: Overrides);

        public FleetEngine CreateEngine() => new(
            Root,
            new EnginePorts(
                Boards,
                Paths,
                Environment,
                Git,
                Processes,
                Capacity,
                Configs,
                Clock,
                Loop,
                Ticker,
                Sync,
                Rules,
                Postmortems,
                Glossary,
                RuleReviews,
                BoardReviews,
                Initializer,
                Quota,
                new SpawnTarget(new SystemGitProbe(), TestFiles.FileSystem),
                EffortSupport: EffortSupport,
                EffortLog: EffortLog,
                Overrides: Overrides,
                LoggingHealth: LoggingHealth),
            new AttachmentSourceResolver(HostAttachmentFileSystem.CreateDefault()));

        public IOpenCodeOverrideReader? Overrides { get; set; }

        public IEngineLoggingHealth? LoggingHealth { get; set; }

        public object Dispatch(string method, JsonElement? parameters = null) =>
            CreateEngine().Dispatch(method, parameters ?? default);
    }

    private sealed class TempRepo : IDisposable
    {
        public TempRepo(bool initialize = true)
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-engine-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            if (initialize)
            {
                _ = FleetInitializer.Initialize(Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
            }
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temporary repository is harmless.
            }
            catch (UnauthorizedAccessException)
            {
                // A leftover temporary repository is harmless.
            }
        }
    }

    // Test kind: collaboration test. Reload observations reach the engine log
    // for the workspace and carry only the revision or the closed reason.
    [Fact]
    public void ConfigReloadLogAdapterEmitsAWorkspaceScopedReloadedEvent()
    {
        // Arrange
        var logging = new RecordingEngineLogging();
        var adapter = new EngineConfigReloadLog(logging);

        // Act
        adapter.Reloaded("/workspace", 2);

        // Assert
        Assert.Equal(["config_reloaded"], logging.Events.Events.Select(call => call.Event));
        Assert.Equal(["/workspace"], logging.Events.OperationRequests.Select(request => request.Workspace));
    }

    // Test kind: collaboration test. A rejected edit reaches the engine log for
    // the workspace with the closed reason.
    [Fact]
    public void ConfigReloadLogAdapterEmitsAWorkspaceScopedRejectedEvent()
    {
        // Arrange
        var logging = new RecordingEngineLogging();
        var adapter = new EngineConfigReloadLog(logging);

        // Act
        adapter.Rejected("/workspace", "invalid_config");

        // Assert
        Assert.Equal(["config_reload_rejected"], logging.Events.Events.Select(call => call.Event));
        Assert.Equal(["/workspace"], logging.Events.OperationRequests.Select(request => request.Workspace));
    }

    private sealed class RecordingEngineLogging : IEngineLogging
    {
        public RecordingEngineLog Events { get; } = new();

        public List<int> StartProtocols { get; } = [];

        public List<(int Protocol, TimeSpan Uptime)> Stops { get; } = [];

        public string? FallbackReason { get; set; }

        public string? StartupProbeFailure { get; set; }

        public int DropReports { get; private set; }

        public List<(JsonElement Parameters, string WorkspaceRoot, EngineLogIngressResult Result)>
            Ingests
        { get; } = [];

        public Func<JsonElement, string, EngineLogIngressResult>? IngestHandler { get; set; }

        public IEngineLog Log => Events;

        public EngineLogIngressResult Ingest(JsonElement parameters, string workspaceRoot)
        {
            EngineLogIngressResult result = IngestHandler?.Invoke(parameters, workspaceRoot)
                ?? new EngineLogIngressResult(1, 0, 0, true, "debug");
            Ingests.Add((
                parameters.ValueKind == JsonValueKind.Undefined ? default : parameters.Clone(),
                workspaceRoot,
                result));
            return result;
        }

        public ValueTask StartAsync(int protocol)
        {
            StartProtocols.Add(protocol);
            Events.PipelineStarted();
            Events.HostStarted(protocol);
            return ValueTask.CompletedTask;
        }

        public void ReportDrops() => DropReports++;

        public ValueTask StopAsync(int protocol, TimeSpan uptime)
        {
            Stops.Add((protocol, uptime));
            Events.HostStopped(protocol, uptime);
            Events.PipelineStopped();
            return ValueTask.CompletedTask;
        }
    }

    private sealed record EngineLogCall(
        string Event,
        string? Method,
        LogOutcome? Outcome,
        string? Detail,
        OperationContext? Operation);

    private sealed class RecordingEngineLog : IEngineLog
    {
        public List<EngineLogCall> Events { get; } = [];

        public List<OperationContext> Operations { get; } = [];

        public List<(string? CorrelationId, string? Workspace, string? TaskId, string? SessionId)>
            OperationRequests
        { get; } = [];

        /// <summary>When set, an operation requested with no context at all throws it.</summary>
        public Exception? BareOperationFailure { get; set; }

        public OperationContext NewOperation(
            string? correlationId = null,
            string? workspace = null,
            string? taskId = null,
            string? sessionId = null)
        {
            if (BareOperationFailure is { } failure
                && correlationId is null && workspace is null && taskId is null && sessionId is null)
            {
                throw failure;
            }

            OperationRequests.Add((correlationId, workspace, taskId, sessionId));
            OperationContext operation = string.IsNullOrWhiteSpace(correlationId)
                ? LogCorrelation.NewRoot()
                : new OperationContext(correlationId, LogCorrelation.NewSpanId());
            Operations.Add(operation);
            return operation;
        }

        public void PipelineStarted() =>
            Events.Add(new EngineLogCall("pipeline.start", null, null, null, null));

        public void PipelineStopped() =>
            Events.Add(new EngineLogCall("pipeline.stop", null, null, null, null));

        public void HostStarted(int protocol) =>
            Events.Add(new EngineLogCall("host.start", null, null, null, null));

        public void HostStopped(int protocol, TimeSpan uptime) =>
            Events.Add(new EngineLogCall("host.stop", null, null, null, null));

        public void RequestRejected(OperationContext operation, string? method, string reason) =>
            Events.Add(new EngineLogCall("rejected", method, null, reason, operation));

        public void Dispatch(
            OperationContext operation,
            EngineDispatchKind kind,
            string method,
            LogOutcome outcome,
            long durationMicroseconds,
            string? errorCode) =>
            Events.Add(new EngineLogCall(
                kind == EngineDispatchKind.Command ? "command" : "query",
                method,
                outcome,
                errorCode,
                operation));

        public void PeakHourDecision(OperationContext operation, bool active, string? window) =>
            Events.Add(new EngineLogCall("peak_hours", null, null, $"{(active ? "paused" : "running")}:{window}", operation));

        public void LoopStall(OperationContext operation, LoopStallLogEntry entry) =>
            Events.Add(new EngineLogCall("loop_stall", entry.Action, null, $"{entry.State}:{entry.Outcome}", operation));

        public void UserAction(OperationContext operation, string method, LogOutcome outcome) =>
            Events.Add(new EngineLogCall("user", method, outcome, null, operation));

        public List<string> Lifecycle { get; } = [];

        public List<OperationContext> LifecycleOperations { get; } = [];

        public void RequestReceived(OperationContext operation, string requestId, string? method)
        {
            LifecycleOperations.Add(operation);
            Lifecycle.Add($"received:{requestId}:{method}");
        }

        public void RequestStarted(
            OperationContext operation,
            string requestId,
            string method,
            long queueWaitMs,
            string? busyMethod,
            long? busyAgeMs)
        {
            LifecycleOperations.Add(operation);
            Lifecycle.Add($"started:{requestId}:{method}:{busyMethod}:{busyAgeMs}");
        }

        public void RequestFinished(
            OperationContext operation,
            string requestId,
            string? method,
            long? queueWaitMs,
            long durationMs,
            LogOutcome outcome,
            string? errorCode)
        {
            LifecycleOperations.Add(operation);
            Lifecycle.Add($"finished:{requestId}:{method}:{(queueWaitMs is null ? "none" : "wait")}:{outcome}:{errorCode}");
        }

        public void LoggingFallback(string reason) =>
            Events.Add(new EngineLogCall("fallback", null, null, reason, null));

        public void ConfigReloaded(OperationContext operation, int revision) =>
            Events.Add(new EngineLogCall("config_reloaded", null, null, revision.ToString(System.Globalization.CultureInfo.InvariantCulture), null));

        public void ConfigReloadRejected(OperationContext operation, string reason) =>
            Events.Add(new EngineLogCall("config_reload_rejected", null, null, reason, null));
    }
}
