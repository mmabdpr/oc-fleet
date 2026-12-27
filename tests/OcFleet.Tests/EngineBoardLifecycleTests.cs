using System.Text.Json;
using System.Text.RegularExpressions;
using OcFleet.Core;
using OcFleet.Core.Engine;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// Guardrail and collaboration tests for the engine's board lifecycle. Every
/// dispatch route is classified once in the route table; the lifecycle binds
/// the board before a non-exempt handler runs, and handlers can never open
/// the board writably on their own.
/// </summary>
public sealed partial class EngineTests
{
    private static readonly string[] ExemptRoutes =
    [
        "ping", "loop_preflight", "loop_restart_plan", "loop_lease_status", "loop_lease_acquire", "loop_lease_release", "loop_create_reserve", "loop_create_resolve", "loop_create_release", "loop_candidate_read", "loop_candidate_clear", "loop_fence", "loop_place", "loop_quota_stop_record", "loop_quota_stop_ack",
        "loop_status", "loop_reset", "loop_pause", "loop_resume", "loop_ticker",
        "sync_enable", "sync_status", "sync_disable", "tool", "rules", "rule_show",
        "rule_add", "rule_update", "rule_archive", "postmortems", "postmortem_show", "postmortem_add",
        "postmortem_update", "postmortem_close", "glossary", "glossary_brief", "glossary_show", "term_add", "term_update", "term_archive", "rules_review_status", "rules_review_complete",
        "board_review_complete", "export", "doctor", "model_selections", "set_model_selections",
    ];

    private static readonly string[] ProductionProjects = ["OcFleet.Core", "OcFleet.Engine"];

    public static TheoryData<string> BoundRoutes() => RoutesWhere(BoardLifecycle.Bound);

    public static TheoryData<string> ExemptRouteNames()
    {
        var data = new TheoryData<string>();
        data.AddRange(ExemptRoutes);

        return data;
    }

    // Test kind: contract (guardrail) test.
    [Fact]
    public void EveryDispatchRouteIsClassifiedAndOnlyDiagnosticsAreExempt()
    {
        // Arrange
        IReadOnlyDictionary<string, BoardLifecycle> lifecycles = new EngineHarness().CreateEngine().RouteLifecycles;

        // Act
        IEnumerable<string> exempt = lifecycles.Where(pair => pair.Value == BoardLifecycle.Exempt).Select(pair => pair.Key);

        // Assert
        Assert.DoesNotContain(BoardLifecycle.Unclassified, lifecycles.Values);
        Assert.Equal(ExemptRoutes.Order(StringComparer.Ordinal), exempt.Order(StringComparer.Ordinal));
        Assert.Equal(["import", "init"], NamesWhere(BoardLifecycle.Owner).Order(StringComparer.Ordinal));
        Assert.Equal(["quota"], NamesWhere(BoardLifecycle.BoundForTask));
    }

    // Test kind: contract (guardrail) test.
    [Fact]
    public void OnlyTheLifecycleBindingStepOpensTheBoardInProductionCode()
    {
        // Arrange
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent ?? throw new InvalidOperationException("repository root not found");
        }

        var source = File.ReadAllText(Path.Combine(directory.FullName, "src", "OcFleet.Engine", "Program.cs"));

        // Act
        var opens = BoardOpenCallRegex().Count(source);

