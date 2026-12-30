using System.Diagnostics;
using System.Globalization;
using System.Reflection;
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
            FileName = DaemonPath(),
            WorkingDirectory = root,
            RedirectStandardOutput = true,
        };
        foreach (var argument in new[] { "once", "--root", root, "--force", "--opencode", "/bin/sh" })
        {
            info.ArgumentList.Add(argument);
        }

        Process? daemon = null;
        try
        {
            // Act
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            daemon = Process.Start(info)!;
            Task<string> output = daemon.StandardOutput.ReadToEndAsync(bound.Token);
            await daemon.WaitForExitAsync(bound.Token);
            string outputText = await output;

            // Assert
            using var result = JsonDocument.Parse(outputText);
            var log = result.RootElement.GetProperty("log").GetString()!;
            Assert.Contains("kept text", await File.ReadAllTextAsync(log), StringComparison.Ordinal);
        }
        finally
        {
            daemon?.Kill(entireProcessTree: true);
            if (File.Exists(pidPath))
            {
                var pid = int.Parse(await File.ReadAllTextAsync(pidPath), CultureInfo.InvariantCulture);
                using var child = Process.GetProcessById(pid);
                child.Kill();
            }

            Directory.Delete(root, recursive: true);
        }
    }

    private static string DaemonPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException("could not locate OcFleet.slnx above the test output directory");
        }

        var configuration = typeof(ActiveEntryDaemonProofTests).Assembly
            .GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration;
        if (string.IsNullOrWhiteSpace(configuration))
        {
            throw new InvalidOperationException("the test assembly has no build configuration");
        }

        // The test output directory is bin/<configuration>/<framework>, and the
        // daemon project builds beside it with the same configuration.
        var framework = new DirectoryInfo(AppContext.BaseDirectory).Name;
        var path = Path.Combine(
            directory.FullName,
            "src",
            "OcFleet.Daemon",
            "bin",
            configuration,
            framework,
            "fleetd");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"fleetd is not built at {path}", path);
        }

        return path;
    }
}
