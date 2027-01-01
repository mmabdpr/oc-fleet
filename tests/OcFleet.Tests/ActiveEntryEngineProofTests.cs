using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// True external-boundary integration proof over the shipped Engine stdio
/// process, a real temporary git repository, and the real SQLite board. It
/// proves the gated active command path rejects a runtime submission whose
/// task-body proof has no local workspace approval.
/// </summary>
public sealed class ActiveEntryEngineProofTests
{
    private static readonly string[] RuntimeTouches = ["plugin/gui/init.js"];
    private static readonly string[] ProofTests = ["sh plugin/gui/init.js => exit 0"];

    // Test kind: true external-boundary integration test through the shipped
    // Engine process boundary, real git worktree, and real board store.
    [Fact]
    public async Task EngineSubmitRejectsRuntimeProofThatIsNotLocallyApproved()
    {
        // Arrange
        using var repo = new TempRepo();
        (Process process, Task<string> stderr) = StartEngine(repo.Root);
        try
        {
            JsonElement added = await Send(
                process,
                "add",
                new
                {
                    root = repo.Root,
                    title = "runtime plugin change",
                    acceptance = "runtime proof rejected",
                    body = "# runtime\n"
                        + "Active-entry:\n"
                        + "Entry: plugin/gui/init.js\n"
                        + "Proof: sh plugin/gui/init.js\n",
                    ready = true,
                    touches = RuntimeTouches,
                });
            string taskId = added.GetProperty("id").GetString()!;
            JsonElement claimed = await Send(
                process,
                "claim",
                new { root = repo.Root, id = taskId, owner = "worker" });
            var worktree = claimed.GetProperty("worktree").GetString();
            if (string.IsNullOrWhiteSpace(worktree))
            {
                throw new InvalidOperationException("engine claim returned no worktree");
            }

            TempRepo.CommitInWorktree(worktree, "plugin/gui/init.js", "#!/bin/sh\nexit 0\n");

            // Act
            JsonElement response = await SendRaw(
                process,
                "submit",
                new
                {
                    root = repo.Root,
                    id = taskId,
                    summary = "runtime plugin change",
                    evidence = "ran sh plugin/gui/init.js => exit 0",
                    tests = ProofTests,
                });

            // Assert
            Assert.True(
                response.TryGetProperty("error", out JsonElement error),
                $"expected rejection but Engine returned {response.GetRawText()}");
            Assert.Equal("active_entry_proof_unapproved", error.GetProperty("code").GetString());
            Assert.Contains(
                "approved",
                error.GetProperty("message").GetString(),
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await Stop(process, stderr);
        }
    }

    // Test kind: true external-boundary integration test through the shipped
    // Engine process boundary and a real filesystem lifecycle record.
    [Fact]
    public async Task EngineReportsCorruptLifecycleDiagnosticWithoutChangingTheFile()
    {
        // Arrange
        using var repo = new TempRepo();
        WriteCorruptLifecycle(repo.Root);
        byte[] before = await File.ReadAllBytesAsync(CorruptLifecyclePath(repo.Root));
        (Process process, Task<string> stderr) = StartEngine(repo.Root);
        try
        {
            // Act
            JsonElement result = await Send(process, "loop_candidate_read", new { root = repo.Root });

            // Assert
            Assert.Equal(
                "loop/lifecycle.json is corrupt; repair it and restart the engine",
                result.GetProperty("diagnostic").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("pending_create").ValueKind);
            Assert.Equal(JsonValueKind.Array, result.GetProperty("fenced").ValueKind);
            Assert.Equal(0, result.GetProperty("fenced").GetArrayLength());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("candidate").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("placement").ValueKind);
            Assert.Equal(0, result.GetProperty("generation").GetInt64());
            byte[] after = await File.ReadAllBytesAsync(CorruptLifecyclePath(repo.Root));
            Assert.True(before.SequenceEqual(after));
        }
        finally
        {
            await Stop(process, stderr);
        }
    }

