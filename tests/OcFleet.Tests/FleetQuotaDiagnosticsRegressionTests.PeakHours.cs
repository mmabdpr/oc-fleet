using System.Globalization;
using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Peak-hour auto-pause: pure UTC window math, config validation, and how the
/// derived pause composes with the manual pause marker.
/// </summary>
public sealed partial class FleetQuotaDiagnosticsRegressionTests
{
    private const string AlwaysOnConfig =
        """{"peak_hour_auto_pause":{"enabled":true,"days":["sun","mon","tue","wed","thu","fri","sat"],"windows":[{"start":"00:00","end":"24:00"}]}}""";

    private static PeakHourSchedule DefaultSchedule() =>
        PeakHourSchedule.FromConfig(new PeakHourPauseConfig { Enabled = true }, "config");

    private static DateTimeOffset Utc(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    // Test kind: state-based unit test of the pure UTC window math.
    [Theory]
    [InlineData("2026-12-23T00:59:59Z", false, null)]
    [InlineData("2026-12-23T01:00:00Z", true, "01:00-04:00")]
    [InlineData("2026-12-23T03:59:59Z", true, "01:00-04:00")]
    [InlineData("2026-12-23T04:00:00Z", false, null)]
    [InlineData("2026-12-23T05:59:59Z", false, null)]
    [InlineData("2026-12-23T06:00:00Z", true, "06:00-10:00")]
    [InlineData("2026-12-23T09:59:59Z", true, "06:00-10:00")]
    [InlineData("2026-12-23T10:00:00Z", false, null)]
    [InlineData("2026-12-25T23:59:59Z", false, null)]
    [InlineData("2026-12-26T03:00:00Z", false, null)]
    [InlineData("2026-12-27T07:00:00Z", false, null)]
    [InlineData("2026-12-28T00:59:59Z", false, null)]
    [InlineData("2026-12-28T01:00:00Z", true, "01:00-04:00")]
    [InlineData("2026-12-25T03:59:59Z", true, "01:00-04:00")]
    public void DefaultScheduleUsesHalfOpenUtcWeekdayWindows(string instant, bool active, string? window)
    {
        // Arrange
        PeakHourSchedule schedule = DefaultSchedule();

        // Act
        PeakHourDecision decision = schedule.Evaluate(Utc(instant));

        // Assert
        Assert.Equal((active, window), (decision.Active, decision.Window));
    }

    // Test kind: state-based unit test; the same instant expressed in many
    // local offsets (including DST-style shifts) yields the same answer.
    [Theory]
    [InlineData("2026-12-23T20:00:00-05:00", true)]
    [InlineData("2026-12-23T19:59:59-05:00", false)]
    [InlineData("2026-12-23T21:00:00-04:00", true)]
    [InlineData("2026-12-23T10:00:00+09:00", true)]
    [InlineData("2026-12-23T10:00:00+05:45", false)]
    [InlineData("2026-12-23T06:45:00+05:45", true)]
    [InlineData("2026-12-24T01:00:00+10:00", false)]
    [InlineData("2026-12-25T15:00:00+14:00", true)]
    [InlineData("2026-12-25T19:00:00-08:00", false)]
    public void EvaluationIgnoresTheOffsetOfTheInstant(string instant, bool active)
    {
        // Arrange
        PeakHourSchedule schedule = DefaultSchedule();

        // Act
        PeakHourDecision decision = schedule.Evaluate(DateTimeOffset.Parse(instant, CultureInfo.InvariantCulture));

        // Assert
        Assert.Equal(active, decision.Active);
    }

    // Test kind: state-based unit test of the resume instant and reason text.
    [Fact]
    public void ActiveDecisionNamesTheWindowAndWhenAutoTicksResume()
    {
        // Arrange
        PeakHourSchedule schedule = DefaultSchedule();

        // Act
        PeakHourDecision decision = schedule.Evaluate(Utc("2026-12-23T06:30:00Z"));

        // Assert
        Assert.Equal(Utc("2026-12-23T10:00:00Z"), decision.ResumesAt);
        Assert.Equal("peak hours (06:00-10:00 UTC); auto-ticks resume at 10:00 UTC", decision.Reason());
    }

    // Test kind: state-based unit test.
    [Fact]
    public void InactiveDecisionReportsOutsidePeakHours()
    {
        // Arrange
        PeakHourSchedule schedule = DefaultSchedule();

        // Act
        PeakHourDecision decision = schedule.Evaluate(Utc("2026-12-23T12:00:00Z"));

        // Assert
        Assert.Equal("outside peak hours", decision.Reason());
    }

    // Test kind: state-based unit test of a window that ends at 24:00.
    [Fact]
    public void WindowEndingAtMidnightResumesAtTheStartOfTheNextUtcDay()
    {
        // Arrange
        var schedule = PeakHourSchedule.FromConfig(
            new PeakHourPauseConfig
            {
                Enabled = true,
                Days = [" SAT "],
                Windows = [new PeakWindowConfig { Start = "22:30", End = "24:00" }],
            },
            "config");

        // Act
        PeakHourDecision decision = schedule.Evaluate(Utc("2026-12-26T23:59:59Z"));

        // Assert
        Assert.Equal((true, "22:30-24:00", Utc("2026-12-27T00:00:00Z")), (decision.Active, decision.Window, decision.ResumesAt));
    }

    // Test kind: state-based unit test of custom days and windows.
    [Fact]
    public void CustomDaysAndWindowsReplaceTheDefaults()
    {
        // Arrange
        var schedule = PeakHourSchedule.FromConfig(
            new PeakHourPauseConfig
            {
                Enabled = true,
                Days = ["sun"],
                Windows = [new PeakWindowConfig { Start = "12:00", End = "13:00" }],
            },
            "config");

        // Act
        var decisions = new[]
        {
            schedule.Evaluate(Utc("2026-12-27T12:00:00Z")).Active,
            schedule.Evaluate(Utc("2026-12-23T12:00:00Z")).Active,
            schedule.Evaluate(Utc("2026-12-27T02:00:00Z")).Active,
        };

        // Assert
        Assert.Equal([true, false, false], decisions);
    }

    // Test kind: state-based unit test of the opt-in default.
    [Fact]
    public void DisabledScheduleNeverPausesAndIgnoresStaleWindows()
    {
        // Arrange
        var schedule = PeakHourSchedule.FromConfig(
            new PeakHourPauseConfig { Enabled = false, Days = [], Windows = [] },
            "config");

        // Act
        PeakHourDecision decision = schedule.Evaluate(Utc("2026-12-23T02:00:00Z"));

        // Assert
        Assert.False(decision.Active);
    }

    // Test kind: state-based unit test of explicit validation diagnostics.
    [Theory]
    [InlineData("days_empty", "days must list at least one weekday")]
    [InlineData("day_unknown", "day 'funday' must be one of")]
    [InlineData("day_null", "day '' must be one of")]
    [InlineData("day_duplicate", "day 'MON' is listed more than once")]
    [InlineData("windows_empty", "windows must list at least one window")]
    [InlineData("window_null", "window start '' must be a UTC HH:mm time")]
    [InlineData("start_short", "window start '1:00' must be a UTC HH:mm time")]
    [InlineData("start_hour", "window start '25:00' must be a UTC HH:mm time")]
    [InlineData("start_minute", "window start '10:60' must be a UTC HH:mm time")]
    [InlineData("end_after_midnight", "window end '24:30' must be a UTC HH:mm time")]
    [InlineData("start_midnight_end", "window start must be before 24:00")]
    [InlineData("reversed", "must end after it starts; windows cannot cross midnight")]
    [InlineData("empty_window", "window 05:00-05:00 must end after it starts")]
    [InlineData("hour_letters", "window start 'ab:00' must be a UTC HH:mm time")]
    [InlineData("minute_letters", "window start '01:xx' must be a UTC HH:mm time")]
    [InlineData("wrong_separator", "window start '01-00' must be a UTC HH:mm time")]
    public void InvalidScheduleFailsWithAClearDiagnostic(string scenario, string expected)
    {
        // Arrange
        PeakHourPauseConfig config = InvalidConfig(scenario);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => PeakHourSchedule.FromConfig(config, "cfg.json"));

        // Assert
        Assert.Equal("invalid_config", error.Code);
        Assert.Contains("invalid fleet config cfg.json: peak_hour_auto_pause", error.Message, StringComparison.Ordinal);
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    private static PeakHourPauseConfig InvalidConfig(string scenario)
    {
        static PeakHourPauseConfig Windows(string? start, string? end) => new()
        {
            Enabled = true,
            Windows = [new PeakWindowConfig { Start = start, End = end }],
        };

        return scenario switch
        {
            "days_empty" => new PeakHourPauseConfig { Enabled = true, Days = [] },
            "day_unknown" => new PeakHourPauseConfig { Enabled = true, Days = ["funday"] },
            "day_null" => new PeakHourPauseConfig { Enabled = true, Days = [null!] },
            "day_duplicate" => new PeakHourPauseConfig { Enabled = true, Days = ["mon", "MON"] },
            "windows_empty" => new PeakHourPauseConfig { Enabled = true, Windows = [] },
            "window_null" => new PeakHourPauseConfig { Enabled = true, Windows = [null!] },
            "start_short" => Windows("1:00", "04:00"),
            "start_hour" => Windows("25:00", "26:00"),
            "start_minute" => Windows("10:60", "11:00"),
            "end_after_midnight" => Windows("01:00", "24:30"),
            "start_midnight_end" => Windows("24:00", "24:00"),
            "reversed" => Windows("10:00", "06:00"),
            "hour_letters" => Windows("ab:00", "04:00"),
            "minute_letters" => Windows("01:xx", "04:00"),
            "wrong_separator" => Windows("01-00", "04:00"),
            _ => Windows("05:00", "05:00"),
        };
    }

    // Test kind: contract test of the config shape clients write.
    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("""{"enabled":true}""", true)]
    [InlineData("null", false)]
    public void ConfigAcceptsBooleanObjectAndNullForms(string value, bool enabled)
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig($$"""{"peak_hour_auto_pause":{{value}}}""");

