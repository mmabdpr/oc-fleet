using System.Text.Json;
using OcFleet.Core;
using OcFleet.Core.Engine;
using OcFleet.Engine;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

public sealed partial class EngineCoverageTests
{
    private static readonly string[] CreateFenceMethods = ["loop_create_reserve", "loop_create_resolve", "loop_create_release"];

    private const string CorruptLifecycleDiagnostic =
        "loop/lifecycle.json is corrupt; repair it and restart the engine";

    private static readonly string[] GuardedLifecycleRoutes =
    [
        "claim", "claim_next", "loop_create_reserve", "loop_create_resolve",
        "loop_create_release", "loop_candidate_clear", "loop_fence", "loop_place",
        "loop_quota_stop_record", "loop_quota_stop_ack",
    ];

    private static string LifecycleFilePath(string root) =>
        Path.Combine(FleetRoot.LoopDir(root), "lifecycle.json");

    private static IEngine CorruptLifecycleEngine(Harness harness, string content = "not json")
    {
        Directory.CreateDirectory(FleetRoot.LoopDir(harness.Root));
        File.WriteAllText(LifecycleFilePath(harness.Root), content);
        return harness.CreateEngine();
    }

    private static string GuardedRouteParams(string method, string taskId) => method switch
    {
        "claim" => $$"""{"id":"{{taskId}}","session":"ses_a"}""",
        "claim_next" => """{"session":"ses_a"}""",
        "loop_create_reserve" => """{"id":"create_1","owner":"owner-a","generation":0}""",
        "loop_create_resolve" => """{"id":"create_1","generation":0,"session":"ses_new"}""",
        "loop_create_release" => """{"id":"create_1","generation":0}""",
        "loop_candidate_clear" => """{"generation":0}""",
        "loop_fence" => """{"session":"ses_old"}""",
        "loop_place" => """{"session":"ses_new"}""",
        "loop_quota_stop_record" => """{"generation":0,"id":"stop_1","session":"ses_a"}""",
        "loop_quota_stop_ack" => """{"generation":0,"id":"stop_1"}""",
        _ => throw new InvalidOperationException($"unexpected route {method}"),
    };

    // Test kind: state-based unit test through the engine dispatch.
    [Fact]
    public void CandidateReadProjectsPendingCreateAndFencedWithoutWriting()
    {
        // Arrange
        using var harness = new Harness();
        Directory.CreateDirectory(FleetRoot.LoopDir(harness.Root));
        File.WriteAllText(
            LifecycleFilePath(harness.Root),
            """{"placement":"ses_a","candidate":"ses_b","generation":5,"pending_create":"create_1","fenced":["ses_old"],"pending_quota_stop":{"id":"stop_1","session":"ses_a"}}""");
        byte[] before = File.ReadAllBytes(LifecycleFilePath(harness.Root));
        IEngine engine = harness.CreateEngine();

        // Act
        JsonElement result = Json(engine.Dispatch("loop_candidate_read", default));

        // Assert
        Assert.Equal(("ses_a", "ses_b", 5L, "create_1", "stop_1", "ses_a"), (
            result.GetProperty("placement").GetString(),
            result.GetProperty("candidate").GetString(),
            result.GetProperty("generation").GetInt64(),
            result.GetProperty("pending_create").GetString(),
            result.GetProperty("quota_stop").GetProperty("id").GetString(),
            result.GetProperty("quota_stop").GetProperty("session").GetString()));
        Assert.Equal("ses_old", result.GetProperty("fenced")[0].GetString());
        Assert.Equal(1, result.GetProperty("fenced").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("diagnostic").ValueKind);
        Assert.True(before.SequenceEqual(File.ReadAllBytes(LifecycleFilePath(harness.Root))));
        Assert.Empty(Directory.GetFiles(FleetRoot.LoopDir(harness.Root), "*.tmp"));
    }

