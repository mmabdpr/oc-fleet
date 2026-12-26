using OcFleet.Core;

#pragma warning disable CA1707 // Test names use underscores as readable separators

namespace OcFleet.Tests;

public sealed class FleetEffortTests
{
    private static readonly string[] Levels = ["low", "medium", "high"];

    private static EffortSignals Signals(
        TaskSize size = TaskSize.S,
        TaskRisk risk = TaskRisk.Trivial,
        int touches = 0,
        bool declaration = false,
        int diff = 0,
        int reworks = 0) => new()
        {
            Size = size,
            Risk = risk,
            TouchCount = touches,
            HasDeclaration = declaration,
            DiffLines = diff,
            Reworks = reworks,
        };

    private sealed class FakeSupport(params string[] supported) : IEffortVariantSupport
    {
        public bool Supports(string model, string level) => supported.Contains(level);
    }

    [Fact]
    public void Decide_SimpleTaskPicksLowest()
    {
        // Arrange
        EffortSignals signals = Signals(TaskSize.Xs, TaskRisk.Standard);

        // Act
        EffortDecision decision = EffortPolicy.Decide(EffortRoles.ReviewPrimary, signals, Levels, new EffortPins());

        // Assert
        Assert.Equal("low", decision.Level);
        Assert.Equal("score=1;rework=0", decision.Reason);
    }

    [Fact]
    public void Decide_MediumScorePicksMiddle()
    {
        // Arrange
        EffortSignals signals = Signals(TaskSize.M, TaskRisk.Standard);

        // Act
        EffortDecision decision = EffortPolicy.Decide(EffortRoles.Architect, signals, Levels, new EffortPins());

        // Assert
        Assert.Equal("medium", decision.Level);
    }

    [Fact]
    public void Decide_HighScorePicksHighest()
    {
        // Arrange
        EffortSignals signals = Signals(TaskSize.L, TaskRisk.Risky, 6, true);

        // Act
        EffortDecision decision = EffortPolicy.Decide(EffortRoles.Architect, signals, Levels, new EffortPins());

        // Assert
        Assert.Equal("high", decision.Level);
    }

    [Fact]
    public void Decide_DiffCountsForReviewOnly()
    {
        // Arrange
        EffortSignals signals = Signals(TaskSize.L, TaskRisk.Standard, diff: 401);

        // Act
        EffortDecision review = EffortPolicy.Decide(EffortRoles.ReviewPrimary, signals, Levels, new EffortPins());
        EffortDecision design = EffortPolicy.Decide(EffortRoles.Architect, signals, Levels, new EffortPins());

        // Assert
        Assert.Equal(("high", "medium"), (review.Level, design.Level));
    }

    [Fact]
    public void Decide_ReworkEscalatesOneLevelPerBlock()
    {
        // Arrange
        EffortSignals signals = Signals(reworks: 1);

        // Act
        EffortDecision decision = EffortPolicy.Decide(EffortRoles.ReviewFallback, signals, Levels, new EffortPins());

        // Assert
        Assert.Equal("medium", decision.Level);
    }

    [Fact]
    public void Decide_ReworkIsCappedAtHighest()
    {
        // Arrange
        EffortSignals signals = Signals(reworks: 9);

        // Act
        EffortDecision decision = EffortPolicy.Decide(EffortRoles.ReviewSecondary, signals, Levels, new EffortPins());

        // Assert
        Assert.Equal("high", decision.Level);
    }

    [Fact]
    public void Decide_NegativeReworkIsIgnored()
    {
        // Arrange
        EffortSignals signals = Signals(reworks: -3);

        // Act
        EffortDecision decision = EffortPolicy.Decide(EffortRoles.ReviewSecondary, signals, Levels, new EffortPins());

        // Assert
        Assert.Equal("score=0;rework=0", decision.Reason);
    }

    [Fact]
    public void Decide_PinOverridesScoreAndEscalation()
    {
        // Arrange
        var pins = new EffortPins { ReviewPrimary = "low" };
        EffortSignals signals = Signals(TaskSize.L, TaskRisk.Risky, reworks: 2);

        // Act
        EffortDecision decision = EffortPolicy.Decide(EffortRoles.ReviewPrimary, signals, Levels, pins);

        // Assert
        Assert.Equal(("low", "pinned"), (decision.Level, decision.Reason));
    }

