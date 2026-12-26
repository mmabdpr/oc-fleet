using System.Diagnostics;
using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class MultiRootEngineTests
{
    [Fact]
    public async Task OneEnginePingsEachRootWithoutRestart()
    {
        using var alpha = new TestRepo("oc-fleet-multiroot-alpha-");
        using var beta = new TestRepo("oc-fleet-multiroot-beta-");

        (Process? process, Task<string>? stderr) = StartEngine();
        try
        {
            JsonElement pingAlpha = await Send(process, "ping-alpha", "ping", RootParams(alpha.Root));
            Assert.Equal(alpha.Root, pingAlpha.GetProperty("root").GetString());
            Assert.Equal("0.8.1", pingAlpha.GetProperty("version").GetString());
            Assert.Equal(12, pingAlpha.GetProperty("protocol").GetInt32());

            JsonElement pingBeta = await Send(process, "ping-beta", "ping", RootParams(beta.Root));
            Assert.Equal(beta.Root, pingBeta.GetProperty("root").GetString());
            Assert.Equal("0.8.1", pingBeta.GetProperty("version").GetString());
            Assert.Equal(12, pingBeta.GetProperty("protocol").GetInt32());

            // One process keeps serving the first root after switching roots.
            JsonElement pingAlphaAgain = await Send(
                process,
                "ping-alpha-again",
                "ping",
                RootParams(alpha.Root));
            Assert.Equal(alpha.Root, pingAlphaAgain.GetProperty("root").GetString());
        }
        finally
        {
            await Stop(process, stderr);
        }
    }

    private static Dictionary<string, object?> RootParams(string root) =>
        new() { ["root"] = root };

    private static (Process Process, Task<string> Stderr) StartEngine()
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        start.ArgumentList.Add(EnginePath());
        Process process = Process.Start(start)
                      ?? throw new InvalidOperationException("could not start oc-fleet engine");
        return (process, process.StandardError.ReadToEndAsync());
    }

    private static async Task<JsonElement> Send(
        Process process,
        string id,
        string method,
        object? parameters = null)
    {
        var request = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters ?? new Dictionary<string, object?>(),
        };

        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
        await process.StandardInput.FlushAsync();
        var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(string.IsNullOrWhiteSpace(line), "engine returned no response");

        using var document = JsonDocument.Parse(line!);
        if (document.RootElement.TryGetProperty("error", out JsonElement error))
        {
            throw new InvalidOperationException(error.GetRawText());
        }

        return document.RootElement.GetProperty("result").Clone();
    }

    private static async Task Stop(Process process, Task<string> stderr)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (InvalidOperationException)
        {
            // The child already closed its input.
        }

        if (!process.WaitForExit(10_000))
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }

        var error = await stderr;
        var exitCode = process.ExitCode;
        process.Dispose();
        Assert.True(exitCode == 0, $"engine exited {exitCode}: {error}");
    }

    private static string EnginePath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException("could not locate OcFleet.slnx");
        }

        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = output.Parent?.Name ?? "Release";
        var framework = output.Name;
        var path = Path.Combine(
            directory.FullName,
            "src",
            "OcFleet.Engine",
            "bin",
            configuration,
            framework,
            "oc-fleet-engine.dll");
        Assert.True(File.Exists(path), $"engine is not built at {path}");
        return path;
    }

    private sealed class TestRepo : IDisposable
    {
        public TestRepo(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        }

        public string Root { get; }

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
