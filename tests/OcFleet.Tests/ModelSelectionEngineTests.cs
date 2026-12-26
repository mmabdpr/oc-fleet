using System.Text.Json;
using OcFleet.Core;
using OcFleet.Engine;
using Xunit;

namespace OcFleet.Tests;

/// <summary>Collaboration tests: the engine dispatches both model selection routes through owned ports.</summary>
public sealed partial class EngineTests
{
    private sealed class RecordingWriter : IEngineConfigWritePort
    {
        public List<ModelSelectionEdit> Replaced { get; } = [];

        public void Replace(string root, ModelSelectionEdit edit) => Replaced.Add(edit);
    }

    private sealed class FixedCatalog(params string[] models) : IModelCatalogPort
    {
        public IReadOnlyCollection<string> Models(string root) => models;
    }

    private static FleetEngine ModelSelectionEngine(EngineHarness harness, RecordingWriter? writer, IModelCatalogPort? catalog) =>
        new(
            harness.Root,
            harness.CreateEngineWith(harness.Configs) with { ConfigWriter = writer, ModelCatalog = catalog },
            new AttachmentSourceResolver(HostAttachmentFileSystem.CreateDefault()));

    private static JsonElement Params(string json) => JsonElement.Parse(json);

    [Fact]
    public void DispatchModelSelectionsReportsEveryRoleAndTheGlobalConflict()
    {
        // Arrange
        var harness = new EngineHarness { Overrides = new FakeOverrideReader(Pinned("worker", "prov/other")) };
        harness.Configs.Config = new FleetConfig { AgentModels = new AgentModels { Worker = "prov/model-a" } };
        FleetEngine engine = ModelSelectionEngine(harness, null, null);

        // Act
        JsonElement result = Json(engine.Dispatch("model_selections", default));

        // Assert
        Assert.Equal(10, result.GetProperty("roles").GetArrayLength());
        Assert.Equal("/cfg/opencode.json", result.GetProperty("conflicts")[0].GetProperty("source_path").GetString());
        Assert.False(result.GetProperty("needs_recovery").GetBoolean());
    }

    [Fact]
    public void DispatchModelSelectionsFlagsRecoveryWhenTheLoopModelDiffers()
    {
        // Arrange
        var harness = new EngineHarness { Overrides = new FakeOverrideReader(new([], [])) };
        harness.Configs.Config = new FleetConfig { AgentModels = new AgentModels { FleetLoop = "prov/model-a" } };
        FleetEngine engine = ModelSelectionEngine(harness, null, null);

        // Act
        JsonElement result = Json(engine.Dispatch("model_selections", Params("""{"loop_model":"prov/model-b"}""")));

        // Assert
        Assert.True(result.GetProperty("needs_recovery").GetBoolean());
        Assert.Contains("fleet_model_recover", result.GetProperty("recovery_hint").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DispatchSetModelSelectionsWritesOnceAndReturnsTheNewSelections()
    {
        // Arrange
        var harness = new EngineHarness { Overrides = new FakeOverrideReader(new([], [])) };
        var writer = new RecordingWriter();
        FleetEngine engine = ModelSelectionEngine(harness, writer, new FixedCatalog("prov/model-a"));

        // Act
        JsonElement result = Json(engine.Dispatch("set_model_selections", Params("""{"models":{"worker":"prov/model-a"}}""")));

        // Assert
        Assert.Equal("prov/model-a", Assert.Single(writer.Replaced).ModelOf("worker"));
        Assert.Equal(10, result.GetProperty("roles").GetArrayLength());
    }

    [Fact]
    public void DispatchSetModelSelectionsRejectsAnUnknownModelWithoutWriting()
    {
        // Arrange
        var harness = new EngineHarness { Overrides = new FakeOverrideReader(new([], [])) };
        var writer = new RecordingWriter();
        FleetEngine engine = ModelSelectionEngine(harness, writer, new FixedCatalog("prov/model-a"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() =>
            engine.Dispatch("set_model_selections", Params("""{"models":{"worker":"prov/missing"}}""")));

        // Assert
        Assert.Equal("invalid_model_selection", error.Code);
        Assert.Empty(writer.Replaced);
    }

    [Fact]
    public void DispatchSetModelSelectionsReportsUnavailableWithoutWriteWiring()
    {
        // Arrange
        var harness = new EngineHarness { Overrides = new FakeOverrideReader(new([], [])) };
        FleetEngine engine = ModelSelectionEngine(harness, null, null);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => engine.Dispatch("set_model_selections", default));

        // Assert
        Assert.Equal("model_selection_unavailable", error.Code);
    }

    [Fact]
    public void DispatchSetModelSelectionsRejectsMalformedParameters()
    {
        // Arrange
        var harness = new EngineHarness { Overrides = new FakeOverrideReader(new([], [])) };
        FleetEngine engine = ModelSelectionEngine(harness, new RecordingWriter(), new FixedCatalog("prov/model-a"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => engine.Dispatch("set_model_selections", Params("""{"models":[]}""")));

        // Assert
        Assert.Equal("invalid_params", error.Code);
    }
}
