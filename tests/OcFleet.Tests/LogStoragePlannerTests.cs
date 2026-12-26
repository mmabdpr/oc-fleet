using System.Text;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics.LogStorage;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit/microtests for the pure storage planner, metadata codec,
/// owned models, record validation, and layout path rules. No filesystem is
/// touched except a read-only golden fixture and pure digest input.
/// </summary>
public sealed class LogStoragePlannerTests
{
    // Test kind: state-based unit test.
    [Fact]
    public void PositionRunDerivesItsLastPosition()
    {
        // Arrange
        var run = new LogPositionRun(10, 3);

        // Act
        var last = run.LastPosition;

        // Assert
        Assert.Equal(12, last);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void NewPositionStateStartsAtZeroAndKeepsTheEpoch()
    {
        // Arrange / Act
        var state = LogPositionState.New("epoch");

        // Assert
        Assert.Equal(0, state.PublishedThrough);
        Assert.Equal(0, state.RetentionFloor);
        Assert.Equal("epoch", state.Epoch);
        Assert.False(state.Retired);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SegmentInfoPairsWithItsMetaFileName()
    {
        // Arrange
        var info = new LogSegmentInfo("engine-x.ndjson.open", Sealed: false);

        // Act
        var meta = info.MetaFileName;

        // Assert
        Assert.Equal("engine-x.ndjson.open.meta.json", meta);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("segment", 4L * 1024 * 1024)]
    [InlineData("identities", 32L)]
    [InlineData("active-bytes", 128L * 1024 * 1024)]
    [InlineData("sealed-segments", 24L)]
    [InlineData("sealed-bytes", 96L * 1024 * 1024)]
    [InlineData("accounted-bytes", 224L * 1024 * 1024)]
    [InlineData("headroom", 32L * 1024 * 1024)]
    [InlineData("hard-cap", 256L * 1024 * 1024)]
    [InlineData("max-age-ticks", TimeSpan.TicksPerDay * 7)]
    [InlineData("stale-ticks", TimeSpan.TicksPerMinute * 10)]
    [InlineData("page-max", 500L)]
    public void RetentionPolicyDefaultsEncodeTheApprovedBudget(string property, long expected)
    {
        // Arrange
        LogRetentionPolicy policy = LogRetentionPolicy.Default;

        // Act
        var actual = property switch
        {
            "segment" => policy.MaxSegmentBytes,
            "identities" => policy.MaxActiveIdentities,
            "active-bytes" => policy.MaxActiveBytes,
            "sealed-segments" => policy.MaxSealedSegments,
            "sealed-bytes" => policy.MaxSealedBytes,
            "accounted-bytes" => policy.MaxAccountedBytes,
            "headroom" => policy.TransientHeadroomBytes,
            "hard-cap" => policy.HardStoreCapBytes,
            "max-age-ticks" => policy.MaxAge.Ticks,
            "stale-ticks" => policy.StaleSealAge.Ticks,
            "page-max" => policy.QueryPageMax,
            _ => throw new ArgumentOutOfRangeException(nameof(property)),
        };

        // Assert
        Assert.Equal(expected, actual);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void StoreExceptionsExposeOwnedMessages()
    {
        // Arrange
        var inner = new IOException("inner");

        // Act
        var busy = new LogStoreBusyException("busy", inner);
        var pressure = new LogStorePressureException("pressure", inner);
        var corrupt = new LogStoreCorruptException("corrupt", inner);

        // Assert
        Assert.Equal("busy", busy.Message);
        Assert.Same(inner, busy.InnerException);
        Assert.Equal("pressure", pressure.Message);
        Assert.Same(inner, pressure.InnerException);
        Assert.Equal("corrupt", corrupt.Message);
        Assert.Same(inner, corrupt.InnerException);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PositionMapAcceptsAValidOpenPrefix()
    {
        // Arrange
        LogSegmentMeta meta = Meta(
            records: 3,
            runs: [new LogPositionRun(5, 2), new LogPositionRun(9, 1)],
            firstPosition: 5,
            lastPosition: 9,
            state: LogSegmentStates.Open);

        // Act
        var intact = meta.HasIntactPositionMap;

        // Assert
        Assert.True(intact);
        Assert.False(meta.Sealed);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PositionMapRejectsAnEmptySegmentWithARun()
    {
        // Arrange
        LogSegmentMeta meta = Meta(records: 0, runs: [new LogPositionRun(1, 1)], firstPosition: 1, lastPosition: 1);

        // Act
        var intact = meta.HasIntactPositionMap;

        // Assert
        Assert.False(intact);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PositionMapRejectsAnEmptySegmentWithAPosition()
    {
        // Arrange
        LogSegmentMeta meta = Meta(records: 0, runs: [], firstPosition: 0, lastPosition: 1);

        // Act
        var intact = meta.HasIntactPositionMap;

        // Assert
        Assert.False(intact);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void StoreExceptionsExposeTheDefaultMessages()
    {
        // Act
        var busy = new LogStoreBusyException();
        var pressure = new LogStorePressureException();
        var corrupt = new LogStoreCorruptException();
        var busyMessage = new LogStoreBusyException("busy");
        var pressureMessage = new LogStorePressureException("pressure");
        var corruptMessage = new LogStoreCorruptException("corrupt");

        // Assert
        Assert.NotEmpty(busy.Message);
        Assert.NotEmpty(pressure.Message);
        Assert.NotEmpty(corrupt.Message);
        Assert.Equal("busy", busyMessage.Message);
        Assert.Equal("pressure", pressureMessage.Message);
        Assert.Equal("corrupt", corruptMessage.Message);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PositionMapAcceptsAnEmptySegment()
    {
        // Arrange
        LogSegmentMeta meta = Meta(records: 0, runs: [], firstPosition: 0, lastPosition: 0);

        // Act
        var intact = meta.HasIntactPositionMap;

        // Assert
        Assert.True(intact);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("version")]
    [InlineData("file")]
    [InlineData("bytes")]
    [InlineData("records")]
    [InlineData("null-runs")]
    [InlineData("state")]
    [InlineData("open-complete")]
    [InlineData("empty-runs")]
    [InlineData("first")]
    [InlineData("last")]
    [InlineData("count")]
    [InlineData("run-first")]
    [InlineData("order")]
    [InlineData("total")]
    public void PositionMapRejectsInconsistentMetadata(string corruption)
    {
        // Arrange
        LogSegmentMeta meta = Meta(records: 2, runs: [new LogPositionRun(5, 2)], firstPosition: 5, lastPosition: 6);
        meta = corruption switch
        {
            "version" => meta with { Version = 2 },
            "file" => meta with { File = string.Empty },
            "bytes" => meta with { Bytes = -1 },
            "records" => meta with { Records = -1 },
            "null-runs" => meta with { PositionRuns = null! },
            "state" => meta with { State = "unknown" },
            "open-complete" => meta with { Complete = true },
            "empty-runs" => meta with { Records = 2, PositionRuns = [] },
            "first" => meta with { FirstPosition = 4 },
            "last" => meta with { LastPosition = 7 },
            "count" => meta with { PositionRuns = [new LogPositionRun(5, 0)] },
            "run-first" => meta with
            {
                PositionRuns = [new LogPositionRun(0, 2)],
                FirstPosition = 0,
                LastPosition = 1,
            },
            "order" => meta with
            {
                PositionRuns = [new LogPositionRun(5, 1), new LogPositionRun(5, 1)],
                FirstPosition = 5,
                LastPosition = 5,
            },
            "total" => meta with
            {
                PositionRuns = [new LogPositionRun(5, 1)],
                Records = 2,
                FirstPosition = 5,
                LastPosition = 5,
            },
            _ => meta,
        };

        // Act
        var intact = meta.HasIntactPositionMap;

        // Assert
        Assert.False(intact);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SealedSegmentReportsItsState()
    {
        // Arrange
        LogSegmentMeta meta = Meta(state: LogSegmentStates.Sealed);

        // Act
        var sealedState = meta.Sealed;

        // Assert
        Assert.True(sealedState);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void NextPositionFollowsTheCommittedWatermark()
    {
        // Arrange
        var state = new LogPositionState(40, 3, "epoch", Retired: false);

        // Act
        var next = JsonlSegmentPlanner.NextPosition(state);

        // Assert
        Assert.Equal(41, next);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RecoveryTakesTheMaximumOverStateAndIntactMetas()
    {
        // Arrange
        var state = new LogPositionState(10, 0, "epoch", Retired: false);
        var metas = new LogSegmentMeta?[]
        {
            Meta(records: 1, runs: [new LogPositionRun(4, 1)], firstPosition: 4, lastPosition: 4),
            null,
            Meta(
                records: 1,
                runs: [new LogPositionRun(25, 1)],
                firstPosition: 25,
                lastPosition: 25,
                state: LogSegmentStates.Sealed,
                complete: false),
        };

        // Act
        var next = JsonlSegmentPlanner.RecoveryNextPosition(state, metas);

        // Assert
        Assert.Equal(26, next);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RecoveryIgnoresACorruptPositionMap()
    {
        // Arrange
        var state = new LogPositionState(8, 0, "epoch", Retired: false);
        LogSegmentMeta corrupt = Meta(records: 2, runs: [new LogPositionRun(100, 1)], firstPosition: 100, lastPosition: 100);

        // Act
        var next = JsonlSegmentPlanner.RecoveryNextPosition(state, [corrupt]);

        // Assert
        Assert.Equal(9, next);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void AppendRunMergesAnExactSuccessor()
    {
        // Arrange
        var runs = new List<LogPositionRun> { new(5, 2) };

        // Act
        IReadOnlyList<LogPositionRun> updated = JsonlSegmentPlanner.AppendRun(runs, 7);

        // Assert
        Assert.Equal([new LogPositionRun(5, 3)], updated);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void AppendRunStartsANewRunForAnInterleavedPosition()
    {
        // Arrange
        var runs = new List<LogPositionRun> { new(5, 2) };

        // Act
        IReadOnlyList<LogPositionRun> updated = JsonlSegmentPlanner.AppendRun(runs, 9);

        // Assert
        Assert.Equal([new LogPositionRun(5, 2), new LogPositionRun(9, 1)], updated);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void AppendRunStartsTheFirstRun()
    {
        // Arrange
        IReadOnlyList<LogPositionRun> runs = [];

        // Act
        IReadOnlyList<LogPositionRun> updated = JsonlSegmentPlanner.AppendRun(runs, 1);

        // Assert
        Assert.Equal([new LogPositionRun(1, 1)], updated);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void AppendRunRejectsAnInvalidPosition()
    {
        // Arrange
        IReadOnlyList<LogPositionRun> runs = [];

        // Act / Assert
        Assert.Throws<ArgumentOutOfRangeException>(
            () => JsonlSegmentPlanner.AppendRun(runs, 0));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RetentionFloorIsTheSmallestRetainedFirstPositionMinusOne()
    {
        // Arrange
        var metas = new LogSegmentMeta?[]
        {
            Meta(records: 1, runs: [new LogPositionRun(7, 1)], firstPosition: 7, lastPosition: 7),
            Meta(records: 1, runs: [new LogPositionRun(3, 1)], firstPosition: 3, lastPosition: 3),
            Meta(records: 0, runs: [], firstPosition: 0, lastPosition: 0),
        };

        // Act
        var floor = JsonlSegmentPlanner.RetentionFloor(metas);

        // Assert
        Assert.Equal(2, floor);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RetentionFloorIsNullWithoutARetainedMap()
    {
        // Arrange
        var metas = new LogSegmentMeta?[]
        {
            null,
            Meta(records: 0, runs: [], firstPosition: 0, lastPosition: 0),
            Meta(records: 2, runs: [new LogPositionRun(1, 1)], firstPosition: 1, lastPosition: 1),
        };

        // Act
        var floor = JsonlSegmentPlanner.RetentionFloor(metas);

        // Assert
        Assert.Null(floor);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RetentionKeepsEverythingWhenNoTriggerFires()
    {
        // Arrange
        DateTimeOffset now = LogStorageFixtures.Start;
        LogRetentionPolicy policy = LogStorageFixtures.Policy();
        JsonlSegmentPlanner.StoredSegment[] segments = new[]
        {
            Stored(1, now, account: 2_000),
            Stored(2, now, account: 2_000),
        };

        // Act
        JsonlSegmentPlanner.RetentionPlan plan = JsonlSegmentPlanner.SelectRetention(segments, 4_000, policy, now);

        // Assert
        Assert.Empty(plan.Delete);
        Assert.False(plan.OverBudget);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RetentionDeletesOnlyTheAgedOldestPrefix()
    {
        // Arrange
        DateTimeOffset now = LogStorageFixtures.Start.AddHours(2);
        LogRetentionPolicy policy = LogStorageFixtures.Policy();
        JsonlSegmentPlanner.StoredSegment old = Stored(1, now.AddHours(-2), account: 2_000);
        JsonlSegmentPlanner.StoredSegment young = Stored(2, now.AddMinutes(-1), account: 2_000);

        // Act
        JsonlSegmentPlanner.RetentionPlan plan = JsonlSegmentPlanner.SelectRetention([young, old], 4_000, policy, now);

        // Assert
        Assert.Equal([old.Info], plan.Delete);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RetentionDeletesOldestUntilTheByteBudgetFits()
    {
        // Arrange
        DateTimeOffset now = LogStorageFixtures.Start;
        LogRetentionPolicy policy = LogStorageFixtures.Policy(maxAccountedBytes: 2_500);
        JsonlSegmentPlanner.StoredSegment first = Stored(1, now, account: 1_000);
        JsonlSegmentPlanner.StoredSegment second = Stored(2, now, account: 1_000);
        JsonlSegmentPlanner.StoredSegment third = Stored(3, now, account: 1_000);

        // Act
        JsonlSegmentPlanner.RetentionPlan plan = JsonlSegmentPlanner.SelectRetention([first, second, third], 3_000, policy, now);

        // Assert
        Assert.Equal([first.Info], plan.Delete);
        Assert.False(plan.OverBudget);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RetentionReportsOverBudgetWhenSegmentsCannotReclaimEnough()
    {
        // Arrange
        DateTimeOffset now = LogStorageFixtures.Start;
        LogRetentionPolicy policy = LogStorageFixtures.Policy(maxAccountedBytes: 500);
        JsonlSegmentPlanner.StoredSegment first = Stored(1, now, account: 1_000);

        // Act
        JsonlSegmentPlanner.RetentionPlan plan = JsonlSegmentPlanner.SelectRetention([first], 5_000, policy, now);

        // Assert
        Assert.Equal([first.Info], plan.Delete);
        Assert.True(plan.OverBudget);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RetentionUsesTheSealedByteAndCountCaps()
    {
        // Arrange
        DateTimeOffset now = LogStorageFixtures.Start;
        LogRetentionPolicy policy = LogStorageFixtures.Policy(maxSealedSegments: 1, maxSealedBytes: 1_000);
        JsonlSegmentPlanner.StoredSegment first = Stored(1, now, account: 600, segmentBytes: 600);
        JsonlSegmentPlanner.StoredSegment second = Stored(2, now, account: 600, segmentBytes: 600);

        // Act
        JsonlSegmentPlanner.RetentionPlan plan = JsonlSegmentPlanner.SelectRetention([first, second], 1_200, policy, now);

        // Assert
        Assert.Equal([first.Info], plan.Delete);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RetentionTreatsACorruptSealedSegmentAsOldest()
    {
        // Arrange
        DateTimeOffset now = LogStorageFixtures.Start;
        LogRetentionPolicy policy = LogStorageFixtures.Policy(maxSealedSegments: 1);
        var corrupt = new JsonlSegmentPlanner.StoredSegment(
            new LogSegmentInfo("broken.ndjson", Sealed: true),
            Meta: null,
            SegmentBytes: 10,
            AccountedBytes: 10);
        JsonlSegmentPlanner.StoredSegment valid = Stored(1, now, account: 10, segmentBytes: 10);

        // Act
        JsonlSegmentPlanner.RetentionPlan plan = JsonlSegmentPlanner.SelectRetention([valid, corrupt], 20, policy, now);

        // Assert
        Assert.Equal([corrupt.Info], plan.Delete);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RotationTriggersOnTheByteBudget()
    {
        // Arrange
        LogRetentionPolicy policy = LogStorageFixtures.Policy(maxSegmentBytes: 100);

        // Act
        var rotate = JsonlSegmentPlanner.ShouldRotate(
            90,
            11,
            LogStorageFixtures.Start,
            LogStorageFixtures.Start,
            policy);

        // Assert
        Assert.True(rotate);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RotationTriggersOnAUtcDateChange()
    {
        // Arrange
        LogRetentionPolicy policy = LogStorageFixtures.Policy();

        // Act
        var rotate = JsonlSegmentPlanner.ShouldRotate(
            10,
            10,
            LogStorageFixtures.Start,
            LogStorageFixtures.Start.AddDays(1),
            policy);

        // Assert
        Assert.True(rotate);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RotationDoesNotTriggerInsideTheSameDayAndBudget()
    {
        // Arrange
        LogRetentionPolicy policy = LogStorageFixtures.Policy(maxSegmentBytes: 100);

        // Act
        var rotate = JsonlSegmentPlanner.ShouldRotate(
            10,
            10,
            LogStorageFixtures.Start,
            LogStorageFixtures.Start.AddMinutes(1),
            policy);

        // Assert
        Assert.False(rotate);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RotationRejectsNegativeSizes(bool activeNegative)
    {
        // Arrange
        LogRetentionPolicy policy = LogStorageFixtures.Policy();

        // Act
        Exception failure = Record.Exception(() => JsonlSegmentPlanner.ShouldRotate(
            activeNegative ? -1 : 1,
            activeNegative ? 1 : -1,
            LogStorageFixtures.Start,
            LogStorageFixtures.Start,
            policy));

        // Assert
        Assert.IsType<ArgumentOutOfRangeException>(failure);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PruningSkipsASegmentWithoutAMapOrRecords(bool empty)
    {
        // Arrange
        var filter = new LogFilter();
        LogSegmentMeta meta = empty
            ? Meta(records: 0, runs: [], firstPosition: 0, lastPosition: 0)
            : Meta(records: 2, runs: [new LogPositionRun(1, 1)], firstPosition: 1, lastPosition: 1);

        // Act
        var keep = JsonlSegmentPlanner.MayContain(meta, filter);

        // Assert
        Assert.False(keep);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("minimum-fatal", false)]
    [InlineData("minimum-info", true)]
    [InlineData("subsystem-board", false)]
    [InlineData("subsystem-logging", true)]
    [InlineData("correlation-b", false)]
    [InlineData("correlation-a", true)]
    [InlineData("since", false)]
    [InlineData("until", false)]
    [InlineData("range", true)]
    public void PruningAppliesLevelSubsystemTimeAndCorrelationBounds(
        string filterCase,
        bool expected)
    {
        // Arrange
        LogSegmentMeta meta = RichMeta();
        CorrelationBloom bloom = JsonlSegmentPlanner.BuildBloom([LogStorageFixtures.CorrelationA]);
        meta = meta with { CorrelationBloom = bloom };
        LogFilter filter = filterCase switch
        {
            "minimum-fatal" => new LogFilter(MinimumLevel: LogLevel.Fatal),
            "minimum-info" => new LogFilter(MinimumLevel: LogLevel.Info),
            "subsystem-board" => new LogFilter(Subsystem: LogSubsystem.Board),
            "subsystem-logging" => new LogFilter(Subsystem: LogSubsystem.Logging),
            "correlation-b" => new LogFilter(CorrelationId: LogStorageFixtures.CorrelationB),
            "correlation-a" => new LogFilter(CorrelationId: LogStorageFixtures.CorrelationA),
            "since" => new LogFilter(Since: LogStorageFixtures.Start.AddHours(1)),
            "until" => new LogFilter(Until: LogStorageFixtures.Start.AddHours(-1)),
            "range" => new LogFilter(
                Since: LogStorageFixtures.Start,
                Until: LogStorageFixtures.Start.AddMinutes(1)),
            _ => throw new ArgumentOutOfRangeException(nameof(filterCase)),
        };

        // Act
        var keep = JsonlSegmentPlanner.MayContain(meta, filter);

        // Assert
        Assert.Equal(expected, keep);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PruningIsDisabledWhenOptionalFieldsAreDamaged()
    {
        // Arrange
        LogSegmentMeta meta = RichMeta() with { PruningIntact = false };

        // Act
        var keep = JsonlSegmentPlanner.MayContain(meta, new LogFilter(
            MinimumLevel: LogLevel.Fatal,
            Subsystem: LogSubsystem.Board,
            CorrelationId: LogStorageFixtures.CorrelationB,
            Since: LogStorageFixtures.Start.AddYears(1)));

        // Assert
        Assert.True(keep);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BloomFindsIncludedCorrelationsAndRejectsEmptyBits(bool included)
    {
        // Arrange
        CorrelationBloom bloom = included
            ? JsonlSegmentPlanner.BuildBloom([LogStorageFixtures.CorrelationA])
            : JsonlSegmentPlanner.BuildBloom([]);
        var correlation = included
            ? LogStorageFixtures.CorrelationA
            : LogStorageFixtures.CorrelationB;

        // Act
        var mayContain = JsonlSegmentPlanner.BloomMayContain(bloom, correlation);

        // Assert
        Assert.Equal(included, mayContain);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(0, 2, "base64")]
    [InlineData(64, 0, "base64")]
    [InlineData(64, 2, "hex")]
    public void DamagedBloomParametersDegradeToScan(int bits, int hashes, string encoding)
    {
        // Arrange
        var bloom = new CorrelationBloom(bits, hashes, encoding, "AAAA");

        // Act
        var mayContain = JsonlSegmentPlanner.BloomMayContain(bloom, LogStorageFixtures.CorrelationA);

        // Assert
        Assert.True(mayContain);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InvalidBase64OrShortBloomDegradesToScan(bool badBase64)
    {
        // Arrange
        CorrelationBloom bloom = badBase64
            ? new CorrelationBloom(64, 2, "base64", "not-base64!")
            : new CorrelationBloom(1024, 2, "base64", "AAAA");

        // Act
        var mayContain = JsonlSegmentPlanner.BloomMayContain(
            bloom,
            LogStorageFixtures.CorrelationA);

        // Assert
        Assert.True(mayContain);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void AddToBloomSetsBits()
    {
        // Arrange
        var bits = new byte[8192];

        // Act
        JsonlSegmentPlanner.AddToBloom(bits, LogStorageFixtures.CorrelationA);
        var bloom = new CorrelationBloom(8192 * 8, 2, "base64", Convert.ToBase64String(bits));

        // Assert
        Assert.Contains(bits, value => value != 0);
        Assert.True(JsonlSegmentPlanner.BloomMayContain(bloom, LogStorageFixtures.CorrelationA));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void AddToBloomRejectsAnEmptyArray()
    {
        // Act
        Exception failure = Record.Exception(() => JsonlSegmentPlanner.AddToBloom([], "x"));

        // Assert
        Assert.IsType<ArgumentException>(failure);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void LevelNamesRoundTrip()
    {
        // Arrange
        LogLevel[] levels = Enum.GetValues<LogLevel>();

        // Act
        LogLevel[] parsed = levels
            .Select(level => JsonlSegmentPlanner.ParseLevel(JsonlSegmentPlanner.LevelName(level)))
            .Select(level => level!.Value)
            .ToArray();

        // Assert
        Assert.Equal(levels, parsed);
        Assert.Null(JsonlSegmentPlanner.ParseLevel("unknown"));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => JsonlSegmentPlanner.LevelName((LogLevel)99));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void DigestIsStableSha256Hex()
    {
        // Arrange
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("segment"));

        // Act
        var digest = JsonlSegmentPlanner.Digest(stream);

        // Assert
        Assert.Equal(64, digest.Length);
        Assert.Equal(digest.ToLowerInvariant(), digest);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void MetaCodecRoundTripsEveryField()
    {
        // Arrange
        LogSegmentMeta meta = RichMeta() with
        {
            Sha256 = new string('a', 64),
        };

        // Act
        LogSegmentMeta? parsed = JsonlSegmentMeta.TryParse(
            Encoding.UTF8.GetString(JsonlSegmentMeta.Serialize(meta)),
            meta.File);

        // Assert
        Assert.NotNull(parsed);
        Assert.Equal(meta.Process, parsed.Process);
        Assert.Equal(meta.Instance, parsed.Instance);
        Assert.Equal(meta.State, parsed.State);
        Assert.Equal(meta.Complete, parsed.Complete);
        Assert.Equal(meta.Bytes, parsed.Bytes);
        Assert.Equal(meta.Records, parsed.Records);
        Assert.Equal(meta.PositionRuns, parsed.PositionRuns);
        Assert.Equal(meta.FirstSequence, parsed.FirstSequence);
        Assert.Equal(meta.LastSequence, parsed.LastSequence);
        Assert.Equal(meta.FirstTimestamp, parsed.FirstTimestamp);
        Assert.Equal(meta.LastTimestamp, parsed.LastTimestamp);
        Assert.Equal(meta.FirstReceiptTimestamp, parsed.FirstReceiptTimestamp);
        Assert.Equal(meta.LastReceiptTimestamp, parsed.LastReceiptTimestamp);
        Assert.Equal(meta.FirstPosition, parsed.FirstPosition);
        Assert.Equal(meta.LastPosition, parsed.LastPosition);
        Assert.Equal(meta.Levels, parsed.Levels);
        Assert.Equal(meta.Subsystems, parsed.Subsystems);
        Assert.Equal(meta.CorrelationBloom, parsed.CorrelationBloom);
        Assert.Equal(meta.Sha256, parsed.Sha256);
        Assert.True(parsed.PruningIntact);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("[[1]]")]
    [InlineData("[[0,1]]")]
    [InlineData("[[1,0]]")]
    public void MetaParseRejectsMalformedPositionRuns(string runs)
    {
        // Arrange
        var json = SerializedRichJson();
        var replaced = json.Replace("[[1,1],[5,1]]", runs, StringComparison.Ordinal);

        // Act
        LogSegmentMeta? parsed = JsonlSegmentMeta.TryParse(replaced, RichMeta().File);

        // Assert
        Assert.Null(parsed);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GoldenMetaFixtureParsesToTheDocumentedShape()
    {
        // Arrange
        var json = File.ReadAllText(LogStorageFixtures.ManifestPath());
        LogSegmentMeta meta = RichMeta() with { Sha256 = new string('a', 64) };

        // Act
        LogSegmentMeta? parsed = JsonlSegmentMeta.TryParse(json, meta.File);

        // Assert
        Assert.NotNull(parsed);
        Assert.Equal(meta.Records, parsed.Records);
        Assert.Equal(meta.PositionRuns, parsed.PositionRuns);
        Assert.Equal(meta.FirstPosition, parsed.FirstPosition);
        Assert.Equal(meta.LastPosition, parsed.LastPosition);
        Assert.Equal(meta.FirstSequence, parsed.FirstSequence);
        Assert.Equal(meta.LastSequence, parsed.LastSequence);
        Assert.Equal(meta.File, parsed.File);
        Assert.True(parsed.Complete);
        Assert.True(parsed.Sealed);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("")]
    [InlineData("not-json")]
    [InlineData("null")]
    [InlineData("{\"v\":2}")]
    public void MetaParseRejectsUnparseableOrUnknownSchemas(string json)
    {
        // Act
        LogSegmentMeta? parsed = JsonlSegmentMeta.TryParse(json, "engine-x.ndjson");

        // Assert
        Assert.Null(parsed);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void MetaParseRejectsAFileNameMismatch()
    {
        // Arrange
        var json = Encoding.UTF8.GetString(JsonlSegmentMeta.Serialize(RichMeta()));

        // Act
        LogSegmentMeta? parsed = JsonlSegmentMeta.TryParse(json, "other.ndjson");

        // Assert
        Assert.Null(parsed);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("missing-levels")]
    [InlineData("bad-level")]
    [InlineData("negative-level")]
    [InlineData("missing-subsystems")]
    [InlineData("bad-subsystem")]
    [InlineData("missing-bloom")]
    [InlineData("bad-bloom-bits")]
    [InlineData("bad-bloom-hashes")]
    [InlineData("bad-bloom-encoding")]
    [InlineData("bad-bloom-value")]
    [InlineData("bad-bloom-base64")]
    public void OptionalPruningDamageKeepsTheMapIntact(string damage)
    {
        // Arrange
        var json = SerializedRichJson();
        json = damage switch
        {
            "missing-levels" => RemoveProperty(json, "levels"),
            "bad-level" => json.Replace("\"info\":", "\"unknown\":", StringComparison.Ordinal),
            "negative-level" => json.Replace("\"info\":1", "\"info\":-1", StringComparison.Ordinal),
            "missing-subsystems" => RemoveProperty(json, "subsystems"),
            "bad-subsystem" => json.Replace("\"logging\"", "\"unknown\"", StringComparison.Ordinal),
            "missing-bloom" => RemoveProperty(json, "correlation_bloom"),
            "bad-bloom-bits" => json.Replace("\"bits\":8", "\"bits\":0", StringComparison.Ordinal),
            "bad-bloom-hashes" => json.Replace("\"hashes\":1", "\"hashes\":0", StringComparison.Ordinal),
            "bad-bloom-encoding" => json.Replace("\"encoding\":\"base64\"", "\"encoding\":\"hex\"", StringComparison.Ordinal),
            "bad-bloom-value" => json.Replace("\"value\":\"AA==\"", "\"value\":\"\"", StringComparison.Ordinal),
            "bad-bloom-base64" => json.Replace("\"value\":\"AA==\"", "\"value\":\"!!!\"", StringComparison.Ordinal),
            _ => json,
        };

        // Act
        LogSegmentMeta? parsed = JsonlSegmentMeta.TryParse(json, RichMeta().File);

        // Assert
        Assert.NotNull(parsed);
        Assert.True(parsed.HasIntactPositionMap);
        Assert.False(parsed.PruningIntact);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void MetaParseRejectsAnOpenMetaMarkedComplete()
    {
        // Arrange
        LogSegmentMeta meta = Meta(state: LogSegmentStates.Open, complete: true);
        var json = Encoding.UTF8.GetString(JsonlSegmentMeta.Serialize(meta));

        // Act
        LogSegmentMeta? parsed = JsonlSegmentMeta.TryParse(json, meta.File);

        // Assert
        Assert.Null(parsed);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void MetaParseAcceptsASealWithoutOptionalPruningFields()
    {
        // Arrange
        var json = SerializedRichJson();
        json = RemoveProperty(json, "levels");
        json = RemoveProperty(json, "subsystems");
        json = RemoveProperty(json, "correlation_bloom");

        // Act
        LogSegmentMeta? parsed = JsonlSegmentMeta.TryParse(json, RichMeta().File);

        // Assert
        Assert.NotNull(parsed);
        Assert.True(parsed.HasIntactPositionMap);
        Assert.False(parsed.PruningIntact);
        Assert.Empty(parsed.Levels);
        Assert.Empty(parsed.Subsystems);
        Assert.Null(parsed.CorrelationBloom);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidatorAcceptsAWellFormedRecord()
    {
        // Arrange
        LogRecord record = LogStorageFixtures.Record(1);

        // Act
        var valid = LogRecordValidator.IsValid(record, LogStorageFixtures.Catalog());

        // Assert
        Assert.True(valid);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("version")]
    [InlineData("sequence")]
    [InlineData("instance-null")]
    [InlineData("instance-shape")]
    [InlineData("instance-zero")]
    [InlineData("build-null")]
    [InlineData("build-shape")]
    [InlineData("level")]
    [InlineData("process")]
    [InlineData("subsystem")]
    [InlineData("event-null")]
    [InlineData("event-unknown")]
    [InlineData("subsystem-mismatch")]
    [InlineData("attributes-null")]
    [InlineData("attributes-invalid")]
    [InlineData("outcome")]
    [InlineData("error")]
    [InlineData("correlation")]
    [InlineData("span")]
    [InlineData("span-character")]
    [InlineData("parent")]
    [InlineData("workspace")]
    [InlineData("task")]
    [InlineData("session")]
    public void ValidatorRejectsStructurallyInvalidRecords(string corruption)
    {
        // Arrange
        LogCatalog catalog = RestrictedCatalog();
        LogRecord record = LogStorageFixtures.Record(1);
        record = corruption switch
        {
            "version" => record with { Version = 2 },
            "sequence" => record with { Sequence = 0 },
            "instance-null" => record with { Instance = null! },
            "instance-shape" => record with { Instance = "xyz" },
            "instance-zero" => record with { Instance = new string('0', 32) },
            "build-null" => record with { Build = null! },
            "build-shape" => record with { Build = "nope" },
            "level" => record with { Level = (LogLevel)99 },
            "process" => record with { Process = (LogProcess)99 },
            "subsystem" => record with { Subsystem = (LogSubsystem)99 },
            "event-null" => record with { Event = null! },
            "event-unknown" => record with { Event = "unknown.event" },
            "subsystem-mismatch" => record with { Subsystem = LogSubsystem.Board },
            "attributes-null" => record with { Attributes = null! },
            "attributes-invalid" => record with
            {
                Attributes = LogFields.From(("other", LogValue.FromInteger(1))),
            },
            "outcome" => record with { Outcome = LogOutcome.Denied },
            "error" => record with { ErrorCode = "not_allowed" },
            "correlation" => record with { CorrelationId = new string('0', 32) },
            "span" => record with { SpanId = "xyz" },
            "span-character" => record with { SpanId = "gggggggggggggggg" },
            "parent" => record with { ParentSpanId = "xyz" },
            "workspace" => record with { WorkspaceRef = "xyz" },
            "task" => record with { TaskRef = new string('0', 32) },
            "session" => record with { SessionRef = "xyz" },
            _ => record,
        };

        // Act
        var valid = LogRecordValidator.IsValid(record, catalog);

        // Assert
        Assert.False(valid);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidatorRejectsNullAndReportsTheCatalogDefinition()
    {
        // Arrange
        LogCatalog catalog = LogStorageFixtures.Catalog();

        // Act
        var nullValid = LogRecordValidator.IsValid(null, catalog);
        var valid = LogRecordValidator.IsValid(
            LogStorageFixtures.Record(1),
            catalog,
            out LogEventDefinition? definition);

        // Assert
        Assert.False(nullValid);
        Assert.True(valid);
        Assert.Equal("logging.test", definition!.Code);
    }

    private static LogCatalog RestrictedCatalog() => new(
    [
        new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [LogFieldDefinition.Number("count", 0)],
            allowedErrors: ["allowed_error"],
            allowedOutcomes: [LogOutcome.Ok, LogOutcome.Error]),
    ]);

    private static LogSegmentMeta Meta(
        long records = 1,
        IReadOnlyList<LogPositionRun>? runs = null,
        long firstPosition = 1,
        long lastPosition = 1,
        string state = LogSegmentStates.Open,
        bool complete = false)
    {
        return new LogSegmentMeta(
            LogLimits.SchemaVersion,
            "engine",
            LogStorageFixtures.InstanceA,
            state,
            complete,
            "engine-x.ndjson",
            100,
            records,
            runs ?? [new LogPositionRun(firstPosition, records)],
            FirstSequence: 1,
            LastSequence: records,
            FirstTimestamp: LogStorageFixtures.Start,
            LastTimestamp: LogStorageFixtures.Start.AddMinutes(1),
            FirstReceiptTimestamp: LogStorageFixtures.Start.AddSeconds(1),
            LastReceiptTimestamp: LogStorageFixtures.Start.AddMinutes(1),
            firstPosition,
            lastPosition,
            Enum.GetValues<LogLevel>().ToDictionary(level => level, _ => 0L),
            [],
            new CorrelationBloom(8, 1, "base64", "AA=="),
            Sha256: null,
            PruningIntact: true);
    }

    private static LogSegmentMeta RichMeta()
    {
        Dictionary<LogLevel, long> levels = Enum.GetValues<LogLevel>().ToDictionary(level => level, level =>
            level == LogLevel.Info ? 1L : 0L);
        return new LogSegmentMeta(
            LogLimits.SchemaVersion,
            "engine",
            LogStorageFixtures.InstanceA,
            LogSegmentStates.Sealed,
            Complete: true,
            "engine-x.ndjson",
            100,
            2,
            [new LogPositionRun(1, 1), new LogPositionRun(5, 1)],
            FirstSequence: 10,
            LastSequence: 11,
            FirstTimestamp: LogStorageFixtures.Start,
            LastTimestamp: LogStorageFixtures.Start.AddMinutes(1),
            FirstReceiptTimestamp: LogStorageFixtures.Start.AddSeconds(1),
            LastReceiptTimestamp: LogStorageFixtures.Start.AddMinutes(1).AddSeconds(1),
            1,
            5,
            levels,
            [LogSubsystem.Logging],
            new CorrelationBloom(8, 1, "base64", "AA=="),
            Sha256: null,
            PruningIntact: true);
    }

    private static string SerializedRichJson() =>
        Encoding.UTF8.GetString(JsonlSegmentMeta.Serialize(RichMeta()));

    private static string RemoveProperty(string json, string property)
    {
        var marker = $"\"{property}\":";
        var start = json.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0);
        var valueStart = start + marker.Length;
        var end = FindPropertyValueEnd(json, valueStart);
        var removeEnd = end < json.Length && json[end] == ',' ? end + 1 : end;
        return json.Remove(start, removeEnd - start);
    }

    private static int FindPropertyValueEnd(string json, int valueStart)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var end = valueStart; end < json.Length; end++)
        {
            var character = json[end];
            if (IsInsideString(character, ref inString, ref escaped))
            {
                continue;
            }

            if (character is '[' or '{')
            {
                depth++;
            }
            else if (character is ']' or '}')
            {
                depth--;
                if (depth <= 0)
                {
                    return end + 1;
                }
            }
            else if (character == ',' && depth == 0)
            {
                return end;
            }
        }

        return json.Length;
    }

    private static bool IsInsideString(char character, ref bool inString, ref bool escaped)
    {
        if (inString)
        {
            if (escaped)
            {
                escaped = false;
            }
            else if (character == '\\')
            {
                escaped = true;
            }
            else if (character == '"')
            {
                inString = false;
            }

            return true;
        }

        if (character == '"')
        {
            inString = true;
            return true;
        }

        return false;
    }

    private static JsonlSegmentPlanner.StoredSegment Stored(
        long firstPosition,
        DateTimeOffset receipt,
        long account,
        long segmentBytes = 500)
    {
        LogSegmentMeta meta = Meta(
            records: 1,
            runs: [new LogPositionRun(firstPosition, 1)],
            firstPosition: firstPosition,
            lastPosition: firstPosition) with
        {
            File = $"engine-{firstPosition}.ndjson",
            FirstReceiptTimestamp = receipt,
            FirstPosition = firstPosition,
            LastPosition = firstPosition,
        };
        return new JsonlSegmentPlanner.StoredSegment(
            new LogSegmentInfo(meta.File, Sealed: true),
            meta,
            segmentBytes,
            account);
    }
}