        // Act
        var config = FleetConfig.Load(repo.Root, TestFiles.FileSystem);

        // Assert
        Assert.Equal(enabled, config.PeakHourAutoPause.Enabled);
    }

    // Test kind: contract test; a missing option keeps the feature off.
    [Fact]
    public void MissingConfigOptionKeepsPeakHourPauseDisabled()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("{}");

        // Act
        var config = FleetConfig.Load(repo.Root, TestFiles.FileSystem);

        // Assert
        Assert.False(config.PeakHourAutoPause.Enabled);
    }

    // Test kind: contract test of config diagnostics for a malformed option.
    [Theory]
    [InlineData("""{"peak_hour_auto_pause":7}""", "must be true, false, or an object")]
    [InlineData("""{"peak_hour_auto_pause":{"enabled":true,"days":[]}}""", "days must list at least one weekday")]
    [InlineData("""{"peak_hour_auto_pause":{"days":"mon"}}""", "has an invalid shape")]
    public void MalformedOptionIsRejectedWithADiagnostic(string json, string expected)
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig(json);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetConfig.Load(repo.Root, TestFiles.FileSystem).PeakHours("config"));

        // Assert
        Assert.Equal("invalid_config", error.Code);
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test; an invalid peak-hour setting never fails the
    // operational config load that board open and admission depend on.
    [Theory]
    [InlineData("""{"peak_hour_auto_pause":7}""")]
    [InlineData("""{"peak_hour_auto_pause":{"enabled":true,"days":["xyz"]}}""")]
    public void MalformedOptionDoesNotFailOperationalConfigLoad(string json)
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig(json);

        // Act
        var config = FleetConfig.Load(repo.Root, TestFiles.FileSystem);

        // Assert
        Assert.True(config.PeakHourAutoPause.Enabled);
    }

    // Test kind: contract test of the written config form.
    [Theory]
    [InlineData(false, false, "\"peak_hour_auto_pause\": false")]
    [InlineData(true, false, "\"peak_hour_auto_pause\": true")]
    [InlineData(true, true, "\"windows\"")]
    public void SavedConfigUsesTheShorthandUnlessACustomScheduleIsSet(bool enabled, bool custom, string expected)
    {
        // Arrange
        var config = new FleetConfig
        {
            PeakHourAutoPause = new PeakHourPauseConfig
            {
                Enabled = enabled,
                Windows = custom ? [new PeakWindowConfig { Start = "01:00", End = "02:00" }] : null,
            },
        };

        // Act
        var json = JsonSerializer.Serialize(config, FleetJson.ConfigOptions);

        // Assert
        Assert.Contains(expected, json, StringComparison.Ordinal);
    }

    private static readonly JsonSerializerOptions HolderOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    private sealed class PeakHolder
    {
        [System.Text.Json.Serialization.JsonConverter(typeof(PeakHourPauseConfigConverter))]
        public PeakHourPauseConfig Value { get; set; } = new();
    }

    // Test kind: unit test of the converter; a malformed value is written back
    // verbatim, never as the enabled shorthand.
    [Theory]
    [InlineData("7")]
    [InlineData("\"yes\"")]
    [InlineData("[1,2]")]
    [InlineData("""{"enabled":true,"days":"mon"}""")]
    public void ConverterWritesAMalformedValueVerbatim(string raw)
    {
        // Arrange
        PeakHolder holder = JsonSerializer.Deserialize<PeakHolder>($$"""{"value":{{raw}}}""", HolderOptions)!;

        // Act
        var json = JsonSerializer.Serialize(holder, HolderOptions);

        // Assert
        Assert.Equal($$"""{"value":{{raw}}}""", json);
    }

    // Test kind: unit test of the converter; with no original text the value is
    // written as null so it can never read back as enabled.
    [Fact]
    public void ConverterWritesNullForAShapeErrorWithoutRawJson()
    {
        // Arrange
        var holder = new PeakHolder { Value = new PeakHourPauseConfig { Enabled = true, ShapeError = "bad" } };

        // Act
        var json = JsonSerializer.Serialize(holder, HolderOptions);

        // Assert
        Assert.Equal("""{"value":null}""", json);
    }

    // Test kind: collaboration test with the real config file; Load, Save, Load
    // keeps the malformed setting rejected and unchanged.
    [Theory]
    [InlineData("7")]
    [InlineData("""{"enabled":true,"days":"mon"}""")]
    [InlineData("[1,]")]
    public void SavingAMalformedSettingKeepsItRejected(string raw)
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig($$"""{"peak_hour_auto_pause":{{raw}}}""");
        var loaded = FleetConfig.Load(repo.Root, TestFiles.FileSystem);

        // Act
        loaded.Save(repo.Root, TestFiles.FileSystem);

        // Assert
        var reloaded = FleetConfig.Load(repo.Root, TestFiles.FileSystem);
        var saved = File.ReadAllText(Path.Combine(repo.Root, FleetRoot.FleetDir, FleetRoot.ConfigName));
        Assert.Contains(raw, saved, StringComparison.Ordinal);
        Assert.Throws<FleetException>(() => reloaded.PeakHours("config"));
    }

    // Test kind: unit test of the converter; the preserved text is parser-owned,
    // so a raw_json property in the config file is ignored and never emitted.
    [Fact]
    public void ConverterIgnoresARawJsonPropertyInTheConfigText()
    {
        // Arrange
        PeakHolder holder = JsonSerializer.Deserialize<PeakHolder>(
            """{"value":{"enabled":false,"raw_json":"7","shape_error":"x"}}""",
            HolderOptions)!;

        // Act
        var json = JsonSerializer.Serialize(holder, HolderOptions);

        // Assert
        Assert.Equal("""{"value":false}""", json);
    }

    // Test kind: unit test of the converter; a days-only schedule is written as
    // an object so the custom days survive a save.
    [Fact]
    public void ConverterWritesAnObjectForADaysOnlySchedule()
    {
        // Arrange
        var holder = new PeakHolder { Value = new PeakHourPauseConfig { Enabled = true, Days = ["mon"] } };

        // Act
        var json = JsonSerializer.Serialize(holder, HolderOptions);

        // Assert
        Assert.Contains("\"days\":[\"mon\"]", json, StringComparison.Ordinal);
    }

    // Test kind: collaboration test of the loop with the clock and file ports.
    [Fact]
    public void LoopReportsADerivedPeakPauseWithoutWritingTheMarker()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("""{"peak_hour_auto_pause":true}""");
        FleetLoop loop = repo.Loop("2026-12-23T02:00:00Z");

        // Act
        LoopPauseState pause = loop.PauseState();

        // Assert
        Assert.True(pause.Paused);
        Assert.Equal(FleetLoop.PeakHourSource, pause.Source);
        Assert.Equal("01:00-04:00", pause.Window);
        Assert.Equal("peak hours (01:00-04:00 UTC); auto-ticks resume at 04:00 UTC", pause.Reason);
        Assert.False(File.Exists(FleetRoot.PausePath(repo.Root)));
        Assert.False(loop.ManualPauseState().Paused);
    }

    // Test kind: collaboration test; admission resumes when the window ends.
    [Fact]
    public void LoopResumesAutomaticallyOutsideTheWindow()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("""{"peak_hour_auto_pause":true}""");
        FleetLoop loop = repo.Loop("2026-12-23T04:00:00Z");

        // Act
        LoopPauseState pause = loop.PauseState();

        // Assert
        Assert.False(pause.Paused);
    }

    // Test kind: collaboration test; the opt-in default never pauses.
    [Fact]
    public void LoopDoesNotPauseWhenTheOptionIsMissing()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("{}");
        FleetLoop loop = repo.Loop("2026-12-23T02:00:00Z");

        // Act
        var paused = loop.Paused();

        // Assert
        Assert.False(paused);
    }

    // Test kind: collaboration test; manual pause stays authoritative.
    [Fact]
    public void ManualPauseOutranksThePeakPauseAndIsNeverOverwritten()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("""{"peak_hour_auto_pause":true}""");
        FleetLoop loop = repo.Loop("2026-12-23T02:00:00Z");
        _ = loop.Pause("maintenance");

        // Act
        LoopPauseState pause = loop.PauseState();

        // Assert
        Assert.Equal(("maintenance", null), (pause.Reason, pause.Source));
        Assert.Equal("maintenance", loop.ManualPauseState().Reason);
    }

    // Test kind: collaboration test; resume clears only the manual marker.
    [Fact]
    public void ResumeClearsTheManualMarkerAndLeavesThePeakPause()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("""{"peak_hour_auto_pause":true}""");
        FleetLoop loop = repo.Loop("2026-12-23T02:00:00Z");
        _ = loop.Pause("maintenance");

        // Act
        _ = loop.Resume();

        // Assert
        Assert.Equal(FleetLoop.PeakHourSource, loop.PauseState().Source);
    }

    // Test kind: collaboration test; a bad config must not break queries.
    [Fact]
    public void LoopFailsOpenToManualOnlyBehaviorWhenTheConfigIsInvalid()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("""{"peak_hour_auto_pause":{"enabled":true,"days":[]}}""");
        FleetLoop loop = repo.Loop("2026-12-23T02:00:00Z");

        // Act
        var paused = loop.Paused();

        // Assert
        Assert.False(paused);
    }

    // Test kind: collaboration test of tick admission during a peak window.
    [Fact]
    public void AutomaticDecisionWaitsWithThePeakReasonAndNoTick()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig(AlwaysOnConfig);
        FleetLoop loop = repo.Loop("2026-12-23T02:00:00Z");

        // Act
        LoopDecision decision = loop.Decide(new LoopObservation());

        // Assert
        Assert.Equal("wait", decision.Action);
        Assert.True(decision.Paused);
        Assert.False(decision.NeedsTick);
        Assert.Contains("peak hours", decision.Reason, StringComparison.Ordinal);
    }

    // Test kind: collaboration test; a forced tick follows existing semantics.
    [Fact]
    public void ForcedDecisionStillTicksDuringAPeakWindow()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig(AlwaysOnConfig);
        FleetLoop loop = repo.Loop("2026-12-23T02:00:00Z");

        // Act
        LoopDecision decision = loop.Decide(new LoopObservation { Force = true });

        // Assert
        Assert.Equal("tick", decision.Action);
    }

    // Test kind: collaboration test; the status read reports the reason.
    [Fact]
    public void StatusReportsThePeakReasonAndSuppressesNeedsTick()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig(AlwaysOnConfig);
        FleetLoop loop = repo.Loop("2026-12-23T02:00:00Z");

        // Act
        BoardStatus status = loop.Status();

        // Assert
        Assert.True(status.Paused);
        Assert.False(status.NeedsTick);
        Assert.Contains("peak hours", status.PausedReason, StringComparison.Ordinal);
    }

    private static PeakHourSchedule Custom(string[]? days, params (string Start, string End)[] windows) =>
        PeakHourSchedule.FromConfig(
            new PeakHourPauseConfig
            {
                Enabled = true,
                Days = days is null ? null : [.. days],
                Windows = [.. windows.Select(window => new PeakWindowConfig { Start = window.Start, End = window.End })],
            },
            "config");

    // Test kind: state-based unit test; overlapping windows are joined so the
    // reported resume instant is never inside another window.
    [Theory]
    [InlineData("01:00", "04:00", "03:00", "06:00", "2026-12-23T02:00:00Z", "01:00-06:00", "2026-12-23T06:00:00Z")]
    [InlineData("03:00", "06:00", "01:00", "04:00", "2026-12-23T05:00:00Z", "01:00-06:00", "2026-12-23T06:00:00Z")]
    [InlineData("01:00", "04:00", "04:00", "05:00", "2026-12-23T03:00:00Z", "01:00-05:00", "2026-12-23T05:00:00Z")]
    [InlineData("01:00", "08:00", "02:00", "03:00", "2026-12-23T02:30:00Z", "01:00-08:00", "2026-12-23T08:00:00Z")]
    [InlineData("01:00", "02:00", "03:00", "04:00", "2026-12-23T03:30:00Z", "03:00-04:00", "2026-12-23T04:00:00Z")]
    public void OverlappingOrAdjacentWindowsAreMergedBeforeEvaluation(
        string firstStart,
        string firstEnd,
        string secondStart,
        string secondEnd,
        string instant,
        string window,
        string resumes)
    {
        // Arrange
        PeakHourSchedule schedule = Custom(null, (firstStart, firstEnd), (secondStart, secondEnd));

        // Act
        PeakHourDecision decision = schedule.Evaluate(Utc(instant));

        // Assert
        Assert.Equal((window, Utc(resumes)), (decision.Window, decision.ResumesAt));
    }

    // Test kind: state-based unit test; a window ending at midnight continues
    // into the next day only when that day is a peak day starting at 00:00.
    [Theory]
    [InlineData("2026-12-23T23:00:00Z", "2026-12-24T06:00:00Z")]
    [InlineData("2026-12-25T23:00:00Z", "2026-12-26T00:00:00Z")]
    public void WindowsContinueAcrossMidnightOnlyWhileTheNextDayIsPaused(string instant, string resumes)
    {
        // Arrange
        PeakHourSchedule schedule = Custom(["wed", "thu", "fri"], ("00:00", "06:00"), ("22:00", "24:00"));

        // Act
        PeakHourDecision decision = schedule.Evaluate(Utc(instant));

        // Assert
        Assert.Equal(Utc(resumes), decision.ResumesAt);
    }

    // Test kind: state-based unit test; a following day without a midnight window.
    [Fact]
    public void WindowEndingAtMidnightResumesWhenTheNextDayHasNoMidnightWindow()
    {
        // Arrange
        PeakHourSchedule schedule = Custom(null, ("22:00", "24:00"));

        // Act
        PeakHourDecision decision = schedule.Evaluate(Utc("2026-12-23T23:00:00Z"));

        // Assert
        Assert.Equal(Utc("2026-12-24T00:00:00Z"), decision.ResumesAt);
    }

    // Test kind: state-based unit test; a schedule that covers every instant
    // never promises a resume time.
    [Fact]
    public void ScheduleCoveringEveryDayNeverPromisesAResume()
    {
        // Arrange
        var schedule = PeakHourSchedule.FromConfig(
            JsonSerializer.Deserialize<FleetConfig>(AlwaysOnConfig, FleetJson.ConfigOptions)!.PeakHourAutoPause,
            "config");

        // Act
        PeakHourDecision decision = schedule.Evaluate(Utc("2026-12-23T12:00:00Z"));

        // Assert
        Assert.Null(decision.ResumesAt);
        Assert.Equal(
            "peak hours (00:00-24:00 UTC); the schedule never resumes while it covers every day",
            decision.Reason());
    }

    // Test kind: state-based unit test of named IANA zones across DST changes.
    // The zone database only produces the local offset of the same UTC instant.
    // The schedule must answer identically whatever the zone or season.
    [Theory]
    [InlineData("America/New_York", "2026-03-06T03:59:59Z", true)]
    [InlineData("America/New_York", "2026-03-09T01:00:00Z", true)]
    [InlineData("America/New_York", "2026-03-09T00:59:59Z", false)]
    [InlineData("America/New_York", "2026-11-02T04:00:00Z", false)]
    [InlineData("America/New_York", "2026-11-02T03:59:59Z", true)]
    [InlineData("America/New_York", "2026-11-06T06:00:00Z", true)]
    [InlineData("Europe/London", "2026-10-26T03:59:59Z", true)]
    [InlineData("Europe/London", "2026-10-26T04:00:00Z", false)]
    [InlineData("Europe/London", "2026-03-30T05:59:59Z", false)]
    [InlineData("Australia/Sydney", "2026-10-05T06:00:00Z", true)]
    [InlineData("Australia/Sydney", "2026-10-02T10:00:00Z", false)]
    [InlineData("Asia/Kolkata", "2026-12-23T09:59:59Z", true)]
    [InlineData("Pacific/Auckland", "2026-12-28T01:00:00Z", true)]
    [InlineData("Pacific/Auckland", "2026-12-26T02:00:00Z", false)]
    public void NamedTimeZonesAndDaylightSavingChangesDoNotMoveTheWindows(
        string zoneId,
        string utcInstant,
        bool active)
    {
        // Arrange
        PeakHourSchedule schedule = DefaultSchedule();
        DateTimeOffset local = TimeZoneInfo.ConvertTime(Utc(utcInstant), TimeZoneInfo.FindSystemTimeZoneById(zoneId));

        // Act
        PeakHourDecision decision = schedule.Evaluate(local);

        // Assert
        Assert.Equal(active, decision.Active);
    }

    // Test kind: collaboration test; one injected clock advances across the
    // window end and automatic admission flips from paused to running.
    [Fact]
    public void AutomaticAdmissionResumesWhenTheInjectedClockCrossesTheWindowEnd()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("""{"peak_hour_auto_pause":true}""");
        TestClock clock = TestClocks.Fixed("2026-12-23T03:59:59Z");
        FleetLoop loop = repo.Loop(clock, TestFiles.FileSystem);

        // Act
        var samples = new List<bool>();
        for (var step = 0; step < 3; step++)
        {
            samples.Add(loop.Paused());
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        // Assert
        Assert.Equal([true, false, false], samples);
    }

    // Test kind: collaboration test; one decision samples the pause once, even
    // when the clock crosses the window end between reads.
    [Fact]
    public void DecisionUsesOnePauseSnapshotWhenTheClockCrossesTheBoundary()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("""{"peak_hour_auto_pause":true}""");
        FleetLoop loop = repo.Loop(new BoundaryCrossingClock(Utc("2026-12-23T03:59:59Z")), TestFiles.FileSystem);

        // Act
        LoopDecision decision = loop.Decide(new LoopObservation());

        // Assert
        Assert.True(decision.Paused);
        Assert.Equal("wait", decision.Action);
        Assert.Contains("paused", decision.Reasons);
    }

    // Test kind: collaboration test; an unreadable config is a diagnostic at the
    // config boundary and the pause query fails open to manual-only behavior.
    [Fact]
    public void AccessDeniedConfigIsADiagnosticAndPauseFallsBackToManualOnly()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("""{"peak_hour_auto_pause":true}""");
        var files = new RecordingFileSystem
        {
            BeforeReadAllText = path =>
            {
                if (path.EndsWith(FleetRoot.ConfigName, StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException("denied");
                }
            },
        };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => FleetConfig.Load(repo.Root, files));

        // Assert
        Assert.Equal("invalid_config", error.Code);
        Assert.Contains("cannot read fleet config", error.Message, StringComparison.Ordinal);
        Assert.Contains("denied", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test; the pause query stays available when the
    // config cannot be read.
    [Fact]
    public void PauseQueryFailsOpenWhenTheConfigIsAccessDenied()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("""{"peak_hour_auto_pause":true}""");
        var files = new RecordingFileSystem
        {
            BeforeReadAllText = path =>
            {
                if (path.EndsWith(FleetRoot.ConfigName, StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException("denied");
                }
            },
        };
        FleetLoop loop = repo.Loop(TestClocks.Fixed("2026-12-23T02:00:00Z"), files);

        // Act
        var paused = loop.Paused();

        // Assert
        Assert.False(paused);
    }

    // Test kind: collaboration test; a config that cannot be validated never
    // blocks admission and the failure travels with the pause snapshot.
    [Fact]
    public void InvalidConfigFailsOpenWithADiagnosticOnTheSnapshot()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("""{"peak_hour_auto_pause":{"enabled":true,"days":["xyz"]}}""");
        FleetLoop loop = repo.Loop("2026-12-23T02:00:00Z");

        // Act
        LoopPauseState pause = loop.PauseState();

        // Assert
        Assert.False(pause.Paused);
        Assert.Contains("peak_hour_auto_pause", pause.ConfigDiagnostic, StringComparison.Ordinal);
    }

    // Test kind: collaboration test; loop status exposes the diagnostic.
    [Fact]
    public void LoopStatusExposesTheConfigDiagnostic()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("""{"peak_hour_auto_pause":{"enabled":true,"days":["xyz"]}}""");
        FleetLoop loop = repo.Loop("2026-12-23T02:00:00Z");

        // Act
        LoopStatusInfo info = loop.StatusInfo(new LoopObservation());

        // Assert
        Assert.False(info.Paused);
        Assert.NotNull(info.ConfigDiagnostic);
    }

    // Test kind: collaboration test; a decision exposes the diagnostic.
    [Fact]
    public void LoopDecisionExposesTheConfigDiagnostic()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        FleetLoop loop = repo.Loop("2026-12-23T02:00:00Z");
        var snapshot = new LoopPauseState { ConfigDiagnostic = "unreadable config" };

        // Act
        LoopDecision decision = loop.Decide(new LoopObservation(), snapshot);

        // Assert
        Assert.Equal("unreadable config", decision.ConfigDiagnostic);
    }

    // Test kind: collaboration test; a valid config yields no diagnostic.
    [Fact]
    public void ValidConfigHasNoDiagnostic()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("""{"peak_hour_auto_pause":true}""");
        FleetLoop loop = repo.Loop("2026-12-23T12:00:00Z");

        // Act
        LoopPauseState pause = loop.PauseState();

        // Assert
        Assert.Null(pause.ConfigDiagnostic);
    }

    // Test kind: collaboration test; status and decision use the supplied
    // snapshot rather than sampling the clock again.
    [Fact]
    public void StatusInfoAndDecisionHonorTheSuppliedSnapshot()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("""{"peak_hour_auto_pause":true}""");
        FleetLoop loop = repo.Loop("2026-12-23T12:00:00Z");
        var snapshot = new LoopPauseState { Paused = true, Reason = "peak hours 01:00-04:00 UTC", Source = FleetLoop.PeakHourSource };

        // Act
        LoopStatusInfo info = loop.StatusInfo(new LoopObservation(), snapshot);
        LoopDecision decision = loop.Decide(new LoopObservation(), snapshot);

        // Assert
        Assert.Equal((true, true, "wait"), (info.Paused, decision.Paused, decision.Action));
    }

    // Test kind: collaboration test; a config that exists but cannot be read for
    // a non-absence reason is not treated as missing.
    [Fact]
    public void ConfigLoadSurfacesNonAbsenceIoFailures()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        var files = new RecordingFileSystem
        {
            BeforeReadAllText = _ => throw new IOException("locked"),
        };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => FleetConfig.Load(repo.Root, files));

        // Assert
        Assert.Equal("invalid_config", error.Code);
    }

    // Test kind: collaboration test; a vanished config directory is absence.
    [Fact]
    public void ConfigLoadTreatsAMissingDirectoryAsAbsent()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        var files = new RecordingFileSystem
        {
            BeforeReadAllText = _ => throw new DirectoryNotFoundException("gone"),
        };

        // Act
        var config = FleetConfig.Load(repo.Root, files);

        // Assert
        Assert.False(config.PeakHourAutoPause.Enabled);
    }

    // Deterministic clock whose first read is inside a window and every later
    // read is exactly at the window end, to expose double sampling.
    private sealed class BoundaryCrossingClock(DateTimeOffset first) : IClock
    {
        private int _reads;

        public DateTimeOffset UtcNow => first.AddSeconds(_reads++);

        public void Sleep(TimeSpan duration)
        {
        }
    }

    private sealed class PeakHourRepo : IDisposable
    {
        public PeakHourRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-peak-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "base\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        }

        public string Root { get; }

        public void WriteConfig(string json) =>
            File.WriteAllText(Path.Combine(Root, FleetRoot.FleetDir, FleetRoot.ConfigName), json);

        public FleetLoop Loop(string now) => Loop(TestClocks.Fixed(now), TestFiles.FileSystem);

        public FleetLoop Loop(IClock clock, IFleetFileSystem files) => new(
            Root,
            clock,
            TestBoards.Source(new SystemGitProbe()),
            files);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }
}
