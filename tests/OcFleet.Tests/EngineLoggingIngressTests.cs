using System.Text.Json;
using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit, collaboration, and contract tests for the write-only
/// engine log ingress adapter. Real process and file-system boundaries live in
/// the logging boundary and process suites.
/// </summary>
public sealed class EngineLoggingIngressTests
{
    private const string WorkspaceHash = "11111111111111111111111111111111";
    private const string TaskHash = "22222222222222222222222222222222";
    private const string SessionHash = "33333333333333333333333333333333";
    private const string ValidCorrelation = "0123456789abcdef0123456789abcdef";
    private const string ValidSpan = "0123456789abcdef";
    private const string ValidParent = "fedcba9876543210";

    // Test kind: state-based unit test. Every constructor port is required.
    [Theory]
    [InlineData("write")]
    [InlineData("refHasher")]
    [InlineData("catalog")]
    [InlineData("sink")]
    public void EngineLogIngressRequiresEveryOwnedPort(string missing)
    {
        // Arrange
        var write = new RecordingLogWrite();
        var refHasher = new RecordingRefHasher();
        var catalog = LogCatalog.CreateCore();
        ILogSink sink = new TestLogSink();

        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(() => missing switch
        {
            "write" => new EngineLogIngress(null!, refHasher, catalog, sink),
            "refHasher" => new EngineLogIngress(write, null!, catalog, sink),
            "catalog" => new EngineLogIngress(write, refHasher, null!, sink),
            _ => new EngineLogIngress(write, refHasher, catalog, null!),
        });

        // Assert
        Assert.Equal(missing, exception.ParamName);
    }

    // Test kind: state-based unit test. The request envelope is closed and
    // bounded before any record is admitted.
    [Theory]
    [InlineData("[]")]
    [InlineData("5")]
    [InlineData("\"text\"")]
    [InlineData("{\"origin\":\"plugin\",\"records\":[],\"extra\":1}")]
    [InlineData("{\"origin\":\"plugin\",\"origin\":\"plugin\",\"records\":[]}")]
    [InlineData("{\"root\":5,\"origin\":\"plugin\",\"records\":[]}")]
    [InlineData("{\"origin\":\"plugin\"}")]
    [InlineData("{\"origin\":\"plugin\",\"records\":{}}")]
    [InlineData("{\"records\":[]}")]
    [InlineData("{\"origin\":7,\"records\":[]}")]
    [InlineData("{\"origin\":\"cli\",\"records\":[]}")]
    public void IngestRejectsInvalidRequestEnvelope(string json)
    {
        // Arrange
        EngineLogIngress ingress = Ingress();
        using var document = JsonDocument.Parse(json);

        // Act
        FleetException exception = Assert.Throws<FleetException>(
            () => ingress.Ingest(document.RootElement, "/workspace"));

        // Assert
        Assert.Equal("invalid_params", exception.Code);
    }