    [Fact]
    public void Decide_CustomLevelListUsesItsOwnBands()
    {
        // Arrange
        string[] custom = ["minimal", "low", "medium", "high", "xhigh"];
        EffortSignals signals = Signals(TaskSize.M, TaskRisk.Standard);

        // Act
        EffortDecision decision = EffortPolicy.Decide(EffortRoles.Architect, signals, custom, new EffortPins());

        // Assert
        Assert.Equal("medium", decision.Level);
    }

    [Fact]
    public void Decide_SingleLevelListAlwaysUsesIt()
    {
        // Arrange
        EffortSignals signals = Signals(TaskSize.L, TaskRisk.Risky, reworks: 3);

        // Act
        EffortDecision decision = EffortPolicy.Decide(EffortRoles.Architect, signals, ["only"], new EffortPins());

        // Assert
        Assert.Equal("only", decision.Level);
    }

    [Theory]
    [InlineData("primary", EffortRoles.ReviewPrimary)]
    [InlineData("secondary", EffortRoles.ReviewSecondary)]
    [InlineData("fallback", EffortRoles.ReviewFallback)]
    public void ForReviewFamily_MapsFamilyToRole(string family, string role)
    {
        // Arrange / Act
        var actual = EffortRoles.ForReviewFamily(family);

        // Assert
        Assert.Equal(role, actual);
    }

    [Fact]
    public void FromTask_ReadsSignalsAndDeclarations()
    {
        // Arrange
        FleetTask task = Task("CQRS: read only", 2, ["a", "b"]);

        // Act
        var signals = EffortSignals.FromTask(task, 12);

        // Assert
        Assert.Equal((TaskSize.M, 2, 2, true, 12), (signals.Size, signals.Reworks, signals.TouchCount, signals.HasDeclaration, signals.DiffLines));
    }

    [Fact]
    public void FromTask_BoundaryMarkerCountsAndPlainBodyDoesNot()
    {
        // Arrange
        FleetTask boundary = Task("Boundary: port", 0, []);
        FleetTask plain = Task("nothing", 0, []);

        // Act
        (bool, bool) results = (EffortSignals.FromTask(boundary).HasDeclaration, EffortSignals.FromTask(plain).HasDeclaration);

        // Assert
        Assert.Equal((true, false), results);
    }

    [Fact]
    public void ApplyVariant_ReplacesOnlyTheVariantSuffix()
    {
        // Arrange
        var decision = new EffortDecision { Role = "architect", Level = "high", Reason = "r" };

        // Act
        (var model, EffortDecision? applied) = EffortPolicy.ApplyVariant("p/m#low", decision, Levels, new AnyEffortVariantSupport());

        // Assert
        Assert.Equal(("p/m#high", "r"), (model, applied.Reason));
    }

    [Fact]
    public void ApplyVariant_FallsBackToNearestSupportedPreferringLower()
    {
        // Arrange
        var decision = new EffortDecision { Role = "architect", Level = "medium", Reason = "r" };

        // Act
        (var model, EffortDecision? applied) = EffortPolicy.ApplyVariant("p/m", decision, Levels, new FakeSupport("low", "high"));

        // Assert
        Assert.Equal(("p/m#low", "low", "r;fallback"), (model, applied.Level, applied.Reason));
    }

    [Fact]
    public void ApplyVariant_FallsBackUpwardWhenOnlyHigherIsSupported()
    {
        // Arrange
        var decision = new EffortDecision { Role = "architect", Level = "low", Reason = "r" };

        // Act
        (var model, EffortDecision _) = EffortPolicy.ApplyVariant("p/m", decision, Levels, new FakeSupport("high"));

        // Assert
        Assert.Equal("p/m#high", model);
    }

    [Fact]
    public void ApplyVariant_LeavesModelUnchangedWhenNoLevelSupported()
    {
        // Arrange
        var decision = new EffortDecision { Role = "architect", Level = "low", Reason = "r" };

        // Act
        (var model, EffortDecision? applied) = EffortPolicy.ApplyVariant("p/m#x", decision, Levels, new FakeSupport());

        // Assert
        Assert.Equal(("p/m#x", "none", "r;unsupported"), (model, applied.Level, applied.Reason));
    }

