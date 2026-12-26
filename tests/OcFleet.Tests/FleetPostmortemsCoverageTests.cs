using System.Text;
using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class FleetPostmortemsCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"fleet-postmortems-coverage-{Guid.NewGuid():N}");

    public FleetPostmortemsCoverageTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void AddNormalizesLinksAndSetsClosedAt()
    {
        var store = new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem);
        Postmortem open = store.Add(new PostmortemInput
        {
            Title = "  Lost updates  ",
            Summary = "  summary  ",
            Impact = "  impact  ",
            RootCause = "  cause  ",
            Detection = "  detection  ",
            Resolution = "  resolution  ",
            Prevention = "  prevention  ",
            Severity = " Critical ",
            Status = " OPEN ",
            SourceTask = " t-1 ",
            RuleIds = [" r-1 ", "R-1", "", " t-2 "],
            GateTaskIds = [" t-3 ", "T-3"],
        });

        Assert.Equal("PM-0001", open.Id);
        Assert.Equal("Lost updates", open.Title);
        Assert.Equal("summary", open.Summary);
        Assert.Equal("impact", open.Impact);
        Assert.Equal("cause", open.RootCause);
        Assert.Equal("detection", open.Detection);
        Assert.Equal("resolution", open.Resolution);
        Assert.Equal("prevention", open.Prevention);
        Assert.Equal("critical", open.Severity);
        Assert.Equal("open", open.Status);
        Assert.Equal("T-1", open.SourceTask);
        Assert.Equal(["R-1", "T-2"], open.RuleIds);
        Assert.Equal(["T-3"], open.GateTaskIds);
        Assert.Null(open.ClosedAt);

        Postmortem closed = store.Add(new PostmortemInput
        {
            Title = "Already closed",
            RootCause = "cause",
            Resolution = "resolution",
            Status = "closed",
            SourceTask = "  ",
        });
        Assert.Equal("closed", closed.Status);
        Assert.NotNull(closed.ClosedAt);
        Assert.Null(closed.SourceTask);
    }

    [Fact]
    public void AddRejectsInvalidInput()
    {
        var store = new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem);

        AssertValidation(() => store.Add(Input(title: " ")));
        AssertValidation(() => store.Add(Input(rootCause: " ")));
        AssertValidation(() => store.Add(Input(resolution: " ")));
        AssertValidation(() => store.Add(Input(severity: "minor")));
        AssertValidation(() => store.Add(Input(status: "archived")));
    }

    [Fact]
    public void LoadRepairsNextIdAndHandlesEmptyDocuments()
    {
        var path = FleetRoot.PostmortemsPath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var book = new PostmortemBook
        {
            Schema = 2,
            NextId = 0,
            Postmortems =
            [
                Item("PM-0004", "open"),
                Item("8", "open"),
                Item("not-an-id", "open"),
            ],
        };
        File.WriteAllText(path, JsonSerializer.Serialize(book, FleetJson.Options));

        Postmortem added = new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem).Add(Input(title: "Next"));
        Assert.Equal("PM-0009", added.Id);

        File.WriteAllText(path, "null");
        PostmortemBook empty = new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem).Load();
        Assert.Equal(1, empty.NextId);
        Assert.Empty(empty.Postmortems);

        File.WriteAllText(path, "{not-json");
        FleetException error = Assert.Throws<FleetException>(() => new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem).Load());
        Assert.Equal("invalid_postmortems", error.Code);

        File.Delete(path);
        Assert.Empty(new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem).Load().Postmortems);
    }

    [Fact]
    public void GetNormalizesIdsAndReportsMissingItems()
    {
        var store = new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem);
        Postmortem item = store.Add(Input());

        Assert.Equal(item.Id, store.Get(item.Id).Id);
        Assert.Equal(item.Id, store.Get("  1  ").Id);
        Assert.Equal(item.Id, store.Get(" pm-0001 ").Id);

        FleetException missing = Assert.Throws<FleetException>(() => store.Get("PM-0999"));
        Assert.Equal("not_found", missing.Code);
        FleetException named = Assert.Throws<FleetException>(() => store.Get("PM-X"));
        Assert.Equal("not_found", named.Code);
        FleetException text = Assert.Throws<FleetException>(() => store.Get("ABC"));
        Assert.Equal("not_found", text.Code);
    }

    [Fact]
    public void UpdatePatchesEveryFieldAndManagesClosedAt()
    {
        var store = new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem);
        Postmortem created = store.Add(Input());

        Postmortem updated = store.Update(
            "1",
            new PostmortemUpdate
            {
                Title = " Updated ",
                Summary = " summary ",
                Impact = " impact ",
                RootCause = " root cause ",
                Detection = " detection ",
                Resolution = " resolution ",
                Prevention = " prevention ",
                Severity = " Critical ",
                Status = " Closed ",
                SourceTask = " t-4 ",
                RuleIds = [" r-1 ", "R-1"],
                GateTaskIds = [" t-5 "],
            });

        Assert.Equal("Updated", updated.Title);
        Assert.Equal("summary", updated.Summary);
        Assert.Equal("impact", updated.Impact);
        Assert.Equal("root cause", updated.RootCause);
        Assert.Equal("detection", updated.Detection);
        Assert.Equal("resolution", updated.Resolution);
        Assert.Equal("prevention", updated.Prevention);
        Assert.Equal("critical", updated.Severity);
        Assert.Equal("closed", updated.Status);
        Assert.Equal("T-4", updated.SourceTask);
        Assert.Equal(["R-1"], updated.RuleIds);
        Assert.Equal(["T-5"], updated.GateTaskIds);
        Assert.NotNull(updated.ClosedAt);

        Postmortem closedAgain = store.Update(created.Id, new PostmortemUpdate { Status = "closed" });
        Assert.Equal(updated.ClosedAt, closedAgain.ClosedAt);

        Postmortem reopened = store.Update(
            created.Id,
            new PostmortemUpdate
            {
                Status = "open",
                Summary = " ",
                Impact = " ",
                Detection = " ",
                Prevention = " ",
                SourceTask = " ",
                RuleIds = [],
                GateTaskIds = [],
            });
        Assert.Equal("open", reopened.Status);
        Assert.Null(reopened.ClosedAt);
        Assert.Equal(string.Empty, reopened.Summary);
        Assert.Equal(string.Empty, reopened.Impact);
        Assert.Equal(string.Empty, reopened.Detection);
        Assert.Equal(string.Empty, reopened.Prevention);
        Assert.Null(reopened.SourceTask);
        Assert.Empty(reopened.RuleIds);
        Assert.Empty(reopened.GateTaskIds);

        Postmortem unchanged = store.Update(created.Id, new PostmortemUpdate());
        Assert.Equal(reopened.Title, unchanged.Title);
        Assert.Equal(reopened.RootCause, unchanged.RootCause);
        Assert.Equal(reopened.Resolution, unchanged.Resolution);
    }

    [Fact]
    public void UpdateRejectsInvalidFieldsAndMissingItems()
    {
        var store = new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem);
        Postmortem item = store.Add(Input());

        AssertValidation(() => store.Update(item.Id, new PostmortemUpdate { Title = " " }));
        AssertValidation(() => store.Update(item.Id, new PostmortemUpdate { RootCause = " " }));
        AssertValidation(() => store.Update(item.Id, new PostmortemUpdate { Resolution = " " }));
        AssertValidation(() => store.Update(item.Id, new PostmortemUpdate { Severity = "minor" }));
        AssertValidation(() => store.Update(item.Id, new PostmortemUpdate { Status = "archived" }));

        FleetException missing = Assert.Throws<FleetException>(() => store.Update("PM-0999", new PostmortemUpdate()));
        Assert.Equal("not_found", missing.Code);
    }

    [Fact]
    public void ListFiltersClosedItemsAndOrdersNewestFirst()
    {
        var book = new PostmortemBook
        {
            Postmortems =
            [
                Item("PM-0001", "open", createdAt: "2026-01-01T00:00:00Z"),
                Item("PM-0002", "open", createdAt: "2026-02-01T00:00:00Z"),
                Item("PM-0003", "closed", createdAt: "2026-03-01T00:00:00Z"),
            ],
        };
        WriteBook(book);

        var store = new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem);
        Assert.Equal(["PM-0002", "PM-0001", "PM-0003"], store.List().Select(item => item.Id));
        Assert.Equal(["PM-0002", "PM-0001"], store.List(includeClosed: false).Select(item => item.Id));
    }

    [Fact]
    public void RenderMarkdownCoversSectionsAndEmptyDocument()
    {
        var store = new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem);
        Assert.Contains(
            "_No post-mortems recorded._",
            store.RenderMarkdown([]),
            StringComparison.Ordinal);

        Postmortem detailed = store.Add(new PostmortemInput
        {
            Title = "Detailed",
            Summary = "summary",
            Impact = "impact",
            RootCause = "cause",
            Detection = "detection",
            Resolution = "resolution",
            Prevention = "prevention",
            SourceTask = "t-1",
            RuleIds = ["r-1"],
            GateTaskIds = ["t-2"],
        });
        Postmortem sparse = store.Add(Input(title: "Sparse"));
        _ = store.Update(sparse.Id, new PostmortemUpdate { Status = "closed" });

        var markdown = store.RenderMarkdown();
        Assert.Contains("## Open (1)", markdown, StringComparison.Ordinal);
        Assert.Contains("## Closed (1)", markdown, StringComparison.Ordinal);
        Assert.Contains($"### {detailed.Id} · Detailed", markdown, StringComparison.Ordinal);
        Assert.Contains("- Source task: T-1", markdown, StringComparison.Ordinal);
        Assert.Contains("- Source task: —", markdown, StringComparison.Ordinal);
        Assert.Contains("- Rules: R-1", markdown, StringComparison.Ordinal);
        Assert.Contains("- Rules: —", markdown, StringComparison.Ordinal);
        Assert.Contains("- Gate tasks: T-2", markdown, StringComparison.Ordinal);
        Assert.Contains("**Summary**", markdown, StringComparison.Ordinal);
        Assert.Contains("**Impact**", markdown, StringComparison.Ordinal);
        Assert.Contains("**Root cause**", markdown, StringComparison.Ordinal);
        Assert.Contains("**Detection**", markdown, StringComparison.Ordinal);
        Assert.Contains("**Resolution**", markdown, StringComparison.Ordinal);
        Assert.Contains("**Prevention**", markdown, StringComparison.Ordinal);

        var explicitMarkdown = store.RenderMarkdown([detailed]);
        Assert.DoesNotContain("Sparse", explicitMarkdown, StringComparison.Ordinal);
    }

    [Fact]
    public void ConcurrentSaveFailsWithIOExceptionInsteadOfCorruptingPostmortems()
    {
        var store = new FleetPostmortems(_root, TestClocks.Real(), TestFiles.FileSystem);
        var lockPath = Path.Combine(_root, FleetRoot.FleetDir, "postmortems.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);

        using (var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => store.Add(Input(title: "Blocked")));
        }

        Assert.False(File.Exists(FleetRoot.PostmortemsPath(_root)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static PostmortemInput Input(
        string title = "Bug",
        string rootCause = "cause",
        string resolution = "resolution",
        string severity = "major",
        string status = "open") => new()
        {
            Title = title,
            RootCause = rootCause,
            Resolution = resolution,
            Severity = severity,
            Status = status,
        };

    private static Postmortem Item(string id, string status, string createdAt = "2026-01-01T00:00:00Z") => new()
    {
        Id = id,
        Title = id,
        RootCause = "cause",
        Resolution = "resolution",
        Status = status,
        CreatedAt = createdAt,
        UpdatedAt = createdAt,
    };

    private void WriteBook(PostmortemBook book)
    {
        var path = FleetRoot.PostmortemsPath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(book, FleetJson.Options), Encoding.UTF8);
    }

    private static void AssertValidation(Action action)
    {
        FleetException error = Assert.Throws<FleetException>(action);
        Assert.Equal("validation", error.Code);
    }
}
