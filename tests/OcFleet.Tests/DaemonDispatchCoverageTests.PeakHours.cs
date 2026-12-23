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
        var status = source.Status(repo.Root);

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
        var status = source.Status(repo.Root);

        // Assert
        Assert.False(status.Paused);
    }
}