    // Test kind: true external-boundary integration test through the shipped
    // Engine process boundary, real board store, and filesystem lifecycle record.
    [Fact]
    public async Task EngineRefusesClaimOnCorruptLifecycleAndPreservesTheFile()
    {
        // Arrange
        using var repo = new TempRepo();
        WriteCorruptLifecycle(repo.Root);
        byte[] before = await File.ReadAllBytesAsync(CorruptLifecyclePath(repo.Root));
        (Process process, Task<string> stderr) = StartEngine(repo.Root);
        try
        {
            JsonElement added = await Send(
                process,
                "add",
                new
                {
                    root = repo.Root,
                    title = "ready task",
                    acceptance = "not claimed",
                    ready = true,
                });
            string taskId = added.GetProperty("id").GetString()!;

            // Act
            JsonElement response = await SendRaw(
                process,
                "claim",
                new { root = repo.Root, id = taskId, owner = "worker", session = "ses_a" });

            // Assert
            Assert.True(
                response.TryGetProperty("error", out JsonElement error),
                $"expected rejection but Engine returned {response.GetRawText()}");
            Assert.Equal("loop_lifecycle_corrupt", error.GetProperty("code").GetString());
            Assert.Equal(
                "loop/lifecycle.json is corrupt; repair it and restart the engine",
                error.GetProperty("message").GetString());
            byte[] after = await File.ReadAllBytesAsync(CorruptLifecyclePath(repo.Root));
            Assert.True(before.SequenceEqual(after));
            JsonElement shown = await Send(process, "show", new { root = repo.Root, id = taskId });
            Assert.Equal("ready", shown.GetProperty("status").GetString());
        }
        finally
        {
            await Stop(process, stderr);
        }
    }

    // Test kind: true external-boundary integration test through the shipped
    // Engine process boundary and real SQLite board.
    [Fact]
    public async Task EngineRejectsDependencyCycleAndPreservesTheBoard()
    {
        // Arrange
        using var repo = new TempRepo();
        (Process process, Task<string> stderr) = StartEngine(repo.Root);
        try
        {
            JsonElement firstAdded = await Send(
                process,
                "add",
                new { root = repo.Root, title = "first" });
            JsonElement secondAdded = await Send(
                process,
                "add",
                new { root = repo.Root, title = "second" });
            string first = firstAdded.GetProperty("id").GetString()!;
            string second = secondAdded.GetProperty("id").GetString()!;
            _ = await Send(
                process,
                "dep",
                new { root = repo.Root, id = first, depends_on = second });
            var before = BoardState(repo.Root);

            // Act
            JsonElement response = await SendRaw(
                process,
                "dep",
                new { root = repo.Root, id = second, depends_on = first });

            // Assert
            Assert.True(
                response.TryGetProperty("error", out JsonElement error),
                $"expected rejection but Engine returned {response.GetRawText()}");
            Assert.Equal("dependency_cycle", error.GetProperty("code").GetString());
            Assert.Contains(
                $"{first} -> {second} -> {first}",
                error.GetProperty("message").GetString(),
                StringComparison.Ordinal);
            Assert.Equal(before, BoardState(repo.Root));
        }
        finally
        {
            await Stop(process, stderr);
        }
    }

    // Test kind: true external-boundary integration test through the shipped
    // Engine process boundary, real git linked checkout, and real board store.
    [Fact]
    public async Task EngineSpawnTargetResolvesClaimedLinkedWorktreeWithoutChangingBoard()
    {
        // Arrange
        using var repo = new TempRepo();
        (Process process, Task<string> stderr) = StartEngine(repo.Root);
        try
        {
            JsonElement added = await Send(
                process,
                "add",
                new
                {
                    root = repo.Root,
                    title = "spawn target task",
                    acceptance = "spawn_target resolves worktree",
                    ready = true,
                });
            string taskId = added.GetProperty("id").GetString()!;
            JsonElement claimed = await Send(
                process,
                "claim",
                new { root = repo.Root, id = taskId, owner = "fleet-worker", session = "ses_worker" });
            var worktree = claimed.GetProperty("worktree").GetString()!;
            byte[] before = await File.ReadAllBytesAsync(FleetRoot.BoardPath(repo.Root));

            // Act
            JsonElement result = await Send(
                process,
                "spawn_target",
                new { root = repo.Root, id = taskId, role = "worker" });

            // Assert
            Assert.Equal(taskId, result.GetProperty("task").GetString());
            Assert.Equal("worker", result.GetProperty("role").GetString());
            Assert.Equal(
                GitRunner.Out(worktree, ["rev-parse", "--show-toplevel"])!.Trim(),
                result.GetProperty("directory").GetString());
            Assert.Equal($"fleet/{taskId}", result.GetProperty("branch").GetString());
            byte[] after = await File.ReadAllBytesAsync(FleetRoot.BoardPath(repo.Root));
            Assert.True(before.SequenceEqual(after), "spawn_target query must not mutate the board");
        }
        finally
        {
            await Stop(process, stderr);
        }
    }

