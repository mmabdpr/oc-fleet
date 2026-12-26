using OcFleet.Core;
using OcFleet.Daemon;

namespace OcFleet.Tests;

public sealed partial class DaemonDispatchCoverageTests
{
    // Test kind: collaboration test. The daemon status source shares the
    // effective peak-hour pause, so it suppresses spawns during a window.
    [Fact]
    public void BoardStatusSourceReportsThePeakHourPauseAndSuppressesTicks()
    {
        // Arrange
        using var repo = new TempRepo();
        File.WriteAllText(
            Path.Combine(repo.Root, FleetRoot.FleetDir, FleetRoot.ConfigName),
            """{"peak_hour_auto_pause":{"enabled":true,"days":["sun","mon","tue","wed","thu","fri","sat"],"windows":[{"start":"00:00","end":"24:00"}]}}""");
        var source = new FleetBoardStatusSource(
            TestBoards.Source(new SystemGitProbe()),
            new FleetBoardStatusReadPort(TestBoards.Source(new SystemGitProbe())),
            TestFiles.FileSystem,
            new SystemClock());

        // Act
        BoardStatus status = source.Status(repo.Root);

        // Assert
        Assert.True(status.Paused);
        Assert.False(status.NeedsTick);
        Assert.Contains("peak hours", status.PausedReason, StringComparison.Ordinal);
    }

    // Test kind: collaboration test. An invalid peak-hour setting must not stop
    // the daemon from opening the board and reporting status.
    [Fact]
    public void BoardStatusSourceStaysAvailableForAnInvalidPeakSetting()
    {
        // Arrange
        using var repo = new TempRepo();
        File.WriteAllText(
            Path.Combine(repo.Root, FleetRoot.FleetDir, FleetRoot.ConfigName),
            """{"peak_hour_auto_pause":{"enabled":true,"days":["xyz"]}}""");
        var source = new FleetBoardStatusSource(
            TestBoards.Source(new SystemGitProbe()),
            new FleetBoardStatusReadPort(TestBoards.Source(new SystemGitProbe())),
            TestFiles.FileSystem,
            new SystemClock());

        // Act
        BoardStatus status = source.Status(repo.Root);

        // Assert
        Assert.False(status.Paused);
    }

    // Test kind: collaboration test. A malformed setting fails open but the
    // config diagnostic is surfaced in the status reasons.
    [Fact]
    public void BoardStatusSourceSurfacesTheConfigDiagnosticForAMalformedSetting()
    {
        // Arrange
        using var repo = new TempRepo();
        File.WriteAllText(
            Path.Combine(repo.Root, FleetRoot.FleetDir, FleetRoot.ConfigName),
            """{"peak_hour_auto_pause":7}""");
        var source = new FleetBoardStatusSource(
            TestBoards.Source(new SystemGitProbe()),
            new FleetBoardStatusReadPort(TestBoards.Source(new SystemGitProbe())),
            TestFiles.FileSystem,
            new SystemClock());

        // Act
        BoardStatus status = source.Status(repo.Root);

        // Assert
        Assert.False(status.Paused);
        var reason = Assert.Single(status.Reasons, r => r.StartsWith("peak-hour config invalid:", StringComparison.Ordinal));
        Assert.Contains("must be true, false, or an object", reason, StringComparison.Ordinal);
    }

    // Test kind: collaboration test. A valid setting adds no diagnostic reason.
    [Fact]
    public void BoardStatusSourceAddsNoDiagnosticForAValidSetting()
    {
        // Arrange
        using var repo = new TempRepo();
        File.WriteAllText(
            Path.Combine(repo.Root, FleetRoot.FleetDir, FleetRoot.ConfigName),
            """{"peak_hour_auto_pause":false}""");
        var source = new FleetBoardStatusSource(
            TestBoards.Source(new SystemGitProbe()),
            new FleetBoardStatusReadPort(TestBoards.Source(new SystemGitProbe())),
            TestFiles.FileSystem,
            new SystemClock());

        // Act
        BoardStatus status = source.Status(repo.Root);

        // Assert
        Assert.DoesNotContain(status.Reasons, r => r.Contains("peak-hour config invalid", StringComparison.Ordinal));
    }

    // Test kind: collaboration test. A manual pause stays authoritative and its
    // reasons are unchanged even when the peak-hour setting is malformed.
    [Fact]
    public void BoardStatusSourceKeepsManualPauseReasonsWithAMalformedSetting()
    {
        // Arrange
        using var repo = new TempRepo();
        File.WriteAllText(
            Path.Combine(repo.Root, FleetRoot.FleetDir, FleetRoot.ConfigName),
            """{"peak_hour_auto_pause":7}""");
        _ = new FleetLoop(repo.Root, new SystemClock(), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem)
            .Pause("maintenance");
        var source = new FleetBoardStatusSource(
            TestBoards.Source(new SystemGitProbe()),
            new FleetBoardStatusReadPort(TestBoards.Source(new SystemGitProbe())),
            TestFiles.FileSystem,
            new SystemClock());

        // Act
        BoardStatus status = source.Status(repo.Root);

        // Assert
        Assert.Equal(["paused", "pause reason: maintenance"], status.Reasons);
    }
}
