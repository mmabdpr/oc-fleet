using System.Diagnostics;
using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class MultiRootEngineTests
{
    [Fact]
    public async Task OneEngineRoutesAlternatingRequestsToTheirOwnRoots()
    {
        using var alpha = new TestRepo("oc-fleet-multiroot-alpha-");
        using var beta = new TestRepo("oc-fleet-multiroot-beta-");
        AddBacklogTask(alpha.Root, "alpha-only task");
        AddBacklogTask(beta.Root, "beta-only task");

        var (process, stderr) = StartEngine();
        try
        {
            var pingAlpha = await Send(
                process,
                "ping-alpha",
                "ping",
                RootParams(alpha.Root));
            Assert.Equal(alpha.Root, pingAlpha.GetProperty("root").GetString());
            Assert.Equal("0.8.1", pingAlpha.GetProperty("version").GetString());
            Assert.Equal(12, pingAlpha.GetProperty("protocol").GetInt32());

            var statusAlpha = await Send(process, "status-alpha", "status", RootParams(alpha.Root));
            Assert.Equal(alpha.Root, statusAlpha.GetProperty("root").GetString());
            Assert.Equal("0.8.1", statusAlpha.GetProperty("engine_version").GetString());
            Assert.Equal(12, statusAlpha.GetProperty("engine_protocol").GetInt32());
            Assert.Equal(1, statusAlpha.GetProperty("counts").GetProperty("backlog").GetInt32());

            var statusBeta = await Send(process, "status-beta", "status", RootParams(beta.Root));
            Assert.Equal(beta.Root, statusBeta.GetProperty("root").GetString());
            Assert.Equal("0.8.1", statusBeta.GetProperty("engine_version").GetString());
            Assert.Equal(12, statusBeta.GetProperty("engine_protocol").GetInt32());
            Assert.Equal(1, statusBeta.GetProperty("counts").GetProperty("backlog").GetInt32());

            var boardAlpha = await Send(process, "board-alpha", "board_tasks", RootParams(alpha.Root));
            Assert.Equal(["alpha-only task"], Titles(boardAlpha));

            var boardBeta = await Send(process, "board-beta", "board_tasks", RootParams(beta.Root));
            Assert.Equal(["beta-only task"], Titles(boardBeta));

            var toolAlpha = await Send(
                process,
                "tool-alpha",
                "tool",
                new Dictionary<string, object?>
                {
                    ["root"] = alpha.Root,
                    ["name"] = "fleet_board",
                    ["input"] = new Dictionary<string, object?>(),
                });
            var content = toolAlpha.GetProperty("content").GetString() ?? string.Empty;
            Assert.Contains("alpha-only task", content, StringComparison.Ordinal);
            Assert.DoesNotContain("beta-only task", content, StringComparison.Ordinal);

            var contextBeta = await Send(process, "context-beta", "context", RootParams(beta.Root));
            Assert.Equal(beta.Root, contextBeta.GetProperty("root").GetString());
            Assert.Equal(1, contextBeta.GetProperty("board").GetProperty("counts").GetProperty("backlog").GetInt32());

            // Move-like behavior: the same process must switch back without a restart.
            var statusAlphaAgain = await Send(process, "status-alpha-again", "status", RootParams(alpha.Root));
            Assert.Equal(alpha.Root, statusAlphaAgain.GetProperty("root").GetString());

            // Top-level root remains supported for older callers.
            var topLevelPing = await Send(
                process,
                "ping-top-level",
                "ping",
                parameters: null,
                topLevelRoot: alpha.Root);
            Assert.Equal(alpha.Root, topLevelPing.GetProperty("root").GetString());
        }
        finally
        {
            await Stop(process, stderr);
        }
    }

    private static void AddBacklogTask(string root, string title) =>
        _ = TestBoards.Open(root).AddTask(new AddTaskRequest
        {
            Title = title,
            Ready = false,
        });

    private static Dictionary<string, object?> RootParams(string root) =>
        new() { ["root"] = root };

    private static string[] Titles(JsonElement result) =>
        result.EnumerateArray()
            .Select(item => item.GetProperty("title").GetString() ?? string.Empty)
            .ToArray();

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
        var process = Process.Start(start)
                      ?? throw new InvalidOperationException("could not start oc-fleet engine");
        return (process, process.StandardError.ReadToEndAsync());
    }

    private static async Task<JsonElement> Send(
        Process process,
        string id,
        string method,
        object? parameters = null,
        string? topLevelRoot = null)
    {
        var request = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters ?? new Dictionary<string, object?>(),
        };
        if (topLevelRoot is not null)
        {
            request["root"] = topLevelRoot;
        }

        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
        await process.StandardInput.FlushAsync();
        var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(string.IsNullOrWhiteSpace(line), "engine returned no response");

        using var document = JsonDocument.Parse(line!);
        if (document.RootElement.TryGetProperty("error", out var error))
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
            process.WaitForExit();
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
            _ = FleetInitializer.Initialize(Root, new SystemGitProbe());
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