    private static string BoardState(string root)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = FleetRoot.BoardPath(root),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                (SELECT COUNT(*) FROM tasks),
                (SELECT COALESCE(group_concat(task_id || '>' || depends_on, ','), '') FROM deps),
                (SELECT COUNT(*) FROM events),
                (SELECT value FROM meta WHERE key = 'next_task')
            """;
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
        {
            throw new InvalidOperationException("board state query returned no row");
        }

        return string.Join(
            "|",
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetInt64(2),
            reader.GetString(3));
    }

    // Test kind: true external-boundary integration test through the shipped
    // Engine process boundary; an unclaimed task has no linked checkout target.
    [Fact]
    public async Task EngineSpawnTargetRejectsUnclaimedTaskWithoutChangingBoard()
    {
        // Arrange
        using var repo = new TempRepo();
        (Process process, Task<string> stderr) = StartEngine(repo.Root);
        try
        {
            JsonElement added = await Send(
                process,
                "add",
                new
                {
                    root = repo.Root,
                    title = "unclaimed task",
                    acceptance = "spawn_target rejects",
                    ready = true,
                });
            string taskId = added.GetProperty("id").GetString()!;
            byte[] before = await File.ReadAllBytesAsync(FleetRoot.BoardPath(repo.Root));

            // Act
            JsonElement response = await SendRaw(
                process,
                "spawn_target",
                new { root = repo.Root, id = taskId, role = "worker" });

            // Assert
            Assert.True(response.TryGetProperty("error", out JsonElement error), response.GetRawText());
            Assert.Equal("target_status_rejected", error.GetProperty("code").GetString());
            byte[] after = await File.ReadAllBytesAsync(FleetRoot.BoardPath(repo.Root));
            Assert.True(before.SequenceEqual(after), "rejected spawn_target must not mutate the board");
        }
        finally
        {
            await Stop(process, stderr);
        }
    }

    private static string CorruptLifecyclePath(string root) =>
        Path.Combine(FleetRoot.LoopDir(root), "lifecycle.json");

    private static void WriteCorruptLifecycle(string root)
    {
        Directory.CreateDirectory(FleetRoot.LoopDir(root));
        File.WriteAllText(CorruptLifecyclePath(root), "not json");
    }

    private static (Process Process, Task<string> Stderr) StartEngine(string root)
    {
        var home = Path.Combine(root, "engine-home");
        var stateHome = Path.Combine(root, "engine-state");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(stateHome);
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        start.Environment["HOME"] = home;
        start.Environment["XDG_STATE_HOME"] = stateHome;
        start.ArgumentList.Add(EnginePath());
        Process process = Process.Start(start)
                      ?? throw new InvalidOperationException("could not start oc-fleet engine");
        return (process, process.StandardError.ReadToEndAsync());
    }

    private static async Task<JsonElement> Send(
        Process process,
        string method,
        object parameters)
    {
        JsonElement root = await SendRaw(process, method, parameters);
        if (root.TryGetProperty("error", out JsonElement error))
        {
            throw new InvalidOperationException(error.GetRawText());
        }

        return root.GetProperty("result").Clone();
    }

    private static async Task<JsonElement> SendRaw(
        Process process,
        string method,
        object parameters)
    {
        var request = new Dictionary<string, object?>
        {
            ["id"] = method,
            ["method"] = method,
            ["params"] = parameters,
        };

        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
        await process.StandardInput.FlushAsync();
        var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
        if (string.IsNullOrWhiteSpace(line))
        {
            throw new InvalidOperationException("engine returned no response");
        }

        using var document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }

    private static async Task Stop(Process process, Task<string> stderr)
    {
        try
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

            _ = await stderr;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Cleanup must not mask the test's rejection or board-state assertions.
        }
        finally
        {
            process.Dispose();
        }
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
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"engine is not built at {path}");
        }

        return path;
    }

    private sealed class TempRepo : IDisposable
    {
        public TempRepo()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-active-entry-engine-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(
                Root,
                TestClocks.Real(),
                new SystemGitProbe(),
                TestFiles.FileSystem,
                "main",
                4);
        }

        public string Root { get; }

        public static void CommitInWorktree(string worktree, string relativePath, string content)
        {
            var fullPath = Path.Combine(
                worktree,
                relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content);
            GitRunner.Ensure(worktree, "add", "--", relativePath);
            GitRunner.Ensure(worktree, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "runtime change");
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
            catch (UnauthorizedAccessException)
            {
                // Best effort cleanup.
            }
        }
    }
}
