using System.Diagnostics;

namespace BoardPrototype.Tests;

/// <summary>
/// Real external-boundary checks for the shipped board executable. They run
/// only inside the selected disposable VM through the documented board suite;
/// outside the VM xUnit records a real skip rather than a passing test. The
/// macOS status item is asserted on macOS; other guests report the no-op
/// status fields instead.
/// </summary>
public sealed class ShippedBoardAppInteractionTests
{
    // Test kind: true external-boundary integration (VM only).
    [VmFact]
    public void ShippedBoardAppLaunchesWithPlatformStatusAndReadyOutput()
    {
        // Arrange
        string appDirectory = AppDirectory();
        string executable = Path.Combine(appDirectory, "BoardPrototype");
        if (!File.Exists(executable))
        {
            throw new InvalidOperationException("the shipped board executable is missing: " + executable);
        }

        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        string work = Path.Combine(Path.GetTempPath(), "board-shipped-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            string ready = Path.Combine(work, "ready.json");
            string screenshot = Path.Combine(work, "board.png");
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = appDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (string argument in new[]
                     {
                         "--root", temp.Root,
                         "--ready-file", ready,
                         "--screenshot", screenshot,
                         "--exit-after-ms", "1200",
                     })
            {
                start.ArgumentList.Add(argument);
            }

            // Act
            using Process process = Process.Start(start) ?? throw new InvalidOperationException("board app failed to start");
            string stderr = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(20000), "shipped board app did not exit: " + stderr);
            int exitCode = process.ExitCode;

            // Assert
            Assert.True(exitCode == 0, stderr);
            string payload = File.ReadAllText(ready);
            if (OperatingSystem.IsMacOS())
            {
                Assert.Contains("\"status\":\"running\"", payload, StringComparison.Ordinal);
                Assert.Contains("\"statusLabel\":\"Running\"", payload, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("\"status\":null", payload, StringComparison.Ordinal);
                Assert.Contains("\"statusLabel\":null", payload, StringComparison.Ordinal);
            }

            byte[] image = File.ReadAllBytes(screenshot);
            Assert.True(image.Length > 100);
            Assert.Equal(0x89, image[0]);
            Assert.Equal(0x50, image[1]);
            Assert.Equal(0x4E, image[2]);
            Assert.Equal(0x47, image[3]);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static string AppDirectory() =>
        Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "BoardPrototype.Avalonia",
            "bin",
            "Release",
            "net11.0"));
}