    // Test kind: contract test. The request payload byte cap is enforced before
    // the closed field check.
    [Fact]
    public void IngestRejectsAnOversizeRequestPayload()
    {
        // Arrange
        EngineLogIngress ingress = Ingress();
        var payload = "{" + new string(' ', LogLimits.PayloadMaxBytes) + "\"origin\":\"plugin\",\"records\":[]}";
        using var document = JsonDocument.Parse(payload);

        // Act
        FleetException exception = Assert.Throws<FleetException>(
            () => ingress.Ingest(document.RootElement, "/workspace"));

        // Assert
        Assert.Equal("invalid_params", exception.Code);
        Assert.Contains("65532", exception.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test. The batch size cap is enforced before records
    // are validated.
    [Fact]
    public void IngestRejectsMoreRecordsThanTheBatchCap()
    {
        // Arrange
        EngineLogIngress ingress = Ingress();
        var records = string.Join(',', Enumerable.Repeat("{}", LogLimits.BatchMaxRecords + 1));
        using var document = JsonDocument.Parse($"{{\"origin\":\"plugin\",\"records\":[{records}]}}");

        // Act
        FleetException exception = Assert.Throws<FleetException>(
            () => ingress.Ingest(document.RootElement, "/workspace"));

        // Assert
        Assert.Equal("invalid_params", exception.Code);
        Assert.Contains("64", exception.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test. Each closed origin value is accepted and
    // stamped into the record attributes.
    [Theory]
    [InlineData("plugin")]
    [InlineData("gui")]
    [InlineData("tui")]
    public void IngestAcceptsEachClosedOrigin(string origin)
    {
        // Arrange
        var write = new RecordingLogWrite();
        EngineLogIngress ingress = Ingress(write);
        var json = $$"""
            {
              "root": "/workspace",
              "origin": "{{origin}}",
              "records": [
                { "event": "plugin.rpc.call", "attrs": { "method": "fleet.status" } }
              ]
            }
            """;
        using var document = JsonDocument.Parse(json);

        // Act
        EngineLogIngressResult result = ingress.Ingest(document.RootElement, "/workspace");

        // Assert
        Assert.Equal(1, result.Accepted);
        Assert.Equal(0, result.Filtered);
        Assert.Equal(0, result.Dropped);
        Assert.True(result.Stored);
        Assert.Equal("trace", result.MinLevel);
        Assert.Equal(
            origin,
            Assert.Single(write.Specs).Fields.Values["origin"].Text);
    }

    // Test kind: contract test. Unknown events, extra fields, free text, raw
    // identifier failures, and malformed optional fields reject one record each
    // without ever reaching the write port.
    [Theory]
    [InlineData("\"text\"")]
    [InlineData("[]")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"attrs\":{\"method\":\"fleet.status\"},\"extra\":1}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"event\":\"plugin.rpc.call\",\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":7,\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"plugin.unknown\",\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"board.add\",\"attrs\":{}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\"}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"attrs\":[]}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"attrs\":{\"method\":\"fleet.status\",\"origin\":\"gui\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"attrs\":{\"method\":null}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"attrs\":{\"method\":[]}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"attrs\":{\"method\":{}}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"attrs\":{\"method\":1.5}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"attrs\":{\"method\":true}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"attrs\":{\"method\":false}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"attrs\":{\"method\":\"fleet.status\",\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"attrs\":{\"method\":\"fleet.status\",\"Bad-Key\":\"x\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"attrs\":{\"method\":\"fleet.status\",\"extra\":\"x\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"attrs\":{\"method\":\"Bad Space\"}}")]
    [InlineData("{\"event\":\"plugin.engine.lifecycle\",\"attrs\":{\"action\":\"not-a-state\"}}")]
    [InlineData("{\"event\":\"logging.ingress.dropped\",\"attrs\":{\"reason\":\"queue_full\",\"count\":-1}}")]
    [InlineData("{\"event\":\"logging.ingress.dropped\",\"attrs\":{\"reason\":\"queue_full\",\"count\":1.5}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"level\":1,\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"level\":\"verbose\",\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"outcome\":1,\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"outcome\":\"unknown\",\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"dur_us\":\"1\",\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"dur_us\":1.5,\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"dur_us\":-1,\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"task\":5,\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"task\":\"bad task\",\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"task\":\"task_identifier_that_is_definitely_too_long\",\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"session\":5,\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"session\":\"bad/session\",\"attrs\":{\"method\":\"fleet.status\"}}")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"session\":\"session_identifier_that_is_definitely_far_too_long_for_the_bound_1234567890\",\"attrs\":{\"method\":\"fleet.status\"}}")]
    public void IngestRejectsAnInvalidRecordWithoutCallingTheWritePort(string recordJson)
    {
        // Arrange
        var write = new RecordingLogWrite();
        EngineLogIngress ingress = Ingress(write);
        using var document = JsonDocument.Parse(
            $"{{\"origin\":\"plugin\",\"records\":[{recordJson}]}}");

        // Act
        EngineLogIngressResult result = ingress.Ingest(document.RootElement, "/workspace");

        // Assert
        Assert.Equal(0, result.Accepted);
        Assert.Equal(0, result.Filtered);
        Assert.Equal(1, result.Dropped);
        Assert.Equal(0, write.TryEmitCalls);
        Assert.Empty(write.Specs);
    }

    // Test kind: contract test. A single record larger than the record byte cap
    // is rejected as dropped.
    [Fact]
    public void IngestRejectsAnOversizeRecord()
    {
        // Arrange
        var write = new RecordingLogWrite();
        EngineLogIngress ingress = Ingress(write);
        var record = "{"
            + new string(' ', LogLimits.RecordMaxBytes)
            + "\"event\":\"plugin.rpc.call\",\"attrs\":{\"method\":\"fleet.status\"}}";
        using var document = JsonDocument.Parse(
            $"{{\"origin\":\"plugin\",\"records\":[{record}]}}");

        // Act
        EngineLogIngressResult result = ingress.Ingest(document.RootElement, "/workspace");

        // Assert
        Assert.Equal(0, result.Accepted);
        Assert.Equal(1, result.Dropped);
        Assert.Equal(0, write.TryEmitCalls);
    }

    // Test kind: contract test. A free-text attribute longer than the shared
    // text bound is rejected.
    [Fact]
    public void IngestRejectsAnOversizeAttributeText()
    {
        // Arrange
        var write = new RecordingLogWrite();
        EngineLogIngress ingress = Ingress(write);
        var text = new string('a', LogLimits.TextMaxLength + 1);
        using var document = JsonDocument.Parse(
            $"{{\"origin\":\"plugin\",\"records\":[{{\"event\":\"plugin.rpc.call\",\"attrs\":{{\"method\":\"{text}\"}}}}]}}");

        // Act
        EngineLogIngressResult result = ingress.Ingest(document.RootElement, "/workspace");

        // Assert
        Assert.Equal(1, result.Dropped);
        Assert.Equal(0, write.TryEmitCalls);
    }

    // Test kind: contract test. A catalog event whose outcome set is closed
    // rejects an outcome outside that set.
    [Fact]
    public void IngestRejectsAnOutcomeOutsideTheCatalogEventAllowList()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var catalog = new LogCatalog(
        [
            new LogEventDefinition(
                "plugin.rpc.call",
                LogLevel.Info,
                LogSubsystem.Rpc,
                [
                    LogFieldDefinition.Text("origin", "plugin", "gui", "tui"),
                    LogFieldDefinition.Token("method"),
                ],
                allowedOutcomes: [LogOutcome.Ok]),
        ]);
        EngineLogIngress ingress = Ingress(write, catalog: catalog);
        using var document = JsonDocument.Parse(
            "{\"origin\":\"plugin\",\"records\":[{\"event\":\"plugin.rpc.call\","
            + "\"outcome\":\"error\",\"attrs\":{\"method\":\"fleet.status\"}}]}");

        // Act
        EngineLogIngressResult result = ingress.Ingest(document.RootElement, "/workspace");

        // Assert
        Assert.Equal(1, result.Dropped);
        Assert.Equal(0, write.TryEmitCalls);
    }

    // Test kind: collaboration test. A closed accepted, filtered, and dropped
    // record is admitted once each and counted by admission.
    [Fact]
    public void IngestCountsAcceptedFilteredAndDroppedAdmissions()
    {
        // Arrange
        var write = new RecordingLogWrite();
        write.Admissions.Enqueue(LogAdmission.Accepted);
        write.Admissions.Enqueue(LogAdmission.Filtered);
        write.Admissions.Enqueue(LogAdmission.Dropped);
        EngineLogIngress ingress = Ingress(write);
        using var document = JsonDocument.Parse(
            """
            {
              "origin": "plugin",
              "records": [
                { "event": "plugin.rpc.call", "attrs": { "method": "a" } },
                { "event": "plugin.rpc.call", "attrs": { "method": "b" } },
                { "event": "plugin.rpc.call", "attrs": { "method": "c" } }
              ]
            }
            """);

        // Act
        EngineLogIngressResult result = ingress.Ingest(document.RootElement, "/workspace");

        // Assert
        Assert.Equal(1, result.Accepted);
        Assert.Equal(1, result.Filtered);
        Assert.Equal(1, result.Dropped);
        Assert.Equal(3, write.TryEmitCalls);
        Assert.Equal(
            ["a", "b", "c"],
            write.Specs.Select(spec => spec.Fields.Values["method"].Text!).ToArray());
    }

    // Test kind: state-based unit test. Optional record fields take catalog
    // defaults when absent.
    [Fact]
    public void IngestUsesCatalogDefaultsForAbsentOptionalFields()
    {
        // Arrange
        var write = new RecordingLogWrite();
        EngineLogIngress ingress = Ingress(write);
        using var document = JsonDocument.Parse(
            "{\"origin\":\"plugin\",\"records\":[{\"event\":\"plugin.rpc.call\","
            + "\"attrs\":{\"method\":\"fleet.status\"}}]}");

        // Act
        ingress.Ingest(document.RootElement, "/workspace");

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal("plugin.rpc.call", spec.EventCode);
        Assert.Equal(LogLevel.Info, spec.Level);
        Assert.Null(spec.Outcome);
        Assert.Null(spec.DurationMicroseconds);
        Assert.Equal(1, spec.Attempt);
        Assert.Null(spec.ErrorCode);
    }

    // Test kind: collaboration test. Client tracing fields and raw task/session
    // identifiers are hashed into the operation context; the raw values are
    // never placed in attributes.
    [Fact]
    public void IngestHashesRawReferencesAndPreservesValidTracing()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var hasher = new RecordingRefHasher();
        EngineLogIngress ingress = Ingress(write, hasher);
        using var document = JsonDocument.Parse(
            $$"""
            {
              "origin": "plugin",
              "records": [
                {
                  "event": "plugin.rpc.call",
                  "level": "info",
                  "outcome": "ok",
                  "dur_us": 123,
                  "corr": "{{ValidCorrelation}}",
                  "span": "{{ValidSpan}}",
                  "parent": "{{ValidParent}}",
                  "task": "task-1",
                  "session": "session:1",
                  "attrs": { "method": "fleet.status" }
                }
              ]
            }
            """);

        // Act
        EngineLogIngressResult result = ingress.Ingest(document.RootElement, "/workspace");

        // Assert
        Assert.Equal(1, result.Accepted);
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal(LogLevel.Info, spec.Level);
        Assert.Equal(LogOutcome.Ok, spec.Outcome);
        Assert.Equal(123, spec.DurationMicroseconds);
        Assert.Equal("plugin", spec.Fields.Values["origin"].Text);
        OperationContext context = Assert.Single(write.Contexts);
        Assert.Equal(ValidCorrelation, context.CorrelationId);
        Assert.Equal(ValidSpan, context.SpanId);
        Assert.Equal(ValidParent, context.ParentSpanId);
        Assert.Equal(WorkspaceHash, context.WorkspaceRef);
        Assert.Equal(TaskHash, context.TaskRef);
        Assert.Equal(SessionHash, context.SessionRef);
        Assert.Equal(
            [
                (LogRefKind.Workspace, "/workspace"),
                (LogRefKind.Task, "task-1"),
                (LogRefKind.Session, "session:1"),
            ],
            hasher.Calls);
        Assert.DoesNotContain("task-1", spec.Fields.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("session:1", spec.Fields.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("/workspace", spec.Fields.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test. A valid correlation and span without a
    // parent span are preserved and references are still hashed.
    [Fact]
    public void IngestPreservesValidTracingWithoutAParentSpan()
    {
        // Arrange
        var write = new RecordingLogWrite();
        EngineLogIngress ingress = Ingress(write);
        using var document = JsonDocument.Parse(
            $$"""
            {
              "origin": "plugin",
              "records": [
                {
                  "event": "plugin.rpc.call",
                  "corr": "{{ValidCorrelation}}",
                  "span": "{{ValidSpan}}",
                  "attrs": { "method": "fleet.status" }
                }
              ]
            }
            """);

        // Act
        ingress.Ingest(document.RootElement, "/workspace");

        // Assert
        OperationContext context = Assert.Single(write.Contexts);
        Assert.Equal(ValidCorrelation, context.CorrelationId);
        Assert.Equal(ValidSpan, context.SpanId);
        Assert.Null(context.ParentSpanId);
        Assert.Equal(WorkspaceHash, context.WorkspaceRef);
        Assert.Null(context.TaskRef);
        Assert.Null(context.SessionRef);
    }

    // Test kind: collaboration test. Absent, malformed, or non-string tracing
    // fields start a fresh root while preserving the hashed references.
    [Theory]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"task\":\"task-1\",\"session\":\"session:1\",\"attrs\":{\"method\":\"fleet.status\"}}", null)]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"corr\":\"bad\",\"task\":\"task-1\",\"session\":\"session:1\",\"attrs\":{\"method\":\"fleet.status\"}}", "bad")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"corr\":7,\"task\":\"task-1\",\"session\":\"session:1\",\"attrs\":{\"method\":\"fleet.status\"}}", null)]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"span\":\"bad\",\"task\":\"task-1\",\"session\":\"session:1\",\"attrs\":{\"method\":\"fleet.status\"}}", null)]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"span\":false,\"task\":\"task-1\",\"session\":\"session:1\",\"attrs\":{\"method\":\"fleet.status\"}}", null)]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"corr\":\"0123456789abcdef0123456789abcdef\",\"task\":\"task-1\",\"session\":\"session:1\",\"attrs\":{\"method\":\"fleet.status\"}}", "0123456789abcdef0123456789abcdef")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"corr\":\"0123456789abcdef0123456789abcdef\",\"span\":\"0123456789abcdef\",\"parent\":\"bad\",\"task\":\"task-1\",\"session\":\"session:1\",\"attrs\":{\"method\":\"fleet.status\"}}", "0123456789abcdef0123456789abcdef")]
    [InlineData("{\"event\":\"plugin.rpc.call\",\"corr\":\"0123456789abcdef0123456789abcdef\",\"span\":\"0123456789abcdef\",\"parent\":[],\"task\":\"task-1\",\"session\":\"session:1\",\"attrs\":{\"method\":\"fleet.status\"}}", "0123456789abcdef0123456789abcdef")]
    public void IngestStartsAFreshRootWhenTracingIsAbsentOrInvalid(
        string recordJson,
        string? rejectedCorrelation)
    {
        // Arrange
        var write = new RecordingLogWrite();
        EngineLogIngress ingress = Ingress(write);
        using var document = JsonDocument.Parse(
            $"{{\"origin\":\"plugin\",\"records\":[{recordJson}]}}");

        // Act
        EngineLogIngressResult result = ingress.Ingest(document.RootElement, "/workspace");

        // Assert
        Assert.Equal(1, result.Accepted);
        OperationContext context = Assert.Single(write.Contexts);
        Assert.Matches(@"\A[0-9a-f]{32}\z", context.CorrelationId);
        Assert.Matches(@"\A[0-9a-f]{16}\z", context.SpanId);
        Assert.NotEqual(rejectedCorrelation, context.CorrelationId);
        Assert.Null(context.ParentSpanId);
        Assert.Equal(WorkspaceHash, context.WorkspaceRef);
        Assert.Equal(TaskHash, context.TaskRef);
        Assert.Equal(SessionHash, context.SessionRef);
    }

    // Test kind: collaboration test. A null reference hash omits the
    // corresponding refs instead of substituting raw identifiers.
    [Fact]
    public void IngestOmitsReferencesWhenTheHasherReturnsNull()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var hasher = new RecordingRefHasher { Responder = (_, _) => null };
        EngineLogIngress ingress = Ingress(write, hasher);
        using var document = JsonDocument.Parse(
            """
            {
              "origin": "plugin",
              "records": [
                {
                  "event": "plugin.rpc.call",
                  "task": "task-1",
                  "session": "session:1",
                  "attrs": { "method": "fleet.status" }
                }
              ]
            }
            """);

        // Act
        ingress.Ingest(document.RootElement, "/workspace");

        // Assert
        OperationContext context = Assert.Single(write.Contexts);
        Assert.Null(context.WorkspaceRef);
        Assert.Null(context.TaskRef);
        Assert.Null(context.SessionRef);
        Assert.Equal(
            [
                (LogRefKind.Workspace, "/workspace"),
                (LogRefKind.Task, "task-1"),
                (LogRefKind.Session, "session:1"),
            ],
            hasher.Calls);
    }

    // Test kind: state-based unit test. The response reports min_level from the
    // write port, including the fatal fallback when every level is disabled.
    [Theory]
    [InlineData("trace", "trace")]
    [InlineData("debug", "debug")]
    [InlineData("fatal", "fatal")]
    public void IngestReportsTheMinimumEnabledLevel(string enabledFrom, string expected)
    {
        // Arrange
        var write = new RecordingLogWrite
        {
            Enabled = enabledFrom == "fatal"
                ? _ => false
                : level => (int)level >= (int)Enum.Parse<LogLevel>(enabledFrom, ignoreCase: true),
        };
        EngineLogIngress ingress = Ingress(write);
        using var document = JsonDocument.Parse("{\"origin\":\"plugin\",\"records\":[]}");

        // Act
        EngineLogIngressResult result = ingress.Ingest(document.RootElement, "/workspace");

        // Assert
        Assert.Equal(expected, result.MinLevel);
    }

    // Test kind: state-based unit test. A no-op sink is reported as not stored.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void IngestReportsStoredOnlyForAPersistentSink(bool noOpSink, bool expected)
    {
        // Arrange
        ILogSink sink = noOpSink ? new NullLogSink() : new TestLogSink();
        var ingress = new EngineLogIngress(
            new RecordingLogWrite(),
            new RecordingRefHasher(),
            LogCatalog.CreateCore(),
            sink);
        using var document = JsonDocument.Parse("{\"origin\":\"plugin\",\"records\":[]}");

        // Act
        EngineLogIngressResult result = ingress.Ingest(document.RootElement, "/workspace");

        // Assert
        Assert.Equal(expected, result.Stored);
        Assert.False(noOpSink && result.Stored);
    }

    // Test kind: contract test. Every catalog event code outside the closed
    // ingress schema (including existing engine events and board events) is
    // rejected as dropped and never reaches TryEmit.
    [Fact]
    public void AnyRecordOutsideTheIngressCatalogIsRejected()
    {
        // Arrange
        var write = new RecordingLogWrite();
        EngineLogIngress ingress = Ingress(write);
        var invalidCodes = new[] { "board.add", "board.show", "", "PLUGIN.RPC.CALL", "plugin.unknown" };
        var outside = LogCatalog.CreateCore().Definitions
            .Where(definition => !definition.FieldRules.ContainsKey("origin"))
            .Select(definition => definition.Code)
            .Concat(invalidCodes)
            .Concat(Enumerable.Range(0, 32).Select(index => $"plugin.unknown.{index}"))
            .ToArray();
        var records = string.Join(
            ',',
            outside.Select(code =>
                JsonSerializer.Serialize(new
                {
                    @event = code,
                    attrs = new Dictionary<string, object>(),
                })));
        using var raw = JsonDocument.Parse($"{{\"origin\":\"plugin\",\"records\":[{records}]}}");
        JsonElement parameters = raw.RootElement.Clone();

        // Act
        EngineLogIngressResult result = ingress.Ingest(parameters, "/workspace");

        // Assert
        Assert.Equal(outside.Length, result.Dropped);
        Assert.Equal(0, result.Accepted);
        Assert.Equal(0, result.Filtered);
        Assert.Equal(0, write.TryEmitCalls);
        Assert.Empty(write.Specs);
    }

    // Test kind: property-style contract test. For a deterministic mixed batch,
    // every record is admitted through TryEmit at most once and every emitted
    // spec exists in the shipped catalog.
    [Fact]
    public void MixedBatchCallsTryEmitAtMostOncePerRecord()
    {
        // Arrange
        var write = new RecordingLogWrite();
        EngineLogIngress ingress = Ingress(write);
        const int recordCount = 64;
        var validMethods = new List<string>();
        var records = new List<string>();
        for (var index = 0; index < recordCount; index++)
        {
            if (index % 2 == 0)
            {
                var method = $"method_{index}";
                validMethods.Add(method);
                records.Add(JsonSerializer.Serialize(new
                {
                    @event = "plugin.rpc.call",
                    attrs = new Dictionary<string, string> { ["method"] = method },
                }));
            }
            else
            {
                records.Add(JsonSerializer.Serialize(new
                {
                    @event = $"plugin.outside.{index}",
                    attrs = new Dictionary<string, string>(),
                }));
            }
        }

        using var raw = JsonDocument.Parse(
            $"{{\"origin\":\"plugin\",\"records\":[{string.Join(',', records)}]}}");
        JsonElement parameters = raw.RootElement.Clone();

        // Act
        EngineLogIngressResult result = ingress.Ingest(parameters, "/workspace");

        // Assert
        Assert.Equal(recordCount / 2, result.Accepted);
        Assert.Equal(recordCount / 2, result.Dropped);
        Assert.Equal(0, result.Filtered);
        Assert.Equal(recordCount / 2, write.TryEmitCalls);
        Assert.True(write.TryEmitCalls <= recordCount);
        Assert.Equal(
            validMethods.OrderBy(value => value, StringComparer.Ordinal),
            write.Specs
                .Select(spec => spec.Fields.Values["method"].Text!)
                .OrderBy(value => value, StringComparer.Ordinal));
        Assert.All(
            write.Specs,
            spec =>
            {
                Assert.True(LogCatalog.CreateCore().TryGet(spec.EventCode, out LogEventDefinition? definition));
                Assert.True(definition!.AcceptsFields(spec.Fields));
            });
    }

    private static EngineLogIngress Ingress(
        RecordingLogWrite? write = null,
        ILogRefHasher? refHasher = null,
        LogCatalog? catalog = null,
        ILogSink? sink = null) =>
        new(
            write ?? new RecordingLogWrite(),
            refHasher ?? new RecordingRefHasher(),
            catalog ?? LogCatalog.CreateCore(),
            sink ?? new TestLogSink());

    private sealed class RecordingLogWrite : ILogWrite
    {
        public List<LogEventSpec> Specs { get; } = [];

        public List<OperationContext> Contexts { get; } = [];

        public Queue<LogAdmission> Admissions { get; } = new();

        public Func<LogLevel, bool> Enabled { get; init; } = _ => true;

        public int TryEmitCalls { get; private set; }

        public bool IsEnabled(LogLevel level) => Enabled(level);

        public LogAdmission TryEmit(
            LogEventSpec spec,
            OperationContext context,
            LogFields? fields = null)
        {
            TryEmitCalls++;
            Specs.Add(spec);
            Contexts.Add(context);
            return Admissions.Count > 0 ? Admissions.Dequeue() : LogAdmission.Accepted;
        }
    }

    private sealed class RecordingRefHasher : ILogRefHasher
    {
        public List<(LogRefKind Kind, string? Identifier)> Calls { get; } = [];

        public Func<LogRefKind, string?, string?>? Responder { get; init; }

        public string? Hash(LogRefKind kind, string? identifier)
        {
            Calls.Add((kind, identifier));
            if (Responder is not null)
            {
                return Responder(kind, identifier);
            }

            return kind switch
            {
                LogRefKind.Workspace => WorkspaceHash,
                LogRefKind.Task => TaskHash,
                LogRefKind.Session => SessionHash,
                _ => null,
            };
        }
    }
}
