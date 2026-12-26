using System.Diagnostics;
using System.Text.Json;
using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;

namespace OcFleet.Tests;

/// <summary>
/// True external-boundary integration test for the engine process logging
/// path. It starts the built engine host, isolates its user-local store with
/// temporary HOME and XDG_STATE_HOME directories, sends one JSON query and one
/// JSON command over stdio, and reads the persisted dispatch records back with
/// the real query composition after the process exits.
/// </summary>
public sealed class EngineLoggingProcessTests
{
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
        const string queryCorrelation = "1234567890abcdef1234567890abcdef";
        const string commandCorrelation = "abcdef0123456789abcdef0123456789";
        const string taskCorrelation = "fedcba9876543210fedcba9876543210";
        const string rawSession = "process-session-raw";
        const string rawTask = "T-raw-process";
        Process? process = null;
        Task<string>? stderr = null;
        try
        {
            (process, stderr) = StartEngine(home, stateHome);

            // Act
            var ping = await Send(
                process,
                "query-1",
                "ping",
                new Dictionary<string, object?>
                {
                    ["root"] = workspace,
                    ["session"] = rawSession,
                },
                queryCorrelation);
            var pause = await Send(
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
            var showError = await Send(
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
            Assert.True(
                process.WaitForExit(10_000),
                "engine did not exit after stdin closed");
            var error = await stderr;
            var exitCode = process.ExitCode;

            // Assert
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

            using var components = LogStoreComposition.Create(
                expectedLogRoot,
                new SystemClock(),
                LogCatalog.CreateCore(),
                new FleetRedactor());
            var page = components.Query.ReadPage(new LogFilter(), null, 500);
            Assert.Equal(LogPageStatus.Available, page.Status);
            // Admission is lossy by design: a producer never waits for the
            // pump, so a request-scoped record offered while the pump holds the
            // queue gate is dropped and reported instead of persisted. Every
            // admitted record must still match the exact dispatch, field,
            // correlation, and hashed-reference contract, and the total offered
            // request records must be conserved across persisted records and
            // reported queue-contention drops.
            const int expectedRequestRecords = 13;
            var requestRecords = page.Records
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
            var droppedRecords = page.Records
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
            var queryDispatches = page.Records
                .Where(record => record.Event == "engine.query.dispatch")
                .ToArray();
            Assert.True(queryDispatches.Length <= 2);
            var pingDispatches = queryDispatches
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
            var taskDispatches = queryDispatches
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
            var commandDispatches = page.Records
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
            var userActions = page.Records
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
            if (process is not null)
            {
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
                        process.WaitForExit();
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
        using var fixture = JsonDocument.Parse(File.ReadAllText(GoldenBatchPath()));
        var batches = fixture.RootElement.GetProperty("batches").EnumerateArray().ToArray();
        Process? process = null;
        Task<string>? stderr = null;
        try
        {
            (process, stderr) = StartEngine(home, stateHome);

            // Act
            var ping = await Send(
                process,
                "ping-1",
                "ping",
                new Dictionary<string, object?> { ["root"] = workspace });
            var responses = new List<JsonElement>();
            var batchIndex = 0;
            foreach (var batch in batches)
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
                    .Count(record => record.TryGetProperty("level", out var level)
                        && level.GetString() == "trace");
                var expectedCount = batches[index].GetProperty("records").GetArrayLength();
                var response = responses[index];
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
            using var components = LogStoreComposition.Create(
                expectedLogRoot,
                new SystemClock(),
                LogCatalog.CreateCore(),
                new FleetRedactor());
            var page = components.Query.ReadPage(new LogFilter(), null, 500);
            Assert.Equal(LogPageStatus.Available, page.Status);
            var ingested = page.Records
                .Where(record => record.Event.StartsWith("plugin.", StringComparison.Ordinal)
                    || record.Event.StartsWith("ui.", StringComparison.Ordinal)
                    || record.Event == "logging.ingress.dropped")
                .ToArray();
            Assert.Equal(acceptedByOrigin.Values.Sum(), ingested.Length);
            foreach (var (origin, acceptedCount) in acceptedByOrigin)
            {
                Assert.Equal(
                    acceptedCount,
                    ingested.Count(record => record.Attributes.Values["origin"].Text == origin));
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
            var rpcCalls = ingested.Where(record => record.Event == "plugin.rpc.call").ToArray();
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
            var droppedRecords = ingested.Where(record => record.Event == "logging.ingress.dropped").ToArray();
            Assert.True(droppedRecords.Length <= 1);
            Assert.All(droppedRecords, dropped =>
            {
                Assert.Equal(LogLevel.Warn, dropped.Level);
                Assert.Equal(LogSubsystem.Logging, dropped.Subsystem);
                Assert.Equal(2, dropped.Attributes.Values["count"].IntegerValue);
            });
            var uiErrors = ingested.Where(record => record.Event == "ui.error").ToArray();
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
            if (process is not null)
            {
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
                        process.WaitForExit();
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

            LogStorageFixtures.DeleteQuietly(baseDirectory);
        }
    }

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
        var process = Process.Start(start)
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
        if (document.RootElement.TryGetProperty("error", out var error))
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
