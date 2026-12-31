using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace OcFleet.VmRunner;

internal sealed partial class BoardLaunchCheck(
    string repoRoot,
    BoardCommandRunner commands,
    BoardAppLauncher launcher,
    IHostGuard guard,
    TextWriter output,
    bool? isMacOS = null)
{
    private const string AppDirectoryName = "BoardPrototype.Avalonia";
    private const string FixtureExecutableName = "BoardFixture.dll";
    private const string NativeExecutableName = "BoardPrototype";

    private bool IsMacOS => isMacOS ?? OperatingSystem.IsMacOS();

    public int Run(string? evidenceDirectory)
    {
        GuardResult guardResult = guard.Verify("launch-check");
        if (guardResult.ExitCode != 0)
        {
            throw new BoardException(
                (guardResult.StandardError ?? "board launch check is not isolated").Trim());
        }

        var appDirectory = Path.Combine(repoRoot, "apps", "board-prototype");
        var solution = Path.Combine(appDirectory, "BoardPrototype.slnx");
        var tempRoot = Path.Combine(Path.GetTempPath(), $"board-prototype-launch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            commands.Run(
                ["dotnet", "build", solution, "-c", "Release", "--nologo"],
                repoRoot,
                label: "build board app");
            var app = Path.Combine(
                appDirectory,
                AppDirectoryName,
                "bin",
                "Release",
                "net11.0",
                NativeExecutableName);
            if (!File.Exists(app))
            {
                throw new BoardException($"native host executable was not produced at {app}");
            }

            var fixture = Path.Combine(
                appDirectory,
                "BoardPrototype.Fixture",
                "bin",
                "Release",
                "net11.0",
                FixtureExecutableName);
            var root = Path.Combine(tempRoot, "oc-fleet-demo");
            SeedBoard(fixture, root);

            var runDirectory = Path.Combine(tempRoot, "run");
            Directory.CreateDirectory(runDirectory);
            var defaultReady = Path.Combine(runDirectory, "ready.json");
            var defaultScreenshot = Path.Combine(runDirectory, "board.png");
            LaunchAndValidate(
                defaultReady,
                defaultScreenshot,
                [app, "--root", root, "--ready-file", defaultReady, "--screenshot", defaultScreenshot, "--exit-after-ms", "900"],
                ReadyExpectation.DefaultPayload,
                detail: false);

            var detailReady = Path.Combine(runDirectory, "ready-detail.json");
            var detailScreenshot = Path.Combine(runDirectory, "board-detail.png");
            LaunchAndValidate(
                detailReady,
                detailScreenshot,
                [
                    app,
                    "--root",
                    root,
                    "--ready-file",
                    detailReady,
                    "--screenshot",
                    detailScreenshot,
                    "--exit-after-ms",
                    "900",
                    "--filter",
                    "example-task-05",
                    "--detail",
                    "example-task-05",
                    "--sort",
                    "title",
                    "--sort-direction",
                    "asc",
                ],
                ReadyExpectation.DetailPayload,
                detail: true);

            var topologicalReady = Path.Combine(runDirectory, "ready-topological.json");
            var topologicalScreenshot = Path.Combine(runDirectory, "board-topological.png");
            LaunchAndValidate(
                topologicalReady,
                topologicalScreenshot,
                [
                    app,
                    "--root",
                    root,
                    "--ready-file",
                    topologicalReady,
                    "--screenshot",
                    topologicalScreenshot,
                    "--exit-after-ms",
                    "900",
                    "--sort",
                    "topological",
                ],
                ReadyExpectation.DefaultPayload,
                detail: false);

            var cycleRoot = Path.Combine(tempRoot, "oc-fleet-cycle");
            SeedBoard(fixture, cycleRoot);
            AddCycle(Path.Combine(cycleRoot, ".fleet", "board.sqlite3"));
            var cycleReady = Path.Combine(runDirectory, "ready-cycle.json");
            var cycleScreenshot = Path.Combine(runDirectory, "board-cycle.png");
            LaunchAndValidate(
                cycleReady,
                cycleScreenshot,
                [
                    app,
                    "--root",
                    cycleRoot,
                    "--ready-file",
                    cycleReady,
                    "--screenshot",
                    cycleScreenshot,
                    "--exit-after-ms",
                    "900",
                    "--sort",
                    "topological",
                ],
                ReadyExpectation.DefaultPayloadForRoot(cycleRoot),
                detail: false);

            var defaultBytes = File.ReadAllBytes(defaultScreenshot);
            var detailBytes = File.ReadAllBytes(detailScreenshot);
            var topologicalBytes = File.ReadAllBytes(topologicalScreenshot);
            var cycleBytes = File.ReadAllBytes(cycleScreenshot);
            RequireDifferent(defaultBytes, detailBytes, "default", "detail");
            RequireDifferent(topologicalBytes, defaultBytes, "topological", "default");
            RequireDifferent(cycleBytes, topologicalBytes, "cycle warning", "topological");

            RefreshSmoke(fixture, app, tempRoot);
            RunStatusItemContract(appDirectory, evidenceDirectory);

            if (evidenceDirectory is not null)
            {
                WriteEvidence(evidenceDirectory, defaultBytes, detailBytes, topologicalBytes, cycleBytes);
            }

            output.WriteLine("board launch check evidence verified");
            return 0;
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private void SeedBoard(string fixture, string root)
    {
        Directory.CreateDirectory(root);
        commands.Run(
            ["dotnet", fixture, "--root", root],
            repoRoot,
            label: "seed fixture board");
    }

    private void LaunchAndValidate(
        string readyFile,
        string screenshot,
        IReadOnlyList<string> arguments,
        ReadyExpectation expectation,
        bool detail)
    {
        using IProcessHandle handle = launcher.Start(arguments[0], arguments.Skip(1).ToArray(), repoRoot);
        _ = launcher.WaitForReady(handle, readyFile, expectation);
        BoardAppLauncher.WaitForExit(handle, 20_000, "native host");
        var screenshotBytes = File.ReadAllBytes(screenshot);
        PngValidator.Validate(screenshotBytes, detail, Path.GetFileName(screenshot));
    }

    private void RefreshSmoke(string fixture, string app, string tempRoot)
    {
        var root = Path.Combine(tempRoot, "refresh-root");
        SeedBoard(fixture, root);
        var board = ReadyExpectation.BoardNameForRoot(root);
        var initialExpectation = ReadyExpectation.DefaultPayloadForRoot(root);
        var readyFile = Path.Combine(tempRoot, "refresh-ready.json");
        using IProcessHandle handle = launcher.Start(
            app,
            [
                "--root",
                root,
                "--ready-file",
                readyFile,
                "--exit-after-ms",
                "6000",
                "--refresh-ms",
                "150",
            ],
            repoRoot);
        ReadyState initial = launcher.WaitForReady(handle, readyFile, initialExpectation);
        var initialBytes = File.ReadAllBytes(readyFile);
        launcher.Sleep(800);
        if (!initialBytes.AsSpan().SequenceEqual(File.ReadAllBytes(readyFile)))
        {
            throw new BoardException("ready signal changed on an unchanged board");
        }

        var database = Path.Combine(root, ".fleet", "board.sqlite3");
        RemoveDemoTask(database);
        _ = launcher.WaitForReady(handle, readyFile, ReadyExpectation.Refreshed(board, 9), initial.ReadyAt);
        File.Delete(database);
        _ = launcher.WaitForReady(handle, readyFile, ReadyExpectation.MissingBoard(board, 9), initial.ReadyAt);
        if (File.Exists(database))
        {
            throw new BoardException("the read-only board app recreated the missing database");
        }

        BoardAppLauncher.WaitForExit(handle, 20_000, "refresh smoke");
    }

    private void RunStatusItemContract(string appDirectory, string? evidenceDirectory)
    {
        string testProject = Path.Combine(
            appDirectory,
            "BoardPrototype.Tests",
            "BoardPrototype.Tests.csproj");
        string filter =
            "FullyQualifiedName~RealAppKitContract|FullyQualifiedName~ShippedBoardAppLaunches";
        (string commit, string tree) = ReadRevision();
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["OC_FLEET_UI_ISOLATION"] = "vm",
            ["OC_FLEET_CAPTURE_COMMIT"] = commit,
            ["OC_FLEET_CAPTURE_TREE"] = tree,
        };
        if (evidenceDirectory is not null)
        {
            string captureDirectory = Path.GetFullPath(evidenceDirectory, repoRoot);
            environment["OC_FLEET_CAPTURE_DIR"] = captureDirectory;
            filter += "|FullyQualifiedName~RealAppKitCaptureHarnessWritesMenuBarScreenshots";
        }

        ProcessResult result = commands.Run(
            [
                "dotnet",
                "test",
                testProject,
                "-c",
                "Release",
                "--no-build",
                "--filter",
                filter,
            ],
            repoRoot,
            environment: environment,
            label: "run macOS status item contract");
        (int passed, int skipped) = ParseContractCounts(result.StdOut + result.StdErr);
        output.WriteLine($"macOS status item contract: passed={passed} skipped={skipped}");
        if (passed == 0)
        {
            throw new BoardException("the macOS status item contract did not pass any tests");
        }

        if (IsMacOS && skipped > 0)
        {
            throw new BoardException(
                $"the macOS status item contract skipped {skipped} tests on macOS");
        }
    }

    private (string Commit, string Tree) ReadRevision()
    {
        if (!Path.Exists(Path.Combine(repoRoot, ".git")))
        {
            return ("unknown", "unknown");
        }

        ProcessResult commit = commands.Run(
            ["git", "-C", repoRoot, "rev-parse", "HEAD"],
            repoRoot,
            label: "read candidate commit");
        ProcessResult tree = commands.Run(
            ["git", "-C", repoRoot, "rev-parse", "HEAD^{tree}"],
            repoRoot,
            label: "read candidate tree");
        return (commit.StdOut.Trim(), tree.StdOut.Trim());
    }

    private static (int Passed, int Skipped) ParseContractCounts(string output)
    {
        Match match = ContractCounts().Match(output);
        if (!match.Success)
        {
            throw new BoardException("the macOS status item contract summary is missing pass/skip counts");
        }

        return (
            int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    [GeneratedRegex(@"Passed:\s*(\d+),\s*Skipped:\s*(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex ContractCounts();

    private static void RemoveDemoTask(string databasePath)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath}");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "DELETE FROM tasks WHERE id = $id";
        command.Parameters.AddWithValue("$id", "example-task-08");
        var deleted = command.ExecuteNonQuery();
        if (deleted != 1)
        {
            throw new BoardException($"expected to remove one demo task, removed {deleted}");
        }
    }

    private static void AddCycle(string databasePath)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath}");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO deps (task_id, depends_on) VALUES ('example-task-01', 'example-task-02')";
        var inserted = command.ExecuteNonQuery();
        if (inserted != 1)
        {
            throw new BoardException($"expected to add one cycle dependency, added {inserted}");
        }
    }

    private static void RequireDifferent(byte[] first, byte[] second, string firstLabel, string secondLabel)
    {
        if (first.AsSpan().SequenceEqual(second))
        {
            throw new BoardException($"{firstLabel} and {secondLabel} screenshots are identical");
        }
    }

    private static void WriteEvidence(
        string directory,
        byte[] defaultScreenshot,
        byte[] detailScreenshot,
        byte[] topologicalScreenshot,
        byte[] cycleScreenshot)
    {
        Directory.CreateDirectory(directory);
        WriteIfChanged(Path.Combine(directory, "board-prototype.png"), defaultScreenshot);
        WriteIfChanged(Path.Combine(directory, "board-prototype-detail.png"), detailScreenshot);
        WriteIfChanged(Path.Combine(directory, "board-prototype-topological.png"), topologicalScreenshot);
        WriteIfChanged(Path.Combine(directory, "board-prototype-cycle-warning.png"), cycleScreenshot);
        WriteIfChanged(Path.Combine(directory, "ready.json"), ReadyPayload.NormalizedEvidence());
    }

    private static void WriteIfChanged(string path, byte[] content)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
        {
            return;
        }

        File.WriteAllBytes(path, content);
    }
}