    // Test kind: state-based unit test through the engine dispatch.
    [Fact]
    public void CandidateReadReportsEmptyRecoveryFieldsWithoutCreatingTheLifecycleFile()
    {
        // Arrange
        using var harness = new Harness();
        IEngine engine = harness.CreateEngine();

        // Act
        JsonElement result = Json(engine.Dispatch("loop_candidate_read", default));

        // Assert
        Assert.Equal(JsonValueKind.Null, result.GetProperty("candidate").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("placement").ValueKind);
        Assert.Equal(0, result.GetProperty("generation").GetInt64());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("quota_stop").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("pending_create").ValueKind);
        Assert.Equal(JsonValueKind.Array, result.GetProperty("fenced").ValueKind);
        Assert.Equal(0, result.GetProperty("fenced").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("diagnostic").ValueKind);
        Assert.False(File.Exists(LifecycleFilePath(harness.Root)));
    }

    // Test kind: collaboration test through the engine dispatch and file store.
    [Fact]
    public void CandidateReadReportsTheCorruptDiagnosticWithoutWriting()
    {
        // Arrange
        using var harness = new Harness();
        IEngine engine = CorruptLifecycleEngine(harness);
        byte[] before = File.ReadAllBytes(LifecycleFilePath(harness.Root));

        // Act
        JsonElement result = Json(engine.Dispatch("loop_candidate_read", default));

        // Assert
        Assert.Equal(CorruptLifecycleDiagnostic, result.GetProperty("diagnostic").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("pending_create").ValueKind);
        Assert.Equal(JsonValueKind.Array, result.GetProperty("fenced").ValueKind);
        Assert.Equal(0, result.GetProperty("fenced").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("candidate").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("placement").ValueKind);
        Assert.Equal(0, result.GetProperty("generation").GetInt64());
        Assert.True(before.SequenceEqual(File.ReadAllBytes(LifecycleFilePath(harness.Root))));
    }

    // Test kind: collaboration test through the engine dispatch and file store.
    [Theory]
    [MemberData(nameof(GuardedLifecycleRouteNames))]
    public void CorruptLifecycleRefusesEveryGuardedRouteWithoutWriting(string method)
    {
        // Arrange
        using var harness = new Harness();
        FleetTask task = TestBoards.Open(harness.Root).AddTask(new AddTaskRequest { Title = "ready", Acceptance = "done", Ready = true });
        IEngine engine = CorruptLifecycleEngine(harness);
        byte[] before = File.ReadAllBytes(LifecycleFilePath(harness.Root));

        // Act
        FleetException error = Assert.Throws<FleetException>(() =>
            engine.Dispatch(method, JsonElement.Parse(GuardedRouteParams(method, task.Id))));

        // Assert
        Assert.Equal(("loop_lifecycle_corrupt", CorruptLifecycleDiagnostic), (error.Code, error.Message));
        Assert.True(before.SequenceEqual(File.ReadAllBytes(LifecycleFilePath(harness.Root))));
        Assert.Empty(Directory.GetFiles(FleetRoot.LoopDir(harness.Root), "*.tmp"));
        Assert.Equal(TaskStatus.Ready, TestBoards.Open(harness.Root).GetTask(task.Id, false, false).Status);
    }

    public static TheoryData<string> GuardedLifecycleRouteNames()
    {
        var data = new TheoryData<string>();
        data.AddRange(GuardedLifecycleRoutes);

        return data;
    }

    // Test kind: collaboration test through the engine dispatch and file store.
    [Theory]
    [InlineData("fleet_claim")]
    [InlineData("fleet_claim_next")]
    public void CorruptLifecycleRefusesToolClaimsWithoutClaimingTheTask(string tool)
    {
        // Arrange
        using var harness = new Harness();
        FleetTask task = TestBoards.Open(harness.Root).AddTask(new AddTaskRequest { Title = "ready", Acceptance = "done", Ready = true });
        IEngine engine = CorruptLifecycleEngine(harness);
        byte[] before = File.ReadAllBytes(LifecycleFilePath(harness.Root));
        string input = tool == "fleet_claim" ? $$"""{"id":"{{task.Id}}"}""" : "{}";
        string parameters = $$"""{"name":"{{tool}}","session":"ses_a","input":{{input}}}""";

        // Act
        FleetException error = Assert.Throws<FleetException>(() =>
            engine.Dispatch("tool", JsonElement.Parse(parameters)));

        // Assert
        Assert.Equal(("loop_lifecycle_corrupt", CorruptLifecycleDiagnostic), (error.Code, error.Message));
        Assert.True(before.SequenceEqual(File.ReadAllBytes(LifecycleFilePath(harness.Root))));
        Assert.Equal(TaskStatus.Ready, TestBoards.Open(harness.Root).GetTask(task.Id, false, false).Status);
    }

    // Test kind: collaboration test through the engine dispatch and file store.
    [Fact]
    public void CorruptLifecycleStillServesReadTools()
    {
        // Arrange
        using var harness = new Harness();
        IEngine engine = CorruptLifecycleEngine(harness);
        byte[] before = File.ReadAllBytes(LifecycleFilePath(harness.Root));

        // Act
        JsonElement reply = Json(engine.Dispatch(
            "tool",
            JsonElement.Parse("""{"name":"fleet_loop_candidate_read","input":{}}""")));

        // Assert
        using var content = JsonDocument.Parse(reply.GetProperty("content").GetString()!);
        Assert.Equal(CorruptLifecycleDiagnostic, content.RootElement.GetProperty("diagnostic").GetString());
        Assert.Equal(JsonValueKind.Array, content.RootElement.GetProperty("fenced").ValueKind);
        Assert.True(before.SequenceEqual(File.ReadAllBytes(LifecycleFilePath(harness.Root))));
    }

    // Test kind: collaboration test through the engine dispatch and file store.
    [Fact]
    public void CorruptLifecycleRefusesAStaleLeaseReserve()
    {
        // Arrange
        using var harness = new Harness();
        IEngine engine = CorruptLifecycleEngine(harness);
        engine.Dispatch("loop_lease_acquire", JsonElement.Parse("""{"owner":"owner-a"}"""));
        byte[] before = File.ReadAllBytes(LifecycleFilePath(harness.Root));

        // Act
        FleetException error = Assert.Throws<FleetException>(() =>
            engine.Dispatch("loop_create_reserve", JsonElement.Parse("""{"id":"create_1","owner":"owner-b","generation":0}""")));

        // Assert
        Assert.Equal(("loop_lifecycle_corrupt", CorruptLifecycleDiagnostic), (error.Code, error.Message));
        Assert.True(before.SequenceEqual(File.ReadAllBytes(LifecycleFilePath(harness.Root))));
    }

    // Test kind: collaboration test through the engine dispatch and file store.
    [Fact]
    public void CorruptLifecycleLoopFenceRefusesWithoutRequeueingOwnedTasks()
    {
        // Arrange
        using var harness = new Harness();
        FleetBoard board = TestBoards.Open(harness.Root);
        FleetTask added = board.AddTask(new AddTaskRequest { Title = "owned", Acceptance = "done", Ready = true });
        FleetTask task = board.ClaimTask(added.Id, "fleet-worker", "ses_old", null);
        IEngine engine = CorruptLifecycleEngine(harness);
        byte[] before = File.ReadAllBytes(LifecycleFilePath(harness.Root));

        // Act
        FleetException error = Assert.Throws<FleetException>(() =>
            engine.Dispatch("loop_fence", JsonElement.Parse("""{"session":"ses_old"}""")));

        // Assert
        Assert.Equal(("loop_lifecycle_corrupt", CorruptLifecycleDiagnostic), (error.Code, error.Message));
        Assert.True(before.SequenceEqual(File.ReadAllBytes(LifecycleFilePath(harness.Root))));
        FleetTask stored = TestBoards.Open(harness.Root).GetTask(task.Id, false, false);
        Assert.Equal((TaskStatus.Doing, "ses_old"), (stored.Status, stored.OwnerSession));
    }

    private static string CreateParams(string id, string? owner = null, long? generation = null, string? session = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id,
            ["owner"] = owner,
            ["generation"] = generation,
            ["session"] = session,
        }.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value));

    private static void AcquireCreateLease(Harness harness, string owner = "owner-a") =>
        harness.Dispatch("loop_lease_acquire", JsonSerializer.Serialize(new { owner }));

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReserveRefusesASecondCreateWhileOneIsUnresolved()
    {
        // Arrange
        using var harness = new Harness();
        AcquireCreateLease(harness);
        harness.Dispatch("loop_create_reserve", CreateParams("create_1", owner: "owner-a", generation: 0));

        // Act
        JsonElement second = Json(harness.Dispatch(
            "loop_create_reserve", CreateParams("create_2", owner: "owner-a", generation: 1)));

        // Assert
        Assert.Equal("pending", second.GetProperty("action").GetString());
        Assert.Equal(1, second.GetProperty("generation").GetInt64());
        Assert.Equal("create_1", second.GetProperty("pending").GetString());
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReserveAdmitsANewCreateAfterThePreviousOneResolves()
    {
        // Arrange
        using var harness = new Harness();
        AcquireCreateLease(harness);
        harness.Dispatch("loop_create_reserve", CreateParams("create_1", owner: "owner-a", generation: 0));
        harness.Dispatch("loop_create_resolve", CreateParams("create_1", generation: 1, session: "ses_new"));

        // Act
        JsonElement next = Json(harness.Dispatch(
            "loop_create_reserve", CreateParams("create_2", owner: "owner-a", generation: 2)));

        // Assert
        Assert.Equal("reserved", next.GetProperty("action").GetString());
        Assert.Equal(3, next.GetProperty("generation").GetInt64());
        Assert.Equal("create_2", next.GetProperty("pending").GetString());
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateResolveStoresTheSessionAndClearsTheReservation()
    {
        // Arrange
        using var harness = new Harness();
        AcquireCreateLease(harness);
        harness.Dispatch("loop_create_reserve", CreateParams("create_1", owner: "owner-a", generation: 0));

        // Act
        JsonElement resolved = Json(harness.Dispatch(
            "loop_create_resolve", CreateParams("create_1", generation: 1, session: "ses_new")));

        // Assert
        Assert.Equal("resolved", resolved.GetProperty("action").GetString());
        Assert.Equal(2, resolved.GetProperty("generation").GetInt64());
        Assert.Equal(JsonValueKind.Null, resolved.GetProperty("pending").ValueKind);
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReleaseRefusesAnIdThatDoesNotMatchTheReservation()
    {
        // Arrange
        using var harness = new Harness();
        AcquireCreateLease(harness);
        harness.Dispatch("loop_create_reserve", CreateParams("create_1", owner: "owner-a", generation: 0));

        // Act
        JsonElement wrong = Json(harness.Dispatch("loop_create_release", CreateParams("create_9", generation: 1)));

        // Assert
        Assert.Equal("stale", wrong.GetProperty("action").GetString());
        Assert.Equal("create_1", wrong.GetProperty("pending").GetString());
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReleaseClearsTheMatchingReservation()
    {
        // Arrange
        using var harness = new Harness();
        AcquireCreateLease(harness);
        harness.Dispatch("loop_create_reserve", CreateParams("create_1", owner: "owner-a", generation: 0));

        // Act
        JsonElement released = Json(harness.Dispatch(
            "loop_create_release", CreateParams("create_1", generation: 1)));

        // Assert
        Assert.Equal("released", released.GetProperty("action").GetString());
        Assert.Equal(2, released.GetProperty("generation").GetInt64());
        Assert.Equal(JsonValueKind.Null, released.GetProperty("pending").ValueKind);
    }

    // Test kind: collaboration test through the engine dispatch (delayed success
    // after takeover: the stale resolve must neither clear the reservation nor
    // admit a second create).
    [Fact]
    public void LoopCreateResolveWithAStaleGenerationKeepsTheReservation()
    {
        // Arrange
        using var harness = new Harness();
        AcquireCreateLease(harness);
        harness.Dispatch("loop_create_reserve", CreateParams("create_1", owner: "owner-a", generation: 0));

        // Act
        JsonElement stale = Json(harness.Dispatch(
            "loop_create_resolve", CreateParams("create_1", generation: 0, session: "ses_late")));

        // Assert
        Assert.Equal("stale", stale.GetProperty("action").GetString());
        Assert.Equal(1, stale.GetProperty("generation").GetInt64());
        Assert.Equal("create_1", stale.GetProperty("pending").GetString());
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReserveStillRefusesAfterAStaleResolve()
    {
        // Arrange
        using var harness = new Harness();
        AcquireCreateLease(harness);
        harness.Dispatch("loop_create_reserve", CreateParams("create_1", owner: "owner-a", generation: 0));
        harness.Dispatch("loop_create_resolve", CreateParams("create_1", generation: 0, session: "ses_late"));

        // Act
        JsonElement second = Json(harness.Dispatch(
            "loop_create_reserve", CreateParams("create_2", owner: "owner-a", generation: 1)));

        // Assert
        Assert.Equal("pending", second.GetProperty("action").GetString());
        Assert.Equal("create_1", second.GetProperty("pending").GetString());
    }

    // Test kind: state-based unit test.
    [Fact]
    public void LoopCreateRejectsAGenerationThatIsNotANumber()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        FleetException error = Assert.Throws<FleetException>(() =>
            harness.Dispatch("loop_create_release", """{"id":"create_1","generation":"abc"}"""));

        // Assert
        Assert.Equal("invalid_params", error.Code);
    }

    // Test kind: state-based unit test (CQRS guardrail: the create fence methods are commands).
    [Fact]
    public void LoopCreateFenceMethodsAreCommands()
    {
        // Act
        EngineDispatchKind[] kinds = CreateFenceMethods
            .Select(EngineMethods.Classify)
            .ToArray();

        // Assert
        Assert.Equal([EngineDispatchKind.Command, EngineDispatchKind.Command, EngineDispatchKind.Command], kinds);
    }
}
