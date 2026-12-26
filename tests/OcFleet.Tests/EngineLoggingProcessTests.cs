using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;
using Xunit.Abstractions;

namespace OcFleet.Tests;

/// <summary>
/// <para>
/// True external-boundary integration test for the engine process logging
/// path. It starts the built engine host, isolates its user-local store with
/// temporary HOME and XDG_STATE_HOME directories, sends one JSON query and one
/// JSON command over stdio, and reads the persisted dispatch records back with
/// the real query composition after the process exits.
/// </para>
/// <para>
/// Log admission is asynchronous and lossy by design: a producer never waits
/// for the pump, so a record offered while the pump holds the queue gate can
/// be dropped and counted as queue contention. The persisted-dispatch scenario
/// therefore retries a missing expected record in a fresh isolated home and
/// process, at most five times, only while the attempt is otherwise healthy
/// and every present dispatch or user-action record matches an exact expected
/// tuple at most once. Wrong fields, duplicates, or unexpected user-action
/// records are never retried and fail the final assertions.
/// </para>
/// </summary>
public sealed class EngineLoggingProcessTests(ITestOutputHelper output)
{
    private const int MaxAttempts = 5;

    // Test kind: true external-boundary integration test (real process, stdio
    // JSON, filesystem store). The default engine pipeline keeps Debug enabled,
    // so query dispatch records are persisted alongside the command dispatch,
    // and every dispatched operation carries hashed refs plus the inbound
    // correlation id.
    [Fact]
    public async Task EngineProcessPersistsQueryDispatchInIsolatedHome()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var baseDirectory = Path.Combine(
            Path.GetTempPath(),
            "oc-fleet-engine-logging-process-tests",
            Guid.NewGuid().ToString("n"));
        const string queryCorrelation = "1234567890abcdef1234567890abcdef";
        const string commandCorrelation = "abcdef0123456789abcdef0123456789";
        const string taskCorrelation = "fedcba9876543210fedcba9876543210";
        const string rawSession = "process-session-raw";
        const string rawTask = "T-raw-process";
        try
        {
            // Act
            IReadOnlyList<AttemptObservation> attempts = await RunAttemptsAsync(
                baseDirectory,
                queryCorrelation,
                commandCorrelation,
                taskCorrelation,
                rawSession,
                rawTask);

            // Assert
            Assert.NotEmpty(attempts);
            Assert.All(attempts, attempt => Assert.Empty(AttemptHealthFailures(attempt)));
            AttemptObservation lastAttempt = attempts[^1];
            var workspace = lastAttempt.Workspace;
            var expectedLogRoot = lastAttempt.ExpectedLogRoot;
            var exitCode = lastAttempt.ExitCode ?? -1;
            var error = lastAttempt.Stderr ?? string.Empty;
            JsonElement ping = lastAttempt.Ping.Value;
            JsonElement pause = lastAttempt.Pause.Value;
            JsonElement showError = lastAttempt.ShowError.Value;
            Assert.Equal(0, exitCode);
            Assert.DoesNotContain(
                "structured logging disabled",
                error,
                StringComparison.Ordinal);
            Assert.True(ping.GetProperty("ok").GetBoolean());
            Assert.Equal(workspace, ping.GetProperty("root").GetString());
            Assert.True(pause.GetProperty("paused").GetBoolean());
            Assert.Equal("process logging gate", pause.GetProperty("paused_reason").GetString());
            Assert.Equal("not_initialized", showError.GetProperty("code").GetString());
            Assert.True(File.Exists(LogRefHasher.SaltPath(new LogStoreLayout(expectedLogRoot))));
            var hasher = LogRefHasher.OpenExisting(new LogStoreLayout(expectedLogRoot));
            var expectedWorkspaceRef = hasher.Hash(LogRefKind.Workspace, workspace);
            var expectedTaskRef = hasher.Hash(LogRefKind.Task, rawTask);
            var expectedSessionRef = hasher.Hash(LogRefKind.Session, rawSession);
            Assert.NotNull(expectedWorkspaceRef);
            Assert.NotNull(expectedTaskRef);
            Assert.NotNull(expectedSessionRef);

            LogPage page = Assert.IsType<LogPage>(lastAttempt.Page);
            Assert.Equal(LogPageStatus.Available, page.Status);
            // Admission is lossy by design: a producer never waits for the
            // pump, so a request-scoped record offered while the pump holds the
            // queue gate is dropped and reported instead of persisted. Every
            // admitted record must still match the exact dispatch, field,
            // correlation, and hashed-reference contract, and the total offered
            // request records must be conserved across persisted records and
            // reported queue-contention drops.
            const int expectedRequestRecords = 13;
            LogRecord[] requestRecords = page.Records
                .Where(record => record.CorrelationId is queryCorrelation
                    or commandCorrelation
                    or taskCorrelation)
                .ToArray();
            Assert.True(requestRecords.Length <= expectedRequestRecords);
            Assert.True(
                requestRecords.Count(record => record.CorrelationId == queryCorrelation) <= 4);
            Assert.True(
                requestRecords.Count(record => record.CorrelationId == commandCorrelation) <= 5);
            Assert.True(
                requestRecords.Count(record => record.CorrelationId == taskCorrelation) <= 4);
            LogRecord[] droppedRecords = page.Records
                .Where(record => record.Event == "logging.pipeline.dropped")
                .ToArray();
            Assert.All(droppedRecords, dropped =>
            {
                Assert.Equal(LogLevel.Warn, dropped.Level);
                Assert.Equal(LogSubsystem.Logging, dropped.Subsystem);
                Assert.Equal("queue_contention", dropped.Attributes.Values["reason"].Text);
                Assert.True(dropped.Attributes.Values["count"].IntegerValue >= 1);
            });
            var reportedDrops = droppedRecords
                .Sum(record => record.Attributes.Values["count"].IntegerValue);
            Assert.True(
                requestRecords.Length + reportedDrops >= expectedRequestRecords,
                $"expected {expectedRequestRecords} request records or reported queue-contention drops, " +
                $"found {requestRecords.Length} records and {reportedDrops} drops");
            LogRecord[] queryDispatches = page.Records
                .Where(record => record.Event == "engine.query.dispatch")
                .ToArray();
            Assert.True(queryDispatches.Length <= 2);
            LogRecord[] pingDispatches = queryDispatches
                .Where(record => record.Attributes.Values["method"].Text == "ping")
                .ToArray();
            Assert.True(pingDispatches.Length <= 1);
            Assert.All(pingDispatches, queryDispatch =>
            {
                Assert.Equal(LogLevel.Debug, queryDispatch.Level);
                Assert.Equal(LogSubsystem.Method, queryDispatch.Subsystem);
                Assert.Equal(LogOutcome.Ok, queryDispatch.Outcome);
                Assert.Equal("ping", queryDispatch.Attributes.Values["method"].Text);
                Assert.Equal(queryCorrelation, queryDispatch.CorrelationId);
                Assert.Equal(expectedWorkspaceRef, queryDispatch.WorkspaceRef);
                Assert.Null(queryDispatch.TaskRef);
                Assert.Equal(expectedSessionRef, queryDispatch.SessionRef);
            });
            LogRecord[] taskDispatches = queryDispatches
                .Where(record => record.Attributes.Values["method"].Text == "show")
                .ToArray();
            Assert.True(taskDispatches.Length <= 1);
            Assert.All(taskDispatches, taskDispatch =>
            {
                Assert.Equal(LogOutcome.Error, taskDispatch.Outcome);
                Assert.Equal(taskCorrelation, taskDispatch.CorrelationId);
                Assert.Equal(expectedWorkspaceRef, taskDispatch.WorkspaceRef);
                Assert.Equal(expectedTaskRef, taskDispatch.TaskRef);
                Assert.Equal(expectedSessionRef, taskDispatch.SessionRef);
                var serializedTaskDispatch = LogRecordJson.SerializeToString(taskDispatch);
                Assert.DoesNotContain(workspace, serializedTaskDispatch, StringComparison.Ordinal);
                Assert.DoesNotContain(rawTask, serializedTaskDispatch, StringComparison.Ordinal);
                Assert.DoesNotContain(rawSession, serializedTaskDispatch, StringComparison.Ordinal);
            });
            Assert.Equal(queryDispatches.Length, pingDispatches.Length + taskDispatches.Length);
            LogRecord[] commandDispatches = page.Records
                .Where(record => record.Event == "engine.command.dispatch")
                .ToArray();
            Assert.True(commandDispatches.Length <= 1);
            Assert.All(commandDispatches, commandDispatch =>
            {
                Assert.Equal(LogLevel.Info, commandDispatch.Level);
                Assert.Equal(LogSubsystem.Method, commandDispatch.Subsystem);
                Assert.Equal(LogOutcome.Ok, commandDispatch.Outcome);
                Assert.Equal("loop_pause", commandDispatch.Attributes.Values["method"].Text);
                Assert.Equal(commandCorrelation, commandDispatch.CorrelationId);
                Assert.Equal(expectedWorkspaceRef, commandDispatch.WorkspaceRef);
                Assert.Null(commandDispatch.TaskRef);
                Assert.Equal(expectedSessionRef, commandDispatch.SessionRef);
            });
            LogRecord[] userActions = page.Records
                .Where(record => record.Event == "ui.action.invoke")
                .ToArray();
            Assert.True(userActions.Length <= 1);
            Assert.All(userActions, userAction =>
            {
                Assert.Equal(LogLevel.Info, userAction.Level);
                Assert.Equal("plugin", userAction.Attributes.Values["origin"].Text);
                Assert.Equal("loop_pause", userAction.Attributes.Values["action"].Text);
                Assert.Equal(commandCorrelation, userAction.CorrelationId);
                Assert.Equal(expectedWorkspaceRef, userAction.WorkspaceRef);
                Assert.Null(userAction.TaskRef);
                Assert.Equal(expectedSessionRef, userAction.SessionRef);
            });
            Assert.DoesNotContain(page.Records, record => record.Event == "engine.user.action");
            var missingRequired = 4
                - queryDispatches.Length
                - commandDispatches.Length
                - userActions.Length;
            Assert.True(
                reportedDrops >= missingRequired,
                $"missing {missingRequired} required dispatch records without reported queue-contention drops");
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(baseDirectory);
        }
    }

    // Test kind: true external-boundary integration test (real process, stdio
    // JSON, filesystem store). The shared golden ingress batches cross the
    // engine wire contract unchanged, persist with engine-stamped fields, hash
    // raw references, and emit no dispatch, user-action, or rejection noise for
    // log_ingest.
    [Fact]
    public async Task EngineProcessIngestsGoldenBatchWithoutDispatchNoise()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var baseDirectory = Path.Combine(
            Path.GetTempPath(),
            "oc-fleet-engine-ingress-process-tests",
            Guid.NewGuid().ToString("n"));
        var home = Path.Combine(baseDirectory, "home");
        var stateHome = Path.Combine(baseDirectory, "state");
        var workspace = Path.Combine(baseDirectory, "workspace");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(stateHome);
        Directory.CreateDirectory(workspace);
        var expectedLogRoot = LogStoreLayout.ResolveRoot(
            home,
            stateHome,
            OperatingSystem.IsWindows(),
            OperatingSystem.IsMacOS());
        using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(GoldenBatchPath()));
        JsonElement[] batches = fixture.RootElement.GetProperty("batches").EnumerateArray().ToArray();
        Process? process = null;
        Task<string>? stderr = null;
        try
        {
            (process, stderr) = StartEngine(home, stateHome);

            // Act
            JsonElement ping = await Send(
                process,
                "ping-1",
                "ping",
                new Dictionary<string, object?> { ["root"] = workspace });
            var responses = new List<JsonElement>();
            var batchIndex = 0;
            foreach (JsonElement batch in batches)
            {
                responses.Add(await Send(
                    process,
                    $"ingest-{batchIndex}",
                    "log_ingest",
                    new Dictionary<string, object?>
                    {
                        ["root"] = workspace,
                        ["origin"] = batch.GetProperty("origin").GetString(),
                        ["records"] = batch.GetProperty("records").Clone(),
                    }));
                batchIndex++;
            }

            process.StandardInput.Close();
            Assert.True(
                process.WaitForExit(10_000),
                "engine did not exit after stdin closed");
            var error = await stderr;
            var exitCode = process.ExitCode;

            // Assert
            Assert.Equal(0, exitCode);
            Assert.DoesNotContain("structured logging disabled", error, StringComparison.Ordinal);
            Assert.Equal(
                ["log_ingest", "task_tags", "concurrent_requests"],
                ping.GetProperty("capabilities").EnumerateArray()
                    .Select(item => item.GetString()!)
                    .ToArray());
            // Admission is lossy by design: a producer never waits for the
            // pump, so a record offered while the pump holds the queue gate is
            // dropped and reported as dropped. The wire contract is therefore
            // conservation (every record is accepted, filtered, or dropped) and
            // exactness of what was accepted, not a fixed accepted count.
            var acceptedByOrigin = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var index = 0; index < batches.Length; index++)
            {
                var traceRecords = batches[index].GetProperty("records").EnumerateArray()
                    .Count(record => record.TryGetProperty("level", out JsonElement level)
                        && level.GetString() == "trace");
                var expectedCount = batches[index].GetProperty("records").GetArrayLength();
                JsonElement response = responses[index];
                var acceptedCount = response.GetProperty("accepted").GetInt32();
                Assert.Equal(
                    expectedCount - traceRecords,
                    acceptedCount + response.GetProperty("dropped").GetInt32());
                Assert.Equal(traceRecords, response.GetProperty("filtered").GetInt32());
                Assert.True(response.GetProperty("stored").GetBoolean());
                Assert.Equal("debug", response.GetProperty("min_level").GetString());
                acceptedByOrigin[batches[index].GetProperty("origin").GetString()!] = acceptedCount;
            }

            var hasher = LogRefHasher.OpenExisting(new LogStoreLayout(expectedLogRoot));
            var expectedWorkspaceRef = hasher.Hash(LogRefKind.Workspace, workspace);
            var expectedTaskRef = hasher.Hash(LogRefKind.Task, "task-1");
            var expectedSessionRef = hasher.Hash(LogRefKind.Session, "session:1");
            Assert.NotNull(expectedWorkspaceRef);
            Assert.NotNull(expectedTaskRef);
            Assert.NotNull(expectedSessionRef);
            using LogStoreComponents components = LogStoreComposition.Create(
                expectedLogRoot,
                new SystemClock(),
                LogCatalog.CreateCore(),
                new FleetRedactor());
            LogPage page = components.Query.ReadPage(new LogFilter(), null, 500);
            Assert.Equal(LogPageStatus.Available, page.Status);
            LogRecord[] ingested = page.Records
                .Where(record => record.Event.StartsWith("plugin.", StringComparison.Ordinal)
                    || record.Event.StartsWith("ui.", StringComparison.Ordinal)
                    || record.Event == "logging.ingress.dropped")
                .ToArray();
            Assert.Equal(acceptedByOrigin.Values.Sum(), ingested.Length);
            foreach (KeyValuePair<string, int> accepted in acceptedByOrigin)
            {
                Assert.Equal(
                    accepted.Value,
                    ingested.Count(record => record.Attributes.Values["origin"].Text == accepted.Key));
            }

            Assert.All(ingested, record =>
            {
                Assert.Equal(LogProcess.Engine, record.Process);
                Assert.Equal("0.8.1", record.Build);
                Assert.Matches(@"\A[0-9a-f]{32}\z", record.Instance);
                Assert.True(record.Sequence >= 1);
            });
            // Each golden record is offered once, so a record the lossy
            // admission dropped is absent and any admitted copy must match the
            // golden contract exactly.
            LogRecord[] rpcCalls = ingested.Where(record => record.Event == "plugin.rpc.call").ToArray();
            Assert.True(rpcCalls.Length <= 1);
            Assert.All(rpcCalls, rpcCall =>
            {
                Assert.Equal(LogLevel.Info, rpcCall.Level);
                Assert.Equal(LogOutcome.Ok, rpcCall.Outcome);
                Assert.Equal(123, rpcCall.DurationMicroseconds);
                Assert.Equal("0123456789abcdef0123456789abcdef", rpcCall.CorrelationId);
                Assert.Equal("0123456789abcdef", rpcCall.SpanId);
                Assert.Equal("fedcba9876543210", rpcCall.ParentSpanId);
                Assert.Equal(expectedWorkspaceRef, rpcCall.WorkspaceRef);
                Assert.Equal(expectedTaskRef, rpcCall.TaskRef);
                Assert.Equal(expectedSessionRef, rpcCall.SessionRef);
                Assert.Equal("plugin", rpcCall.Attributes.Values["origin"].Text);
                Assert.Equal("fleet.status", rpcCall.Attributes.Values["method"].Text);
                var serialized = LogRecordJson.SerializeToString(rpcCall);
                Assert.DoesNotContain(workspace, serialized, StringComparison.Ordinal);
                Assert.DoesNotContain("task-1", serialized, StringComparison.Ordinal);
                Assert.DoesNotContain("session:1", serialized, StringComparison.Ordinal);
            });
            LogRecord[] droppedRecords = ingested.Where(record => record.Event == "logging.ingress.dropped").ToArray();
            Assert.True(droppedRecords.Length <= 1);
            Assert.All(droppedRecords, dropped =>
            {
                Assert.Equal(LogLevel.Warn, dropped.Level);
                Assert.Equal(LogSubsystem.Logging, dropped.Subsystem);
                Assert.Equal(2, dropped.Attributes.Values["count"].IntegerValue);
            });
            LogRecord[] uiErrors = ingested.Where(record => record.Event == "ui.error").ToArray();
            Assert.True(uiErrors.Length <= 1);
            Assert.All(uiErrors, uiError =>
            {
                Assert.Equal(LogLevel.Error, uiError.Level);
                Assert.Equal(LogSubsystem.Ui, uiError.Subsystem);
                Assert.Equal("gui", uiError.Attributes.Values["origin"].Text);
            });
            Assert.DoesNotContain(
                page.Records,
                record => record.Event is "engine.command.dispatch"
                    or "engine.user.action"
                    or "engine.request.rejected");
        }
        finally
        {
            await StopEngineAsync(process, stderr);
            LogStorageFixtures.DeleteQuietly(baseDirectory);
        }
    }

    private async Task<IReadOnlyList<AttemptObservation>> RunAttemptsAsync(
        string baseDirectory,
        string queryCorrelation,
        string commandCorrelation,
        string taskCorrelation,
        string rawSession,
        string rawTask)
    {
        var attempts = new List<AttemptObservation>();
        for (var attemptNumber = 1; attemptNumber <= MaxAttempts; attemptNumber++)
        {
            AttemptObservation attempt = await RunAttemptAsync(
                baseDirectory,
                attemptNumber,
                queryCorrelation,
                commandCorrelation,
                taskCorrelation,
                rawSession,
                rawTask);
            attempts.Add(attempt);
            if (AttemptHealthFailures(attempt).Count > 0 || attemptNumber == MaxAttempts)
            {
                break;
            }

            List<string>? missing = MissingExpectedRecordsIfAttemptClean(
                attempt,
                queryCorrelation,
                commandCorrelation,
                taskCorrelation,
                rawSession,
                rawTask);
            if (missing is null || missing.Count == 0)
            {
                break;
            }

            output.WriteLine(
                $"engine process attempt {attemptNumber} omitted expected records " +
                $"({string.Join(", ", missing)}); retrying with a fresh home and process.");
        }

        return attempts;
    }

    private static async Task<AttemptObservation> RunAttemptAsync(
        string baseDirectory,
        int attemptNumber,
        string queryCorrelation,
        string commandCorrelation,
        string taskCorrelation,
        string rawSession,
        string rawTask)
    {
        var attemptDirectory = Path.Combine(baseDirectory, $"attempt-{attemptNumber}");
        var home = Path.Combine(attemptDirectory, "home");
        var stateHome = Path.Combine(attemptDirectory, "state");
        var workspace = Path.Combine(attemptDirectory, "workspace");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(stateHome);
        Directory.CreateDirectory(workspace);
        var expectedLogRoot = LogStoreLayout.ResolveRoot(
            home,
            stateHome,
            OperatingSystem.IsWindows(),
            OperatingSystem.IsMacOS());
        Process? process = null;
        Task<string>? stderr = null;
        try
        {
            (Process Process, Task<string> Stderr) started = StartEngine(home, stateHome);
            process = started.Process;
            stderr = started.Stderr;
            AttemptResponse ping = await SendObservedAsync(
                process,
                "query-1",
                "ping",
                new Dictionary<string, object?>
                {
                    ["root"] = workspace,
                    ["session"] = rawSession,
                },
                queryCorrelation);
            AttemptResponse pause = await SendObservedAsync(
                process,
                "command-1",
                "loop_pause",
                new Dictionary<string, object?>
                {
                    ["root"] = workspace,
                    ["reason"] = "process logging gate",
                    ["session"] = rawSession,
                },
                commandCorrelation);
            AttemptResponse showError = await SendObservedAsync(
                process,
                "query-2",
                "show",
                new Dictionary<string, object?>
                {
                    ["root"] = workspace,
                    ["id"] = rawTask,
                    ["session"] = rawSession,
                },
                taskCorrelation,
                expectError: true);
            process.StandardInput.Close();
            var processExited = process.WaitForExit(10_000);
            int? exitCode = null;
            string? error = null;
            LogPage? page = null;
            string? pageReadFailure = null;
            if (processExited)
            {
                exitCode = process.ExitCode;
                error = await started.Stderr;
                (page, pageReadFailure) = ReadPageObservation(expectedLogRoot);
            }

            return new AttemptObservation(
                workspace,
                expectedLogRoot,
                processExited,
                exitCode,
                error,
                ping,
                pause,
                showError,
                page,
                pageReadFailure);
        }
        finally
        {
            await StopEngineAsync(process, stderr);
        }
    }

    private static (LogPage? Page, string? Failure) ReadPageObservation(string expectedLogRoot)
    {
        try
        {
            using LogStoreComponents components = LogStoreComposition.Create(
                expectedLogRoot,
                new SystemClock(),
                LogCatalog.CreateCore(),
                new FleetRedactor());
            return (components.Query.ReadPage(new LogFilter(), null, 500), null);
        }
        catch (Exception exception) when (
            exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return (null, $"{exception.GetType().Name}: {exception.Message}");
        }
    }

    private static List<string> AttemptHealthFailures(AttemptObservation attempt)
    {
        var failures = new List<string>();
        AppendProcessHealthFailures(attempt, failures);
        AppendPingHealthFailures(attempt, failures);
        AppendPauseHealthFailures(attempt, failures);
        AppendShowHealthFailures(attempt, failures);
        AppendPageHealthFailures(attempt, failures);
        return failures;
    }

    private static void AppendProcessHealthFailures(
        AttemptObservation attempt,
        List<string> failures)
    {
        if (!attempt.ProcessExited)
        {
            failures.Add("engine did not exit after stdin closed");
        }

        if (attempt.ExitCode != 0)
        {
            failures.Add(
                $"engine exit code was {attempt.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "missing"}");
        }

        if (attempt.Stderr is not { } stderr)
        {
            failures.Add("engine stderr was not captured");
        }
        else if (stderr.Contains("structured logging disabled", StringComparison.Ordinal))
        {
            failures.Add("engine reported structured logging disabled on stderr");
        }
    }

    private static void AppendPingHealthFailures(
        AttemptObservation attempt,
        List<string> failures)
    {
        if (attempt.Ping.Failure is { } pingFailure)
        {
            failures.Add($"ping request failed: {pingFailure}");
            return;
        }

        if (!HasBoolean(attempt.Ping.Value, "ok", true))
        {
            failures.Add("ping response did not report ok=true");
        }

        if (!HasString(attempt.Ping.Value, "root", attempt.Workspace))
        {
            failures.Add("ping response root did not match the workspace");
        }
    }

    private static void AppendPauseHealthFailures(
        AttemptObservation attempt,
        List<string> failures)
    {
        if (attempt.Pause.Failure is { } pauseFailure)
        {
            failures.Add($"pause request failed: {pauseFailure}");
            return;
        }

        if (!HasBoolean(attempt.Pause.Value, "paused", true))
        {
            failures.Add("pause response did not report paused=true");
        }

        if (!HasString(attempt.Pause.Value, "paused_reason", "process logging gate"))
        {
            failures.Add("pause response paused_reason did not match");
        }
    }

    private static void AppendShowHealthFailures(
        AttemptObservation attempt,
        List<string> failures)
    {
        if (attempt.ShowError.Failure is { } showFailure)
        {
            failures.Add($"show request failed: {showFailure}");
        }
        else if (!HasString(attempt.ShowError.Value, "code", "not_initialized"))
        {
            failures.Add("show error code was not not_initialized");
        }
    }

    private static void AppendPageHealthFailures(
        AttemptObservation attempt,
        List<string> failures)
    {
        if (attempt.PageReadFailure is { } pageFailure)
        {
            failures.Add($"log page read failed: {pageFailure}");
        }
        else if (attempt.Page is not { Status: LogPageStatus.Available })
        {
            failures.Add("log page was not available");
        }
    }

    private static bool HasBoolean(JsonElement element, string name, bool expected)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(name, out JsonElement value))
        {
            return false;
        }

        return value.ValueKind ==
            (expected ? JsonValueKind.True : JsonValueKind.False);
    }

    private static bool HasString(JsonElement element, string name, string expected)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(name, out JsonElement value))
        {
            return false;
        }

        return value.ValueKind == JsonValueKind.String && value.GetString() == expected;
    }

    private static List<string>? MissingExpectedRecordsIfAttemptClean(
        AttemptObservation attempt,
        string queryCorrelation,
        string commandCorrelation,
        string taskCorrelation,
        string rawSession,
        string rawTask)
    {
        if (attempt.Page is not { } page)
        {
            return null;
        }

        ExpectedLogContext? expected = ExpectedContextForAttempt(
            attempt,
            queryCorrelation,
            commandCorrelation,
            taskCorrelation,
            rawSession,
            rawTask);
        if (expected is null)
        {
            return null;
        }

        HashSet<string>? present = PresentExpectedRecordKeys(page, expected);
        return present is null ? null : MissingExpectedRecordKeys(present);
    }

    private static ExpectedLogContext? ExpectedContextForAttempt(
        AttemptObservation attempt,
        string queryCorrelation,
        string commandCorrelation,
        string taskCorrelation,
        string rawSession,
        string rawTask)
    {
        LogRefHasher hasher;
        try
        {
            hasher = LogRefHasher.OpenExisting(new LogStoreLayout(attempt.ExpectedLogRoot));
        }
        catch (Exception exception) when (
            exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }

        var workspaceRef = hasher.Hash(LogRefKind.Workspace, attempt.Workspace);
        var taskRef = hasher.Hash(LogRefKind.Task, rawTask);
        var sessionRef = hasher.Hash(LogRefKind.Session, rawSession);
        if (workspaceRef is null || taskRef is null || sessionRef is null)
        {
            return null;
        }

        return new ExpectedLogContext(
            attempt.Workspace,
            rawTask,
            rawSession,
            workspaceRef,
            taskRef,
            sessionRef,
            queryCorrelation,
            commandCorrelation,
            taskCorrelation);
    }

    private static HashSet<string>? PresentExpectedRecordKeys(
        LogPage page,
        ExpectedLogContext expected)
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (LogRecord record in page.Records)
        {
            if (record.Event == "engine.user.action")
            {
                return null;
            }

            if (record.Event is not ("engine.query.dispatch"
                or "engine.command.dispatch"
                or "ui.action.invoke"))
            {
                continue;
            }

            var key = ExpectedRecordKey(record, expected);
            if (key is null)
            {
                return null;
            }

            if (!present.Add(key))
            {
                return null;
            }
        }

        return present;
    }

    private static List<string> MissingExpectedRecordKeys(HashSet<string> present)
    {
        var missing = new List<string>();
        if (!present.Contains("ping query"))
        {
            missing.Add("ping query");
        }

        if (!present.Contains("show query"))
        {
            missing.Add("show query");
        }

        if (!present.Contains("pause command"))
        {
            missing.Add("pause command");
        }

        if (!present.Contains("loop_pause user action"))
        {
            missing.Add("loop_pause user action");
        }

        return missing;
    }

    private static string? ExpectedRecordKey(LogRecord record, ExpectedLogContext expected)
    {
        return record.Event switch
        {
            "engine.query.dispatch" => QueryDispatchKey(record, expected),
            "engine.command.dispatch" => CommandDispatchKey(record, expected),
            "ui.action.invoke" => UserActionKey(record, expected),
            _ => null,
        };
    }

    private static string? QueryDispatchKey(LogRecord record, ExpectedLogContext expected)
    {
        return IsPingDispatch(record, expected)
            ? "ping query"
            : QueryDispatchShowKey(record, expected);
    }

    private static bool IsPingDispatch(LogRecord record, ExpectedLogContext expected)
    {
        return HasTextAttribute(record, "method", "ping")
            && HasDispatchContext(
                record,
                expected,
                expected.QueryCorrelation,
                LogLevel.Debug,
                LogSubsystem.Method,
                LogOutcome.Ok);
    }

    private static string? CommandDispatchKey(LogRecord record, ExpectedLogContext expected)
    {
        return HasTextAttribute(record, "method", "loop_pause")
            && HasDispatchContext(
                record,
                expected,
                expected.CommandCorrelation,
                LogLevel.Info,
                LogSubsystem.Method,
                LogOutcome.Ok)
            ? "pause command"
            : null;
    }

    private static string? UserActionKey(LogRecord record, ExpectedLogContext expected)
    {
        return HasTextAttribute(record, "action", "loop_pause")
            && HasTextAttribute(record, "origin", "plugin")
            && record.CorrelationId == expected.CommandCorrelation
            && record.Level == LogLevel.Info
            && record.WorkspaceRef == expected.WorkspaceRef
            && record.TaskRef is null
            && record.SessionRef == expected.SessionRef
            ? "loop_pause user action"
            : null;
    }

    private static bool HasTextAttribute(LogRecord record, string name, string text)
    {
        return record.Attributes.Values.TryGetValue(name, out LogValue? value)
            && value.Text == text;
    }

    private static bool HasDispatchContext(
        LogRecord record,
        ExpectedLogContext expected,
        string correlation,
        LogLevel level,
        LogSubsystem subsystem,
        LogOutcome outcome)
    {
        return record.CorrelationId == correlation
            && record.Level == level
            && record.Subsystem == subsystem
            && record.Outcome == outcome
            && record.WorkspaceRef == expected.WorkspaceRef
            && record.TaskRef is null
            && record.SessionRef == expected.SessionRef;
    }

    private static string? QueryDispatchShowKey(LogRecord record, ExpectedLogContext expected)
    {
        if (!IsShowQuery(record, expected))
        {
            return null;
        }

        if (ContainsRawIdentifier(LogRecordJson.SerializeToString(record), expected))
        {
            return null;
        }

        return "show query";
    }

    private static bool IsShowQuery(LogRecord record, ExpectedLogContext expected)
    {
        return HasTextAttribute(record, "method", "show")
            && record.CorrelationId == expected.TaskCorrelation
            && record.Outcome == LogOutcome.Error
            && record.WorkspaceRef == expected.WorkspaceRef
            && record.TaskRef == expected.TaskRef
            && record.SessionRef == expected.SessionRef;
    }

    private static bool ContainsRawIdentifier(string serialized, ExpectedLogContext expected)
    {
        return serialized.Contains(expected.Workspace, StringComparison.Ordinal)
            || serialized.Contains(expected.RawTask, StringComparison.Ordinal)
            || serialized.Contains(expected.RawSession, StringComparison.Ordinal);
    }

    private static async Task<AttemptResponse> SendObservedAsync(
        Process process,
        string id,
        string method,
        object? parameters,
        string? correlationId,
        bool expectError = false)
    {
        var request = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters ?? new Dictionary<string, object?>(),
        };
        if (correlationId is not null)
        {
            request["correlation_id"] = correlationId;
        }

        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
            await process.StandardInput.FlushAsync();
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            if (string.IsNullOrWhiteSpace(line))
            {
                return new AttemptResponse(default, "engine returned no response");
            }

            using var document = JsonDocument.Parse(line);
            if (document.RootElement.TryGetProperty("error", out JsonElement error))
            {
                if (!expectError)
                {
                    return new AttemptResponse(default, error.GetRawText());
                }

                return new AttemptResponse(error.Clone(), null);
            }

            if (expectError)
            {
                return new AttemptResponse(
                    default,
                    "engine succeeded but an error was expected");
            }

            return new AttemptResponse(
                document.RootElement.GetProperty("result").Clone(),
                null);
        }
        catch (Exception exception) when (
            exception is IOException
                or InvalidOperationException
                or JsonException
                or KeyNotFoundException
                or TimeoutException)
        {
            return new AttemptResponse(
                default,
                $"{exception.GetType().Name}: {exception.Message}");
        }
    }

    private static async Task StopEngineAsync(Process? process, Task<string>? stderr)
    {
        if (process is null)
        {
            return;
        }

        if (!process.HasExited)
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (InvalidOperationException)
            {
                // The child already closed its input.
            }

            if (!process.WaitForExit(10_000))
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }

        if (stderr is not null)
        {
            try
            {
                await stderr.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                // Best effort during cleanup of a failed test.
            }
        }

        process.Dispose();
    }

    private sealed record AttemptObservation(
        string Workspace,
        string ExpectedLogRoot,
        bool ProcessExited,
        int? ExitCode,
        string? Stderr,
        AttemptResponse Ping,
        AttemptResponse Pause,
        AttemptResponse ShowError,
        LogPage? Page,
        string? PageReadFailure);

    private sealed record ExpectedLogContext(
        string Workspace,
        string RawTask,
        string RawSession,
        string WorkspaceRef,
        string TaskRef,
        string SessionRef,
        string QueryCorrelation,
        string CommandCorrelation,
        string TaskCorrelation);

    private sealed record AttemptResponse(JsonElement Value, string? Failure);

    private static string GoldenBatchPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException("could not locate OcFleet.slnx");
        }

        return Path.Combine(
            directory.FullName,
            "tests",
            "OcFleet.Tests",
            "golden-ingress-batch.v1.json");
    }

    private static (Process Process, Task<string> Stderr) StartEngine(string home, string stateHome)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        start.Environment["HOME"] = home;
        start.Environment["XDG_STATE_HOME"] = stateHome;
        start.ArgumentList.Add(EnginePath());
        Process process = Process.Start(start)
                      ?? throw new InvalidOperationException("could not start oc-fleet engine");
        return (process, process.StandardError.ReadToEndAsync());
    }

    private static async Task<JsonElement> Send(
        Process process,
        string id,
        string method,
        object? parameters = null,
        string? correlationId = null,
        bool expectError = false)
    {
        var request = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters ?? new Dictionary<string, object?>(),
        };
        if (correlationId is not null)
        {
            request["correlation_id"] = correlationId;
        }

        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
        await process.StandardInput.FlushAsync();
        var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(string.IsNullOrWhiteSpace(line), "engine returned no response");

        using var document = JsonDocument.Parse(line!);
        if (document.RootElement.TryGetProperty("error", out JsonElement error))
        {
            if (!expectError)
            {
                throw new InvalidOperationException(error.GetRawText());
            }

            return error.Clone();
        }

        if (expectError)
        {
            throw new InvalidOperationException("engine succeeded but an error was expected");
        }

        return document.RootElement.GetProperty("result").Clone();
    }

    private static string EnginePath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException("could not locate OcFleet.slnx");
        }

        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = output.Parent?.Name ?? "Release";
        var framework = output.Name;
        var path = Path.Combine(
            directory.FullName,
            "src",
            "OcFleet.Engine",
            "bin",
            configuration,
            framework,
            "oc-fleet-engine.dll");
        Assert.True(File.Exists(path), $"engine is not built at {path}");
        return path;
    }
}
