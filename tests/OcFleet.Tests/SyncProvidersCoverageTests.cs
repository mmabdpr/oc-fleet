using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Unit, collaboration, and thin boundary tests for the GitHub/GitLab board
/// providers. CLI, git, and clock access are narrow ports faked here, so no
/// real gh/glab process or network is involved. The concrete system adapters
/// are exercised once at their real boundary.
/// </summary>
public sealed class SyncProvidersCoverageTests
{
    private const string Root = "/work/repo";
    private const string Now = "2026-01-02T03:04:05Z";

    // ------------------------------------------------------------ selection

    [Fact]
    public void CreateSelectsProviderCaseInsensitivelyAndRejectsUnknown()
    {
        Assert.IsType<GithubKanbanProvider>(KanbanProviders.Create(Root, "  GitHub ", new SystemGitProbe(), new FakeProcess(), TestClocks.Real()));
        Assert.IsType<GitlabKanbanProvider>(KanbanProviders.Create(Root, "GITLAB", new SystemGitProbe(), new FakeProcess(), TestClocks.Real()));

        FleetException exception = Assert.Throws<FleetException>(() => KanbanProviders.Create(Root, "jira", new SystemGitProbe(), new FakeProcess(), TestClocks.Real()));
        Assert.Equal("sync_unsupported", exception.Code);
        Assert.Contains("jira", exception.Message, StringComparison.Ordinal);
    }

    // --------------------------------------------------------------- sync CLI

