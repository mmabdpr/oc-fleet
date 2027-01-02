using System.Diagnostics;

namespace BoardPrototype.Tests;

/// <summary>
/// Active-entry proofs against an isolated copy of the built native app host.
/// The reserved proof mode exits before resolving a board root or constructing
/// the UI launcher, so these checks are safe to run on the host.
/// </summary>
public sealed partial class AvaloniaBoardViewAdapterRenderTests
{
    private const string ProofMarker = "BOARD_APP_ACTIVE_ENTRY_PROOF_OK";

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task BuiltEntryProofModePrintsTheMarkerFromAnUnrelatedDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var cwd = new TestBoardRoot();
        using var isolated = IsolatedApp.Copy();
        isolated.WriteBundledRoot(Path.Combine(cwd.Root, "unreadable-board-root"));
        string[] arguments = ["--board-app-proof", "pre-ui"];

        // Act
        EntryResult result = await RunEntryAsync(isolated.Executable, cwd.Root, arguments);

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.Contains(ProofMarker, result.Output, StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.Error);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task BuiltEntryRejectsMalformedProofArgumentsBeforeLaunching()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var cwd = new TestBoardRoot();
        cwd.SeedWithFixture();
        using var isolated = IsolatedApp.Copy();
        string[] arguments = ["--board-app-proof", "not-a-mode"];

        // Act
        EntryResult result = await RunEntryAsync(isolated.Executable, cwd.Root, arguments);

        // Assert
        Assert.Equal(2, result.ExitCode);
        Assert.Equal(string.Empty, result.Output);
        Assert.Contains("invalid board app proof", result.Error, StringComparison.Ordinal);
    }

    private sealed record EntryResult(int ExitCode, string Output, string Error);

    private sealed class IsolatedApp : IDisposable
    {
        private IsolatedApp(string root, string executable)
        {
            Root = root;
            Executable = executable;
        }

        public string Root { get; }

        public string Executable { get; }

        public static IsolatedApp Copy()
        {
            var source = Path.GetDirectoryName(EntryPath())!;
            var root = Path.Combine(
                Path.GetTempPath(),
                "board-app-active-entry-" + Guid.NewGuid().ToString("N"));
            var contents = Path.Combine(root, "Contents");
            var macos = Path.Combine(contents, "MacOS");
            Directory.CreateDirectory(macos);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                var destination = Path.Combine(macos, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }

            var executable = Path.Combine(macos, "BoardPrototype");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    executable,
                    UnixFileMode.UserRead
                    | UnixFileMode.UserWrite
                    | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead
                    | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead
                    | UnixFileMode.OtherExecute);
            }

            return new IsolatedApp(root, executable);
        }

        public void WriteBundledRoot(string root)
        {
            var resources = Path.Combine(Root, "Contents", "Resources");
            Directory.CreateDirectory(resources);
            File.WriteAllText(Path.Combine(resources, "board-root"), root + Environment.NewLine);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temporary directory is harmless.
            }
            catch (UnauthorizedAccessException)
            {
                // A leftover temporary directory is harmless.
            }
        }

        private static string EntryPath()
        {
            var output = new DirectoryInfo(
                AppContext.BaseDirectory.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar));
            var targetFramework = output.Name;
            var configuration = output.Parent?.Name
                ?? throw new InvalidOperationException(
                    $"Could not determine the test build configuration above {AppContext.BaseDirectory}.");
            for (var directory = output;
                 directory is not null;
                 directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "apps", "board-prototype", "BoardPrototype.slnx")))
                {
                    var executable = Path.Combine(
                        directory.FullName,
                        "apps",
                        "board-prototype",
                        "BoardPrototype.Avalonia",
                        "bin",
                        configuration,
                        targetFramework,
                        OperatingSystem.IsWindows() ? "BoardPrototype.exe" : "BoardPrototype");
                    if (!File.Exists(executable))
                    {
                        throw new FileNotFoundException(
                            $"The board app host for {configuration}/{targetFramework} was not built at {executable}.",
                            executable);
                    }

                    return executable;
                }
            }

            throw new InvalidOperationException($"Could not find the repository root above {AppContext.BaseDirectory}.");
        }
    }

    private static async Task<EntryResult> RunEntryAsync(
        string executable,
        string workingDirectory,
        string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)
            ?? throw new InvalidOperationException("failed to start the isolated board app");
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(timeout.Token);
        return new EntryResult(process.ExitCode, await output, await error);
    }
}