        // Assert
        Assert.Equal(1, opens);
    }

    // Test kind: collaboration test.
    [Theory]
    [MemberData(nameof(BoundRoutes))]
    public void BoundRoutesBindTheBoardOnceBeforeTheHandlerTouchesIt(string method)
    {
        // Arrange
        var harness = new EngineHarness();
        FleetEngine engine = harness.CreateEngine();
        using var parameters = JsonDocument.Parse("{}");

        // Act
        _ = Record.Exception(() => engine.Dispatch(method, parameters.RootElement));

        // Assert
        Assert.Equal(["/root"], harness.Boards.Opened);
        Assert.Equal([0], harness.Boards.CallsAtOpen);
    }

    // Test kind: collaboration test.
    [Theory]
    [MemberData(nameof(ExemptRouteNames))]
    public void ExemptRoutesNeverOpenTheBoard(string method)
    {
        // Arrange
        var harness = new EngineHarness();
        FleetEngine engine = harness.CreateEngine();
        using var parameters = JsonDocument.Parse("{}");

        // Act
        _ = Record.Exception(() => engine.Dispatch(method, parameters.RootElement));

        // Assert
        Assert.Empty(harness.Boards.Opened);
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("status")]
    [InlineData("delivery_list")]
    [InlineData("list")]
    public void QueryOnAnUninitializedRootReportsNotInitializedWithoutALazyOpen(string method)
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Boards.Board = null;
        FleetEngine engine = harness.CreateEngine();
        using var parameters = JsonDocument.Parse("{}");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => engine.Dispatch(method, parameters.RootElement));

        // Assert
        Assert.Equal("not_initialized", error.Code);
        Assert.Equal(["/root"], harness.Boards.Opened);
    }

    // Test kind: collaboration test.
    [Fact]
    public void QuotaWithoutATaskDoesNotBindTheBoard()
    {
        // Arrange
        var harness = new EngineHarness();
        FleetEngine engine = harness.CreateEngine();
        using var parameters = JsonDocument.Parse("{}");

        // Act
        _ = Record.Exception(() => engine.Dispatch("quota", parameters.RootElement));

        // Assert
        Assert.Empty(harness.Boards.Opened);
    }

    // Test kind: collaboration test.
    [Fact]
    public void QuotaWithATaskButNoReviewerCountSucceedsWithoutOpeningTheBoard()
    {
        // Arrange
        var harness = new EngineHarness();
        FleetEngine engine = harness.CreateEngine();
        using var parameters = JsonDocument.Parse("{\"task\":\"T-0001\"}");

        // Act
        var result = engine.Dispatch("quota", parameters.RootElement);

        // Assert
        Assert.NotNull(result);
        Assert.Empty(harness.Boards.Opened);
    }

    // Test kind: collaboration test.
    [Fact]
    public void QuotaWithATaskAndReviewerCountBindsTheBoardBeforeReadingIt()
    {
        // Arrange
        var harness = new EngineHarness();
        FleetEngine engine = harness.CreateEngine();
        using var parameters = JsonDocument.Parse("{\"task\":\"T-0001\",\"for_review\":1}");

        // Act
        _ = Record.Exception(() => engine.Dispatch("quota", parameters.RootElement));

        // Assert
        Assert.Equal(["/root"], harness.Boards.Opened);
    }

    // Test kind: contract (guardrail) test. Pins every production call site that
    // opens the writable board store, so a collaborator cannot open it behind
    // the lifecycle bind unnoticed.
    [Fact]
    public void OnlyThePinnedCollaboratorsOpenTheBoardStoreInProductionCode()
    {
        // Arrange
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent ?? throw new InvalidOperationException("repository root not found");
        }

        Regex pattern = BoardOpenReferenceRegex();
        IEnumerable<string> sources = ProductionProjects
            .SelectMany(project => Directory.EnumerateFiles(
                Path.Combine(directory.FullName, "src", project),
                "*.cs",
                SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"));

        // Act
        var opens = sources
            .Select(path => (File: Path.GetFileName(path), Count: pattern.Count(File.ReadAllText(path))))
            .Where(entry => entry.Count > 0)
            .OrderBy(entry => entry.File, StringComparer.Ordinal)
            .Select(entry => $"{entry.File}:{entry.Count}")
            .ToList();

        // Assert
        Assert.Equal(
            [
                "FleetBoardReviews.cs:1",
                "FleetLoop.cs:2",
                "FleetSync.cs:1",
                "Program.cs:2",
            ],
            opens);
    }

    private static List<string> NamesWhere(BoardLifecycle lifecycle) =>
        [.. new EngineHarness().CreateEngine().RouteLifecycles.Where(p => p.Value == lifecycle).Select(p => p.Key)];

    private static TheoryData<string> RoutesWhere(BoardLifecycle lifecycle)
    {
        var data = new TheoryData<string>();
        foreach (var name in NamesWhere(lifecycle))
        {
            data.Add(name);
        }

        return data;
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void CandidateReadProjectsTheStoredStateWithoutWriting()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 5));

        // Act
        JsonElement result = Json(CandidateEngine(store).Dispatch("loop_candidate_read", default));

        // Assert
        Assert.Equal("ses_b", result.GetProperty("candidate").GetString());
        Assert.Equal("ses_a", result.GetProperty("placement").GetString());
        Assert.Equal(5, result.GetProperty("generation").GetInt64());
        Assert.Empty(store.Saves);
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void CandidateClearAtTheExpectedGenerationPersistsTheClearedCandidate()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 5));

        // Act
        JsonElement result = Json(CandidateEngine(store).Dispatch("loop_candidate_clear", CandidateParams(5)));

        // Assert
        Assert.Equal("cleared", result.GetProperty("action").GetString());
        Assert.Equal(6, result.GetProperty("generation").GetInt64());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("candidate").ValueKind);
        Assert.Equal([new LoopLifecycleCheckpoint("ses_a", null, 6)], store.Saves);
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void CandidateClearAtAStaleGenerationLeavesTheCandidateUnchanged()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 5));

        // Act
        JsonElement result = Json(CandidateEngine(store).Dispatch("loop_candidate_clear", CandidateParams(4)));

        // Assert
        Assert.Equal("stale", result.GetProperty("action").GetString());
        Assert.Equal(5, result.GetProperty("generation").GetInt64());
        Assert.Equal("ses_b", result.GetProperty("candidate").GetString());
        Assert.Empty(store.Saves);
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void CandidateClearWithoutAStoredCandidateReportsNoneAndWritesNothing()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", null, 5));

        // Act
        JsonElement result = Json(CandidateEngine(store).Dispatch("loop_candidate_clear", CandidateParams(5)));

        // Assert
        Assert.Equal("none", result.GetProperty("action").GetString());
        Assert.Equal(5, result.GetProperty("generation").GetInt64());
        Assert.Empty(store.Saves);
    }

    // Test kind: collaboration test through the engine dispatch.
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"generation":"abc"}""")]
    public void CandidateClearRejectsAMissingOrNonNumericGeneration(string json)
    {
        // Arrange
        var store = new RecordingLifecycleStore();
        using var parameters = JsonDocument.Parse(json);

        // Act
        FleetException error = Assert.Throws<FleetException>(() =>
            CandidateEngine(store).Dispatch("loop_candidate_clear", parameters.RootElement));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Empty(store.Saves);
    }

    // Test kind: collaboration test through the engine dispatch (CQRS guardrail: status is a query).
    [Fact]
    public void LoopStatusWithAPendingQuotaStopSavesNothing()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", null, 5, null, PendingQuotaStop: new QuotaStopIntent("stop_1", "ses_a")));

        // Act
        _ = CandidateEngine(store).Dispatch("loop_status", JsonElement.Parse("{}"));

        // Assert
        Assert.Empty(store.Saves);
    }

    // Test kind: collaboration test through the engine dispatch (CQRS guardrail: the candidate read is a query).
    [Fact]
    public void CandidateReadProjectsTheQuotaStopFieldAndTheGenerationWithoutWriting()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", null, 5, null, PendingQuotaStop: new QuotaStopIntent("stop_1", "ses_a")));

        // Act
        JsonElement result = Json(CandidateEngine(store).Dispatch("loop_candidate_read", default));

        // Assert
        Assert.Equal(("stop_1", "ses_a", "ses_a", 5L), (
            result.GetProperty("quota_stop").GetProperty("id").GetString(),
            result.GetProperty("quota_stop").GetProperty("session").GetString(),
            result.GetProperty("placement").GetString(),
            result.GetProperty("generation").GetInt64()));
        Assert.Empty(store.Saves);
    }

    // Test kind: contract test of the engine reply the quota stop replay reads: a
    // resolved create records a candidate only, so until the plugin places a
    // session the placement reads null.
    [Fact]
    public void CandidateReadAfterAResolvedCreateReportsNoPlacement()
    {
        // Arrange
        FleetEngine engine = CandidateEngine(new RecordingLifecycleStore());
        engine.Dispatch("loop_lease_acquire", JsonElement.Parse("""{"owner":"owner-a"}"""));
        engine.Dispatch("loop_create_reserve", ReserveParams("create_1", "owner-a", 0));
        engine.Dispatch("loop_create_resolve", JsonElement.Parse("""{"generation":1,"id":"create_1","session":"ses_a"}"""));

        // Act
        JsonElement result = Json(engine.Dispatch("loop_candidate_read", default));

        // Assert
        Assert.Equal(("ses_a", JsonValueKind.Null), (
            result.GetProperty("candidate").GetString(),
            result.GetProperty("placement").ValueKind));
    }

    // Test kind: collaboration test through the engine dispatch (CQRS write fence:
    // the reservation requires a live unexpired lease owner and the observed generation).
    [Fact]
    public void LoopCreateReserveWithoutALeaseLeavesTheLifecycleUnchanged()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_old", null, 5));
        FleetEngine engine = CandidateEngine(store);

        // Act
        JsonElement result = Json(engine.Dispatch("loop_create_reserve", ReserveParams("create_1", "owner-a", 5)));

        // Assert
        Assert.Equal(("stale", 5L, JsonValueKind.Null), (
            result.GetProperty("action").GetString(),
            result.GetProperty("generation").GetInt64(),
            result.GetProperty("pending").ValueKind));
        Assert.Empty(store.Saves);
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReserveWithAnExpiredLeaseLeavesTheLifecycleUnchanged()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_old", null, 5));
        var harness = new EngineHarness();
        FleetEngine engine = CandidateEngine(store, harness);
        engine.Dispatch("loop_lease_acquire", JsonElement.Parse("""{"owner":"owner-a"}"""));
        harness.Clock.UtcNow = harness.Clock.UtcNow.AddMinutes(3);

        // Act
        JsonElement result = Json(engine.Dispatch("loop_create_reserve", ReserveParams("create_1", "owner-a", 5)));

        // Assert
        Assert.Equal(("stale", 5L, JsonValueKind.Null), (
            result.GetProperty("action").GetString(),
            result.GetProperty("generation").GetInt64(),
            result.GetProperty("pending").ValueKind));
        Assert.Empty(store.Saves);
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReserveWithAnotherLiveOwnerLeavesTheLifecycleUnchanged()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_old", null, 5));
        FleetEngine engine = CandidateEngine(store);
        engine.Dispatch("loop_lease_acquire", JsonElement.Parse("""{"owner":"owner-a"}"""));

        // Act
        JsonElement result = Json(engine.Dispatch("loop_create_reserve", ReserveParams("create_1", "owner-b", 5)));

        // Assert
        Assert.Equal(("stale", 5L, JsonValueKind.Null), (
            result.GetProperty("action").GetString(),
            result.GetProperty("generation").GetInt64(),
            result.GetProperty("pending").ValueKind));
        Assert.Empty(store.Saves);
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReserveWithAStaleGenerationLeavesTheLifecycleUnchanged()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_old", null, 5));
        FleetEngine engine = CandidateEngine(store);
        engine.Dispatch("loop_lease_acquire", JsonElement.Parse("""{"owner":"owner-a"}"""));

        // Act
        JsonElement result = Json(engine.Dispatch("loop_create_reserve", ReserveParams("create_1", "owner-a", 4)));

        // Assert
        Assert.Equal(("stale", 5L, JsonValueKind.Null), (
            result.GetProperty("action").GetString(),
            result.GetProperty("generation").GetInt64(),
            result.GetProperty("pending").ValueKind));
        Assert.Empty(store.Saves);
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReserveAtTheLiveOwnerAndGenerationPersistsTheReservation()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_old", null, 5));
        FleetEngine engine = CandidateEngine(store);
        engine.Dispatch("loop_lease_acquire", JsonElement.Parse("""{"owner":"owner-a"}"""));

        // Act
        JsonElement result = Json(engine.Dispatch("loop_create_reserve", ReserveParams("create_1", "owner-a", 5)));

        // Assert
        Assert.Equal(("reserved", 6L, "create_1"), (
            result.GetProperty("action").GetString(),
            result.GetProperty("generation").GetInt64(),
            result.GetProperty("pending").GetString()));
        LoopLifecycleCheckpoint saved = Assert.Single(store.Saves);
        Assert.Equal(6L, saved.Generation);
        Assert.Equal("create_1", saved.PendingCreate);
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReserveReportsPendingWithoutWritingWhileAnotherCreateIsUnresolved()
    {
        // Arrange
        var store = new RecordingLifecycleStore(
            new LoopLifecycleCheckpoint("ses_old", null, 5, PendingCreate: "create_0"));
        FleetEngine engine = CandidateEngine(store);
        engine.Dispatch("loop_lease_acquire", JsonElement.Parse("""{"owner":"owner-a"}"""));

        // Act
        JsonElement result = Json(engine.Dispatch("loop_create_reserve", ReserveParams("create_1", "owner-a", 5)));

        // Assert
        Assert.Equal(("pending", 5L, "create_0"), (
            result.GetProperty("action").GetString(),
            result.GetProperty("generation").GetInt64(),
            result.GetProperty("pending").GetString()));
        Assert.Empty(store.Saves);
    }

    // Test kind: state-based unit test of the reserve fence input contract.
    [Theory]
    [InlineData("""{"id":"create_1","owner":"owner-a"}""")]
    [InlineData("""{"id":"create_1","generation":5}""")]
    [InlineData("""{"owner":"owner-a","generation":5}""")]
    [InlineData("""{"id":"create_1","owner":"owner-a","generation":"abc"}""")]
    public void LoopCreateReserveRejectsMissingOrInvalidFenceFieldsWithoutWriting(string parameters)
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_old", null, 5));
        FleetEngine engine = CandidateEngine(store);

        // Act
        FleetException error = Assert.Throws<FleetException>(() =>
            engine.Dispatch("loop_create_reserve", JsonElement.Parse(parameters)));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Empty(store.Saves);
    }

    // Test kind: collaboration test through the engine dispatch.
    [Theory]
    [InlineData(5L, "recorded", 6L)]
    [InlineData(4L, "stale", 5L)]
    public void QuotaStopRecordJournalsOnlyAtTheExpectedGeneration(long expected, string action, long generation)
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", null, 5));

        // Act
        JsonElement result = Json(CandidateEngine(store).Dispatch("loop_quota_stop_record", QuotaStopParams(expected, "stop_1", "ses_a")));

        // Assert
        Assert.Equal((action, generation), (result.GetProperty("action").GetString(), result.GetProperty("generation").GetInt64()));
        Assert.Equal(action == "recorded" ? 1 : 0, store.Saves.Count);
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void QuotaStopRecordReportsPendingWhileAnIntentIsJournaled()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(null, null, 5, null, PendingQuotaStop: new QuotaStopIntent("stop_1", "ses_a")));

        // Act
        JsonElement result = Json(CandidateEngine(store).Dispatch("loop_quota_stop_record", QuotaStopParams(5, "stop_2", "ses_a")));

        // Assert
        Assert.Equal("pending", result.GetProperty("action").GetString());
        Assert.Empty(store.Saves);
    }

    // Test kind: collaboration test through the engine dispatch.
    [Theory]
    [InlineData(5L, "stop_1", "acked", 1)]
    [InlineData(4L, "stop_1", "stale", 0)]
    [InlineData(5L, "stop_9", "none", 0)]
    public void QuotaStopAckIsIdempotentAndFenced(long expected, string id, string action, int saves)
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(null, null, 5, null, PendingQuotaStop: new QuotaStopIntent("stop_1", "ses_a")));

        // Act
        JsonElement result = Json(CandidateEngine(store).Dispatch("loop_quota_stop_ack", QuotaStopParams(expected, id, null)));

        // Assert
        Assert.Equal((action, saves), (result.GetProperty("action").GetString(), store.Saves.Count));
    }

    // Test kind: contract test of the engine dispatch sequence the quota stop
    // replay relies on: fencing advances the generation and clears a matching
    // placement while leaving the pending intent for the fresh-generation ack.
    [Fact]
    public void FenceAdvancesTheGenerationAndKeepsTheJournaledQuotaStop()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", null, 5, null, PendingQuotaStop: new QuotaStopIntent("stop_1", "ses_a")));

        // Act
        JsonElement result = Json(CandidateEngine(store).Dispatch("loop_fence", JsonElement.Parse("""{"session":"ses_a"}""")));

        // Assert
        Assert.Equal(("fenced", 6L), (result.GetProperty("action").GetString(), result.GetProperty("generation").GetInt64()));
        LoopLifecycleCheckpoint saved = Assert.Single(store.Saves);
        Assert.Null(saved.Placement);
        Assert.Equal(6L, saved.Generation);
        Assert.Equal(new QuotaStopIntent("stop_1", "ses_a"), saved.PendingQuotaStop);
        Assert.Equal(["ses_a"], saved.Fenced);
    }

    // Test kind: contract test of the engine acknowledgement guard: the
    // generation read before fencing is stale and cannot clear the intent.
    [Fact]
    public void QuotaStopAckWithTheGenerationBeforeAFenceIsStale()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(null, null, 6, null, PendingQuotaStop: new QuotaStopIntent("stop_1", "ses_a")));

        // Act
        JsonElement result = Json(CandidateEngine(store).Dispatch("loop_quota_stop_ack", QuotaStopParams(5, "stop_1", null)));

        // Assert
        Assert.Equal(("stale", 6L, "stop_1", "ses_a"), (
            result.GetProperty("action").GetString(),
            result.GetProperty("generation").GetInt64(),
            result.GetProperty("quota_stop").GetProperty("id").GetString(),
            result.GetProperty("quota_stop").GetProperty("session").GetString()));
        Assert.Empty(store.Saves);
    }

    // Test kind: contract test of the engine acknowledgement guard: the
    // generation the fence advanced to clears the intent and stores the clear.
    [Fact]
    public void QuotaStopAckAtTheFreshGenerationAfterAFenceClearsTheIntent()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(null, null, 6, null, PendingQuotaStop: new QuotaStopIntent("stop_1", "ses_a")));

        // Act
        JsonElement result = Json(CandidateEngine(store).Dispatch("loop_quota_stop_ack", QuotaStopParams(6, "stop_1", null)));

        // Assert
        Assert.Equal(("acked", 7L, JsonValueKind.Null), (
            result.GetProperty("action").GetString(),
            result.GetProperty("generation").GetInt64(),
            result.GetProperty("quota_stop").ValueKind));
        LoopLifecycleCheckpoint saved = Assert.Single(store.Saves);
        Assert.Equal(7L, saved.Generation);
        Assert.Null(saved.PendingQuotaStop);
    }

    private static JsonElement QuotaStopParams(long generation, string id, string? session) =>
        JsonElement.Parse(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["generation"] = generation,
            ["id"] = id,
            ["session"] = session,
        }.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value)));

    private static JsonElement ReserveParams(string id, string owner, long generation) =>
        JsonElement.Parse(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id,
            ["owner"] = owner,
            ["generation"] = generation,
        }));

    private static FleetEngine CandidateEngine(RecordingLifecycleStore store, EngineHarness? harness = null)
    {
        harness ??= new EngineHarness();
        return new FleetEngine(
            harness.Root,
            harness.CreateEngineWith(harness.Configs),
            new AttachmentSourceResolver(HostAttachmentFileSystem.CreateDefault()),
            sharedLifecycle: store.Open());
    }

    private static JsonElement CandidateParams(long generation) =>
        JsonElement.Parse($$"""{"generation":{{generation}}}""");

    [GeneratedRegex(@"ports\.Boards\.Open\(")]
    private static partial Regex BoardOpenCallRegex();

    [GeneratedRegex(@"\b_?boards\.Open\(|\bports\.Boards\.Open\(")]
    private static partial Regex BoardOpenReferenceRegex();
}