    [Fact]
    public void RequireResolvesOrThrows()
    {
        var process = new FakeProcess();
        var cli = new SyncCli(process);

        Assert.Equal("/fake/gh", cli.Require("gh"));

        process.Missing.Add("glab");
        FleetException exception = Assert.Throws<FleetException>(() => cli.Require("glab"));
        Assert.Equal("sync_cli_missing", exception.Code);
        Assert.Contains("glab CLI was not found", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RunForwardsArgumentsAndRejectsTimeouts()
    {
        var process = new FakeProcess();
        var cli = new SyncCli(process);

        process.Respond(new ProcessResult(0, "[]", string.Empty, TimedOut: true));
        FleetException timeout = Assert.Throws<FleetException>(() => cli.Run(Root, "gh", ["issue", "list"]));
        Assert.Equal("sync_cli_failed", timeout.Code);
        Assert.Contains("timed out", timeout.Message, StringComparison.Ordinal);

        process.Respond(0, "[]");
        ProcessResult result = cli.Run(Root, "gh", ["issue", "list"]);
        Assert.Equal("[]", result.StdOut);
        Assert.Equal("/fake/gh", process.Calls[^1].Executable);
        Assert.Equal(["issue", "list"], process.Calls[^1].Arguments);
        Assert.Equal(Root, process.Calls[^1].WorkingDirectory);
    }

    [Fact]
    public void SystemProcessRunnerDelegatesAtTheRealBoundary()
    {
        // Contract test: this is the one place the real process adapter is
        // exercised; it documents why spawning git is a true boundary.
        var processes = new SystemProcessRunner();
        Assert.Null(processes.Which("oc-fleet-missing-tool"));

        var git = processes.Which("git");
        Assert.False(string.IsNullOrWhiteSpace(git));
        ProcessResult version = processes.Run(git!, ["--version"], Environment.CurrentDirectory);
        Assert.Equal(0, version.ExitCode);
        Assert.Contains("git version", version.StdOut, StringComparison.Ordinal);

        Assert.True(new SystemClock().UtcNow > DateTimeOffset.UnixEpoch);
        Assert.Equal(git, new SyncCli(processes).Require("git"));
    }

    [Fact]
    public void DescribePrefersErrorOutputAndTruncates()
    {
        Assert.Equal("stdout", SyncCli.Describe(new ProcessResult(0, "stdout", string.Empty)));
        Assert.Equal("stderr", SyncCli.Describe(new ProcessResult(0, "stdout", " stderr ")));
        Assert.Equal("no output", SyncCli.Describe(new ProcessResult(0, " ", " ")));

        var described = SyncCli.Describe(new ProcessResult(0, new string('x', 700), string.Empty));
        Assert.Equal(601, described.Length);
        Assert.EndsWith("…", described, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactMasksTokenShapes()
    {
        Assert.Equal("[redacted]", SyncCli.Redact("ghp_12345678901234567890"));
        Assert.Equal("[redacted]", SyncCli.Redact("glpat-12345678901234567890"));
        Assert.Equal("[redacted]", SyncCli.Redact("Bearer abcdefghijkl"));
        Assert.Equal("plain text", SyncCli.Redact("plain text"));
    }

    [Fact]
    public void StatusAndAuthClassificationCoversEverySignal()
    {
        Assert.Equal(401, SyncCli.StatusOf("request failed 401"));
        Assert.Equal(403, SyncCli.StatusOf("403"));
        Assert.Equal(404, SyncCli.StatusOf("404"));
        Assert.Equal(0, SyncCli.StatusOf("no code"));

        Assert.True(SyncCli.LooksLikeAuth("401"));
        Assert.True(SyncCli.LooksLikeAuth("Authentication required"));
        Assert.True(SyncCli.LooksLikeAuth("UNAUTHORIZED"));
        Assert.True(SyncCli.LooksLikeAuth("not logged in"));
        Assert.True(SyncCli.LooksLikeAuth("login required"));
        Assert.True(SyncCli.LooksLikeAuth("Bad credentials"));
        Assert.False(SyncCli.LooksLikeAuth("all good"));
    }

    [Fact]
    public void FailureClassifiesAuthErrors()
    {
        FleetException auth = SyncCli.Failure("gh issue list", new ProcessResult(1, string.Empty, "bad credentials"));
        Assert.Equal("sync_auth", auth.Code);
        Assert.Contains("gh issue list failed", auth.Message, StringComparison.Ordinal);

        FleetException other = SyncCli.Failure("gh issue list", new ProcessResult(1, "stdout", "boom"));
        Assert.Equal("sync_cli_failed", other.Code);
        Assert.Contains("boom", other.Message, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------- sync JSON

    [Fact]
    public void ParseRejectsInvalidJson()
    {
        using (JsonDocument document = SyncJson.Parse("""{"a":1}""", "op"))
        {
            Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
        }

        FleetException exception = Assert.Throws<FleetException>(() => SyncJson.Parse("{", "gh issue list"));
        Assert.Equal("sync_cli_failed", exception.Code);
        Assert.Contains("returned invalid JSON", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void StringReadsJsonScalarsCaseInsensitively()
    {
        using var document = JsonDocument.Parse(
            """{"Name":"x","number":42,"truth":true,"lie":false,"nil":null,"list":[1],"obj":{},"other":"y"}""");
        JsonElement root = document.RootElement;

        Assert.Equal("x", SyncJson.String(root, "name"));
        Assert.Equal("42", SyncJson.String(root, "NUMBER"));
        Assert.Equal("true", SyncJson.String(root, "truth"));
        Assert.Equal("false", SyncJson.String(root, "lie"));
        Assert.Null(SyncJson.String(root, "nil"));
        Assert.Null(SyncJson.String(root, "list"));
        Assert.Null(SyncJson.String(root, "obj"));
        Assert.Null(SyncJson.String(root, "missing"));

        using var array = JsonDocument.Parse("[1]");
        Assert.Null(SyncJson.String(array.RootElement, "name"));
    }

    [Fact]
    public void IntParsesNumbersAndRejectsGarbage()
    {
        using var document = JsonDocument.Parse("""{"number":7,"text":"8","bad":"x"}""");
        JsonElement root = document.RootElement;

        Assert.Equal(7, SyncJson.Int(root, "number"));
        Assert.Equal(8, SyncJson.Int(root, "text"));
        Assert.Null(SyncJson.Int(root, "bad"));
        Assert.Null(SyncJson.Int(root, "missing"));
    }

    [Fact]
    public void LabelsReadsStringsAndNamedObjects()
    {
        using var document = JsonDocument.Parse(
            """{"labels":[" one ","",null,{"name":"two"},{"other":"x"}]}""");
        Assert.Equal(["one", "two"], SyncJson.Labels(document.RootElement));

        using var absent = JsonDocument.Parse("{}");
        Assert.Empty(SyncJson.Labels(absent.RootElement));

        using var wrongKind = JsonDocument.Parse("""{"labels":{}}""");
        Assert.Empty(SyncJson.Labels(wrongKind.RootElement));

        using var array = JsonDocument.Parse("[]");
        Assert.Empty(SyncJson.Labels(array.RootElement));
    }

    [Fact]
    public void IsClosedReadsStateAndBoolean()
    {
        using var closedState = JsonDocument.Parse("""{"state":"CLOSED"}""");
        Assert.True(SyncJson.IsClosed(closedState.RootElement));

        using var openState = JsonDocument.Parse("""{"state":"open"}""");
        Assert.False(SyncJson.IsClosed(openState.RootElement));

        using var closedFlag = JsonDocument.Parse("""{"state":"open","closed":true}""");
        Assert.True(SyncJson.IsClosed(closedFlag.RootElement));

        using var openFlag = JsonDocument.Parse("""{"state":"open","closed":false}""");
        Assert.False(SyncJson.IsClosed(openFlag.RootElement));

        using var array = JsonDocument.Parse("[]");
        Assert.False(SyncJson.IsClosed(array.RootElement));
    }

    [Fact]
    public void FirstNonEmptyReturnsTrimmedFirstValue()
    {
        Assert.Equal("x", SyncJson.FirstNonEmpty(null, " x "));
        Assert.Equal("a", SyncJson.FirstNonEmpty(" a ", "b"));
        Assert.Null(SyncJson.FirstNonEmpty(string.Empty, "  "));
    }

    // -------------------------------------------------------- github discover

    [Fact]
    public void GithubDiscoverConfiguredNumberUsesProjectView()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(
            0,
            """{"title":"Fleet","url":"https://example.test/board","number":9}""");

        RemoteBoard board = harness.Provider.Discover(Config(number: 7));

        Assert.True(board.Exists);
        Assert.Equal("github", board.Provider);
        Assert.Equal("Fleet", board.Name);
        Assert.Equal("https://example.test/board", board.Url);
        Assert.Equal("acme", board.Owner);
        Assert.Equal("acme/repo", board.Repo);
        Assert.Equal(9, board.Number);
        Assert.False(board.UsedIssuesFallback);
        Assert.Equal("project view 7 --owner acme --format json", harness.Process.Calls[0].Line);
    }

    [Fact]
    public void GithubDiscoverMissingProjectReturnsBoardError()
    {
        var nonAuth = new GithubHarness();
        nonAuth.Process.Respond(1, string.Empty, "boom");
        RemoteBoard missing = nonAuth.Provider.Discover(Config(number: 7));
        Assert.False(missing.Exists);
        Assert.Equal(7, missing.Number);
        Assert.Equal("boom", missing.Error);

        var auth = new GithubHarness();
        auth.Process.Respond(1, string.Empty, "401 Unauthorized");
        FleetException exception = Assert.Throws<FleetException>(() => auth.Provider.Discover(Config(number: 7)));
        Assert.Equal("sync_auth", exception.Code);
    }

    [Fact]
    public void GithubDiscoverChoosesSingleProjectWithoutName()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(0, """{"projects":[{"number":3,"title":"Board"}]}""");
        harness.Process.Respond(0, """{"title":"Board","number":3}""");

        RemoteBoard board = harness.Provider.Discover(Config());

        Assert.Equal(3, board.Number);
        Assert.Equal("Board", board.Name);
        Assert.False(board.UsedIssuesFallback);
        Assert.Equal(
            "project list --owner acme --format json --limit 100",
            harness.Process.Calls[0].Line);
        Assert.Equal("project view 3 --owner acme --format json", harness.Process.Calls[1].Line);
    }

    [Fact]
    public void GithubDiscoverChoosesNamedProjectCaseInsensitively()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(
            0,
            """{"projects":[{"number":1,"title":"Alpha"},{"number":2,"title":"Team"}]}""");
        harness.Process.Respond(0, """{"title":"Team"}""");

        RemoteBoard board = harness.Provider.Discover(Config(name: "tEaM"));

        Assert.Equal(2, board.Number);
        Assert.Equal("Team", board.Name);
    }

    [Fact]
    public void GithubDiscoverUnmatchedNameFallsBackToIssues()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(
            0,
            """{"projects":[{"number":1,"title":"Alpha"},{"number":2,"title":"Beta"}]}""");

        RemoteBoard board = harness.Provider.Discover(Config(name: "nope"));

        Assert.True(board.Exists);
        Assert.True(board.UsedIssuesFallback);
        Assert.Equal("acme/repo", board.Name);
        Assert.Equal("https://github.com/acme/repo", board.Url);
        Assert.Contains("multiple project boards found (2)", board.Error, StringComparison.Ordinal);
        Assert.Single(harness.Process.Calls);
    }

    [Fact]
    public void GithubDiscoverProjectListErrors()
    {
        var nonAuth = new GithubHarness();
        nonAuth.Process.Respond(1, string.Empty, "boom");
        RemoteBoard inaccessible = nonAuth.Provider.Discover(Config());
        Assert.True(inaccessible.UsedIssuesFallback);
        Assert.Equal("boom", inaccessible.Error);

        var auth = new GithubHarness();
        auth.Process.Respond(1, string.Empty, "not logged in");
        FleetException exception = Assert.Throws<FleetException>(() => auth.Provider.Discover(Config()));
        Assert.Equal("sync_auth", exception.Code);
    }

    [Fact]
    public void GithubDiscoverWithoutProjectsUsesDefaultNote()
    {
        var missing = new GithubHarness();
        missing.Process.Respond(0, "{}");
        RemoteBoard missingBoard = missing.Provider.Discover(Config());
        Assert.Equal(
            "no project board configured; using repository issues",
            missingBoard.Error);

        var wrongKind = new GithubHarness();
        wrongKind.Process.Respond(0, """{"projects":{}}""");
        RemoteBoard wrongKindBoard = wrongKind.Provider.Discover(Config());
        Assert.Equal(
            "no project board configured; using repository issues",
            wrongKindBoard.Error);
    }

    [Fact]
    public void GithubDiscoverSkipsProjectsWithoutNumbers()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(0, """{"projects":[{"title":"No id"},{"number":4}]}""");
        harness.Process.Respond(0, "{}");

        RemoteBoard board = harness.Provider.Discover(Config());

        Assert.Equal(4, board.Number);
        Assert.Null(board.Name);
        Assert.False(board.UsedIssuesFallback);
    }

    [Fact]
    public void GithubDiscoverResolvesOwnerAndRepoFromCli()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(
            0,
            """{"nameWithOwner":"cli-owner/cli-repo","url":"https://github.com/cli-owner/cli-repo"}""");
        harness.Process.Respond(0, "{}");

        RemoteBoard board = harness.Provider.Discover(Config(owner: null, repo: null, number: 5));

        Assert.Equal("cli-owner", board.Owner);
        Assert.Equal("cli-owner/cli-repo", board.Repo);
        Assert.Equal(5, board.Number);
        Assert.Equal("repo view --json nameWithOwner,url", harness.Process.Calls[0].Line);
        Assert.Equal("project view 5 --owner cli-owner --format json", harness.Process.Calls[1].Line);
    }

    [Fact]
    public void GithubResolveRepoUsesConfiguredShapes()
    {
        var full = new GithubHarness();
        full.Process.Respond(0, "{}");
        RemoteBoard fullBoard = full.Provider.Discover(Config(owner: null, repo: "owner/name", number: 1));
        Assert.Equal("owner", fullBoard.Owner);
        Assert.Equal("owner/name", fullBoard.Repo);
        Assert.Equal("project view 1 --owner owner --format json", full.Process.Calls[0].Line);

        var named = new GithubHarness();
        named.Process.Respond(0, "{}");
        RemoteBoard namedBoard = named.Provider.Discover(Config(owner: "owner", repo: "name", number: 1));
        Assert.Equal("owner/name", namedBoard.Repo);
        Assert.Equal("project view 1 --owner owner --format json", named.Process.Calls[0].Line);

        var trailing = new GithubHarness();
        trailing.Process.Respond(0, """{"nameWithOwner":"acme/first","url":"u"}""");
        trailing.Process.Respond(0, "{}");
        RemoteBoard trailingBoard = trailing.Provider.Discover(Config(owner: "acme", repo: "owner/", number: 1));
        Assert.Equal("acme/first", trailingBoard.Repo);
        Assert.Equal("repo view --json nameWithOwner,url", trailing.Process.Calls[0].Line);

        var leading = new GithubHarness();
        leading.Process.Respond(0, """{"nameWithOwner":"acme/second","url":"u"}""");
        leading.Process.Respond(0, "{}");
        RemoteBoard leadingBoard = leading.Provider.Discover(Config(owner: "acme", repo: "/repo", number: 1));
        Assert.Equal("acme/second", leadingBoard.Repo);

        var noOwner = new GithubHarness();
        noOwner.Process.Respond(0, """{"nameWithOwner":"acme/third","url":"u"}""");
        noOwner.Process.Respond(0, "{}");
        RemoteBoard noOwnerBoard = noOwner.Provider.Discover(Config(owner: "  ", repo: "repo", number: 1));
        Assert.Equal("acme/third", noOwnerBoard.Repo);

        var blankRepo = new GithubHarness();
        blankRepo.Process.Respond(0, """{"nameWithOwner":"acme/fourth","url":"u"}""");
        blankRepo.Process.Respond(0, "{}");
        RemoteBoard blankRepoBoard = blankRepo.Provider.Discover(Config(owner: "acme", repo: "  ", number: 1));
        Assert.Equal("acme/fourth", blankRepoBoard.Repo);
    }

    [Fact]
    public void GithubResolveRepoFailurePaths()
    {
        var plain = new GithubHarness();
        plain.Process.Respond(1, string.Empty, "fatal");
        FleetException plainException = Assert.Throws<FleetException>(
            () => plain.Provider.Discover(Config(owner: null, repo: null, number: 1)));
        Assert.Equal("sync_board_missing", plainException.Code);
        Assert.Contains("cannot resolve GitHub repository", plainException.Message, StringComparison.Ordinal);

        var auth = new GithubHarness();
        auth.Process.Respond(1, string.Empty, "unauthorized");
        FleetException authException = Assert.Throws<FleetException>(
            () => auth.Provider.Discover(Config(owner: null, repo: null, number: 1)));
        Assert.Equal("sync_auth", authException.Code);

        var empty = new GithubHarness();
        empty.Process.Respond(0, "{}");
        FleetException emptyException = Assert.Throws<FleetException>(
            () => empty.Provider.Discover(Config(owner: null, repo: null, number: 1)));
        Assert.Equal("sync_board_missing", emptyException.Code);
        Assert.Contains("did not return a repository", emptyException.Message, StringComparison.Ordinal);

        var noSlash = new GithubHarness();
        noSlash.Process.Respond(0, """{"nameWithOwner":"noslash"}""");
        FleetException noSlashException = Assert.Throws<FleetException>(
            () => noSlash.Provider.Discover(Config(owner: null, repo: null, number: 1)));
        Assert.Equal("sync_board_missing", noSlashException.Code);
    }

    // -------------------------------------------------------- github snapshot

    [Fact]
    public void GithubSnapshotDispatchesOnBoardShape()
    {
        var harness = new GithubHarness();

        harness.Process.Respond(0, "[]");
        Assert.Empty(harness.Provider.Snapshot(Config(), Board(number: null, fallback: true)));
        Assert.Contains("issue list", harness.Process.Calls[0].Line, StringComparison.Ordinal);

        harness.Process.Respond(0, "[]");
        Assert.Empty(harness.Provider.Snapshot(Config(), Board(number: null, fallback: false)));
        Assert.Contains("issue list", harness.Process.Calls[1].Line, StringComparison.Ordinal);

        harness.Process.Respond(0, "{}");
        Assert.Empty(harness.Provider.Snapshot(Config(), Board(number: 4, fallback: false)));
        Assert.Contains("project item-list 4", harness.Process.Calls[2].Line, StringComparison.Ordinal);
    }

    [Fact]
    public void GithubSnapshotProjectParsesItemsAndSkipsIncompleteOnes()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(0, ProjectItemsJson);

        IReadOnlyList<RemoteItem> items = harness.Provider.Snapshot(Config(), Board(number: 4));

        Assert.Equal(8, items.Count);

        RemoteItem first = items[0];
        Assert.Equal("I1", first.Id);
        Assert.Equal("11", first.Number);
        Assert.Equal("First", first.Title);
        Assert.Equal("Body1", first.Body);
        Assert.Equal("Done", first.Status);
        Assert.Equal("u1", first.Url);
        Assert.Equal("t1", first.UpdatedAt);
        Assert.True(first.IsPullRequest);
        Assert.True(first.IsClosed);
        Assert.Equal(["Todo", "Done"], first.Labels);

        RemoteItem second = items[1];
        Assert.Equal("I2", second.Id);
        Assert.Equal("12", second.Number);
        Assert.Equal("Second", second.Title);
        Assert.False(second.IsPullRequest);
        Assert.True(second.IsClosed);
        Assert.Equal(["x"], second.Labels);

        Assert.Equal("I3", items[2].Id);
        Assert.Null(items[2].Number);
        Assert.Equal("Third", items[2].Title);
        Assert.Equal("Body3", items[2].Body);
        Assert.Equal(string.Empty, items[2].Status);
        Assert.Equal(string.Empty, items[2].Url);
        Assert.Null(items[2].UpdatedAt);
        Assert.False(items[2].IsPullRequest);
        Assert.False(items[2].IsClosed);
        Assert.Empty(items[2].Labels);

        Assert.Equal("I4", items[3].Id);
        Assert.Equal("Fourth", items[3].Title);
        Assert.True(items[3].IsPullRequest);

        Assert.Equal("I7", items[4].Id);
        Assert.Equal("Seventh", items[4].Title);
        Assert.Equal(string.Empty, items[4].Body);

        Assert.Equal("C8", items[5].Id);
        Assert.Equal("Eighth", items[5].Title);

        Assert.Equal("I9", items[6].Id);
        Assert.Equal("Body9", items[6].Body);

        Assert.Equal("I10", items[7].Id);
        Assert.True(items[7].IsClosed);
    }

    [Fact]
    public void GithubSnapshotProjectHandlesMissingItems()
    {
        var missing = new GithubHarness();
        missing.Process.Respond(0, "{}");
        Assert.Empty(missing.Provider.Snapshot(Config(), Board(number: 4)));

        var wrongKind = new GithubHarness();
        wrongKind.Process.Respond(0, """{"items":{}}""");
        Assert.Empty(wrongKind.Provider.Snapshot(Config(), Board(number: 4)));
    }

    [Fact]
    public void GithubSnapshotProjectFailures()
    {
        var plain = new GithubHarness();
        plain.Process.Respond(1, string.Empty, "boom");
        FleetException plainException = Assert.Throws<FleetException>(
            () => plain.Provider.Snapshot(Config(), Board(number: 4)));
        Assert.Equal("sync_cli_failed", plainException.Code);

        var auth = new GithubHarness();
        auth.Process.Respond(1, string.Empty, "unauthorized");
        FleetException authException = Assert.Throws<FleetException>(
            () => auth.Provider.Snapshot(Config(), Board(number: 4)));
        Assert.Equal("sync_auth", authException.Code);

        var noOwner = new GithubHarness();
        FleetException ownerException = Assert.Throws<FleetException>(() => noOwner.Provider.Snapshot(
            Config(owner: null),
            Board(number: 4, owner: null)));
        Assert.Equal("sync_board_missing", ownerException.Code);
        Assert.Contains("owner is required", ownerException.Message, StringComparison.Ordinal);
        Assert.Empty(noOwner.Process.Calls);
    }

    [Fact]
    public void GithubSnapshotIssuesParsesAndSkips()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(0, IssuesJson);

        IReadOnlyList<RemoteItem> items = harness.Provider.Snapshot(Config(), Board(fallback: true, repo: null));

        Assert.Equal(2, items.Count);

        RemoteItem done = items[0];
        Assert.Equal("4", done.Id);
        Assert.Equal("Done", done.Title);
        Assert.Equal("b4", done.Body);
        Assert.Equal("u4", done.Url);
        Assert.Equal("t4", done.UpdatedAt);
        Assert.Equal("Done", done.Status);
        Assert.True(done.IsClosed);
        Assert.Equal(["Done"], done.Labels);

        RemoteItem todo = items[1];
        Assert.Equal("5", todo.Id);
        Assert.Equal("Todo", todo.Status);
        Assert.Equal(string.Empty, todo.Body);
        Assert.Equal(string.Empty, todo.Url);
        Assert.Null(todo.UpdatedAt);
        Assert.False(todo.IsClosed);

        Assert.Contains("--repo acme/repo", harness.Process.Calls[0].Line, StringComparison.Ordinal);
    }

