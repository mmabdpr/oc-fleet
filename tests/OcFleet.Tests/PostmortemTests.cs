using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class PostmortemTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-postmortems-{Guid.NewGuid():N}");

    public PostmortemTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void AddUpdateCloseAndPersist()
    {
        var store = new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem);
        Postmortem created = store.Add(new PostmortemInput
        {
            Title = "Unbounded output buffer",
            Summary = "A large build output exhausted memory.",
            Impact = "The worker process was killed.",
            RootCause = "ProcessRunner retained all output instead of capping it.",
            Detection = "Memory monitor alert during a large build.",
            Resolution = "Cap output and stream through pooled buffers.",
            Prevention = "Keep allocations bounded and add a size-limit test.",
            Severity = "critical",
            SourceTask = "T-0001",
            RuleIds = ["R-0001"],
            GateTaskIds = ["T-0002"],
        });

        Assert.Equal("PM-0001", created.Id);
        Assert.Equal("open", created.Status);
        Assert.True(File.Exists(FleetRoot.PostmortemsPath(_root)));

        Postmortem closed = store.Update(created.Id, new PostmortemUpdate
        {
            Status = "closed",
            Prevention = "Bounded output and a regression test are in place.",
        });

        Assert.Equal("closed", closed.Status);
        Assert.NotNull(closed.ClosedAt);

        Postmortem reloaded = new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem).Get(created.Id);
        Assert.Equal("closed", reloaded.Status);
        Assert.Equal(["R-0001"], reloaded.RuleIds);
        Assert.Equal(["T-0002"], reloaded.GateTaskIds);

        var markdown = File.ReadAllText(FleetRoot.PostmortemsMarkdownPath(_root));
        Assert.Contains("PM-0001", markdown, StringComparison.Ordinal);
        Assert.Contains("Unbounded output buffer", markdown, StringComparison.Ordinal);
        Assert.Contains("T-0002", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingPostmortemIsNotFound()
    {
        var store = new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem);
        FleetException error = Assert.Throws<FleetException>(() => store.Get("PM-9999"));
        Assert.Equal("not_found", error.Code);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
