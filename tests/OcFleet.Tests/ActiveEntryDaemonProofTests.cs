using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// True external-boundary integration proof over the built daemon executable and
/// real processes: a descendant that keeps the tick's output pipes open must not
/// hold the tick past its bound.
/// </summary>
public sealed class ActiveEntryDaemonProofTests
{
    [Fact]
    public async Task DaemonTickEndsWhileADescendantKeepsThePipesOpen()
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "oc-fleet-tick-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        new FleetDbContextFactory(root, create: true).EnsureCreated();
        var pidPath = Path.Combine(root, "child.pid");

        // The daemon passes "run" as the first argument, so /bin/sh reads the
        // script of that name from the workspace.
        await File.WriteAllTextAsync(
            Path.Combine(root, "run"),
            "sleep 30 &\necho $! > child.pid\nprintf 'kept text'\n");
        var info = new ProcessStartInfo
        {
            FileName = Path.Combine(AppContext.BaseDirectory, "fleetd"),
            WorkingDirectory = root,
            RedirectStandardOutput = true,
        };
        foreach (var argument in new[] { "once", "--root", root, "--force", "--opencode", "/bin/sh" })
        {
            info.ArgumentList.Add(argument);
        }

        using Process daemon = Process.Start(info)!;
        try
        {
            Task<string> output = daemon.StandardOutput.ReadToEndAsync();
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(25));

            // Act
            await daemon.WaitForExitAsync(bound.Token);

            // Assert
            using var result = JsonDocument.Parse(await output);
            var log = result.RootElement.GetProperty("log").GetString()!;
            Assert.Contains("kept text", await File.ReadAllTextAsync(log), StringComparison.Ordinal);
        }
        finally
        {
            daemon.Kill(entireProcessTree: true);
            if (File.Exists(pidPath))
            {
                var pid = int.Parse(await File.ReadAllTextAsync(pidPath), CultureInfo.InvariantCulture);
                using var child = Process.GetProcessById(pid);
                child.Kill();
            }

            Directory.Delete(root, recursive: true);
        }
    }
}