    [Fact]
    public void Pins_ToDictionaryListsOnlyConfiguredRoles()
    {
        // Arrange
        var pins = new EffortPins
        {
            ReviewPrimary = "low",
            ReviewSecondary = "medium",
            ReviewFallback = "high",
            Architect = "low",
        };

        // Act
        IReadOnlyDictionary<string, string> dictionary = pins.ToDictionary();

        // Assert
        Assert.Equal(4, dictionary.Count);
    }

    [Fact]
    public void Pins_ToDictionaryIsEmptyByDefault()
    {
        // Arrange / Act
        IReadOnlyDictionary<string, string> dictionary = new EffortPins().ToDictionary();

        // Assert
        Assert.Empty(dictionary);
    }

    [Fact]
    public void AnySupport_AcceptsEveryLevel()
    {
        // Arrange / Act
        var supported = new AnyEffortVariantSupport().Supports("m", "x");

        // Assert
        Assert.True(supported);
    }

    [Theory]
    [InlineData("[]", "must not be empty")]
    [InlineData("[\"low\",\"low\"]", "must not repeat")]
    [InlineData("[\"high\",\"low\"]", "ordered low to high")]
    [InlineData("[\"lo w\"]", "non-empty tokens")]
    [InlineData("[\"a#b\"]", "non-empty tokens")]
    [InlineData("[\"\"]", "non-empty tokens")]
    public void Load_RejectsInvalidEffortLevels(string levels, string message)
    {
        // Arrange
        var root = WriteConfig($"{{\"effort_levels\":{levels}}}");

        // Act
        Exception exception = Record.Exception(() => FleetConfig.Load(root, TestFiles.FileSystem));

        // Assert
        FleetException fleet = Assert.IsType<FleetException>(exception);
        Assert.Contains(message, fleet.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_RejectsPinOutsideConfiguredLevels()
    {
        // Arrange
        var root = WriteConfig("{\"effort_pins\":{\"architect\":\"extreme\"}}");

        // Act
        Exception exception = Record.Exception(() => FleetConfig.Load(root, TestFiles.FileSystem));

        // Assert
        Assert.Contains("effort_pins.architect", Assert.IsType<FleetException>(exception).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_AcceptsCustomLevelsAndPins()
    {
        // Arrange
        var root = WriteConfig(
            "{\"effort_levels\":[\"low\",\"max\"],\"effort_pins\":{\"review_primary\":\"max\"}}");

        // Act
        var config = FleetConfig.Load(root, TestFiles.FileSystem);

        // Assert
        Assert.Equal(("max", 2), (config.EffortPins.ReviewPrimary, config.EffortLevels.Count));
    }

    [Fact]
    public void Load_DefaultsWhenEffortNullOrAbsent()
    {
        // Arrange
        var root = WriteConfig("{\"effort_levels\":null,\"effort_pins\":null}");

        // Act
        var config = FleetConfig.Load(root, TestFiles.FileSystem);

        // Assert
        Assert.Equal(["low", "medium", "high"], config.EffortLevels);
        Assert.Null(config.EffortPins.Architect);
    }

    [Fact]
    public void EffortPolicy_HasNoWriterOrClockDependency()
    {
        // Arrange
        IEnumerable<Type> members = typeof(EffortPolicy).GetMethods()
            .SelectMany(method => method.GetParameters().Select(parameter => parameter.ParameterType));

        // Act
        IEnumerable<Type> forbidden = members.Where(type =>
            type == typeof(IClock) || type == typeof(IFleetFileSystem) || type == typeof(IEffortDecisionLog));

        // Assert
        Assert.Empty(forbidden);
    }

    private static string WriteConfig(string json)
    {
        var root = Path.Combine(Path.GetTempPath(), $"fleet-effort-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, ".fleet"));
        File.WriteAllText(Path.Combine(root, ".fleet", "config.json"), json);
        return root;
    }

    private static FleetTask Task(string body, int blocks, IReadOnlyList<string> touches) => new()
    {
        Id = "T-1",
        Title = "t",
        Body = body,
        Status = OcFleet.Core.TaskStatus.Ready,
        Priority = 1,
        Size = TaskSize.M,
        Risk = TaskRisk.Standard,
        ReviewCount = 1,
        VerifyRequired = false,
        Iteration = 1,
        Acceptance = "a",
        Touches = touches,
        BlockCount = blocks,
        CreatedAt = "2026-01-01T00:00:00Z",
        UpdatedAt = "2026-01-01T00:00:00Z",
    };
}
