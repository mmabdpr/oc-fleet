using System.Text.Json;
using System.Text.Json.Nodes;
using OcFleet.Core.Logging;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// Non-VM contract tests for the shared golden ingress batch wire fixture.
/// The same JSON batch can be sent over the engine stdio boundary by any
/// producer.
/// </summary>
public sealed class EngineIngressGoldenBatchTests
{
    // Test kind: contract test. Each golden batch is accepted by the engine
    // ingress adapter exactly once per record with the origin stamped and no
    // raw identifier stored.
    [Theory]
    [InlineData(0, "plugin", 7)]
    [InlineData(1, "gui", 3)]
    [InlineData(2, "tui", 1)]
    public void GoldenIngressBatchIsAcceptedWithStampedOrigin(
        int batchIndex,
        string expectedOrigin,
        int expectedRecords)
    {
        // Arrange
        JsonNode fixture = JsonNode.Parse(File.ReadAllText(FixturePath()))!;
        JsonObject batch = fixture["batches"]!.AsArray()[batchIndex]!.AsObject();
        var root = batch["root"]!.GetValue<string>();
        var parameters = new JsonObject
        {
            ["root"] = root,
            ["origin"] = batch["origin"]!.GetValue<string>(),
            ["records"] = batch["records"]!.DeepClone(),
        };
        using var document = JsonDocument.Parse(parameters.ToJsonString());
        var write = new RecordingLogWrite();
        var hasher = new RecordingRefHasher();
        var ingress = new EngineLogIngress(write, hasher, LogCatalog.CreateCore(), new TestLogSink());

        // Act
        EngineLogIngressResult result = ingress.Ingest(document.RootElement, "/workspace-root");

        // Assert
        Assert.Equal(expectedRecords, result.Accepted);
        Assert.Equal(0, result.Filtered);
        Assert.Equal(0, result.Dropped);
        Assert.True(result.Stored);
        Assert.Equal("trace", result.MinLevel);
        Assert.Equal(expectedRecords, write.Specs.Count);
        Assert.Equal(expectedRecords, write.Contexts.Count);
        Assert.All(
            write.Specs,
            spec =>
            {
                Assert.True(LogCatalog.CreateCore().TryGet(spec.EventCode, out LogEventDefinition? definition));
                Assert.True(definition!.AcceptsFields(spec.Fields));
                Assert.Equal(expectedOrigin, spec.Fields.Values["origin"].Text);
            });
        Assert.Equal(expectedRecords, hasher.Calls.Count(call => call.Kind == LogRefKind.Workspace));
        Assert.All(
            hasher.Calls.Where(call => call.Kind == LogRefKind.Workspace),
            call => Assert.Equal("/workspace-root", call.Identifier));
        Assert.All(write.Specs, spec =>
        {
            var fields = spec.Fields.ToString();
            Assert.DoesNotContain("task-1", fields, StringComparison.Ordinal);
            Assert.DoesNotContain("session:1", fields, StringComparison.Ordinal);
            Assert.DoesNotContain("/workspace-root", fields, StringComparison.Ordinal);
        });
    }

    private static string FixturePath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
               && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException("could not locate the repository root");
        }

        return Path.Combine(
            directory.FullName,
            "tests",
            "OcFleet.Tests",
            "golden-ingress-batch.v1.json");
    }

    private sealed class RecordingLogWrite : ILogWrite
    {
        public List<LogEventSpec> Specs { get; } = [];

        public List<OperationContext> Contexts { get; } = [];

        public bool IsEnabled(LogLevel level) => true;

        public LogAdmission TryEmit(
            LogEventSpec spec,
            OperationContext context,
            LogFields? fields = null)
        {
            Specs.Add(spec);
            Contexts.Add(context);
            return LogAdmission.Accepted;
        }
    }

    private sealed class RecordingRefHasher : ILogRefHasher
    {
        public List<(LogRefKind Kind, string? Identifier)> Calls { get; } = [];

        public string? Hash(LogRefKind kind, string? identifier)
        {
            Calls.Add((kind, identifier));
            return kind switch
            {
                LogRefKind.Workspace => "11111111111111111111111111111111",
                LogRefKind.Task => "22222222222222222222222222222222",
                LogRefKind.Session => "33333333333333333333333333333333",
                _ => null,
            };
        }
    }
}
