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
        var schedule = DefaultSchedule();

        // Act
        var decision = schedule.Evaluate(Utc(instant));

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
        var schedule = DefaultSchedule();

        // Act
        var decision = schedule.Evaluate(DateTimeOffset.Parse(instant, CultureInfo.InvariantCulture));

        // Assert
        Assert.Equal(active, decision.Active);
    }

    // Test kind: state-based unit test of the resume instant and reason text.
    [Fact]
    public void ActiveDecisionNamesTheWindowAndWhenAutoTicksResume()
    {
        // Arrange
        var schedule = DefaultSchedule();

        // Act
        var decision = schedule.Evaluate(Utc("2026-12-23T06:30:00Z"));

        // Assert
        Assert.Equal(Utc("2026-12-23T10:00:00Z"), decision.ResumesAt);
        Assert.Equal("peak hours (06:00-10:00 UTC); auto-ticks resume at 10:00 UTC", decision.Reason());
    }

    // Test kind: state-based unit test.
    [Fact]
    public void InactiveDecisionReportsOutsidePeakHours()
    {
        // Arrange
        var schedule = DefaultSchedule();

        // Act
        var decision = schedule.Evaluate(Utc("2026-12-23T12:00:00Z"));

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
        var decision = schedule.Evaluate(Utc("2026-12-26T23:59:59Z"));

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
        var decision = schedule.Evaluate(Utc("2026-12-23T02:00:00Z"));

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
    public void InvalidScheduleFailsWithAClearDiagnostic(string scenario, string expected)
    {
        // Arrange
        var config = InvalidConfig(scenario);

        // Act
        var error = Assert.Throws<FleetException>(() => PeakHourSchedule.FromConfig(config, "cfg.json"));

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
    public void MalformedOptionIsRejectedWithADiagnostic(string json, string expected)
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig(json);

        // Act
        var error = Assert.Throws<FleetException>(() => FleetConfig.Load(repo.Root, TestFiles.FileSystem));

        // Assert
        Assert.Equal("invalid_config", error.Code);
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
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

    // Test kind: collaboration test of the loop with the clock and file ports.
    [Fact]
    public void LoopReportsADerivedPeakPauseWithoutWritingTheMarker()
    {
        // Arrange
        using var repo = new PeakHourRepo();
        repo.WriteConfig("""{"peak_hour_auto_pause":true}""");
        var loop = repo.Loop("2026-12-23T02:00:00Z");

        // Act
        var pause = loop.PauseState();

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
        var loop = repo.Loop("2026-12-23T04:00:00Z");

        // Act
        var pause = loop.PauseState();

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
        var loop = repo.Loop("2026-12-23T02:00:00Z");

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
        var loop = repo.Loop("2026-12-23T02:00:00Z");
        _ = loop.Pause("maintenance");

        // Act
        var pause = loop.PauseState();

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
        var loop = repo.Loop("2026-12-23T02:00:00Z");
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
        var loop = repo.Loop("2026-12-23T02:00:00Z");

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
        var loop = repo.Loop("2026-12-23T02:00:00Z");

        // Act
        var decision = loop.Decide(new LoopObservation());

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
        var loop = repo.Loop("2026-12-23T02:00:00Z");

        // Act
        var decision = loop.Decide(new LoopObservation { Force = true });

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
        var loop = repo.Loop("2026-12-23T02:00:00Z");

        // Act
        var status = loop.Status();

        // Assert
        Assert.True(status.Paused);
        Assert.False(status.NeedsTick);
        Assert.Contains("peak hours", status.PausedReason, StringComparison.Ordinal);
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

        public FleetLoop Loop(string now) => new(
            Root,
            TestClocks.Fixed(now),
            TestBoards.Source(new SystemGitProbe()),
            TestFiles.FileSystem);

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
