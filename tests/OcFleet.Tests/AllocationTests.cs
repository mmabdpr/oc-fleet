using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class AllocationTests
{
    [Fact]
    public void PathListingCountsAllFilesButSamplesOnlyWhatIsNeeded()
    {
        using var repo = new TempRepo();
        File.WriteAllText(Path.Combine(repo.Root, "a file.cs"), "a\n");
        File.WriteAllText(Path.Combine(repo.Root, "unicode-λ.cs"), "b\n");
        GitRunner.Ensure(repo.Root, "add", ".");
        GitRunner.Ensure(repo.Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "files");

        PathListing listing = GitRunner.ListPaths(repo.Root, 1);

        Assert.Equal(3, listing.Count);
        Assert.Single(listing.Sample);
        Assert.False(listing.Sample[0].Contains('\0', StringComparison.Ordinal));
    }

    [Fact]
    public void ProcessOutputIsBounded()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = new TempRepo();
        ProcessResult result = ProcessRunner.Run(
            "/bin/sh",
            ["-c", "yes x | head -c 3000000"],
            repo.Root,
            timeoutMilliseconds: 30_000,
            maxOutputChars: 4_096);

        Assert.True(result.StdOut.Length < 4_200);
        Assert.Contains("output truncated", result.StdOut, StringComparison.Ordinal);
    }

    [Fact]
    public void TouchGlobsRemainConservativeWithoutRegexAllocations()
    {
        Assert.True(FleetValues.TouchesOverlap(["src/**"], ["src/a/b.cs"]));
        Assert.True(FleetValues.TouchesOverlap(["src/*/a.cs"], ["src/x/a.cs"]));
        Assert.True(FleetValues.TouchesOverlap(["src"], ["src/a.cs"]));
        Assert.False(FleetValues.TouchesOverlap(["src/a.cs"], ["test/a.cs"]));
    }

    private sealed class TempRepo : IDisposable
    {
        public TempRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-alloc-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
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