    [Fact]
    public void GithubSnapshotIssuesHandlesWrongShapeAndFailures()
    {
        var wrongKind = new GithubHarness();
        wrongKind.Process.Respond(0, "{}");
        Assert.Empty(wrongKind.Provider.Snapshot(Config(), Board(fallback: true)));

        var plain = new GithubHarness();
        plain.Process.Respond(1, string.Empty, "boom");
        FleetException plainException = Assert.Throws<FleetException>(
            () => plain.Provider.Snapshot(Config(), Board(fallback: true)));
        Assert.Equal("sync_cli_failed", plainException.Code);

        var auth = new GithubHarness();
        auth.Process.Respond(1, string.Empty, "bad credentials");
        FleetException authException = Assert.Throws<FleetException>(
            () => auth.Provider.Snapshot(Config(), Board(fallback: true)));
        Assert.Equal("sync_auth", authException.Code);
    }

    // ---------------------------------------------------------- github create

    [Fact]
    public void GithubCreateIssueFallsBackWithoutProject()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(0, """{"number":17,"html_url":"https://example.test/issues/17"}""");

        RemoteItem item = harness.Provider.Create(
            Config(),
            Board(fallback: true),
            Draft(title: "New", body: "Body", status: "Todo", "bug", "prio"));

        Assert.Equal("17", item.Id);
        Assert.Equal("17", item.Number);
        Assert.Equal("New", item.Title);
        Assert.Equal("Body", item.Body);
        Assert.Equal("Todo", item.Status);
        Assert.Equal("https://example.test/issues/17", item.Url);
        Assert.Equal(Now, item.UpdatedAt);
        Assert.Equal(["bug", "prio"], item.Labels);
        Assert.Equal(
            "api repos/acme/repo/issues --method POST -f title=New -f body=Body -f labels=bug,prio",
            harness.Process.Calls[0].Line);
    }

    [Fact]
    public void GithubCreateIssueHandlesMissingOptionalFields()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(0, "{}");

        RemoteItem item = harness.Provider.Create(
            Config(),
            Board(number: null, fallback: false),
            Draft(status: "Todo"));

        Assert.Equal(string.Empty, item.Id);
        Assert.Equal(string.Empty, item.Number);
        Assert.Equal(string.Empty, item.Url);
        Assert.Empty(item.Labels);
        Assert.Single(harness.Process.Calls);
    }

    [Fact]
    public void GithubCreateIssueFailures()
    {
        var auth = new GithubHarness();
        auth.Process.Respond(1, string.Empty, "bad credentials");
        FleetException authException = Assert.Throws<FleetException>(
            () => auth.Provider.Create(Config(), Board(fallback: true), Draft()));
        Assert.Equal("sync_auth", authException.Code);

        var plain = new GithubHarness();
        plain.Process.Respond(1, string.Empty, "boom");
        FleetException plainException = Assert.Throws<FleetException>(
            () => plain.Provider.Create(Config(), Board(fallback: true), Draft()));
        Assert.Equal("sync_cli_failed", plainException.Code);
    }

    [Fact]
    public void GithubCreateAddsItemToProject()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(0, """{"number":"17","html_url":"u17"}""");
        harness.Process.Respond(0, """{"id":"ITEM"}""");

        RemoteItem item = harness.Provider.Create(
            Config(owner: null),
            Board(number: 2, fallback: false, repo: null, owner: null),
            Draft(status: "Todo"));

        Assert.Equal("ITEM", item.Id);
        Assert.Equal("17", item.Number);
        Assert.Equal("u17", item.Url);
        Assert.Equal(Now, item.UpdatedAt);
        Assert.Equal(2, harness.Process.Calls.Count);
        Assert.Equal(
            "project item-add 2 --owner acme --url u17 --format json",
            harness.Process.Calls[1].Line);
    }

    [Fact]
    public void GithubCreateSkipsStatusUpdateForBlankStatus()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(0, """{"number":"18","html_url":"u18"}""");
        harness.Process.Respond(0, """{"id":"ITEM"}""");

        RemoteItem item = harness.Provider.Create(
            Config(),
            Board(number: 2, fallback: false),
            Draft(status: "  "));

        Assert.Equal("  ", item.Status);
        Assert.Equal(2, harness.Process.Calls.Count);
    }

    [Fact]
    public void GithubCreateProjectItemFailures()
    {
        var rejected = new GithubHarness();
        rejected.Process.Respond(0, """{"number":"1","html_url":"u"}""");
        rejected.Process.Respond(1, string.Empty, "boom");
        FleetException rejectedException = Assert.Throws<FleetException>(() => rejected.Provider.Create(
            Config(),
            Board(number: 2, fallback: false),
            Draft()));
        Assert.Equal("sync_cli_failed", rejectedException.Code);

        var missingId = new GithubHarness();
        missingId.Process.Respond(0, """{"number":"1","html_url":"u"}""");
        missingId.Process.Respond(0, "{}");
        FleetException missingIdException = Assert.Throws<FleetException>(() => missingId.Provider.Create(
            Config(),
            Board(number: 2, fallback: false),
            Draft()));
        Assert.Equal("sync_cli_failed", missingIdException.Code);
        Assert.Contains("no item id", missingIdException.Message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------- github update

    [Fact]
    public void GithubUpdateEditsTitleThenLabels()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(0, string.Empty);
        harness.Process.Respond(0, string.Empty);

        harness.Provider.Update(
            Config(),
            Board(fallback: true),
            Item(number: "5", title: "old", status: "Todo", "Todo", "keep"),
            Draft(title: "new", status: "Done"));

        Assert.Equal(2, harness.Process.Calls.Count);
        Assert.Equal("issue edit 5 --repo acme/repo --title new", harness.Process.Calls[0].Line);
        Assert.Equal(
            "issue edit 5 --repo acme/repo --remove-label Todo --add-label Done",
            harness.Process.Calls[1].Line);
    }

    [Fact]
    public void GithubUpdateSkipsWorkWhenNothingChanged()
    {
        var unchanged = new GithubHarness();
        unchanged.Provider.Update(
            Config(),
            Board(fallback: true),
            Item(title: "same", status: "Done"),
            Draft(title: "same", status: "done"));
        Assert.Empty(unchanged.Process.Calls);

        var unparseable = new GithubHarness();
        unparseable.Provider.Update(
            Config(),
            Board(fallback: true),
            Item(number: "abc", title: "old", status: "Todo"),
            Draft(title: "new", status: "Done"));
        Assert.Empty(unparseable.Process.Calls);

        var blankStatus = new GithubHarness();
        blankStatus.Provider.Update(
            Config(),
            Board(fallback: true),
            Item(number: "5", title: "same", status: "Todo"),
            Draft(title: "same", status: " "));
        Assert.Empty(blankStatus.Process.Calls);
    }

    [Fact]
    public void GithubUpdateSkipsWhenStatusLabelAlreadyPresent()
    {
        var harness = new GithubHarness();

        harness.Provider.Update(
            Config(),
            Board(fallback: true),
            Item(number: "5", title: "same", status: "Todo", "Done"),
            Draft(title: "same", status: "Done"));

        Assert.Empty(harness.Process.Calls);
    }

    [Fact]
    public void GithubUpdateFiltersBlankMappings()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(0, string.Empty);

        harness.Provider.Update(
            Config(mapping: new Dictionary<string, string>
            {
                ["backlog"] = string.Empty,
                ["ready"] = "Todo",
            }),
            Board(fallback: true),
            Item(number: "5", title: "same", status: "Todo", "Todo", "odd"),
            Draft(title: "same", status: "Done"));

        Assert.Single(harness.Process.Calls);
        Assert.Equal(
            "issue edit 5 --repo acme/repo --remove-label Todo --add-label Done",
            harness.Process.Calls[0].Line);
    }

    [Fact]
    public void GithubUpdateTitleEditFailures()
    {
        var auth = new GithubHarness();
        auth.Process.Respond(1, string.Empty, "401 Unauthorized");
        FleetException authException = Assert.Throws<FleetException>(() => auth.Provider.Update(
            Config(),
            Board(fallback: true),
            Item(title: "old"),
            Draft(title: "new")));
        Assert.Equal("sync_auth", authException.Code);

        var plain = new GithubHarness();
        plain.Process.Respond(1, string.Empty, "boom");
        FleetException plainException = Assert.Throws<FleetException>(() => plain.Provider.Update(
            Config(),
            Board(fallback: true),
            Item(title: "old"),
            Draft(title: "new")));
        Assert.Equal("sync_cli_failed", plainException.Code);
    }

    [Fact]
    public void GithubUpdateLabelEditFailureThrows()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(1, string.Empty, "boom");

        FleetException exception = Assert.Throws<FleetException>(() => harness.Provider.Update(
            Config(),
            Board(fallback: true),
            Item(number: "5", title: "same", status: "Todo", "Todo"),
            Draft(title: "same", status: "Done")));

        Assert.Equal("sync_cli_failed", exception.Code);
        Assert.Single(harness.Process.Calls);
    }

    [Fact]
    public void GithubUpdateProjectStatusSucceeds()
    {
        var harness = new GithubHarness();
        harness.Process.Respond(0, """{"id":"PROJ"}""");
        harness.Process.Respond(
            0,
            """{"fields":[{"name":"priority","id":"F0"},{"name":"Status","id":"F1","options":[{"name":"Todo","id":"O1"},{"name":"Done","id":"O2"}]}]}""");
        harness.Process.Respond(0, string.Empty);

        harness.Provider.Update(
            Config(),
            Board(number: 2, fallback: false, repo: null),
            Item(number: "5", title: "same", status: "Todo"),
            Draft(title: "same", status: "Done"));

        Assert.Equal(3, harness.Process.Calls.Count);
        Assert.Equal(
            "project view 2 --owner acme --format json",
            harness.Process.Calls[0].Line);
        Assert.Equal(
            "project field-list 2 --owner acme --format json --limit 100",
            harness.Process.Calls[1].Line);
        Assert.Equal(
            "project item-edit --id I --project-id PROJ --field-id F1 --single-select-option-id O2",
            harness.Process.Calls[2].Line);
    }

    [Fact]
    public void GithubUpdateProjectStatusRequiresOwner()
    {
        var noOwner = new GithubHarness();
        FleetException ownerException = Assert.Throws<FleetException>(() => noOwner.Provider.Update(
            Config(owner: null),
            Board(number: 2, fallback: false, owner: null),
            Item(status: "Todo"),
            Draft(title: "same", status: "Done")));
        Assert.Equal("sync_board_missing", ownerException.Code);
        Assert.Contains("owner is required", ownerException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GithubUpdateProjectStatusFailures()
    {
        AssertProjectFailure(
            "sync_cli_failed",
            "gh project view failed",
            new ProcessResult(1, string.Empty, "boom"));

        AssertProjectFailure(
            "sync_cli_failed",
            "no project id",
            new ProcessResult(0, "{}", string.Empty));

        AssertProjectFailure(
            "sync_cli_failed",
            "gh project field-list failed",
            new ProcessResult(0, """{"id":"PROJ"}""", string.Empty),
            new ProcessResult(1, string.Empty, "boom"));

        AssertProjectFailure(
            "sync_unsupported",
            "no Status field option 'Done'",
            new ProcessResult(0, """{"id":"PROJ"}""", string.Empty),
            new ProcessResult(0, "{}", string.Empty));

        AssertProjectFailure(
            "sync_unsupported",
            "no Status field option 'Done'",
            new ProcessResult(0, """{"id":"PROJ"}""", string.Empty),
            new ProcessResult(0, """{"fields":{}}""", string.Empty));

        AssertProjectFailure(
            "sync_unsupported",
            "no Status field option 'Done'",
            new ProcessResult(0, """{"id":"PROJ"}""", string.Empty),
            new ProcessResult(0, """{"fields":[{"name":"Status","id":"F1"}]}""", string.Empty));

        AssertProjectFailure(
            "sync_unsupported",
            "no Status field option 'Done'",
            new ProcessResult(0, """{"id":"PROJ"}""", string.Empty),
            new ProcessResult(0, """{"fields":[{"name":"Status","id":"F1","options":{}}]}""", string.Empty));

        AssertProjectFailure(
            "sync_unsupported",
            "no Status field option 'Done'",
            new ProcessResult(0, """{"id":"PROJ"}""", string.Empty),
            new ProcessResult(
                0,
                """{"fields":[{"name":"Status","id":"F1","options":[{"name":"Other","id":"O1"}]}]}""",
                string.Empty));

        AssertProjectFailure(
            "sync_cli_failed",
            "gh project item-edit failed",
            new ProcessResult(0, """{"id":"PROJ"}""", string.Empty),
            new ProcessResult(
                0,
                """{"fields":[{"name":"Status","id":"F1","options":[{"name":"Done","id":"O2"}]}]}""",
                string.Empty),
            new ProcessResult(1, string.Empty, "boom"));
    }

    // -------------------------------------------------------- gitlab discover

    [Fact]
    public void GitlabDiscoverReturnsFirstBoard()
    {
        var harness = new GitlabHarness();
        harness.Process.Respond(
            0,
            """{"path_with_namespace":"group/proj","name":"Proj","web_url":"https://gitlab.test/group/proj"}""");
        harness.Process.Respond(0, """[{"id":9,"name":"Board"}]""");

        RemoteBoard board = harness.Provider.Discover(Config(provider: "gitlab", owner: null, repo: "group/proj"));

        Assert.True(board.Exists);
        Assert.Equal("gitlab", board.Provider);
        Assert.Equal("Board", board.Name);
        Assert.Equal("https://gitlab.test/group/proj", board.Url);
        Assert.Equal("group", board.Owner);
        Assert.Equal("group/proj", board.Repo);
        Assert.Equal(9, board.Number);
        Assert.False(board.UsedIssuesFallback);
        Assert.Equal("api projects/group%2Fproj", harness.Process.Calls[0].Line);
        Assert.Equal("api projects/group%2Fproj/boards", harness.Process.Calls[1].Line);
    }

    [Fact]
    public void GitlabDiscoverChoosesNamedBoardOrFirst()
    {
        var named = new GitlabHarness();
        named.Process.Respond(0, """{"path_with_namespace":"group/proj"}""");
        named.Process.Respond(
            0,
            """[{"id":1,"name":"Alpha"},{"id":2,"name":"Team"}]""");
        RemoteBoard namedBoard = named.Provider.Discover(
            Config(provider: "gitlab", owner: null, repo: "group/proj", name: "tEaM"));
        Assert.Equal(2, namedBoard.Number);
        Assert.Equal("Team", namedBoard.Name);

        var unmatched = new GitlabHarness();
        unmatched.Process.Respond(0, """{"path_with_namespace":"group/proj"}""");
        unmatched.Process.Respond(
            0,
            """[{"id":1,"name":"Alpha"},{"id":2,"name":"Team"}]""");
        RemoteBoard unmatchedBoard = unmatched.Provider.Discover(
            Config(provider: "gitlab", owner: null, repo: "group/proj", name: "nope"));
        Assert.Equal(1, unmatchedBoard.Number);
        Assert.Equal("Alpha", unmatchedBoard.Name);
    }

    [Fact]
    public void GitlabDiscoverMissingProjectReturnsBoard()
    {
        var notFound = new GitlabHarness();
        notFound.Process.Respond(1, string.Empty, "404 Not Found");
        RemoteBoard missing = notFound.Provider.Discover(Config(provider: "gitlab", owner: null, repo: "group/proj"));
        Assert.False(missing.Exists);
        Assert.Equal("gitlab", missing.Provider);
        Assert.Equal("group/proj", missing.Repo);
        Assert.Contains("group/proj", missing.Error, StringComparison.Ordinal);
        Assert.Single(notFound.Process.Calls);

        var forbidden = new GitlabHarness();
        forbidden.Process.Respond(1, string.Empty, "403");
        RemoteBoard forbiddenBoard = forbidden.Provider.Discover(
            Config(provider: "gitlab", owner: null, repo: "group/proj"));
        Assert.False(forbiddenBoard.Exists);
    }

    [Fact]
    public void GitlabDiscoverProjectErrors()
    {
        var auth = new GitlabHarness();
        auth.Process.Respond(1, string.Empty, "bad credentials");
        FleetException authException = Assert.Throws<FleetException>(
            () => auth.Provider.Discover(Config(provider: "gitlab", owner: null, repo: "group/proj")));
        Assert.Equal("sync_auth", authException.Code);

        var plain = new GitlabHarness();
        plain.Process.Respond(1, string.Empty, "boom");
        FleetException plainException = Assert.Throws<FleetException>(
            () => plain.Provider.Discover(Config(provider: "gitlab", owner: null, repo: "group/proj")));
        Assert.Equal("sync_cli_failed", plainException.Code);
    }

    [Fact]
    public void GitlabDiscoverFallsBackWhenBoardsUnavailable()
    {
        var harness = new GitlabHarness();
        harness.Process.Respond(0, """{"path_with_namespace":"group/proj","name":"Proj"}""");
        harness.Process.Respond(1, string.Empty, "boom");

        RemoteBoard board = harness.Provider.Discover(Config(provider: "gitlab", owner: null, repo: "group/proj"));

        Assert.True(board.Exists);
        Assert.True(board.UsedIssuesFallback);
        Assert.Equal("Proj", board.Name);
        Assert.Equal(
            "GitLab boards unavailable: boom",
            board.Error);
    }

    [Fact]
    public void GitlabDiscoverUsesDefaultNoteWithoutBoards()
    {
        var empty = new GitlabHarness();
        empty.Process.Respond(0, "{}");
        empty.Process.Respond(0, "[]");
        RemoteBoard emptyBoard = empty.Provider.Discover(Config(provider: "gitlab", owner: null, repo: "group/proj"));
        Assert.True(emptyBoard.UsedIssuesFallback);
        Assert.Equal("group/proj", emptyBoard.Name);
        Assert.Equal("group/proj", emptyBoard.Repo);
        Assert.Equal("group", emptyBoard.Owner);
        Assert.Equal(
            "no GitLab issue board found; using project issues",
            emptyBoard.Error);

        var wrongKind = new GitlabHarness();
        wrongKind.Process.Respond(0, """{"path_with_namespace":"group/proj"}""");
        wrongKind.Process.Respond(0, "{}");
        RemoteBoard wrongKindBoard = wrongKind.Provider.Discover(
            Config(provider: "gitlab", owner: null, repo: "group/proj"));
        Assert.Equal(
            "no GitLab issue board found; using project issues",
            wrongKindBoard.Error);
    }

    [Fact]
    public void GitlabDiscoverSkipsBoardsWithoutIds()
    {
        var harness = new GitlabHarness();
        harness.Process.Respond(0, """{"path_with_namespace":"group/proj"}""");
        harness.Process.Respond(0, """[{"name":"No id"},{"id":2}]""");

        RemoteBoard board = harness.Provider.Discover(Config(provider: "gitlab", owner: null, repo: "group/proj"));

        Assert.Equal(2, board.Number);
        Assert.Equal("group/proj", board.Name);
    }

    [Fact]
    public void GitlabDiscoverBoardsAuthFailureThrows()
    {
        var harness = new GitlabHarness();
        harness.Process.Respond(0, """{"path_with_namespace":"group/proj"}""");
        harness.Process.Respond(1, string.Empty, "unauthorized");

        FleetException exception = Assert.Throws<FleetException>(
            () => harness.Provider.Discover(Config(provider: "gitlab", owner: null, repo: "group/proj")));

        Assert.Equal("sync_auth", exception.Code);
    }

    [Fact]
    public void GitlabDiscoverEmptyNamespaceWhenPathHasNoSlash()
    {
        var harness = new GitlabHarness();
        harness.Process.Respond(0, "{}");
        harness.Process.Respond(0, "[]");

        RemoteBoard board = harness.Provider.Discover(Config(provider: "gitlab", owner: null, repo: "proj"));

        Assert.Equal(string.Empty, board.Owner);
        Assert.Equal("proj", board.Repo);
        Assert.Equal("proj", board.Name);
    }

    [Fact]
    public void GitlabResolvesProjectFromOwnerAndConfig()
    {
        var ownerPath = new GitlabHarness();
        ownerPath.Process.Respond(0, """{"path_with_namespace":"group/proj"}""");
        ownerPath.Process.Respond(0, "[]");
        RemoteBoard ownerBoard = ownerPath.Provider.Discover(
            Config(provider: "gitlab", owner: "group/proj", repo: null));
        Assert.Equal("group/proj", ownerBoard.Repo);
        Assert.Equal("api projects/group%2Fproj", ownerPath.Process.Calls[0].Line);

        var ownerRepo = new GitlabHarness();
        ownerRepo.Process.Respond(0, """{"path_with_namespace":"group/proj"}""");
        ownerRepo.Process.Respond(0, "[]");
        RemoteBoard ownerRepoBoard = ownerRepo.Provider.Discover(
            Config(provider: "gitlab", owner: "group", repo: "proj"));
        Assert.Equal("group/proj", ownerRepoBoard.Repo);

        var padded = new GitlabHarness();
        padded.Process.Respond(0, """{"path_with_namespace":"group/proj"}""");
        padded.Process.Respond(0, "[]");
        RemoteBoard paddedBoard = padded.Provider.Discover(
            Config(provider: "gitlab", owner: null, repo: " group/proj "));
        Assert.Equal("group/proj", paddedBoard.Repo);
    }

    [Theory]
    [InlineData("git@gitlab.com:group/proj.git", "group/proj")]
    [InlineData("git@gitlab.com:group/proj", "group/proj")]
    [InlineData("ssh://git@gitlab.com/group/proj.git", "group/proj")]
    [InlineData("https://gitlab.com/group/proj.git", "group/proj")]
    [InlineData("https://gitlab.com/group/proj/", "group/proj")]
    public void GitlabResolvesProjectFromRemoteShapes(string remote, string expected)
    {
        var harness = new GitlabHarness();
        harness.Git.Remote = remote;
        harness.Process.Respond(0, """{"path_with_namespace":"group/proj"}""");
        harness.Process.Respond(0, "[]");

        RemoteBoard board = harness.Provider.Discover(Config(provider: "gitlab", owner: null, repo: null));

        Assert.Equal(expected, board.Repo);
        Assert.Equal(["remote", "get-url", "origin"], harness.Git.Calls[0]);
        Assert.Equal("api projects/group%2Fproj", harness.Process.Calls[0].Line);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("proj")]
    [InlineData("http://")]
    public void GitlabRejectsUnparseableRemotes(string? remote)
    {
        var harness = new GitlabHarness();
        harness.Git.Remote = remote;

        FleetException exception = Assert.Throws<FleetException>(
            () => harness.Provider.Discover(Config(provider: "gitlab", owner: null, repo: null)));

        Assert.Equal("sync_board_missing", exception.Code);
        Assert.Contains("set board.owner and board.repo", exception.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Process.Calls);
    }

    // -------------------------------------------------------- gitlab snapshot

    [Fact]
    public void GitlabSnapshotParsesIssues()
    {
        var harness = new GitlabHarness();
        harness.Process.Respond(0, GitlabIssuesJson);

        IReadOnlyList<RemoteItem> items = harness.Provider.Snapshot(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true });

        Assert.Equal(2, items.Count);

        RemoteItem closed = items[0];
        Assert.Equal("1", closed.Id);
        Assert.Equal("1", closed.Number);
        Assert.Equal("One", closed.Title);
        Assert.Equal("body1", closed.Body);
        Assert.Equal("In Progress", closed.Status);
        Assert.Equal("u1", closed.Url);
        Assert.Equal("t1", closed.UpdatedAt);
        Assert.True(closed.IsClosed);
        Assert.Equal(["In Progress"], closed.Labels);

        RemoteItem open = items[1];
        Assert.Equal("4", open.Id);
        Assert.Equal("Four", open.Title);
        Assert.Equal("Todo", open.Status);
        Assert.Equal(string.Empty, open.Body);
        Assert.Equal(string.Empty, open.Url);
        Assert.Null(open.UpdatedAt);
        Assert.False(open.IsClosed);

        Assert.Equal(
            "api projects/group%2Fproj/issues?state=opened&per_page=100&order_by=updated_at",
            harness.Process.Calls[0].Line);
    }

    [Fact]
    public void GitlabSnapshotHandlesWrongShapeAndBoardRepo()
    {
        var harness = new GitlabHarness();
        harness.Process.Respond(0, "{}");

        Assert.Empty(harness.Provider.Snapshot(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true, Repo = "other/proj" }));

        Assert.Equal(
            "api projects/other%2Fproj/issues?state=opened&per_page=100&order_by=updated_at",
            harness.Process.Calls[0].Line);
    }

    [Fact]
    public void GitlabSnapshotFailures()
    {
        var auth = new GitlabHarness();
        auth.Process.Respond(1, string.Empty, "unauthorized");
        FleetException authException = Assert.Throws<FleetException>(() => auth.Provider.Snapshot(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true }));
        Assert.Equal("sync_auth", authException.Code);

        var plain = new GitlabHarness();
        plain.Process.Respond(1, string.Empty, "boom");
        FleetException plainException = Assert.Throws<FleetException>(() => plain.Provider.Snapshot(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true }));
        Assert.Equal("sync_cli_failed", plainException.Code);
    }

    // ---------------------------------------------------------- gitlab create

    [Fact]
    public void GitlabCreateParsesResponseAndPrefersRemoteLabels()
    {
        var harness = new GitlabHarness();
        harness.Process.Respond(
            0,
            """{"iid":"7","web_url":"u7","updated_at":"t7","labels":[{"name":"Done"}]}""");

        RemoteItem item = harness.Provider.Create(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true },
            Draft(title: "New", body: "Body", status: "Todo", "bug"));

        Assert.Equal("7", item.Id);
        Assert.Equal("7", item.Number);
        Assert.Equal("New", item.Title);
        Assert.Equal("Body", item.Body);
        Assert.Equal("Todo", item.Status);
        Assert.Equal("u7", item.Url);
        Assert.Equal("t7", item.UpdatedAt);
        Assert.Equal(["Done"], item.Labels);
        Assert.Equal(
            "api projects/group%2Fproj/issues --method POST -f title=New -f description=Body -f labels=bug",
            harness.Process.Calls[0].Line);
    }

    [Fact]
    public void GitlabCreateFallsBackToTitleAndDraftLabels()
    {
        var harness = new GitlabHarness();
        harness.Process.Respond(0, """{"labels":[]}""");

        RemoteItem item = harness.Provider.Create(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true },
            Draft(title: "New", body: "Body", status: "Todo", "bug"));

        Assert.Equal("New", item.Id);
        Assert.Null(item.Number);
        Assert.Equal(string.Empty, item.Url);
        Assert.Null(item.UpdatedAt);
        Assert.Equal(["bug"], item.Labels);

        var noLabels = new GitlabHarness();
        noLabels.Process.Respond(0, "{}");
        RemoteItem plain = noLabels.Provider.Create(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true },
            Draft(title: "New", body: "Body", status: "Todo"));
        Assert.Empty(plain.Labels);
        Assert.DoesNotContain("-f labels=", noLabels.Process.Calls[0].Line, StringComparison.Ordinal);
    }

    [Fact]
    public void GitlabCreateFailures()
    {
        var auth = new GitlabHarness();
        auth.Process.Respond(1, string.Empty, "401 Unauthorized");
        FleetException authException = Assert.Throws<FleetException>(() => auth.Provider.Create(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true },
            Draft()));
        Assert.Equal("sync_auth", authException.Code);

        var plain = new GitlabHarness();
        plain.Process.Respond(1, string.Empty, "boom");
        FleetException plainException = Assert.Throws<FleetException>(() => plain.Provider.Create(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true },
            Draft()));
        Assert.Equal("sync_cli_failed", plainException.Code);
    }

    // ---------------------------------------------------------- gitlab update

    [Fact]
    public void GitlabUpdateSendsTitleAndLabels()
    {
        var harness = new GitlabHarness();
        harness.Process.Respond(0, string.Empty);

        harness.Provider.Update(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true },
            Item(number: "5", title: "old", status: "Todo", "Todo", "keep"),
            Draft(title: "new", status: "Done"));

        Assert.Single(harness.Process.Calls);
        Assert.Equal(
            "api projects/group%2Fproj/issues/5 --method PUT -f title=new -f labels=keep,Done",
            harness.Process.Calls[0].Line);
    }

    [Fact]
    public void GitlabUpdateSkipsWhenNothingChanged()
    {
        var harness = new GitlabHarness();

        harness.Provider.Update(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true },
            Item(number: "5", title: "same", status: "Done", "keep", "Done"),
            Draft(title: "same", status: "Done"));

        Assert.Empty(harness.Process.Calls);
    }

    [Fact]
    public void GitlabUpdateSendsOnlyChangedFields()
    {
        var titleOnly = new GitlabHarness();
        titleOnly.Process.Respond(0, string.Empty);
        titleOnly.Provider.Update(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true },
            Item(number: "5", title: "old", status: "Done", "keep", "Done"),
            Draft(title: "new", status: "Done"));
        Assert.Equal(
            "api projects/group%2Fproj/issues/5 --method PUT -f title=new",
            titleOnly.Process.Calls[0].Line);

        var labelsOnly = new GitlabHarness();
        labelsOnly.Process.Respond(0, string.Empty);
        labelsOnly.Provider.Update(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true },
            Item(number: "5", title: "same", status: "Todo", "Todo", "Done"),
            Draft(title: "same", status: "Done"));
        Assert.Equal(
            "api projects/group%2Fproj/issues/5 --method PUT -f labels=Done",
            labelsOnly.Process.Calls[0].Line);
    }

    [Fact]
    public void GitlabUpdateFiltersMappedLabelsAndBlankStatus()
    {
        var harness = new GitlabHarness();
        harness.Process.Respond(0, string.Empty);

        harness.Provider.Update(
            Config(
                provider: "gitlab",
                owner: null,
                repo: "group/proj",
                mapping: new Dictionary<string, string>
                {
                    ["backlog"] = string.Empty,
                    ["ready"] = "Todo",
                }),
            new RemoteBoard { Provider = "gitlab", Exists = true },
            Item(number: "5", title: "same", status: "Todo", "Todo", "keep"),
            Draft(title: "same", status: " "));

        Assert.Equal(
            "api projects/group%2Fproj/issues/5 --method PUT -f labels=keep",
            harness.Process.Calls[0].Line);
    }

    [Fact]
    public void GitlabUpdateRequiresIssueNumber()
    {
        var harness = new GitlabHarness();

        FleetException exception = Assert.Throws<FleetException>(() => harness.Provider.Update(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true },
            Item(number: "  ", title: "old"),
            Draft(title: "new")));

        Assert.Equal("sync_cli_failed", exception.Code);
        Assert.Contains("iid is missing", exception.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Process.Calls);
    }

    [Fact]
    public void GitlabUpdateFailures()
    {
        var auth = new GitlabHarness();
        auth.Process.Respond(1, string.Empty, "401 Unauthorized");
        FleetException authException = Assert.Throws<FleetException>(() => auth.Provider.Update(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true },
            Item(number: "5", title: "old"),
            Draft(title: "new")));
        Assert.Equal("sync_auth", authException.Code);

        var plain = new GitlabHarness();
        plain.Process.Respond(1, string.Empty, "boom");
        FleetException plainException = Assert.Throws<FleetException>(() => plain.Provider.Update(
            Config(provider: "gitlab", owner: null, repo: "group/proj"),
            new RemoteBoard { Provider = "gitlab", Exists = true },
            Item(number: "5", title: "old"),
            Draft(title: "new")));
        Assert.Equal("sync_cli_failed", plainException.Code);
    }

    // -------------------------------------------------------------- fixtures

    private const string ProjectItemsJson =
        """
        {
          "items": [
            {
              "id": "I1",
              "status": "Done",
              "content": {
                "title": "First",
                "number": 11,
                "body": "Body1",
                "url": "u1",
                "updatedAt": "t1",
                "type": "PullRequest",
                "state": "closed",
                "labels": ["Todo", {"name": "Done"}]
              }
            },
            {
              "id": "I2",
              "title": "Second",
              "number": 12,
              "body": "Body2",
              "url": "u2",
              "updatedAt": "t2",
              "closed": true,
              "type": "Issue",
              "labels": ["x"]
            },
            {"id": "I3", "content": {"title": "Third", "body": "Body3"}},
            {"id": "I4", "content": {"id": "C4", "title": "Fourth"}, "type": "PullRequest"},
            {"id": "I5", "content": {"body": "no title"}},
            {"content": {"title": "no id"}},
            {"id": "I7", "title": "Seventh", "content": "not an object"},
            {"content": {"id": "C8", "title": "Eighth"}},
            {"id": "I9", "title": "Ninth", "content": {"body": "Body9"}},
            {"id": "I10", "title": "Tenth", "closed": true, "content": {"title": "Tenth"}}
          ]
        }
        """;

    private const string IssuesJson =
        """
        [
          {"number": 1, "title": "PR", "isPullRequest": "TRUE"},
          {"title": "missing number"},
          {"number": 3},
          {"number": 4, "title": "Done", "body": "b4", "url": "u4", "updatedAt": "t4",
           "labels": ["Done"], "state": "closed"},
          {"number": 5, "title": "Todo", "isPullRequest": "false"}
        ]
        """;

    private const string GitlabIssuesJson =
        """
        [
          {"iid": 1, "title": "One", "description": "body1", "labels": ["In Progress"],
           "web_url": "u1", "updated_at": "t1", "state": "closed"},
          {"title": "no iid"},
          {"iid": 3},
          {"iid": 4, "title": "Four"}
        ]
        """;

    private static FleetSyncConfig Config(
        string provider = "github",
        string? owner = "acme",
        string? repo = "acme/repo",
        int? number = null,
        string? name = null,
        Dictionary<string, string>? mapping = null) =>
        new()
        {
            Provider = provider,
            Enabled = true,
            Board = new SyncBoardRef
            {
                Owner = owner,
                Repo = repo,
                Number = number,
                Name = name,
            },
            Mapping = mapping ?? FleetSyncConfig.DefaultMapping(),
        };

    private static RemoteBoard Board(
        int? number = 1,
        bool fallback = false,
        string? repo = "acme/repo",
        string? owner = "acme") =>
        new()
        {
            Provider = "github",
            Exists = true,
            Owner = owner,
            Repo = repo,
            Number = number,
            UsedIssuesFallback = fallback,
        };

    private static RemoteItem Item(
        string number = "5",
        string title = "same",
        string status = "Todo",
        params string[] labels) =>
        new()
        {
            Id = "I",
            Number = number,
            Title = title,
            Status = status,
            Labels = labels,
        };

    private static RemoteDraft Draft(
        string title = "title",
        string body = "body",
        string status = "Todo",
        params string[] labels) =>
        new()
        {
            Title = title,
            Body = body,
            Status = status,
            Labels = labels,
        };

    private static void AssertProjectFailure(
        string code,
        string messagePart,
        params ProcessResult[] responses)
    {
        var harness = new GithubHarness();
        foreach (ProcessResult response in responses)
        {
            harness.Process.Respond(response);
        }

        FleetException exception = Assert.Throws<FleetException>(() => harness.Provider.Update(
            Config(),
            Board(number: 2, fallback: false),
            Item(status: "Todo"),
            Draft(title: "same", status: "Done")));

        Assert.Equal(code, exception.Code);
        Assert.Contains(messagePart, exception.Message, StringComparison.Ordinal);
    }

    private sealed class GithubHarness
    {
        public GithubHarness()
        {
            Provider = new GithubKanbanProvider(Root, new SyncCli(Process), TestClocks.Fixed(Now));
        }

        public FakeProcess Process { get; } = new();

        public GithubKanbanProvider Provider { get; }
    }

    private sealed class GitlabHarness
    {
        public GitlabHarness()
        {
            Provider = new GitlabKanbanProvider(Root, new SyncCli(Process), Git);
        }

        public FakeProcess Process { get; } = new();

        public FakeGit Git { get; } = new();

        public GitlabKanbanProvider Provider { get; }
    }

    private sealed class FakeProcess : IProcessRunner
    {
        public List<ProcessCall> Calls { get; } = [];

        public Queue<ProcessResult> Responses { get; } = new();

        public HashSet<string> Missing { get; } = [with(StringComparer.Ordinal)];

        public string? Which(string command) => Missing.Contains(command) ? null : "/fake/" + command;

        public ProcessResult Run(
            string fileName,
            IEnumerable<string> arguments,
            string workingDirectory,
            int timeoutMilliseconds = 120_000,
            IReadOnlyDictionary<string, string?>? environment = null,
            int maxOutputChars = 2_000_000)
        {
            Calls.Add(new ProcessCall(fileName, [.. arguments], workingDirectory));
            return Responses.Count > 0 ? Responses.Dequeue() : new ProcessResult(0, "{}", string.Empty);
        }

        public ProcessResult RunShell(
            string command,
            string workingDirectory,
            int timeoutMilliseconds = 120_000,
            IReadOnlyDictionary<string, string?>? environment = null) =>
            throw new NotSupportedException();

        public FakeProcess Respond(ProcessResult result)
        {
            Responses.Enqueue(result);
            return this;
        }

        public void Respond(int exitCode, string stdout, string stderr = "") =>
            Respond(new ProcessResult(exitCode, stdout, stderr));
    }

    private sealed record ProcessCall(string Executable, string[] Arguments, string WorkingDirectory)
    {
        public string Line => string.Join(' ', Arguments);
    }

    private sealed class FakeGit : IGit
    {
        public List<string[]> Calls { get; } = [];

        public string? Remote { get; set; }

        public GitResult Run(string root, params string[] arguments) =>
            new(0, string.Empty, string.Empty);

        public string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null)
        {
            Calls.Add([.. arguments]);
            return Remote;
        }

        public bool BranchExists(string root, string branch) => false;

        public bool RefExists(string root, string reference) => false;

        public string? CurrentBranch(string root) => null;

        public bool IsInsideWorkTree(string root) => false;

        public PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000) =>
            new(0, []);
    }
}
