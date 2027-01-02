using System.Globalization;
using System.Security;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration and adapter coverage for the remote-delivery paths. The
/// delivery-store and <see cref="SystemDeliveryProcess"/> contract tests stay
/// at their adapters; the <c>Deliver</c>, <c>MergeDelivery</c>, and
/// <c>RefreshDelivery</c> scenarios are one-Act collaboration tests through the
/// fake delivery process and in-memory delivery store ports over a real SQLite
/// board fixture; the <c>RecordDeliveryReview</c> units pin review verdicts;
/// and one thin real-git test keeps the retarget boundary. Pure stack/retarget,
/// merge-policy, and refresh-mapping tables live in the unit test classes below.
/// </summary>
public sealed class DeliveryCoverageTests
{
    private const string Head = "reviewed-head";
    private const string NewHead = "advanced-head";
    private const string GithubRemote = "https://github.com/acme/repo.git";
    private const string GitlabRemote = "https://gitlab.com/acme/repo.git";
    private static readonly IReadOnlyDictionary<string, string?> IsolatedGitEnvironment =
        new Dictionary<string, string?>
        {
            ["GIT_CONFIG"] = null,
            ["GIT_CONFIG_COUNT"] = "0",
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
            ["GIT_CONFIG_PARAMETERS"] = string.Empty,
            ["GIT_TEMPLATE_DIR"] = null,
            ["GIT_TERMINAL_PROMPT"] = "0",
        };

    private static GitResult IsolatedGit(string root, params string[] arguments)
    {
        ProcessResult result = ProcessRunner.Run(
            "git",
            ["-C", root, "-c", "commit.gpgsign=false", "-c", "push.gpgSign=false", .. arguments],
            root,
            environment: IsolatedGitEnvironment);
        return new GitResult(result.ExitCode, result.StdOut.Trim(), result.StdErr.Trim());
    }

    private static void EnsureIsolatedGit(string root, params string[] arguments)
    {
        GitResult result = IsolatedGit(root, arguments);
        if (result.ExitCode != 0)
        {
            throw new FleetException(
                $"git {string.Join(' ', arguments)} failed: {result.Detail}",
                "git_failed");
        }
    }

    private static string? IsolatedGitOut(string root, params string[] arguments)
    {
        GitResult result = IsolatedGit(root, arguments);
        return result.ExitCode == 0 ? result.StdOut : null;
    }

    private static string CreateEmptyTemplateDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "oc-fleet-empty-template-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    // ---------------------------------------------------------------- store

    [Fact]
    public void DeliveryStoreReturnsNullForAMissingRecord()
    {
        // Arrange
        using var repo = new RepoFixture();
        var store = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        DeliveryRecord? missing = store.Get("T-0001");

        // Assert
        Assert.Null(missing);
    }

    [Fact]
    public void DeliveryStoreListsNoRecordsWhenEmpty()
    {
        // Arrange
        using var repo = new RepoFixture();
        var store = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        IReadOnlyList<DeliveryRecord> records = store.All();

        // Assert
        Assert.Empty(records);
    }

    [Fact]
    public void DeliveryStoreRejectsAnInvalidRecord()
    {
        // Arrange
        using var repo = new RepoFixture();
        var store = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        var record = new DeliveryRecord
        {
            TaskId = " ",
            Branch = "fleet/T-0001",
        };

        // Act
        Exception exception = Xunit.Record.Exception(() => store.Save(record));

        // Assert
        FleetException invalid = Assert.IsType<FleetException>(exception);
        Assert.Equal("invalid_params", invalid.Code);
        Assert.Null(store.Get("T-0001"));
        Assert.Empty(store.All());
    }

    [Fact]
    public void DeliveryStoreSavesARecord()
    {
        // Arrange
        using var repo = new RepoFixture();
        var store = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        DeliveryRecord saved = store.Save(Record("T-0001", number: 3));

        // Assert
        Assert.Equal("T-0001", saved.TaskId);
        Assert.Single(store.All());
        Assert.Equal(3, store.Get("T-0001")!.PullRequestNumber);
    }

    [Fact]
    public void DeliveryStoreReplacesAnExistingRecord()
    {
        // Arrange
        using var repo = new RepoFixture();
        var store = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        _ = store.Save(Record("T-0001", number: 3));

        // Act
        DeliveryRecord replaced = store.Save(Record("T-0001", number: 9));

        // Assert
        Assert.Equal(9, replaced.PullRequestNumber);
        Assert.Single(store.All());
        Assert.Equal(9, store.Get("T-0001")!.PullRequestNumber);
    }

    [Fact]
    public void DeliveryStoreRejectsAnUpdateForAMissingRecord()
    {
        // Arrange
        using var repo = new RepoFixture();
        var store = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        Exception exception = Xunit.Record.Exception(() => store.Update("T-9999", item => item));

        // Assert
        FleetException missing = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_missing", missing.Code);
    }

    [Fact]
    public void DeliveryStoreUpdatesAnExistingRecord()
    {
        // Arrange
        using var repo = new RepoFixture();
        var store = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        _ = store.Save(Record("T-0001", number: 3));

        // Act
        DeliveryRecord updated = store.Update("T-0001", item => item with { Merged = true, MergeSha = "merge" });

        // Assert
        Assert.True(updated.Merged);
        Assert.Equal("merge", store.Get("T-0001")!.MergeSha);
    }

    [Fact]
    public void DeliveryStoreRejectsInvalidJson()
    {
        // Arrange
        using var repo = new RepoFixture();
        var path = FleetRoot.DeliveriesPath(repo.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ not json");
        var store = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        Exception exception = Xunit.Record.Exception(() => store.Get("T-0001"));

        // Assert
        FleetException invalid = Assert.IsType<FleetException>(exception);
        Assert.Equal("invalid_deliveries", invalid.Code);
        Assert.Contains(path, invalid.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliveryStoreTreatsANullBookAsEmptyForGet()
    {
        // Arrange
        using var repo = new RepoFixture();
        var path = FleetRoot.DeliveriesPath(repo.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "null");
        var store = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        DeliveryRecord? record = store.Get("T-0001");

        // Assert
        Assert.Null(record);
    }

    [Fact]
    public void DeliveryStoreTreatsANullBookAsEmptyForList()
    {
        // Arrange
        using var repo = new RepoFixture();
        var path = FleetRoot.DeliveriesPath(repo.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "null");
        var store = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        IReadOnlyList<DeliveryRecord> records = store.All();

        // Assert
        Assert.Empty(records);
    }

    [Fact]
    public void DeliveryStoreFailsAfterLockContentionDeadline()
    {
        // Arrange
        using var repo = new RepoFixture();
        var files = new AlwaysLockedFileSystem();
        var store = new FleetDeliveries(repo.Root, TestClocks.Real(), files);

        // Act
        Exception exception = Xunit.Record.Exception(
            () => store.Save(Record("T-0001", number: 1)));

        // Assert
        FleetException locked = Assert.IsType<FleetException>(exception);
        Assert.Equal("deliveries_locked", locked.Code);
        Assert.True(files.CreateDirectoryCalls > 0);
    }

    // ------------------------------------------------------- real adapters

    // External-boundary contract test: it is retained because it exercises the
    // real process adapter against the actual git executable; the fake-port
    // collaboration tests above cover the same branches without spawning.
    [Fact]
    public void SystemDeliveryProcessAdaptsGitAndProviderCommands()
    {
        using var repo = new RepoFixture();
        var process = new SystemDeliveryProcess(TestProcesses.Runner(), new SystemGitProbe());

        var gitAvailable = process.HasCommand("git");
        var missingAvailable = process.HasCommand("oc-fleet-delivery-missing-command");
        GitResult git = process.Git(repo.Root, ["rev-parse", "HEAD"]);
        var output = process.GitOutput(repo.Root, ["rev-parse", "HEAD"]);
        ProcessResult provider = process.Provider("git", repo.Root, ["rev-parse", "HEAD"]);

        Assert.True(gitAvailable);
        Assert.False(missingAvailable);
        Assert.Equal(0, git.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(git.StdOut));
        Assert.False(string.IsNullOrWhiteSpace(output));
        Assert.Equal(0, provider.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(provider.StdOut));
    }

    [Fact]
    public void SystemDeliveryProcessForwardsProviderEffectsThroughTheInjectedProcessPort()
    {
        var process = new RecordingProcessRunner(new ProcessResult(0, "ok", string.Empty));
        var delivery = new SystemDeliveryProcess(process, new SystemGitProbe());

        ProcessResult result = delivery.Provider("gh", "/work/repo", ["pr", "create"]);

        Assert.Equal("ok", result.StdOut);
        ProcessRunCall call = Assert.Single(process.RunCalls);
        Assert.Equal("gh", call.FileName);
        Assert.Equal(["pr", "create"], call.Arguments);
        Assert.Equal("/work/repo", call.WorkingDirectory);
        Assert.Equal(120_000, call.TimeoutMilliseconds);
        Assert.Equal("0", call.Environment!["GIT_TERMINAL_PROMPT"]);
        Assert.Equal("1", call.Environment["GH_PROMPT_DISABLED"]);
    }

    [Fact]
    public void SystemDeliveryProcessAsksTheInjectedProcessPortForCommands()
    {
        RecordingProcessRunner process = new RecordingProcessRunner()
            .Resolves("gh", "/fake/gh")
            .Missing("glab");
        var delivery = new SystemDeliveryProcess(process, new SystemGitProbe());

        Assert.True(delivery.HasCommand("gh"));
        Assert.False(delivery.HasCommand("glab"));
    }

    // ------------------------------------------------------ delivery body gate

    private const string Explanation =
        "Reviewers could not tell why deliveries changed, so delivery now requires an "
        + "explanation of the change. A file list is refused; very short notes are too.";

    [Theory]
    [InlineData(null)]
    [InlineData("## Changes\n\n- src/a.cs\n- src/b.cs")]
    public void DeliverRejectsMissingOrFileListBodyBeforeAnyWrite(string? body)
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, branch: null, reviewCount: 1);
        harness.Approve(id);

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id, "fleet", body));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_body_rejected", error.Code);
        Assert.Empty(harness.Process.ProviderCalls);
        Assert.DoesNotContain(harness.Process.GitCalls, call => call.Contains("push", StringComparison.Ordinal));
        Assert.Null(harness.Store.Get(id));
    }

    [Fact]
    public void DeliverPublishesAndPersistsTheExplanation()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, branch: null, reviewCount: 1);
        harness.Approve(id);
        Script(
            harness.Process,
            Ok("""
                [{"number":42,"url":"https://github.com/acme/repo/pull/42","headRefOid":"reviewed-head","state":"OPEN"}]
                """),
            Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(id, "fleet", Explanation);

        // Assert
        Assert.Equal(Explanation, record.Prose);
        Assert.Equal(Explanation, harness.Store.Get(id)!.Prose);
        Assert.Contains(Explanation, harness.Process.ProviderCalls[1], StringComparison.Ordinal);
    }

    [Fact]
    public void MergeDeliveryRejectsAMissingExplanationBeforeAnyProviderWrite()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        _ = harness.Store.Save(Delivery(id, head: "parent-head", review: "fleet_approved"));
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })));

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.MergeDelivery(id));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_body_rejected", error.Code);
        Assert.All(
            harness.Process.ProviderCalls,
            call => Assert.Contains("pr view", call, StringComparison.Ordinal));
    }

    [Fact]
    public void MergeDeliveryReusesThePersistedExplanationAsTheSquashBody()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        _ = harness.Store.Save(
            Delivery(id, head: "parent-head", review: "fleet_approved") with { Prose = Explanation });
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        // Act
        FleetTask finished = harness.Board.MergeDelivery(id);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
        Assert.Contains(
            harness.Process.ProviderCalls,
            call => call.Contains("pr merge", StringComparison.Ordinal)
                    && call.Contains(Explanation, StringComparison.Ordinal));
    }

    // Test kind: collaboration through the owned delivery process port.
    // A legacy or already-merged delivery must never be stranded by the gate.
    [Fact]
    public void MergeDeliveryFinishesAnAlreadyMergedRequestWithoutStoredProse()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = harness.Store.Save(Delivery(id, merged: true));
        Script(harness.Process, Ok(GithubView(state: "MERGED")));

        // Act
        FleetTask task = harness.Board.MergeDelivery(id);

        // Assert
        Assert.Equal(TaskStatus.Done, task.Status);
    }

    [Fact]
    public void MergeDeliveryFallsBackToAnExplanatoryRequestBodyForALegacyDelivery()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        _ = harness.Store.Save(Delivery(id, head: "parent-head", review: "fleet_approved"));
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") },
                body: Explanation)),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        // Act
        FleetTask finished = harness.Board.MergeDelivery(id);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
        Assert.Contains(
            harness.Process.ProviderCalls,
            call => call.Contains("pr merge", StringComparison.Ordinal)
                    && call.Contains(Explanation, StringComparison.Ordinal));
    }

    [Fact]
    public void MergeDeliveryRejectsALegacyDeliveryWhoseRequestBodyIsAFileList()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        _ = harness.Store.Save(Delivery(id, head: "parent-head", review: "fleet_approved"));
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") },
                body: "## Changes\n\n- src/a.cs\n- src/b.cs")));

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.MergeDelivery(id));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_body_rejected", error.Code);
        Assert.Contains("fleet_deliver", error.Message, StringComparison.Ordinal);
        Assert.Contains("delivery_body", error.Message, StringComparison.Ordinal);
        var call = Assert.Single(harness.Process.ProviderCalls);
        Assert.Contains("pr view", call, StringComparison.Ordinal);
    }

    // Test kind: collaboration through the owned delivery process port. The
    // observed body repeats the subject, lists paths, and adds boilerplate.
    private const string EchoTitle = "docs(testing): split the testing guide into an index and focused pages";

    private static string EchoBody(string title) =>
        "## Summary\n\n" + title + "\n\n## Changes\n\n"
        + string.Join('\n', Enumerable.Range(1, 13).Select(n => $"- docs/testing/page-{n}.md"))
        + "\n\n## Verification\n\nVerification was not required.\n\n"
        + "## Risk\n\nStandard risk: reviewed before merge.";

    [Theory]
    [InlineData(EchoTitle)]
    [InlineData("  DOCS(testing):   split the testing guide into an INDEX and focused pages ")]
    public void DeliverRejectsATitleEchoBodyWithAChangesListBeforeAnyWrite(string echoedTitle)
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, branch: null, reviewCount: 1, title: EchoTitle);
        harness.Approve(id);

        // Act
        Exception exception = Xunit.Record.Exception(
            () => harness.Board.Deliver(id, "fleet", EchoBody(echoedTitle)));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_body_rejected", error.Code);
        Assert.Empty(harness.Process.ProviderCalls);
        Assert.DoesNotContain(harness.Process.GitCalls, call => call.Contains("push", StringComparison.Ordinal));
    }

    // Threshold-sensitive: each title alone clears the default prose minimum,
    // so only the echo exclusion can reject a body that repeats it.
    private const string LongTitle =
        "feat(delivery): reject request bodies that merely repeat the subject line in the summary";

    private const string LongEditedTitle =
        "fix(delivery): refuse summaries that only restate an edited request title before pushing";

    [Fact]
    public void DeliverRejectsABodyThatOnlyRepeatsALongGeneratedTitleBeforeAnyWrite()
    {
        // Arrange
        Assert.True(LongTitle.Length >= new DeliveryBodyConfig().MinProseChars);
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, branch: null, reviewCount: 1, title: LongTitle);
        harness.Approve(id);

        // Act
        Exception exception = Xunit.Record.Exception(
            () => harness.Board.Deliver(id, "fleet", "## Summary\n\n" + LongTitle));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_body_rejected", error.Code);
        Assert.Empty(harness.Process.ProviderCalls);
        Assert.DoesNotContain(harness.Process.GitCalls, call => call.Contains("push", StringComparison.Ordinal));
    }

    [Fact]
    public void DeliverRejectsABodyThatOnlyRepeatsAnUncachedEditedRequestTitleBeforePushOrEdit()
    {
        // Arrange
        Assert.True(LongEditedTitle.Length >= new DeliveryBodyConfig().MinProseChars);
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, branch: null, reviewCount: 1, title: LongTitle);
        harness.Approve(id);
        Script(
            harness.Process,
            Ok(
                "[{\"number\":42,\"url\":\"https://github.com/acme/repo/pull/42\","
                + "\"headRefOid\":\"reviewed-head\",\"state\":\"OPEN\",\"title\":\""
                + LongEditedTitle + "\"}]"));

        // Act
        Exception exception = Xunit.Record.Exception(
            () => harness.Board.Deliver(id, "fleet", "## Summary\n\n" + LongEditedTitle));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_body_rejected", error.Code);
        var call = Assert.Single(harness.Process.ProviderCalls);
        Assert.Contains("pr list", call, StringComparison.Ordinal);
        Assert.DoesNotContain(harness.Process.GitCalls, git => git.Contains("push", StringComparison.Ordinal));
    }

    // Test kind: collaboration. A failed live request lookup must abort Deliver
    // before any push or saved state, for both providers.
    [Theory]
    [InlineData("github", "gh pr list")]
    [InlineData("gitlab", "glab mr list")]
    public void DeliverFailsClosedWhenTheLiveRequestLookupFails(string provider, string command)
    {
        // Arrange
        using var harness = new Harness(
            remoteUrl: provider == "gitlab" ? GitlabRemote : GithubRemote,
            enforceBody: true);
        var id = harness.NewTask(harness.Worktree, branch: null, reviewCount: 1, title: LongTitle);
        harness.Approve(id);
        Script(harness.Process, Fail("provider unavailable"));

        // Act
        Exception exception = Xunit.Record.Exception(
            () => harness.Board.Deliver(id, "fleet", "## Summary\n\n" + LongEditedTitle));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_lookup_failed", error.Code);
        Assert.Contains("provider unavailable", error.Message, StringComparison.Ordinal);
        var call = Assert.Single(harness.Process.ProviderCalls);
        Assert.Contains(command, call, StringComparison.Ordinal);
        Assert.DoesNotContain(harness.Process.GitCalls, git => git.Contains("push", StringComparison.Ordinal));
        Assert.Null(harness.Store.Get(id));
    }

    // Test kind: collaboration. A lookup failure for a stacked child awaiting
    // a retarget must abort before the rebase, push, or any saved-state change.
    [Fact]
    public void DeliverLeavesAStackedChildRecordUnchangedWhenTheLookupFails()
    {
        // Arrange
        using var harness = new Harness();
        var child = StackedChildAwaitingRetarget(harness);
        harness.Approve(child);
        DeliveryRecord? before = harness.Store.Get(child);
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => "reviewed-head",
            _ => null,
        };
        Script(harness.Process, Fail("provider unavailable"));

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(child));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_lookup_failed", error.Code);
        Assert.Equal(before, harness.Store.Get(child));
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            git => git.Contains("rebase", StringComparison.Ordinal)
                || git.Contains("push", StringComparison.Ordinal));
        Assert.Equal(0, RetargetEvents(harness, child));
    }

    // Test kind: collaboration. Discovery keeps the null lookup contract.
    [Theory]
    [InlineData("github")]
    [InlineData("gitlab")]
    public void RefreshDeliveryStillReportsMissingWhenTheDiscoveryLookupFails(string provider)
    {
        // Arrange
        using var harness = new Harness(remoteUrl: provider == "gitlab" ? GitlabRemote : GithubRemote);
        var id = harness.NewTask(harness.Worktree);
        Script(harness.Process, Fail("provider unavailable"));

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.RefreshDelivery(id));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_missing", error.Code);
    }

    [Fact]
    public void MergeDeliveryRejectsAStoredTitleEchoBodyBeforeAnyProviderWrite()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, headSha: null, title: EchoTitle);
        _ = harness.Store.Save(
            Delivery(id, head: "parent-head", review: "fleet_approved") with { Prose = EchoBody(EchoTitle) });
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })));

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.MergeDelivery(id));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_body_rejected", error.Code);
        var call = Assert.Single(harness.Process.ProviderCalls);
        Assert.Contains("pr view", call, StringComparison.Ordinal);
    }

    [Fact]
    public void MergeDeliveryRejectsALegacyTitleEchoRequestBodyUsingTheEditedRequestTitle()
    {
        // Arrange
        const string edited = LongEditedTitle;
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, headSha: null, title: EchoTitle);
        _ = harness.Store.Save(Delivery(id, head: "parent-head", review: "fleet_approved"));
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") },
                title: edited,
                body: EchoBody(edited))));

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.MergeDelivery(id));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_body_rejected", error.Code);
        var call = Assert.Single(harness.Process.ProviderCalls);
        Assert.Contains("pr view", call, StringComparison.Ordinal);
    }

    [Fact]
    public void MergeDeliverySendsTheCheckedProseUnchangedAsTheGithubSquashBody()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, headSha: null, title: EchoTitle);
        _ = harness.Store.Save(
            Delivery(id, head: "parent-head", review: "fleet_approved") with { Prose = Explanation });
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        // Act
        _ = harness.Board.MergeDelivery(id);

        // Assert
        var merge = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("pr merge", StringComparison.Ordinal));
        Assert.EndsWith(
            "--subject " + EchoTitle + " --body " + Explanation,
            merge,
            StringComparison.Ordinal);
    }

    [Fact]
    public void MergeDeliveryNormalizesAPreservedRequestTitleIntoAConventionalSquashSubject()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, headSha: null, title: EchoTitle);
        _ = harness.Store.Save(
            Delivery(id, head: "parent-head", review: "fleet_approved") with { Prose = Explanation });
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") },
                title: "Refine merge subjects",
                body: Explanation)),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        // Act
        _ = harness.Board.MergeDelivery(id);

        // Assert
        var merge = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("pr merge", StringComparison.Ordinal));
        Assert.Contains("--subject chore: Refine merge subjects --body", merge, StringComparison.Ordinal);
    }

    [Fact]
    public void MergeDeliveryRejectsALegacyRequestBodyCarryingAPlaceholderBeforeAnyWrite()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, headSha: null, title: EchoTitle);
        _ = harness.Store.Save(Delivery(id, head: "parent-head", review: "fleet_approved"));
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") },
                body: Explanation + " <redacted>")));

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.MergeDelivery(id));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_body_rejected", error.Code);
        var call = Assert.Single(harness.Process.ProviderCalls);
        Assert.Contains("pr view", call, StringComparison.Ordinal);
    }

    [Fact]
    public void MergeDeliveryRejectsStoredProseCarryingAPlaceholderBeforeAnyWrite()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, headSha: null, title: EchoTitle);
        _ = harness.Store.Save(
            Delivery(id, head: "parent-head", review: "fleet_approved")
                with
            { Prose = Explanation + " <redacted>" });
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })));

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.MergeDelivery(id));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_unsafe", error.Code);
        var call = Assert.Single(harness.Process.ProviderCalls);
        Assert.Contains("pr view", call, StringComparison.Ordinal);
    }

    [Fact]
    public void MergeDeliverySendsTheCheckedProseUnchangedAsTheGitlabSquashMessage()
    {
        // Arrange
        using var harness = new Harness(remoteUrl: GitlabRemote, enforceBody: true);
        var id = harness.NewTask(harness.Worktree, headSha: null, title: EchoTitle);
        _ = harness.Store.Save(Delivery(id, provider: "gitlab") with { Prose = Explanation });
        Script(
            harness.Process,
            Ok(GitlabView(
                headPipeline: Pipeline("success"),
                approvedBy: new object[] { new Dictionary<string, object?> { ["username"] = "alice" } })),
            Ok(),
            Ok(),
            Ok(GitlabView(state: "merged")));

        // Act
        _ = harness.Board.MergeDelivery(id);

        // Assert
        var merge = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("mr merge", StringComparison.Ordinal));
        Assert.Contains(
            "--squash-message " + EchoTitle + "\n\n" + Explanation + " --remove-source-branch",
            merge,
            StringComparison.Ordinal);
    }

    // Test kind: collaboration through the owned delivery process port.
    // A retarget without a valid stored explanation keeps the published body.
    [Fact]
    public void RefreshDeliveryRetargetKeepsTheExistingBodyWhenNoExplanationWasStored()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));
        const string title = "fix(delivery): keep the published body";
        const string body = "## Changes\n\n- src/a.cs\n- src/b.cs";
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView(title: title, body: body)),
            Ok(),
            Ok(GithubView(title: title, body: body)));

        // Act
        _ = harness.Board.RefreshDelivery(child);

        // Assert
        var edit = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr edit 9", StringComparison.Ordinal));
        Assert.Contains("--base main", edit, StringComparison.Ordinal);
        Assert.DoesNotContain("--body", edit, StringComparison.Ordinal);
    }

    // Test kind: collaboration through the owned delivery process port.
    // A retarget that keeps the body must not publish a generated file list
    // over an existing body that is itself unpublishable.
    [Fact]
    public void RefreshDeliveryRetargetFailsClosedWhenTheKeptBodyIsNotPublishable()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));
        const string title = "fix(delivery): keep the published body";
        var body = "Details live in " + child + " on branch fleet/" + child + ".";
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView(title: title, body: body)),
            Ok(),
            Ok(GithubView(title: title, body: body)));

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.RefreshDelivery(child));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_body_rejected", error.Code);
        Assert.DoesNotContain(harness.Process.ProviderCalls, call => call.Contains("--body", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------- deliver

    [Fact]
    public void DeliverReusesExistingGithubPullRequest()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, branch: null, reviewCount: 1);
        harness.Approve(id);
        Script(
            harness.Process,
            Ok("""
                [{"number":42,"url":"https://github.com/acme/repo/pull/42","headRefOid":"reviewed-head","state":"OPEN"}]
                """),
            Ok());

        DeliveryRecord record = harness.Board.Deliver(id);

        Assert.Equal(id, record.TaskId);
        Assert.Equal("github", record.Provider);
        Assert.Equal("fleet/" + id, record.Branch);
        Assert.Equal("main", record.BaseBranch);
        Assert.Equal(42, record.PullRequestNumber);
        Assert.Equal("https://github.com/acme/repo/pull/42", record.Url);
        Assert.Equal(Head, record.HeadSha);
        Assert.NotNull(record.PushedAt);
        Assert.NotNull(record.UpdatedAt);
        Assert.Null(record.LastError);
        Assert.Contains("gh pr list", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.Contains("gh pr edit 42", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.Contains("push -u origin fleet/" + id, harness.Process.GitCalls);
        Assert.Equal(42, harness.Store.Get(id)!.PullRequestNumber);
    }

    // Test kind: contract fixture for the public title/body generated for a new
    // request. Literal placeholders and legacy template instructions must not
    // reach the provider command.
    [Fact]
    public void DeliverCreatesCleanPublicTextWithoutPlaceholdersOrTemplateInstructions()
    {
        // Arrange
        using var harness = new Harness();
        var id = harness.NewTask(
            harness.Worktree,
            title: "T-0001: Find and fix the source of [redacted] artifacts in commit messages and PR text",
            body: "internal body with [redacted] and T-0001",
            touches: ["src/feature.cs"]);
        Script(
            harness.Process,
            Ok("[]"),
            Ok("https://github.com/acme/repo/pull/17\n"));

        // Act
        DeliveryRecord record = harness.Board.Deliver(id);

        // Assert
        Assert.Equal(17, record.PullRequestNumber);
        var create = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.StartsWith("gh pr create", StringComparison.Ordinal));
        Assert.Contains(
            "--title chore: Find and fix the source of artifacts in commit messages and PR text",
            create,
            StringComparison.Ordinal);
        Assert.DoesNotContain("[redacted]", create, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Intended touches", create, StringComparison.Ordinal);
        Assert.DoesNotContain("internal body", create, StringComparison.Ordinal);
        Assert.Contains("- src/feature.cs", create, StringComparison.Ordinal);
    }

    // Test kind: collaboration test through the owned delivery process port.
    // A clean maintainer-edited title and body on a reused request are kept.
    [Theory]
    [InlineData("github")]
    [InlineData("gitlab")]
    public void DeliverPreservesCleanExistingRequestText(string provider)
    {
        // Arrange
        var isGitlab = provider == "gitlab";
        using var harness = new Harness(remoteUrl: isGitlab ? GitlabRemote : GithubRemote);
        var id = harness.NewTask(harness.Worktree, touches: ["src/feature.cs"]);
        const string title = "fix(delivery): preserve clean public text";
        const string body = "## Summary\n\nClean maintainer-edited body.";
        var existing = isGitlab
            ? GitlabFind(42, baseBranch: "main", title: title, description: body)
            : GithubFind(42, baseBranch: "main", title: title, body: body);
        Script(harness.Process, Ok(existing));

        // Act
        DeliveryRecord record = harness.Board.Deliver(id);

        // Assert
        Assert.Equal(42, record.PullRequestNumber);
        var call = Assert.Single(harness.Process.ProviderCalls);
        Assert.DoesNotContain(" edit ", call, StringComparison.Ordinal);
        Assert.DoesNotContain(" update ", call, StringComparison.Ordinal);
    }

    // Test kind: collaboration test through the owned delivery process port.
    // Only the field that is missing, unsafe, or template text is replaced.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void DeliverRewritesOnlyDirtyPublicTextFields(bool dirtyTitle, bool dirtyBody)
    {
        // Arrange
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, touches: ["src/feature.cs"]);
        const string cleanTitle = "fix(delivery): preserve clean public text";
        const string cleanBody = "## Summary\n\nClean maintainer-edited body.";
        var existingTitle = dirtyTitle ? "chore: old [redacted] title" : cleanTitle;
        var existingBody = dirtyBody
            ? "## Changes\nIntended touches (not a final diff; the delivered diff may include different files):"
            : cleanBody;
        Script(
            harness.Process,
            Ok(GithubFind(42, baseBranch: "main", title: existingTitle, body: existingBody)),
            Ok());

        // Act
        _ = harness.Board.Deliver(id);

        // Assert
        var editCalls = harness.Process.ProviderCalls
            .Where(call => call.Contains("gh pr edit 42", StringComparison.Ordinal))
            .ToArray();
        var edit = Assert.Single(editCalls);
        Assert.Equal(dirtyTitle, edit.Contains("--title", StringComparison.Ordinal));
        Assert.Equal(dirtyBody, edit.Contains("--body", StringComparison.Ordinal));
        Assert.DoesNotContain("[redacted]", edit, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Intended touches", edit, StringComparison.Ordinal);
        if (dirtyTitle)
        {
            Assert.Contains("--title chore: delivery coverage", edit, StringComparison.Ordinal);
        }

        if (dirtyBody)
        {
            Assert.Contains("- src/feature.cs", edit, StringComparison.Ordinal);
            Assert.Contains("## Summary\n\nchore: delivery coverage", edit, StringComparison.Ordinal);
            if (!dirtyTitle)
            {
                Assert.DoesNotContain("--title", edit, StringComparison.Ordinal);
                Assert.DoesNotContain("## Summary\n\n" + cleanTitle, edit, StringComparison.Ordinal);
            }
        }
    }

    // Test kind: contract fixture for reused request text carrying any literal
    // placeholder form in any letter case. Such text is not clean public text
    // and both fields are replaced with freshly composed public text.
    [Theory]
    [InlineData("[Redacted]")]
    [InlineData("<redacted>")]
    [InlineData("<REDACTED>")]
    public void DeliverRewritesExistingRequestContainingAnyPlaceholderForm(string placeholder)
    {
        // Arrange
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, touches: ["src/feature.cs"]);
        Script(
            harness.Process,
            Ok(GithubFind(
                42,
                baseBranch: "main",
                title: "fix(delivery): keep " + placeholder + " out",
                body: "## Summary\n\nClean body with " + placeholder)),
            Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(id);

        // Assert
        Assert.Equal(42, record.PullRequestNumber);
        var edit = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr edit 42", StringComparison.Ordinal));
        Assert.Contains("--title chore: delivery coverage", edit, StringComparison.Ordinal);
        Assert.Contains("--body", edit, StringComparison.Ordinal);
        Assert.Contains("- src/feature.cs", edit, StringComparison.Ordinal);
        Assert.DoesNotContain("redacted", edit, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DeliverForcePushesABranchRebasedAfterReview()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, reviewCount: 1);
        harness.Approve(id);
        var branch = "fleet/" + id;
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => Head,
            _ => null,
        };
        harness.Process.GitHandler = (_, arguments) => arguments[0] switch
        {
            "ls-remote" => new GitResult(
                0,
                "old-remote-head\trefs/heads/" + branch + "\n",
                string.Empty),
            "merge-base" => new GitResult(1, string.Empty, string.Empty),
            _ => new GitResult(0, string.Empty, string.Empty),
        };
        Script(harness.Process, Ok(GithubFind(42)), Ok());

        DeliveryRecord record = harness.Board.Deliver(id);

        Assert.Equal(Head, record.HeadSha);
        Assert.Contains(
            "ls-remote --heads origin " + branch,
            harness.Process.GitCalls);
        Assert.Contains(
            "merge-base --is-ancestor old-remote-head HEAD",
            harness.Process.GitCalls);
        Assert.Contains(
            "push --force-with-lease=refs/heads/" + branch + ":old-remote-head -u origin " + branch,
            harness.Process.GitCalls);
    }

    [Fact]
    public void DeliverPushesANewRemoteBranchWithAPlainUpstreamPush()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        var branch = "fleet/" + id;
        harness.Process.GitHandler = (_, _) => new GitResult(0, string.Empty, string.Empty);
        Script(harness.Process, Ok(GithubFind(42)), Ok());

        DeliveryRecord record = harness.Board.Deliver(id);

        Assert.Equal(Head, record.HeadSha);
        Assert.Contains(
            "ls-remote --heads origin " + branch,
            harness.Process.GitCalls);
        Assert.Contains("push -u origin " + branch, harness.Process.GitCalls);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.Contains("merge-base", StringComparison.Ordinal));
    }

    // ------------------------------------------------------ stacked delivery

    [Fact]
    public void DeliverStacksChildRequestOnParentBranch()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        Script(
            harness.Process,
            Ok("[]"),
            Ok("https://github.com/acme/repo/pull/31\n"));

        DeliveryRecord record = harness.Board.Deliver(child);

        Assert.Equal("fleet/" + parent, record.BaseBranch);
        Assert.Equal(parent, record.StackParentId);
        Assert.Equal(2, record.StackOrder);
        Assert.Null(record.BaseBranchOverride);
        Assert.Contains(
            "--base fleet/" + parent,
            harness.Process.ProviderCalls[1],
            StringComparison.Ordinal);
        DeliveryRecord saved = harness.Store.Get(child)!;
        Assert.Equal("fleet/" + parent, saved.BaseBranch);
        Assert.Equal(parent, saved.StackParentId);
        Assert.Equal(2, saved.StackOrder);
    }

    [Fact]
    public void DeliverReusedStackedRequestKeepsItsCurrentBase()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Review, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        Script(
            harness.Process,
            Ok(GithubFind(42, baseBranch: "fleet/" + parent)),
            Ok());

        DeliveryRecord record = harness.Board.Deliver(child);

        Assert.Equal(42, record.PullRequestNumber);
        Assert.Equal("fleet/" + parent, record.BaseBranch);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
        Assert.DoesNotContain("--base", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.DoesNotContain(
            "gh pr create",
            string.Join('\n', harness.Process.ProviderCalls),
            StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverAfterParentMergeRebasesAndRetargetsChildRequest()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(
            parent,
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));
        var heads = new Queue<string>(["reviewed-head", "rebased-head"]);
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => heads.Dequeue(),
            _ => null,
        };
        Script(
            harness.Process,
            Ok(GithubFind(9, baseBranch: "fleet/" + parent)),
            Ok());

        DeliveryRecord record = harness.Board.Deliver(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Null(record.StackOrder);
        Assert.Equal("rebased-head", record.HeadSha);
        Assert.Contains("fetch origin main", harness.Process.GitCalls);
        Assert.Contains("merge-base --is-ancestor parent-head HEAD", harness.Process.GitCalls);
        Assert.Contains("rebase --onto origin/main parent-head", harness.Process.GitCalls);
        Assert.Contains(
            "push -u origin fleet/" + child,
            harness.Process.GitCalls);
        Assert.Contains("--base main", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        DeliveryRecord saved = harness.Store.Get(child)!;
        Assert.Equal("main", saved.BaseBranch);
        Assert.Null(saved.StackParentId);
        Assert.Equal("rebased-head", saved.HeadSha);
        Assert.Equal("rebased-head", harness.Board.GetTask(child).HeadSha);
    }

    [Fact]
    public void DeliverRebasesOnlyChildCommitsWhenTheStackParentWasCancelled()
    {
        // Arrange
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Cancelled, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head"));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent) with { StackBaseSha = "cut-point" });
        var heads = new Queue<string>(["reviewed-head", "rebased-head"]);
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => heads.Dequeue(),
            _ => null,
        };
        Script(
            harness.Process,
            Ok(GithubFind(9, baseBranch: "fleet/" + parent)),
            Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(child);

        // Assert
        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Equal("rebased-head", record.HeadSha);
        Assert.Contains("rebase --onto origin/main cut-point", harness.Process.GitCalls);
        Assert.Contains("push -u origin fleet/" + child, harness.Process.GitCalls);
        Assert.Contains("--base main", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.Equal("main", harness.Store.Get(child)!.BaseBranch);
    }

    [Fact]
    public void DeliverRetargetsFromTheHeadOfACancelledParentWithNoRecordedCutPoint()
    {
        // Arrange
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Cancelled, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head"));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));
        var heads = new Queue<string>(["reviewed-head", "rebased-head"]);
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => heads.Dequeue(),
            _ => null,
        };
        Script(
            harness.Process,
            Ok(GithubFind(9, baseBranch: "fleet/" + parent)),
            Ok());

        // Act
        _ = harness.Board.Deliver(child);

        // Assert
        Assert.Contains("rebase --onto origin/main parent-head", harness.Process.GitCalls);
    }

    [Fact]
    public void DeliverRetargetsACancelledParentWithoutDeliveryStateFromTheRecordedCutPoint()
    {
        // Arrange
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Cancelled, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent) with { StackBaseSha = "cut-point" });
        var heads = new Queue<string>(["reviewed-head", "rebased-head"]);
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => heads.Dequeue(),
            _ => null,
        };
        Script(
            harness.Process,
            Ok(GithubFind(9, baseBranch: "fleet/" + parent)),
            Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(child);

        // Assert
        Assert.Equal("main", record.BaseBranch);
        Assert.Contains("rebase --onto origin/main cut-point", harness.Process.GitCalls);
    }

    [Fact]
    public void DeliverFailsBeforeAnyRewriteWhenACancelledParentLeavesNoCutPoint()
    {
        // Arrange
        using var harness = new Harness();
        Script(harness.Process, Ok("[]"));
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Cancelled, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => "reviewed-head",
            _ => null,
        };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        // Assert
        Assert.Equal("delivery_parent_unknown", error.Code);
        AssertNoRetargetWrite(harness);
    }

    [Fact]
    public void DeliverResumesAnInterruptedRetargetWithoutReplayingTheRebase()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(
            parent,
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(
            StackedDelivery(child, parent) with
            {
                PendingRetargetHeadSha = "rebased-head",
                PendingRetargetBaseBranch = "main",
            });
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => "rebased-head",
            _ => null,
        };
        Script(
            harness.Process,
            Ok(GithubFind(9, baseBranch: "fleet/" + parent)),
            Ok());

        DeliveryRecord record = harness.Board.Deliver(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Null(record.PendingRetargetHeadSha);
        Assert.Null(record.PendingRetargetBaseBranch);
        Assert.Equal("rebased-head", record.HeadSha);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("fetch", StringComparison.Ordinal)
                    || call.StartsWith("rebase", StringComparison.Ordinal));
        Assert.Contains(
            "push -u origin fleet/" + child,
            harness.Process.GitCalls);
        Assert.Contains("--base main", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.Equal(1, RetargetEvents(harness, child));
        DeliveryRecord saved = harness.Store.Get(child)!;
        Assert.Null(saved.PendingRetargetHeadSha);
        Assert.Null(saved.PendingRetargetBaseBranch);
        Assert.Equal("rebased-head", saved.HeadSha);
        Assert.Equal("rebased-head", harness.Board.GetTask(child).HeadSha);
    }

    [Fact]
    public void DeliverSkipsRebaseWhenTheChildAlreadyDroppedParentCommits()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));
        harness.Process.GitHandler = (_, arguments) =>
            arguments[0] == "merge-base" && arguments[2] == "parent-head"
                ? new GitResult(1, string.Empty, string.Empty)
                : new GitResult(0, string.Empty, string.Empty);
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "main")), Ok());

        DeliveryRecord record = harness.Board.Deliver(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Contains("merge-base --is-ancestor origin/main HEAD", harness.Process.GitCalls);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("rebase --onto", StringComparison.Ordinal));
        Assert.Contains(
            "push -u origin fleet/" + child,
            harness.Process.GitCalls);
    }

    [Fact]
    public void DeliverUsesAnExplicitBaseOverride()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Review, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(new DeliveryRecord
        {
            TaskId = child,
            Branch = "fleet/" + child,
            Provider = "github",
            BaseBranch = "release",
            BaseBranchOverride = "release",
            StackParentId = parent,
            StackOrder = 2,
            PullRequestNumber = 12,
            HeadSha = Head,
        });
        Script(
            harness.Process,
            Ok("[]"),
            Ok("https://github.com/acme/repo/pull/41\n"));

        DeliveryRecord record = harness.Board.Deliver(child);

        Assert.Equal("release", record.BaseBranch);
        Assert.Equal("release", record.BaseBranchOverride);
        Assert.Equal(parent, record.StackParentId);
        Assert.Contains("--base release", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverRerunWithoutRemoteBaseKeepsTheRecordedBase()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Review, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head"));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));
        Script(harness.Process, Ok(GithubFind(9)), Ok());

        DeliveryRecord record = harness.Board.Deliver(child);

        Assert.Equal("fleet/" + parent, record.BaseBranch);
        Assert.Equal(parent, record.StackParentId);
        Assert.DoesNotContain("--base", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverRetargetsAnOverriddenStackAfterTheParentMerges()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(
            parent,
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(new DeliveryRecord
        {
            TaskId = child,
            Branch = "fleet/" + child,
            Provider = "github",
            BaseBranch = "dev",
            BaseBranchOverride = "dev",
            StackParentId = parent,
            StackOrder = 2,
            PullRequestNumber = 9,
            Url = "https://github.com/acme/repo/pull/9",
            HeadSha = Head,
        });
        var heads = new Queue<string>([Head, "rebased-head"]);
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => heads.Dequeue(),
            _ => null,
        };
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "dev")), Ok());

        DeliveryRecord record = harness.Board.Deliver(child);

        Assert.Equal("dev", record.BaseBranch);
        Assert.Equal("dev", record.BaseBranchOverride);
        Assert.Null(record.StackParentId);
        Assert.Null(record.StackOrder);
        Assert.Equal("rebased-head", record.HeadSha);
        Assert.Contains("fetch origin dev", harness.Process.GitCalls);
        Assert.Contains("rebase --onto origin/dev parent-head", harness.Process.GitCalls);
        Assert.Contains(
            "push -u origin fleet/" + child,
            harness.Process.GitCalls);
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    [Fact]
    public void DeliverRebasesAGrandchildFromItsRecordedStackBase()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "middle");
        _ = harness.Store.Save(Delivery(
            parent,
            head: "middle-new-head",
            merged: true));
        var grandchild = harness.NewTask(
            harness.Worktree,
            branch: null,
            title: "leaf",
            parentId: parent);
        _ = harness.Store.Save(new DeliveryRecord
        {
            TaskId = grandchild,
            Branch = "fleet/" + grandchild,
            Provider = "github",
            BaseBranch = "fleet/" + parent,
            StackParentId = parent,
            StackOrder = 3,
            StackBaseSha = "middle-old-head",
            PullRequestNumber = 9,
            Url = "https://github.com/acme/repo/pull/9",
            HeadSha = Head,
        });
        var heads = new Queue<string>([Head, "grandchild-head"]);
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => heads.Dequeue(),
            _ => null,
        };
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "fleet/" + parent)), Ok());

        DeliveryRecord record = harness.Board.Deliver(grandchild);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Null(record.StackBaseSha);
        Assert.Contains(
            "rebase --onto origin/main middle-old-head",
            harness.Process.GitCalls);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.Contains("middle-new-head", StringComparison.Ordinal));
    }

    [Fact]
    public void StatusSummaryIncludesDeliveryBaseAndStackMetadata()
    {
        // Arrange
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));

        // Act
        BoardStatus summary = harness.Board.StatusSummary();

        // Assert
        DeliveryPendingTask pending = Assert.Single(summary.DeliveryPending);
        Assert.Equal("fleet/" + parent, pending.BaseBranch);
        Assert.Equal(parent, pending.StackParentId);
        Assert.Equal(2, pending.StackOrder);
    }

    [Fact]
    public void DeliverFailsWhenStackParentDeliveryIsMissing()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Blocked, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(child));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("delivery_parent_unavailable", error.Code);
        Assert.Contains(parent, error.Message, StringComparison.Ordinal);
        Assert.Contains("no delivery state", error.Message, StringComparison.Ordinal);
        Assert.Contains("fleet_deliver", error.Message, StringComparison.Ordinal);
        Assert.Contains("base_branch", error.Message, StringComparison.Ordinal);
        AssertNoParentWrite(harness);
    }

    [Fact]
    public void DeliverAbortsAFailedRebaseAndFailsClosed()
    {
        using var harness = new Harness();
        var child = StackedChildAwaitingRetarget(harness);
        Script(harness.Process, Ok("[]"));
        harness.Process.GitHandler = (_, arguments) =>
            arguments[0] == "rebase" && arguments[1] != "--abort"
                ? new GitResult(1, string.Empty, "conflict")
                : new GitResult(0, string.Empty, string.Empty);

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(child));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("delivery_rebase_failed", error.Code);
        Assert.Contains("conflict", error.Message, StringComparison.Ordinal);
        Assert.Contains("rebase --abort", harness.Process.GitCalls);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("push", StringComparison.Ordinal));
    }

    [Fact]
    public void DeliverRetargetsGitlabChildRequestToConfiguredBase()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(
            parent,
            provider: "gitlab",
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent, provider: "gitlab"));
        Script(
            harness.Process,
            Ok(GitlabFind(9, baseBranch: "fleet/" + parent)),
            Ok());

        DeliveryRecord record = harness.Board.Deliver(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Contains(
            "--target-branch main",
            harness.Process.ProviderCalls[1],
            StringComparison.Ordinal);
    }

    // ------------------------------------------------- refresh stack retarget

    [Fact]
    public void RefreshDeliveryRetargetsAStackedChildAfterItsParentMerges()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()),
            Ok(),
            Ok(GithubView()));

        DeliveryRecord record = harness.Board.RefreshDelivery(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Null(record.StackOrder);
        Assert.Null(record.StackBaseSha);
        Assert.Equal(Head, record.HeadSha);
        DeliveryRecord saved = harness.Store.Get(child)!;
        Assert.Equal("main", saved.BaseBranch);
        Assert.Null(saved.StackParentId);
        Assert.Null(saved.StackOrder);
        Assert.Null(saved.StackBaseSha);
        Assert.Contains("gh pr view 7", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.Contains("gh pr view 9", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.Contains("gh pr edit 9", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
        Assert.Contains("--base main", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
        Assert.Contains("gh pr view 9", harness.Process.ProviderCalls[3], StringComparison.Ordinal);
        Assert.Contains("fetch origin main", harness.Process.GitCalls);
        Assert.Contains("merge-base --is-ancestor parent-head HEAD", harness.Process.GitCalls);
        Assert.Contains("rebase --onto origin/main parent-head", harness.Process.GitCalls);
        Assert.Contains(
            "push -u origin fleet/" + child,
            harness.Process.GitCalls);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr create", StringComparison.Ordinal));
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    // Test kind: collaboration test through the owned delivery process port.
    // A refresh retarget moves the base while keeping clean edited public text.
    [Fact]
    public void RefreshDeliveryRetargetPreservesCleanEditedRequestText()
    {
        // Arrange
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));
        const string title = "fix(delivery): preserve clean public text";
        const string body = "## Summary\n\nClean maintainer-edited body.";
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView(title: title, body: body)),
            Ok(),
            Ok(GithubView(title: title, body: body)));

        // Act
        DeliveryRecord record = harness.Board.RefreshDelivery(child);

        // Assert
        Assert.Equal("main", record.BaseBranch);
        var edit = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr edit 9", StringComparison.Ordinal));
        Assert.Contains("--base main", edit, StringComparison.Ordinal);
        Assert.DoesNotContain("--title", edit, StringComparison.Ordinal);
        Assert.DoesNotContain("--body", edit, StringComparison.Ordinal);
        Assert.DoesNotContain("[redacted]", edit, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Intended touches", edit, StringComparison.Ordinal);
    }

    [Fact]
    public void RefreshDeliveryRetargetsAGitlabChildAfterItsParentMerges()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(
            parent,
            provider: "gitlab",
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent, provider: "gitlab"));
        Script(
            harness.Process,
            Ok(GitlabView(state: "merged", sha: "parent-head")),
            Ok(GitlabView()),
            Ok(),
            Ok(GitlabView()));

        DeliveryRecord record = harness.Board.RefreshDelivery(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Contains("glab mr view 7", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.Contains("glab mr view 9", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.Contains("glab mr update 9", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
        Assert.Contains("--target-branch main", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryDoesNotRetargetAChildWhoseParentIsStillOpen()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Review, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head"));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));
        Script(harness.Process, Ok(GithubView()), Ok(GithubView()));

        DeliveryRecord record = harness.Board.RefreshDelivery(child);

        Assert.Equal("fleet/" + parent, record.BaseBranch);
        Assert.Equal(parent, record.StackParentId);
        Assert.Equal(2, record.StackOrder);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains(" edit ", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("fetch", StringComparison.Ordinal)
                    || call.StartsWith("rebase", StringComparison.Ordinal)
                    || call.StartsWith("push", StringComparison.Ordinal));
        Assert.Equal(0, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryRetargetsAChildWhoseMergedParentTaskIsGone()
    {
        using var harness = new Harness();
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child");
        _ = harness.Store.Save(StackedDelivery(child, "T-9999"));
        _ = harness.Store.Save(Delivery("T-9999", head: "parent-head", merged: true));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()),
            Ok(),
            Ok(GithubView()));

        DeliveryRecord record = harness.Board.RefreshDelivery(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Contains("gh pr edit 9", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
        Assert.Contains("--base main", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
        Assert.Contains("rebase --onto origin/main parent-head", harness.Process.GitCalls);
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryLeavesAnOutOfBandMergedChildRequestAlone()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView(state: "MERGED", headRefOid: Head)));

        DeliveryRecord record = harness.Board.RefreshDelivery(child);

        Assert.True(record.Merged);
        Assert.Equal("fleet/" + parent, record.BaseBranch);
        Assert.Equal(parent, record.StackParentId);
        Assert.Equal(Head, harness.Board.GetTask(child).HeadSha);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
        AssertNoRetargetWrite(harness);
        Assert.Equal(0, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryLeavesAnOutOfBandClosedChildRequestAlone()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView(state: "CLOSED")));

        DeliveryRecord record = harness.Board.RefreshDelivery(child);

        Assert.True(record.Closed);
        Assert.False(record.Merged);
        Assert.Equal("fleet/" + parent, record.BaseBranch);
        Assert.Equal(parent, record.StackParentId);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
        AssertNoRetargetWrite(harness);
        Assert.Equal(0, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryRetargetsFromTheRecordedStackBaseSha()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(
            StackedDelivery(child, parent) with { StackBaseSha = "cut-point" });
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()),
            Ok(),
            Ok(GithubView()));

        DeliveryRecord record = harness.Board.RefreshDelivery(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Contains("merge-base --is-ancestor cut-point HEAD", harness.Process.GitCalls);
        Assert.Contains("rebase --onto origin/main cut-point", harness.Process.GitCalls);
        Assert.DoesNotContain("rebase --onto origin/main parent-head", harness.Process.GitCalls);
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryFailsWhenAStackedChildHasNoWorktreeToRetarget()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(null, branch: null, title: "child");
        _ = harness.Store.Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()));

        Exception exception = Xunit.Record.Exception(() => harness.Board.RefreshDelivery(child));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("no_worktree", error.Code);
        Assert.Empty(harness.Process.GitCalls);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
    }

    [Fact]
    public void RefreshDeliveryFailsWhenTheStackedChildWorktreeIsMissing()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(
            Path.Combine(harness.Root, "removed-worktree"),
            branch: null,
            title: "child");
        _ = harness.Store.Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()));

        Exception exception = Xunit.Record.Exception(() => harness.Board.RefreshDelivery(child));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("no_worktree", error.Code);
        Assert.Empty(harness.Process.GitCalls);
    }

    [Fact]
    public void RefreshDeliveryFailsWhenTheStackedChildWorktreeIsDirty()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child");
        _ = harness.Store.Save(StackedDelivery(child, parent));
        harness.Process.GitHandler = (_, arguments) =>
            arguments[0] == "status"
                ? new GitResult(0, " M src/file.cs", string.Empty)
                : new GitResult(0, string.Empty, string.Empty);
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()));

        Exception exception = Xunit.Record.Exception(() => harness.Board.RefreshDelivery(child));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("dirty_worktree", error.Code);
        Assert.Contains("status --porcelain", harness.Process.GitCalls);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("fetch", StringComparison.Ordinal)
                    || call.StartsWith("rebase", StringComparison.Ordinal)
                    || call.StartsWith("push", StringComparison.Ordinal));
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
    }

    [Fact]
    public void RefreshDeliveryFailsWhenTheRetargetPushFails()
    {
        // Arrange
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child");
        _ = harness.Store.Save(StackedDelivery(child, parent));
        var rebased = false;
        DeliveryRecord? snapshot = null;
        harness.Process.GitHandler = (_, arguments) =>
        {
            if (arguments[0] == "rebase")
            {
                rebased = true;
                return new GitResult(0, string.Empty, string.Empty);
            }

            if (arguments[0] == "push")
            {
                snapshot = harness.Store.Get(child);
                return new GitResult(1, string.Empty, "remote rejected");
            }

            return new GitResult(0, string.Empty, string.Empty);
        };
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => rebased ? "rebased-head" : Head,
            _ => null,
        };
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()));

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.RefreshDelivery(child));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_push_failed", error.Code);
        Assert.Contains("remote rejected", error.Message, StringComparison.Ordinal);
        Assert.Contains("rebase --onto origin/main parent-head", harness.Process.GitCalls);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
        Assert.Equal(0, RetargetEvents(harness, child));
        Assert.NotNull(snapshot);
        Assert.Equal("rebased-head", snapshot!.PendingRetargetHeadSha);
        Assert.Equal("main", snapshot.PendingRetargetBaseBranch);
        Assert.Equal(Head, snapshot.HeadSha);
        DeliveryRecord saved = harness.Store.Get(child)!;
        Assert.Equal("rebased-head", saved.PendingRetargetHeadSha);
        Assert.Equal("main", saved.PendingRetargetBaseBranch);
        Assert.Equal(parent, saved.StackParentId);
        Assert.Equal(Head, saved.HeadSha);
    }

    [Fact]
    public void RefreshDeliveryResumesAnInterruptedRetargetFromItsRebasedHead()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child");
        _ = harness.Store.Save(
            StackedDelivery(child, parent) with
            {
                PendingRetargetHeadSha = "rebased-head",
                PendingRetargetBaseBranch = "main",
            });
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => "rebased-head",
            _ => null,
        };
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()),
            Ok(),
            Ok(GithubView(headRefOid: "rebased-head")));

        DeliveryRecord record = harness.Board.RefreshDelivery(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Null(record.PendingRetargetHeadSha);
        Assert.Null(record.PendingRetargetBaseBranch);
        Assert.Equal("rebased-head", record.HeadSha);
        Assert.Equal("rebased-head", harness.Board.GetTask(child).HeadSha);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("fetch", StringComparison.Ordinal)
                    || call.StartsWith("rebase", StringComparison.Ordinal));
        Assert.Equal(
            1,
            harness.Process.GitCalls.Count(call => call.StartsWith("push", StringComparison.Ordinal)));
        Assert.Equal(1, RetargetEvents(harness, child));
        DeliveryRecord saved = harness.Store.Get(child)!;
        Assert.Null(saved.PendingRetargetHeadSha);
        Assert.Null(saved.PendingRetargetBaseBranch);
    }

    [Fact]
    public void MergeDeliveryRetargetsDeliveredChildToConfiguredBase()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", review: "fleet_approved"));
        _ = harness.Store.Save(StackedDelivery(child, parent));
        // The child delivery rereads HEAD after its rebase.
        var heads = new Queue<string>(["reviewed-head", "rebased-head"]);
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => heads.Dequeue(),
            _ => null,
        };
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")),
            Ok(GithubFind(9, baseBranch: "fleet/" + parent)),
            Ok());

        FleetTask finished = harness.Board.MergeDelivery(parent);

        Assert.Equal(TaskStatus.Done, finished.Status);
        DeliveryRecord retargeted = harness.Store.Get(child)!;
        Assert.Equal("main", retargeted.BaseBranch);
        Assert.Null(retargeted.StackParentId);
        Assert.Null(retargeted.StackOrder);
        Assert.Equal("rebased-head", retargeted.HeadSha);
        Assert.Contains(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr edit 9", StringComparison.Ordinal)
                    && call.Contains("--base main", StringComparison.Ordinal));
        Assert.Equal("rebased-head", harness.Board.GetTask(child).HeadSha);
    }

    [Fact]
    public void MergeDeliveryRecordsChildRetargetFailuresWithoutFailingTheMerge()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        using (FleetDbContext database = harness.Board.NewContext())
        {
            TaskEntity entity = database.Tasks.Single(row => row.Id == child);
            entity.Worktree = null;
            database.SaveChanges();
        }

        _ = harness.Store.Save(Delivery(parent, head: "parent-head", review: "fleet_approved"));
        _ = harness.Store.Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        FleetTask finished = harness.Board.MergeDelivery(parent);

        Assert.Equal(TaskStatus.Done, finished.Status);
        DeliveryRecord failed = harness.Store.Get(child)!;
        Assert.Contains("no worktree", failed.LastError, StringComparison.Ordinal);
        Assert.Equal("fleet/" + parent, failed.BaseBranch);
    }

    [Fact]
    public void MergeDeliveryRecordsUnexpectedChildRetargetFailuresWithoutFailingTheMerge()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", review: "fleet_approved"));
        _ = harness.Store.Save(StackedDelivery(child, parent));
        harness.Process.GitHandler = (_, arguments) =>
            arguments[0] == "status"
                ? throw new InvalidOperationException("git status exploded")
                : new GitResult(0, string.Empty, string.Empty);
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        FleetTask finished = harness.Board.MergeDelivery(parent);

        Assert.Equal(TaskStatus.Done, finished.Status);
        DeliveryRecord failed = harness.Store.Get(child)!;
        Assert.Contains("git status exploded", failed.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public void MergeDeliverySurfacesAChildFailureThatCannotBeRecorded()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, headSha: null, title: "child", parentId: parent);
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", review: "fleet_approved"));
        _ = harness.Store.Save(StackedDelivery(child, parent));
        harness.Store.FailUpdateFor = id => id == child;
        harness.Process.GitHandler = (_, arguments) =>
        {
            if (arguments[0] == "status")
            {
                throw new InvalidOperationException("child delivery exploded");
            }

            return new GitResult(0, string.Empty, string.Empty);
        };
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        _ = harness.Board.MergeDelivery(parent);

        using FleetDbContext database = harness.Board.NewContext();
        EventEntity surfaced = Assert.Single(
            database.Events.Where(item => item.TaskId == child).ToList(),
            item => item.Kind == "delivery_child_failure_unsurfaced");
        using var data = JsonDocument.Parse(surfaced.DataJson);
        Assert.Equal(
            "child delivery exploded",
            data.RootElement.GetProperty("error").GetString());
        Assert.Equal("github", data.RootElement.GetProperty("provider").GetString());
        Assert.False(data.RootElement.GetProperty("merged").GetBoolean());
    }

    [Fact]
    public void MergeDeliveryKeepsTheParentMergedWhenTheUnsurfacedFailureCannotBeLogged()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, headSha: null, title: "child", parentId: parent);
        _ = harness.Store.Save(Delivery(parent, head: "parent-head", review: "fleet_approved"));
        _ = harness.Store.Save(StackedDelivery(child, parent));
        harness.Store.FailUpdateFor = id => id == child;
        var boardPath = FleetRoot.BoardPath(harness.Root);
        harness.Process.GitHandler = (_, arguments) =>
        {
            if (arguments[0] == "status")
            {
                SqliteConnection.ClearAllPools();
                File.Delete(boardPath);
                throw new InvalidOperationException("child delivery exploded");
            }

            return new GitResult(0, string.Empty, string.Empty);
        };
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        FleetTask finished = harness.Board.MergeDelivery(parent);

        Assert.Equal(TaskStatus.Done, finished.Status);
    }

    [Fact]
    public void MergeDeliveryFailsWhenTheStackParentRefreshFails()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, headSha: null, title: "child", parentId: parent);
        _ = harness.Store.Save(Delivery(parent, head: "parent-head"));
        _ = harness.Store.Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })),
            Fail("gh: could not resolve to a pull request"));

        Exception exception = Xunit.Record.Exception(() => harness.Board.MergeDelivery(child));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("delivery_refresh_failed", error.Code);
        Assert.Contains(parent, error.Message, StringComparison.Ordinal);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
        Assert.Contains("gh pr view 9", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.Contains("gh pr view 7", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr merge", StringComparison.Ordinal));
        Assert.Equal(TaskStatus.Review, harness.Board.GetTask(child).Status);
    }

    [Fact]
    public void MergeDeliveryReconcilesADirectlySetBaseOverrideBeforeMerging()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, headSha: null, title: "child", parentId: parent);
        _ = harness.Store.Save(Delivery(parent, head: "parent-head"));
        _ = harness.Store.Save(
            StackedDelivery(child, parent) with { BaseBranchOverride = "release" });
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        FleetTask finished = harness.Board.MergeDelivery(child);

        Assert.Equal(TaskStatus.Done, finished.Status);
        Assert.Contains(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr edit 9", StringComparison.Ordinal)
                    && call.Contains("--base release", StringComparison.Ordinal));
        Assert.Equal("release", harness.Store.Get(child)!.BaseBranch);
    }

    // Test kind: collaboration test of the stacked merge against fake provider and git ports.
    [Fact]
    public void MergeDeliveryAdvancesTheStackParentTaskHeadToTheMergedRequestHead()
    {
        // Arrange
        using var harness = new Harness();
        string parent;
        string child;
        (parent, child) = StackedMergePair(harness);
        ScriptStackedMerge(harness, merged => Ok(GithubView(headRefOid: merged ? NewHead : Head)));

        // Act
        FleetTask finished = harness.Board.MergeDelivery(child);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
        FleetTask advanced = harness.Board.GetTask(parent, includeReviews: true);
        Assert.Equal(NewHead, advanced.HeadSha);
        Assert.Equal(TaskStatus.Review, advanced.Status);
        Assert.Contains(advanced.Events!, item => item.Kind == "delivery_head_advanced");
        Assert.Equal(NewHead, harness.Store.Get(parent)!.HeadSha);
    }

    // Test kind: collaboration test of the stacked merge against fake provider and git ports.
    [Fact]
    public void RecordDeliveryReviewAcceptsTheStackParentAtTheAdvancedHead()
    {
        // Arrange
        using var harness = new Harness();
        string parent;
        string child;
        (parent, child) = StackedMergePair(harness);
        ScriptStackedMerge(harness, merged => Ok(GithubView(headRefOid: merged ? NewHead : Head)));
        _ = harness.Board.MergeDelivery(child);

        // Act
        DeliveryRecord reviewed = harness.Board.RecordDeliveryReview(parent, ReviewVerdict.Approve, "primary");

        // Assert
        Assert.Equal("fleet_approved", reviewed.ReviewState);
        Assert.Equal(NewHead, reviewed.ReviewHeadSha);
    }

    // Test kind: collaboration test of the read/write split: a query-only refresh never writes the task head.
    [Fact]
    public void RefreshDeliveryDoesNotWriteTheStackParentTaskHead()
    {
        // Arrange
        using var harness = new Harness();
        string parent;
        (parent, _) = StackedMergePair(harness);
        ScriptStackedMerge(harness, _ => Ok(GithubView(headRefOid: NewHead)));

        // Act
        DeliveryRecord refreshed = harness.Board.RefreshDelivery(parent);

        // Assert
        Assert.Equal(NewHead, refreshed.HeadSha);
        Assert.Equal(Head, harness.Board.GetTask(parent).HeadSha);
    }

    // Test kind: collaboration test of the stale-head rule against fake provider and git ports.
    [Fact]
    public void MergeDeliveryLeavesADivergedStackParentTaskHeadAndReviewStillRefusesIt()
    {
        // Arrange
        using var harness = new Harness();
        string parent;
        string child;
        (parent, child) = StackedMergePair(harness, parentTaskHead: "diverged-head");
        ScriptStackedMerge(harness, merged => Ok(GithubView(headRefOid: merged ? NewHead : Head)));
        _ = harness.Board.MergeDelivery(child);

        // Act
        Exception exception = Xunit.Record.Exception(
            () => harness.Board.RecordDeliveryReview(parent, ReviewVerdict.Approve, "primary"));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("candidate_moved", error.Code);
        FleetTask task = harness.Board.GetTask(parent, includeReviews: true);
        Assert.Equal("diverged-head", task.HeadSha);
        Assert.DoesNotContain(task.Events!, item => item.Kind == "delivery_head_advanced");
    }

    // Test kind: state-based unit test of the unchanged-head branch.
    [Fact]
    public void MergeDeliveryDoesNotRewriteAStackParentTaskHeadThatAlreadyMatches()
    {
        // Arrange
        using var harness = new Harness();
        string parent;
        string child;
        (parent, child) = StackedMergePair(harness);
        ScriptStackedMerge(harness, _ => Ok(GithubView(headRefOid: Head)));

        // Act
        FleetTask finished = harness.Board.MergeDelivery(child);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
        FleetTask task = harness.Board.GetTask(parent, includeReviews: true);
        Assert.Equal(Head, task.HeadSha);
        Assert.DoesNotContain(task.Events!, item => item.Kind == "delivery_head_advanced");
    }

    // Test kind: state-based unit test of the merged-parent skip branch.
    [Fact]
    public void MergeDeliverySkipsAStackParentThatMergedBeforeTheHeadSync()
    {
        // Arrange
        using var harness = new Harness();
        string parent;
        string child;
        (parent, child) = StackedMergePair(harness);
        ScriptStackedMerge(
            harness,
            merged => Ok(merged ? GithubView(state: "MERGED", headRefOid: NewHead) : GithubView()));

        // Act
        FleetTask finished = harness.Board.MergeDelivery(child);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
        Assert.Equal(Head, harness.Board.GetTask(parent).HeadSha);
    }

    // Test kind: state-based unit test of the missing-parent-delivery skip branch.
    [Fact]
    public void MergeDeliverySkipsAStackParentWithoutDeliveryState()
    {
        // Arrange
        using var harness = new Harness();
        string parent;
        string child;
        (parent, child) = StackedMergePair(harness, parentDelivery: false);
        ScriptStackedMerge(harness, _ => throw new InvalidOperationException("parent must not be read"));

        // Act
        FleetTask finished = harness.Board.MergeDelivery(child);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
        Assert.Equal(Head, harness.Board.GetTask(parent).HeadSha);
    }

    // Test kind: collaboration test with a provider crash double (unexpected provider process failure after the merge).
    [Fact]
    public void MergeDeliveryStillFinishesWhenTheStackParentReadFailsAfterTheMerge()
    {
        // Arrange
        using var harness = new Harness();
        string parent;
        string child;
        (parent, child) = StackedMergePair(harness);
        ScriptStackedMerge(
            harness,
            merged => merged
                ? throw new InvalidOperationException("provider crashed")
                : Ok(GithubView()));

        // Act
        FleetTask finished = harness.Board.MergeDelivery(child);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
        FleetTask task = harness.Board.GetTask(parent, includeReviews: true);
        Assert.Equal(Head, task.HeadSha);
        Assert.Contains(task.Events!, item => item.Kind == "delivery_head_advance_failed");
    }

    private static (string Parent, string Child) StackedMergePair(
        Harness harness,
        string? parentTaskHead = Head,
        bool parentDelivery = true)
    {
        var parent = harness.NewTask(harness.Worktree, headSha: parentTaskHead, title: "parent");
        var child = harness.NewTask(harness.Worktree, headSha: null, title: "child", parentId: parent);
        if (parentDelivery)
        {
            _ = harness.Store.Save(Delivery(parent, head: Head));
        }

        _ = harness.Store.Save(StackedDelivery(child, parent));
        return (parent, child);
    }

    private static void ScriptStackedMerge(Harness harness, Func<bool, ProcessResult> parentView)
    {
        var merged = false;
        harness.Process.ProviderHandler = (_, arguments) =>
        {
            if (arguments is ["pr", "merge", ..])
            {
                merged = true;
                return Ok();
            }

            if (arguments is ["pr", "view", "9", ..])
            {
                return Ok(GithubView(
                    state: merged ? "MERGED" : "OPEN",
                    reviewDecision: "APPROVED",
                    statusCheckRollup: new object[] { Check("SUCCESS") }));
            }

            return arguments is ["pr", "view", "7", ..] ? parentView(merged) : Ok();
        };
    }

    [Fact]
    public void DeliverFailsClosedWhenAReusedRequestCannotBeRewritten()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        Script(
            harness.Process,
            Ok("""
                [{"number":43,"url":"https://github.com/acme/repo/pull/43","headRefOid":"reviewed-head","state":"OPEN"}]
                """),
            Fail("edit denied"));

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Contains("edit denied", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverWithoutALocalConfigStillPublishesStructuredText()
    {
        using var harness = new Harness();
        File.Delete(Path.Combine(harness.Root, FleetRoot.FleetDir, FleetRoot.ConfigName));
        var id = harness.NewTask(harness.Worktree, touches: ["src/feature.cs"]);
        Script(
            harness.Process,
            Ok("[]"),
            Ok("https://github.com/acme/repo/pull/16\n"));

        _ = harness.Board.Deliver(id);

        var call = harness.Process.ProviderCalls[1];
        Assert.Contains("gh pr create", call, StringComparison.Ordinal);
        Assert.Contains("## Summary", call, StringComparison.Ordinal);
        Assert.Contains("src/feature.cs", call, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverFailsClosedWhenTheLocalConfigPathIsUnreadable()
    {
        using var harness = new Harness();
        var configPath = Path.Combine(harness.Root, FleetRoot.FleetDir, FleetRoot.ConfigName);
        File.Delete(configPath);
        Directory.CreateDirectory(configPath);
        var id = harness.NewTask(harness.Worktree);

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Empty(harness.Process.ProviderCalls);
        Assert.Empty(harness.Process.GitCalls);
    }

    [Fact]
    public void ReadConfigFileTreatsAMissingDirectoryAsAbsent()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "oc-fleet-config-" + Guid.NewGuid().ToString("N"),
            FleetRoot.ConfigName);

        var text = FleetBoard.ReadConfigFile(path, TestFiles.FileSystem);

        Assert.Null(text);
    }

    [Fact]
    public void DeliverFailsClosedWhenTheLegacyConfigCannotBeParsed()
    {
        using var harness = new Harness();
        WriteConfig(harness.Root, "{ not json");
        var id = harness.NewTask(harness.Worktree);

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Empty(harness.Process.ProviderCalls);
        Assert.Empty(harness.Process.GitCalls);
    }

    [Fact]
    public void DeliverFailsClosedWhenTheLegacyConfigCannotBeRead()
    {
        using var harness = new Harness(
            readConfig: _ => throw new IOException("config denied"));
        var id = harness.NewTask(harness.Worktree);

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Contains("config denied", error.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Process.ProviderCalls);
        Assert.Empty(harness.Process.GitCalls);
    }

    [Fact]
    public void DeliverFailsClosedWhenTheLegacyConfigReadIsUnauthorized()
    {
        using var harness = new Harness(
            readConfig: _ => throw new UnauthorizedAccessException("config denied"));
        var id = harness.NewTask(harness.Worktree);

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Contains("config denied", error.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Process.ProviderCalls);
        Assert.Empty(harness.Process.GitCalls);
    }

    [Fact]
    public void DeliverFailsClosedWhenTheLegacyConfigReadIsSecurityRestricted()
    {
        using var harness = new Harness(
            readConfig: _ => throw new SecurityException("config denied"));
        var id = harness.NewTask(harness.Worktree);

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Contains("config denied", error.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Process.ProviderCalls);
        Assert.Empty(harness.Process.GitCalls);
    }

    [Fact]
    public void DeliverPropagatesUnexpectedConfigReadFailures()
    {
        using var harness = new Harness(
            readConfig: _ => throw new InvalidOperationException("unexpected config failure"));
        var id = harness.NewTask(harness.Worktree);

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        InvalidOperationException error = Assert.IsType<InvalidOperationException>(exception);

        Assert.Equal("unexpected config failure", error.Message);
        Assert.Empty(harness.Process.ProviderCalls);
        Assert.Empty(harness.Process.GitCalls);
    }

    [Fact]
    public void DeliverRejectsDirtyWorktrees()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        harness.Process.GitHandler = (_, arguments) => arguments[0] == "status"
            ? new GitResult(0, " M src/file.cs", string.Empty)
            : new GitResult(0, string.Empty, string.Empty);

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("dirty_worktree", error.Code);
    }

    [Fact]
    public void DeliverFailsWhenHeadCannotBeRead()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        harness.Process.GitOutputHandler = (_, arguments) =>
            arguments[0] == "remote" ? GithubRemote : null;

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("git_failed", error.Code);
    }

    [Fact]
    public void DeliverFailsWhenThePushFails()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("[]"));
        harness.Process.GitHandler = (_, arguments) => arguments[0] == "push"
            ? new GitResult(1, string.Empty, "denied")
            : new GitResult(0, string.Empty, string.Empty);

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("delivery_push_failed", error.Code);
        Assert.Contains("denied", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverRequiresTheGithubCli()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        harness.Process.HasCommandHandler = command => command != "gh";
        Script(harness.Process, Ok("[]"));

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("provider_missing", error.Code);
        Assert.Contains("gh", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverRequiresTheGitlabCli()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree);
        harness.Process.HasCommandHandler = command => command != "glab";
        Script(harness.Process, Ok("[]"));

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("provider_missing", error.Code);
        Assert.Contains("glab", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverUsesTheConfiguredBaseBranchWhenTheBoardHasNoMetaValue()
    {
        using var harness = new Harness();
        harness.Config.BaseBranch = "trunk";
        harness.RemoveBaseBranchMeta();
        var id = harness.NewTask(harness.Worktree);
        Script(
            harness.Process,
            Ok("""
                [{"number":5,"url":"https://github.com/acme/repo/pull/5","headRefOid":"reviewed-head","state":"OPEN"}]
                """),
            Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(id);

        // Assert
        Assert.Equal("trunk", record.BaseBranch);
    }

    [Fact]
    public void DeliverFallsBackToMainWhenNoBaseBranchIsConfigured()
    {
        using var harness = new Harness();
        harness.Config.BaseBranch = null;
        harness.RemoveBaseBranchMeta();
        var id = harness.NewTask(harness.Worktree);
        Script(
            harness.Process,
            Ok("""
                [{"number":6,"url":"https://github.com/acme/repo/pull/6","headRefOid":"reviewed-head","state":"OPEN"}]
                """),
            Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(id);

        // Assert
        Assert.Equal("main", record.BaseBranch);
    }

    [Fact]
    public void DeliverFailsClosedWhenAReusedRequestHasNoNumber()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("""[{"state":"OPEN"}]"""));

        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Contains("without a number", error.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------- refresh

    [Fact]
    public void RefreshDeliveryGithubPersistsTheMappedProviderState()
    {
        // Arrange
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        _ = harness.Store.Save(Delivery(id, checks: "pending", review: "pending"));
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS"), Check("FAILURE") },
                reviews: new object[] { Review("alice", "APPROVED") })));

        // Act
        DeliveryRecord record = harness.Board.RefreshDelivery(id);

        // Assert
        Assert.Equal("failure", record.ChecksState);
        Assert.Equal(
            (2, 1, 1, 0),
            (record.ChecksTotal, record.ChecksPassing, record.ChecksFailing, record.ChecksPending));
        Assert.Equal(("approved", 1, 0), (record.ReviewState, record.Approvals, record.ChangesRequested));
        Assert.Equal(("MERGEABLE", "CLEAN"), (record.Mergeable, record.MergeState));
        Assert.False(record.Merged);
        Assert.Null(record.LastError);
        DeliveryRecord stored = harness.Store.Get(id)!;
        Assert.Equal("failure", stored.ChecksState);
        Assert.Equal((2, 1, 1, 0), (stored.ChecksTotal, stored.ChecksPassing, stored.ChecksFailing, stored.ChecksPending));
        Assert.Equal(("approved", 1, 0), (stored.ReviewState, stored.Approvals, stored.ChangesRequested));
        Assert.Equal(("MERGEABLE", "CLEAN"), (stored.Mergeable, stored.MergeState));
    }

    [Fact]
    public void RefreshDeliveryGithubRecordsProviderFailures()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        _ = harness.Store.Save(Delivery(id));
        Script(harness.Process, Fail("github is offline"));

        DeliveryRecord record = harness.Board.RefreshDelivery(id);

        Assert.Null(record.LastError);
        Assert.Equal("success", record.ChecksState);
        Assert.NotNull(record.UpdatedAt);
    }

    [Fact]
    public void RefreshDeliveryReadsTheClockOnceForAResolvedGithubRefresh()
    {
        // Arrange
        var clock = new SequencedClock();
        using var harness = new Harness(clock: clock);
        var id = harness.NewTask(harness.Worktree);
        _ = harness.Store.Save(Delivery(id));
        Script(harness.Process, Ok(GithubView(state: "OPEN")));
        DateTimeOffset stamp = FleetTime.Parse("2026-01-02T03:04:05Z")
                    ?? throw new InvalidOperationException("invalid timestamp");
        clock.Set(stamp, stamp.AddSeconds(10));

        // Act
        DeliveryRecord record = harness.Board.RefreshDelivery(id);

        // Assert
        Assert.Equal(FleetTime.Format(stamp), record.UpdatedAt);
        Assert.Equal(FleetTime.Format(stamp), harness.Store.Get(id)!.UpdatedAt);
    }

    [Fact]
    public void RefreshDeliveryDoesNotReadTheClockForAStrictProviderFailure()
    {
        // Arrange
        var clock = new SequencedClock();
        using var harness = new Harness(clock: clock);
        var id = harness.NewTask(harness.Worktree);
        _ = harness.Store.Save(Delivery(id));
        Script(harness.Process, Fail("github is offline"));
        clock.FailOnRead = true;

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.MergeDelivery(id));

        FleetException error = Assert.IsType<FleetException>(exception);

        // Assert
        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Contains("cannot confirm the pull request is open:", error.Message, StringComparison.Ordinal);
        Assert.Contains("github is offline", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RefreshDeliveryGitlabCollectsPipelineAndReview()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree);
        _ = harness.Store.Save(Delivery(id, provider: "gitlab"));
        Script(
            harness.Process,
            Ok(GitlabView(
                headPipeline: Pipeline("success"),
                approvedBy: new object[] { new Dictionary<string, object?> { ["username"] = "alice" } })));

        DeliveryRecord record = harness.Board.RefreshDelivery(id);

        Assert.Equal("success", record.ChecksState);
        Assert.Equal(1, record.ChecksTotal);
        Assert.Equal(1, record.ChecksPassing);
        Assert.Equal(0, record.ChecksFailing);
        Assert.Equal(0, record.ChecksPending);
        Assert.Equal("approved", record.ReviewState);
        Assert.Equal(1, record.Approvals);
        Assert.Equal("MERGEABLE", record.Mergeable);
        Assert.Equal("mergeable", record.MergeState);
        Assert.False(record.Merged);
        Assert.Null(record.LastError);
    }

    // ------------------------------------------------------------ discover

    [Fact]
    public void RefreshDeliveryDiscoversTheConfiguredBaseBranch()
    {
        using var harness = new Harness();
        harness.Config.BaseBranch = "dev";
        harness.RemoveBaseBranchMeta();
        var task = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok(GithubFind(17)), Ok(GithubView()));

        DeliveryRecord record = harness.Board.RefreshDelivery(task);

        Assert.Equal("dev", record.BaseBranch);
        Assert.Equal("dev", harness.Store.Get(task)!.BaseBranch);
    }

    [Fact]
    public void RefreshDeliveryResolvesAMissingBaseBranchToTheConfiguredBranch()
    {
        using var harness = new Harness();
        harness.Config.BaseBranch = "dev";
        harness.RemoveBaseBranchMeta();
        var task = harness.NewTask(harness.Worktree);
        _ = harness.Store.Save(Delivery(task) with { BaseBranch = null });
        Script(harness.Process, Ok(GithubView()));

        DeliveryRecord record = harness.Board.RefreshDelivery(task);

        Assert.Equal("dev", record.BaseBranch);
        Assert.Equal("dev", harness.Store.Get(task)!.BaseBranch);
        Assert.Equal(7, record.PullRequestNumber);
        Assert.Equal(Head, record.HeadSha);
    }

    [Fact]
    public void RefreshDeliveryRequiresADiscoveredPullRequestNumber()
    {
        using var harness = new Harness();
        var task = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("""
            [{"url":"https://github.com/acme/repo/pull/1","headRefOid":"reviewed-head","state":"OPEN"}]
            """));

        Exception exception = Xunit.Record.Exception(() => harness.Board.RefreshDelivery(task));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("delivery_incomplete", error.Code);
        Assert.Contains(task, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RefreshDeliveryRequiresAStoredPullRequestNumber()
    {
        using var harness = new Harness();
        var task = harness.NewTask(harness.Worktree);
        _ = harness.Store.Save(Delivery(task) with { PullRequestNumber = null });

        Exception exception = Xunit.Record.Exception(() => harness.Board.RefreshDelivery(task));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("delivery_incomplete", error.Code);
    }

    // ----------------------------------------------------- delivery review

    [Theory]
    [InlineData("reviewer", "invalid_params")]
    [InlineData("state", "invalid_state")]
    public void RecordDeliveryReviewValidatesReviewerAndTaskState(string scenario, string expectedCode)
    {
        // Arrange
        using var harness = new Harness();
        var id = scenario == "reviewer"
            ? harness.NewTask(harness.Worktree)
            : harness.NewTask(harness.Worktree, status: TaskStatus.Ready, title: "ready");
        var reviewer = scenario == "reviewer" ? " " : "primary";

        // Act
        Exception exception = Xunit.Record.Exception(
            () => harness.Board.RecordDeliveryReview(id, ReviewVerdict.Approve, reviewer));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal(expectedCode, error.Code);
    }

    [Fact]
    public void RecordDeliveryReviewDiscoversAMissingDelivery()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok(GithubFind(19)), Ok(GithubView()));

        DeliveryRecord record = harness.Board.RecordDeliveryReview(
            id,
            ReviewVerdict.Approve,
            " primary ",
            "reviewed the diff");

        Assert.Equal("fleet_approved", record.ReviewState);
        Assert.Equal("primary", record.Reviewer);
        Assert.Equal("reviewed the diff", record.ReviewSummary);
        Assert.Equal(Head, record.ReviewHeadSha);
        Assert.Equal(1, record.Approvals);
        Assert.Equal(0, record.ChangesRequested);
        Assert.NotNull(record.ReviewedAt);
    }

    [Fact]
    public void RecordDeliveryReviewReturnsAnAlreadyMergedRecord()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        _ = harness.Store.Save(Delivery(id, merged: true));

        DeliveryRecord record = harness.Board.RecordDeliveryReview(id, ReviewVerdict.Block, "secondary");

        Assert.True(record.Merged);
        Assert.Equal("approved", record.ReviewState);
        Assert.Empty(harness.Process.ProviderCalls);
    }

    [Theory]
    [InlineData("missing", "delivery_incomplete")]
    [InlineData("moved", "candidate_moved")]
    public void RecordDeliveryReviewRequiresAHeadAndAStableWorktree(string scenario, string expectedCode)
    {
        // Arrange
        using var harness = new Harness();
        var missingHead = scenario == "missing";
        var id = harness.NewTask(
            harness.Worktree,
            headSha: missingHead ? null : "new-head",
            title: missingHead ? "no head" : "moved");
        _ = harness.Store.Save(Delivery(id, head: missingHead ? null : "old-head"));

        // Act
        Exception exception = Xunit.Record.Exception(
            () => harness.Board.RecordDeliveryReview(id, ReviewVerdict.Approve, "primary"));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal(expectedCode, error.Code);
    }

    [Fact]
    public void RecordDeliveryReviewFallsBackToTheTaskHead()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        _ = harness.Store.Save(Delivery(id, head: null));

        DeliveryRecord record = harness.Board.RecordDeliveryReview(id, ReviewVerdict.Approve, "primary");

        Assert.Equal(Head, record.ReviewHeadSha);
        Assert.Equal("fleet_approved", record.ReviewState);
    }

    [Theory]
    [InlineData("block")]
    [InlineData("approve")]
    [InlineData("approve_with_notes")]
    public void RecordDeliveryReviewCountsApprovalsAndBlocks(string scenario)
    {
        // Arrange
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        var block = scenario == "block";
        _ = harness.Store.Save(block ? Delivery(id) : Delivery(id) with { Approvals = 2 });
        ReviewVerdict verdict = scenario switch
        {
            "block" => ReviewVerdict.Block,
            "approve_with_notes" => ReviewVerdict.ApproveWithNotes,
            _ => ReviewVerdict.Approve,
        };
        var reviewer = block ? "secondary" : "primary";
        var summary = block ? "still wrong" : string.Empty;

        // Act
        DeliveryRecord record = harness.Board.RecordDeliveryReview(id, verdict, reviewer, summary);

        // Assert
        if (block)
        {
            Assert.Equal("fleet_blocked", record.ReviewState);
            Assert.Equal(1, record.ChangesRequested);
            Assert.Equal("still wrong", record.ReviewSummary);
        }
        else
        {
            Assert.Equal("fleet_approved", record.ReviewState);
            Assert.Equal(2, record.Approvals);
            Assert.Equal(0, record.ChangesRequested);
        }
    }

    [Fact]
    public void RecordDeliveryReviewAcceptsAStoredHeadWithoutATaskHead()
    {
        // Arrange
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = harness.Store.Save(Delivery(id, head: Head));

        // Act
        DeliveryRecord record = harness.Board.RecordDeliveryReview(
            id,
            ReviewVerdict.ApproveWithNotes,
            "primary");

        // Assert
        Assert.Equal("fleet_approved", record.ReviewState);
        Assert.Equal(Head, record.ReviewHeadSha);
        Assert.Equal(1, record.Approvals);
    }

    [Fact]
    public void RecordDeliveryReviewWritesThroughTheInjectedDeliveryWritePort()
    {
        // Arrange
        var store = new InMemoryDeliveryStore();
        using var harness = new Harness(deliveryRead: store, deliveryWrite: store);
        var id = harness.NewTask(harness.Worktree);
        store.Save(Delivery(id));

        // Act
        DeliveryRecord record = harness.Board.RecordDeliveryReview(id, ReviewVerdict.Approve, "primary");

        // Assert
        DeliveryRecord? saved = store.Get(id);
        Assert.NotNull(saved);
        Assert.Equal(id, saved!.TaskId);
        Assert.Equal("fleet_approved", saved.ReviewState);
        Assert.Equal("primary", saved.Reviewer);
        Assert.Equal(Head, saved.ReviewHeadSha);
        Assert.Equal("fleet_approved", record.ReviewState);
    }

    // -------------------------------------------------------------- merge

    [Fact]
    public void MergeDeliveryFinishesAnAlreadyMergedRequest()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = harness.Store.Save(Delivery(id, merged: true));
        Script(harness.Process, Ok(GithubView(state: "MERGED")));

        FleetTask task = harness.Board.MergeDelivery(id);

        Assert.Equal(TaskStatus.Done, task.Status);
        Assert.True(task.Delivery!.Merged);
        Assert.Single(harness.Process.ProviderCalls);
    }

    [Fact]
    public void MergeDeliveryMergesAndFinishesGithubRequests()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = harness.Store.Save(Delivery(id, review: "fleet_approved"));
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        FleetTask task = harness.Board.MergeDelivery(id);

        Assert.Equal(TaskStatus.Done, task.Status);
        Assert.Contains(
            "gh pr merge 7 --squash --delete-branch",
            harness.Process.ProviderCalls[2],
            StringComparison.Ordinal);
        Assert.Contains("--subject", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
        Assert.Equal(4, harness.Process.ProviderCalls.Count);
    }

    // Test kind: collaboration test through the owned delivery process port.
    // The squash commit message must describe the product change itself; the
    // pull request may add detail but must never replace the commit body.
    [Fact]
    public void MergeDeliveryBuildsASelfContainedGithubSquashCommitBody()
    {
        // Arrange
        using var harness = new Harness();
        var id = harness.NewTask(
            harness.Worktree,
            headSha: null,
            title: "fix(delivery): keep squash commit messages self-contained",
            touches: ["src/OcFleet.Core/FleetBoard.Delivery.cs"]);
        _ = harness.Store.Save(Delivery(id, review: "fleet_approved"));
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        // Act
        FleetTask task = harness.Board.MergeDelivery(id);

        // Assert
        Assert.Equal(TaskStatus.Done, task.Status);
        var merge = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr merge 7", StringComparison.Ordinal));
        Assert.Contains(
            "--subject fix(delivery): keep squash commit messages self-contained",
            merge,
            StringComparison.Ordinal);
        Assert.Contains("## Summary", merge, StringComparison.Ordinal);
        Assert.Contains("## Changes", merge, StringComparison.Ordinal);
        Assert.Contains("- src/OcFleet.Core/FleetBoard.Delivery.cs", merge, StringComparison.Ordinal);
        Assert.Contains("## Verification", merge, StringComparison.Ordinal);
        Assert.Contains("## Risk", merge, StringComparison.Ordinal);
        Assert.DoesNotContain("See pull request for details", merge, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: collaboration test through the owned delivery process port.
    // Request text that only defers to the pull request for details is dirty:
    // it is rewritten from generated public text before the merge.
    [Fact]
    public void MergeDeliveryRewritesDeferredDetailsPlaceholderRequestText()
    {
        // Arrange
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = harness.Store.Save(Delivery(id, review: "fleet_approved"));
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") },
                title: "See pull request for details.",
                body: "See pull request for details.")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        // Act
        FleetTask task = harness.Board.MergeDelivery(id);

        // Assert
        Assert.Equal(TaskStatus.Done, task.Status);
        var edit = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr edit 7", StringComparison.Ordinal));
        Assert.Contains("--title", edit, StringComparison.Ordinal);
        Assert.Contains("--body", edit, StringComparison.Ordinal);
        Assert.DoesNotContain("See pull request for details", edit, StringComparison.OrdinalIgnoreCase);
        var merge = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr merge 7", StringComparison.Ordinal));
        Assert.DoesNotContain("See pull request for details", merge, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("## Changes", merge, StringComparison.Ordinal);
    }

    // Test kind: collaboration test through the owned delivery process port.
    // A clean maintainer-edited title and body survive merge and the merge
    // uses the preserved clean title as its squash subject.
    [Fact]
    public void MergeDeliveryPreservesCleanEditedGithubRequestTextForTheSquashSubject()
    {
        // Arrange
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = harness.Store.Save(Delivery(id, review: "fleet_approved"));
        const string title = "fix(delivery): preserve clean public text";
        const string body = "## Summary\n\nClean maintainer-edited body.";
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") },
                title: title,
                body: body)),
            Ok(),
            Ok(GithubView(state: "MERGED", title: title, body: body)));

        // Act
        FleetTask task = harness.Board.MergeDelivery(id);

        // Assert
        Assert.Equal(TaskStatus.Done, task.Status);
        Assert.Equal(3, harness.Process.ProviderCalls.Count);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains(" edit ", StringComparison.Ordinal));
        var merge = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr merge 7", StringComparison.Ordinal));
        Assert.Contains("--subject " + title, merge, StringComparison.Ordinal);
        Assert.Contains("## Summary\n\n" + title, merge, StringComparison.Ordinal);
        Assert.DoesNotContain("Clean maintainer-edited body", merge, StringComparison.Ordinal);
        Assert.DoesNotContain("chore: delivery coverage", merge, StringComparison.Ordinal);
        Assert.DoesNotContain("[redacted]", merge, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Intended touches", merge, StringComparison.Ordinal);
    }

    // Test kind: contract fixture for merge with a clean retained title and a
    // dirty body. Only the body is regenerated, its Summary uses the freshly
    // composed title, and the squash subject uses the preserved clean title.
    [Fact]
    public void MergeDeliveryPreservesCleanTitleWhenBodyIsRewritten()
    {
        // Arrange
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, headSha: null, touches: ["src/feature.cs"]);
        _ = harness.Store.Save(Delivery(id, review: "fleet_approved"));
        const string title = "fix(delivery): preserve clean public text";
        const string freshBody = "## Summary\n\nchore: delivery coverage";
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") },
                title: title,
                body: "## Summary\n\nOld body with <redacted>")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED", title: title, body: freshBody)));

        // Act
        FleetTask task = harness.Board.MergeDelivery(id);

        // Assert
        Assert.Equal(TaskStatus.Done, task.Status);
        var edit = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr edit 7", StringComparison.Ordinal));
        Assert.DoesNotContain("--title", edit, StringComparison.Ordinal);
        Assert.Contains("--body", edit, StringComparison.Ordinal);
        Assert.Contains(freshBody, edit, StringComparison.Ordinal);
        Assert.Contains("- src/feature.cs", edit, StringComparison.Ordinal);
        Assert.DoesNotContain("redacted", edit, StringComparison.OrdinalIgnoreCase);
        var merge = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr merge 7", StringComparison.Ordinal));
        Assert.Contains("--subject " + title, merge, StringComparison.Ordinal);
        Assert.DoesNotContain("--subject chore: delivery coverage", merge, StringComparison.Ordinal);
    }

    // Test kind: contract fixture for merge rewrite of dirty generated text.
    // A request still carrying any placeholder form or the legacy template is
    // rewritten with clean public text before the squash merge.
    [Theory]
    [InlineData("[redacted]")]
    [InlineData("<redacted>")]
    [InlineData("<REDACTED>")]
    public void MergeDeliveryRewritesDirtyPlaceholderTextAndUsesCleanSquashSubject(string placeholder)
    {
        // Arrange
        using var harness = new Harness();
        var id = harness.NewTask(
            harness.Worktree,
            headSha: null,
            title: "T-0001: Find and fix the source of " + placeholder
                   + " artifacts in commit messages and PR text");
        _ = harness.Store.Save(Delivery(id, review: "fleet_approved"));
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") },
                title: "chore: Find and fix the source of " + placeholder
                       + " artifacts in commit messages and PR text",
                body: "## Changes\nIntended touches (not a final diff; the delivered diff may include different files):")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        // Act
        FleetTask task = harness.Board.MergeDelivery(id);

        // Assert
        Assert.Equal(TaskStatus.Done, task.Status);
        var edit = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr edit 7", StringComparison.Ordinal));
        Assert.Contains("--title", edit, StringComparison.Ordinal);
        Assert.Contains("--body", edit, StringComparison.Ordinal);
        Assert.Contains(
            "chore: Find and fix the source of artifacts in commit messages and PR text",
            edit,
            StringComparison.Ordinal);
        Assert.DoesNotContain("redacted", edit, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Intended touches", edit, StringComparison.OrdinalIgnoreCase);
        var merge = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr merge 7", StringComparison.Ordinal));
        Assert.Contains(
            "--subject chore: Find and fix the source of artifacts in commit messages and PR text",
            merge,
            StringComparison.Ordinal);
        Assert.DoesNotContain("redacted", merge, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Intended touches", merge, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MergeDeliveryMergesAndFinishesGitlabRequests()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = harness.Store.Save(Delivery(id, provider: "gitlab"));
        Script(
            harness.Process,
            Ok(GitlabView(
                headPipeline: Pipeline("success"),
                approvedBy: new object[] { new Dictionary<string, object?> { ["username"] = "alice" } })),
            Ok(),
            Ok(),
            Ok(GitlabView(state: "merged")));

        FleetTask task = harness.Board.MergeDelivery(id);

        Assert.Equal(TaskStatus.Done, task.Status);
        Assert.Contains(
            "glab mr merge 7 --yes --squash",
            harness.Process.ProviderCalls[2],
            StringComparison.Ordinal);
        Assert.Contains("--remove-source-branch", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
    }

    // Test kind: collaboration test through the owned delivery process port.
    // Clean edited GitLab merge request text is preserved through merge.
    [Fact]
    public void MergeDeliveryPreservesCleanEditedGitlabRequestText()
    {
        // Arrange
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = harness.Store.Save(Delivery(id, provider: "gitlab"));
        const string title = "fix(delivery): preserve clean public text";
        const string body = "## Summary\n\nClean maintainer-edited body.";
        Script(
            harness.Process,
            Ok(GitlabView(
                headPipeline: Pipeline("success"),
                approvedBy: new object[] { new Dictionary<string, object?> { ["username"] = "alice" } },
                title: title,
                description: body)),
            Ok(),
            Ok(GitlabView(state: "merged", title: title, description: body)));

        // Act
        FleetTask task = harness.Board.MergeDelivery(id);

        // Assert
        Assert.Equal(TaskStatus.Done, task.Status);
        Assert.Equal(3, harness.Process.ProviderCalls.Count);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains("mr update", StringComparison.Ordinal));
        var merge = Assert.Single(
            harness.Process.ProviderCalls,
            call => call.Contains("glab mr merge 7", StringComparison.Ordinal));
        Assert.Contains("--squash-message " + title, merge, StringComparison.Ordinal);
        Assert.Contains("## Summary\n\n" + title, merge, StringComparison.Ordinal);
        Assert.Contains("## Changes", merge, StringComparison.Ordinal);
        Assert.DoesNotContain("Clean maintainer-edited body", merge, StringComparison.Ordinal);
        Assert.DoesNotContain("chore: delivery coverage", merge, StringComparison.Ordinal);
        Assert.DoesNotContain("[redacted]", merge, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("github")]
    [InlineData("gitlab")]
    public void MergeDeliveryRecordsMergeCommandFailures(string provider)
    {
        using var harness = new Harness(remoteUrl: provider == "gitlab" ? GitlabRemote : GithubRemote);
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = harness.Store.Save(Delivery(id, provider: provider));
        Script(
            harness.Process,
            provider == "gitlab"
                ? Ok(GitlabView(
                    headPipeline: Pipeline("success"),
                    approvedBy: new object[] { new Dictionary<string, object?> { ["username"] = "alice" } }))
                : Ok(GithubView(
                    reviewDecision: "APPROVED",
                    statusCheckRollup: new object[] { Check("SUCCESS") })),
            Ok(),
            Fail("merge exploded"));

        Exception exception = Xunit.Record.Exception(() => harness.Board.MergeDelivery(id));

        FleetException error = Assert.IsType<FleetException>(exception);

        Assert.Equal("delivery_merge_failed", error.Code);
        Assert.Contains(
            "merge exploded",
            harness.Store.Get(id)!.LastError,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("checks", "delivery_checks")]
    [InlineData("review", "delivery_review")]
    [InlineData("mergeable", "delivery_not_mergeable")]
    public void MergeDeliveryRefusesToWriteWhenAGateIsNotSatisfied(string gate, string expectedCode)
    {
        // Arrange
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = harness.Store.Save(Delivery(id));
        var view = gate switch
        {
            "checks" => GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("FAILURE") }),
            "review" => GithubView(
                reviewDecision: "CHANGES_REQUESTED",
                statusCheckRollup: new object[] { Check("SUCCESS") }),
            _ => GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") },
                mergeable: "CONFLICTING",
                mergeState: "DIRTY"),
        };
        Script(harness.Process, Ok(view));

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.MergeDelivery(id));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal(expectedCode, error.Code);
        Assert.Single(harness.Process.ProviderCalls);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains(" edit ", StringComparison.Ordinal)
                    || call.Contains(" merge ", StringComparison.Ordinal)
                    || call.Contains(" create ", StringComparison.Ordinal));
        Assert.Equal(TaskStatus.Review, harness.Board.GetTask(id).Status);
    }

    [Fact]
    public void MergeDeliveryRefusesToWriteWhenTheRefreshedStackParentIsUnavailable()
    {
        // Arrange
        using var harness = new Harness();
        var parent = harness.NewTask(
            harness.Worktree,
            headSha: null,
            status: TaskStatus.Done,
            title: "parent");
        var child = harness.NewTask(harness.Worktree, headSha: null, title: "child", parentId: parent);
        _ = harness.Store.Save(Delivery(parent, head: "parent-head"));
        _ = harness.Store.Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })),
            Ok(GithubView(state: "OPEN")));

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.MergeDelivery(child));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_parent_unavailable", error.Code);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
        Assert.Contains("gh pr view 9", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.Contains("gh pr view 7", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains(" edit ", StringComparison.Ordinal)
                    || call.Contains(" merge ", StringComparison.Ordinal)
                    || call.Contains(" create ", StringComparison.Ordinal));
        Assert.Equal(TaskStatus.Review, harness.Board.GetTask(child).Status);
    }

    [Theory]
    [InlineData("status", "invalid_state")]
    [InlineData("reviews", "review_incomplete")]
    [InlineData("verify", "verify_incomplete")]
    [InlineData("remote", "no_remote")]
    public void DeliverPreconditionsTable(string scenario, string expectedCode)
    {
        // Arrange
        using Harness harness = scenario == "remote"
            ? new Harness(recordRemote: false)
            : new Harness();
        var id = scenario switch
        {
            "status" => harness.NewTask(harness.Worktree, status: TaskStatus.Ready),
            "reviews" => harness.NewTask(harness.Worktree, reviewCount: 1),
            "verify" => harness.NewTask(harness.Worktree, verifyRequired: true),
            _ => harness.NewTask(harness.Worktree),
        };

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal(expectedCode, error.Code);
    }

    [Fact]
    public void DeliverAcceptsAReviewedAndVerifiedTask()
    {
        // Arrange
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, reviewCount: 1, verifyRequired: true);
        harness.Approve(id);
        harness.Verify(id);
        Script(harness.Process, Ok("[]"), Ok("https://github.com/acme/repo/pull/12"));

        // Act
        DeliveryRecord record = harness.Board.Deliver(id);

        // Assert
        Assert.Equal(12, record.PullRequestNumber);
        Assert.Equal("main", record.BaseBranch);
        Assert.Equal("github", record.Provider);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("missing")]
    public void DeliverRequiresAPresentWorktree(string scenario)
    {
        // Arrange
        using var harness = new Harness();
        var worktree = scenario == "null"
            ? null
            : Path.Combine(harness.Root, "missing-worktree");
        var id = harness.NewTask(worktree);

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("no_worktree", error.Code);
    }

    [Theory]
    [InlineData("github", "success")]
    [InlineData("gitlab", "success")]
    [InlineData("github", "create-failure-existing")]
    [InlineData("gitlab", "create-failure-existing")]
    [InlineData("github", "no-url-existing")]
    [InlineData("gitlab", "no-url-existing")]
    public void DeliverCreateOutcomeTable(string provider, string scenario)
    {
        // Arrange
        var isGitlab = provider == "gitlab";
        using var harness = new Harness(remoteUrl: isGitlab ? GitlabRemote : GithubRemote);
        var id = harness.NewTask(harness.Worktree);
        var createUrl = isGitlab
            ? "https://gitlab.com/acme/repo/-/merge_requests/11"
            : "https://github.com/acme/repo/pull/11";
        var existing = isGitlab
            ? GitlabFind(41, baseBranch: "main")
            : GithubFind(41, baseBranch: "main");
        ProcessResult listResult = Ok("[]");
        switch (scenario)
        {
            case "success":
                Script(harness.Process, listResult, Ok(createUrl));
                break;
            case "create-failure-existing":
                Script(harness.Process, listResult, Fail("create failed"), Ok(existing), Ok());
                break;
            default:
                Script(harness.Process, listResult, Ok("https://example/no-number"), Ok(existing), Ok());
                break;
        }

        // Act
        DeliveryRecord record = harness.Board.Deliver(id);

        // Assert
        if (scenario == "success")
        {
            Assert.Equal(11, record.PullRequestNumber);
            Assert.Equal("fleet/" + id, record.Branch);
            Assert.Equal(provider, record.Provider);
            Assert.Equal("main", record.BaseBranch);
            Assert.Contains(
                harness.Process.ProviderCalls,
                call => call.Contains(isGitlab ? "glab mr create" : "gh pr create", StringComparison.Ordinal));
        }
        else
        {
            Assert.Equal(41, record.PullRequestNumber);
            Assert.Equal("main", record.BaseBranch);
            Assert.Contains(
                harness.Process.ProviderCalls,
                call => call.Contains(isGitlab ? "glab mr update 41" : "gh pr edit 41", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("github")]
    [InlineData("gitlab")]
    public void DeliverCreateFailureTable(string provider)
    {
        // Arrange
        var isGitlab = provider == "gitlab";
        using var harness = new Harness(remoteUrl: isGitlab ? GitlabRemote : GithubRemote);
        var id = harness.NewTask(harness.Worktree);
        Script(
            harness.Process,
            Ok("[]"),
            Fail("create failed"),
            Ok("[]"));

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_create_failed", error.Code);
        Assert.Contains("create failed", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("github")]
    [InlineData("gitlab")]
    public void DeliverCreateNoUrlFailureTable(string provider)
    {
        // Arrange
        var isGitlab = provider == "gitlab";
        using var harness = new Harness(remoteUrl: isGitlab ? GitlabRemote : GithubRemote);
        var id = harness.NewTask(harness.Worktree);
        Script(
            harness.Process,
            Ok("[]"),
            Ok("https://example/no-number"),
            Ok("[]"));

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(id));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_create_failed", error.Code);
        Assert.Contains(
            isGitlab ? "glab mr create did not return" : "gh pr create did not return",
            error.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("no-remote")]
    [InlineData("missing")]
    [InlineData("github")]
    [InlineData("gitlab")]
    public void RefreshDeliveryDiscoveryTable(string scenario)
    {
        // Arrange
        var remoteUrl = scenario == "gitlab" ? GitlabRemote : GithubRemote;
        using Harness harness = scenario == "no-remote"
            ? new Harness(recordRemote: false)
            : new Harness(remoteUrl: remoteUrl);
        string id;
        if (scenario == "github")
        {
            id = harness.NewTask(harness.Worktree, branch: null);
            Script(harness.Process, Ok(GithubFind(21, head: null)), Ok(GithubView()));
        }
        else if (scenario == "gitlab")
        {
            id = harness.NewTask(harness.Worktree, branch: "fleet/custom", headSha: "gitlab-head");
            Script(
                harness.Process,
                Ok(GitlabFind(22, head: "gitlab-head")),
                Ok(GitlabView(sha: "gitlab-head")));
        }
        else
        {
            id = harness.NewTask(harness.Worktree);
            if (scenario == "missing")
            {
                Script(harness.Process, Ok("[]"));
            }
        }

        // Act
        DeliveryRecord? record = null;
        FleetException? error = null;
        try
        {
            record = harness.Board.RefreshDelivery(id);
        }
        catch (FleetException exception)
        {
            error = exception;
        }

        // Assert
        if (scenario == "no-remote")
        {
            Assert.Equal("no_remote", error!.Code);
        }
        else if (scenario == "missing")
        {
            Assert.Equal("delivery_missing", error!.Code);
            Assert.Contains("fleet/" + id, error.Message, StringComparison.Ordinal);
        }
        else if (scenario == "github")
        {
            Assert.Null(error);
            Assert.Equal("github", record!.Provider);
            Assert.Equal("fleet/" + id, record.Branch);
            Assert.Equal(Head, record.HeadSha);
            Assert.Equal(21, harness.Store.Get(id)!.PullRequestNumber);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal("gitlab", record!.Provider);
            Assert.Equal("fleet/custom", record.Branch);
            Assert.Equal("gitlab-head", record.HeadSha);
            Assert.Equal(22, record.PullRequestNumber);
        }
    }

    [Fact]
    public void RefreshDeliveryGitlabRecordsProviderFailures()
    {
        // Arrange
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree);
        _ = harness.Store.Save(Delivery(id, provider: "gitlab"));
        Script(harness.Process, Fail("gitlab is offline"));

        // Act
        DeliveryRecord record = harness.Board.RefreshDelivery(id);

        // Assert
        Assert.Null(record.LastError);
        Assert.Equal("success", record.ChecksState);
        Assert.NotNull(record.UpdatedAt);
    }

    [Fact]
    public void DeliverSkipsBaseEditWhenTheTargetBaseIsBlank()
    {
        // Arrange
        using var harness = new Harness();
        harness.Config.BaseBranch = " ";
        harness.RemoveBaseBranchMeta();
        var id = harness.NewTask(harness.Worktree);
        Script(
            harness.Process,
            Ok("""
                [{"number":42,"url":"https://github.com/acme/repo/pull/42","headRefOid":"reviewed-head","state":"OPEN"}]
                """),
            Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(id);

        // Assert
        Assert.Equal(" ", record.BaseBranch);
        Assert.DoesNotContain("--base", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverFailsWhenTheStackParentDeliveryIsMissingDuringRetarget()
    {
        // Arrange
        using var harness = new Harness();
        Script(harness.Process, Ok("[]"));
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Done, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(
            StackedDelivery(child, parent) with { BaseBranchOverride = "release" });

        // Act
        Exception exception = Xunit.Record.Exception(() => harness.Board.Deliver(child));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_parent_unknown", error.Code);
        Assert.Contains("has no delivery state", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverRetargetsAnUnmergedParentWithAnOverrideWithoutRebasing()
    {
        // Arrange
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, branch: null, status: TaskStatus.Review, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(Delivery(parent, head: "parent-head"));
        _ = harness.Store.Save(
            StackedDelivery(child, parent) with { BaseBranchOverride = "release" });
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "release")), Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(child);

        // Assert
        Assert.Equal("release", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("fetch", StringComparison.Ordinal)
                    || call.StartsWith("rebase", StringComparison.Ordinal));
        Assert.Contains(
            "push -u origin fleet/" + child,
            harness.Process.GitCalls);
    }

    // Test kind: true external-boundary integration test of the
    // retarget path against the real git executable and a local bare remote.
    [Fact]
    public void RefreshDeliveryRetargetsAndForcePushesAtTheRealGitBoundary()
    {
        var remote = Path.Combine(
            Path.GetTempPath(),
            "oc-fleet-retarget-remote-" + Guid.NewGuid().ToString("N") + ".git");
        var template = CreateEmptyTemplateDirectory();
        try
        {
            // Arrange
            static string RequireOut(string root, string[] arguments) =>
                IsolatedGitOut(root, arguments)
                ?? throw new InvalidOperationException("git output was empty");

            using var repo = new RepoFixture();
            // Mirror a developer machine that requests signed commits and
            // pushes: the fixture and delivery adapter must explicitly override
            // both settings instead of inheriting ambient configuration.
            EnsureIsolatedGit(repo.Root, "config", "--local", "commit.gpgsign", "true");
            EnsureIsolatedGit(repo.Root, "config", "--local", "push.gpgSign", "true");
            Directory.CreateDirectory(remote);
            EnsureIsolatedGit(
                remote,
                "init",
                "--bare",
                "-q",
                "--initial-branch=main",
                "--template=" + template);
            File.AppendAllText(
                Path.Combine(repo.Root, ".git", "info", "exclude"),
                "\n.fleet/\nworktree/\n");
            EnsureIsolatedGit(repo.Root, "remote", "add", "origin", remote);
            EnsureIsolatedGit(repo.Root, "push", "-q", "origin", "main");
            var mainSha = RequireOut(repo.Root, ["rev-parse", "main"]);
            EnsureIsolatedGit(repo.Root, "checkout", "-q", "-b", "fleet/parent");
            File.WriteAllText(Path.Combine(repo.Root, "parent.txt"), "parent\n");
            EnsureIsolatedGit(repo.Root, "add", "parent.txt");
            EnsureIsolatedGit(repo.Root, "commit", "-q", "-m", "parent");
            var parentSha = RequireOut(repo.Root, ["rev-parse", "HEAD"]);
            EnsureIsolatedGit(repo.Root, "checkout", "-q", "-b", "fleet/child");
            File.WriteAllText(Path.Combine(repo.Root, "child.txt"), "child\n");
            EnsureIsolatedGit(repo.Root, "add", "child.txt");
            EnsureIsolatedGit(repo.Root, "commit", "-q", "-m", "child");
            var childSha = RequireOut(repo.Root, ["rev-parse", "HEAD"]);
            EnsureIsolatedGit(repo.Root, "push", "-q", "-u", "origin", "fleet/child");

            var store = new InMemoryDeliveryStore();
            var process = new RealGitFakeProvider
            {
                ProviderHandler = (command, arguments) =>
                {
                    if (command == "gh" && arguments is ["pr", "view", "7", ..])
                    {
                        return Ok(GithubView(state: "MERGED", headRefOid: parentSha));
                    }

                    if (command == "gh" && arguments is ["pr", "view", "9", ..])
                    {
                        return Ok(GithubView(state: "OPEN", headRefOid: null));
                    }

                    if (command == "gh" && arguments is ["pr", "edit", "9", ..])
                    {
                        return Ok();
                    }

                    throw new InvalidOperationException(
                        $"unexpected provider call {command} {string.Join(' ', arguments)}");
                },
            };
            var board = new FleetBoard(
                repo.Root,
                new FleetDbContextFactory(repo.Root),
                TestClocks.Real(),
                LoadUnenforced(repo.Root),
                process,
                new SystemProcessRunner(),
                new DeliveryQueryHandler(store),
                new DeliveryStateCommandHandler(store),
                new SystemGitProbe(),
                TestFiles.FileSystem);
            FleetTask parentTask = board.AddTask(new AddTaskRequest
            {
                Title = "parent",
                Acceptance = "done",
                Ready = true,
            });
            FleetTask childTask = board.AddTask(new AddTaskRequest
            {
                Title = "child",
                Acceptance = "done",
                Ready = true,
            });
            SetTaskFields(board, parentTask.Id, TaskStatus.Doing, "fleet/parent", worktree: null, parentSha, null);
            SetTaskFields(board, childTask.Id, TaskStatus.Review, "fleet/child", repo.Root, childSha, parentTask.Id);
            _ = store.Save(Delivery(parentTask.Id, number: 7, head: parentSha, merged: true));
            _ = store.Save(
                StackedDelivery(childTask.Id, parentTask.Id, number: 9, head: childSha) with
                {
                    Branch = "fleet/child",
                    StackBaseSha = parentSha,
                });

            // Act
            DeliveryRecord record = board.RefreshDelivery(childTask.Id);

            // Assert
            var newHead = RequireOut(repo.Root, ["rev-parse", "HEAD"]);
            Assert.NotEqual(childSha, newHead);
            Assert.Equal(newHead, record.HeadSha);
            Assert.Equal("main", record.BaseBranch);
            Assert.Null(record.StackParentId);
            Assert.Null(record.StackBaseSha);
            Assert.Null(record.PendingRetargetHeadSha);
            Assert.Null(record.PendingRetargetBaseBranch);
            Assert.Equal(newHead, store.Get(childTask.Id)!.HeadSha);
            Assert.Equal(newHead, board.GetTask(childTask.Id).HeadSha);
            Assert.Equal(
                newHead,
                RequireOut(remote, ["rev-parse", "refs/heads/fleet/child"]));
            Assert.Equal(mainSha, RequireOut(repo.Root, ["rev-parse", newHead + "^"]));
            Assert.NotEqual(
                0,
                new SystemGitProbe()
                    .Run(repo.Root, "merge-base", "--is-ancestor", parentSha, newHead)
                    .ExitCode);
            Assert.Contains(
                process.ProviderCalls,
                call => call.StartsWith("gh pr edit 9 ", StringComparison.Ordinal)
                        && call.Contains("--base main", StringComparison.Ordinal));
        }
        finally
        {
            try
            {
                Directory.Delete(remote, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }

            try
            {
                Directory.Delete(template, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    // Test kind: true external-boundary integration test of the
    // cancelled-parent retarget path against the real git executable and a local bare remote.
    [Fact]
    public void RefreshDeliveryRetargetsACancelledParentChildAtTheRealGitBoundary()
    {
        var remote = Path.Combine(
            Path.GetTempPath(),
            "oc-fleet-cancelled-remote-" + Guid.NewGuid().ToString("N") + ".git");
        var template = CreateEmptyTemplateDirectory();
        try
        {
            // Arrange
            static string RequireOut(string root, string[] arguments) =>
                IsolatedGitOut(root, arguments)
                ?? throw new InvalidOperationException("git output was empty");

            using var repo = new RepoFixture();
            // Mirror a developer machine that requests signed commits and
            // pushes: the fixture and delivery adapter must explicitly override
            // both settings instead of inheriting ambient configuration.
            EnsureIsolatedGit(repo.Root, "config", "--local", "commit.gpgsign", "true");
            EnsureIsolatedGit(repo.Root, "config", "--local", "push.gpgSign", "true");
            Directory.CreateDirectory(remote);
            EnsureIsolatedGit(
                remote,
                "init",
                "--bare",
                "-q",
                "--initial-branch=main",
                "--template=" + template);
            File.AppendAllText(
                Path.Combine(repo.Root, ".git", "info", "exclude"),
                "\n.fleet/\nworktree/\n");
            EnsureIsolatedGit(repo.Root, "remote", "add", "origin", remote);
            EnsureIsolatedGit(repo.Root, "push", "-q", "origin", "main");
            var mainSha = RequireOut(repo.Root, ["rev-parse", "main"]);
            EnsureIsolatedGit(repo.Root, "checkout", "-q", "-b", "fleet/parent");
            File.WriteAllText(Path.Combine(repo.Root, "parent.txt"), "parent\n");
            EnsureIsolatedGit(repo.Root, "add", "parent.txt");
            EnsureIsolatedGit(repo.Root, "commit", "-q", "-m", "parent");
            var parentSha = RequireOut(repo.Root, ["rev-parse", "HEAD"]);
            EnsureIsolatedGit(repo.Root, "checkout", "-q", "-b", "fleet/child");
            File.WriteAllText(Path.Combine(repo.Root, "child.txt"), "child\n");
            EnsureIsolatedGit(repo.Root, "add", "child.txt");
            EnsureIsolatedGit(repo.Root, "commit", "-q", "-m", "child");
            var childSha = RequireOut(repo.Root, ["rev-parse", "HEAD"]);
            EnsureIsolatedGit(repo.Root, "push", "-q", "-u", "origin", "fleet/child");

            var store = new InMemoryDeliveryStore();
            var process = new RealGitFakeProvider
            {
                ProviderHandler = (command, arguments) =>
                {
                    if (command == "gh" && arguments is ["pr", "view", "7", ..])
                    {
                        return Ok(GithubView(state: "MERGED", headRefOid: parentSha));
                    }

                    if (command == "gh" && arguments is ["pr", "view", "9", ..])
                    {
                        return Ok(GithubView(state: "OPEN", headRefOid: null));
                    }

                    if (command == "gh" && arguments is ["pr", "edit", "9", ..])
                    {
                        return Ok();
                    }

                    throw new InvalidOperationException(
                        $"unexpected provider call {command} {string.Join(' ', arguments)}");
                },
            };
            var board = new FleetBoard(
                repo.Root,
                new FleetDbContextFactory(repo.Root),
                TestClocks.Real(),
                LoadUnenforced(repo.Root),
                process,
                new SystemProcessRunner(),
                new DeliveryQueryHandler(store),
                new DeliveryStateCommandHandler(store),
                new SystemGitProbe(),
                TestFiles.FileSystem);
            FleetTask parentTask = board.AddTask(new AddTaskRequest
            {
                Title = "parent",
                Acceptance = "done",
                Ready = true,
            });
            FleetTask childTask = board.AddTask(new AddTaskRequest
            {
                Title = "child",
                Acceptance = "done",
                Ready = true,
            });
            SetTaskFields(board, parentTask.Id, TaskStatus.Cancelled, "fleet/parent", worktree: null, parentSha, null);
            SetTaskFields(board, childTask.Id, TaskStatus.Review, "fleet/child", repo.Root, childSha, parentTask.Id);
            _ = store.Save(
                StackedDelivery(childTask.Id, parentTask.Id, number: 9, head: childSha) with
                {
                    Branch = "fleet/child",
                    StackBaseSha = parentSha,
                });

            // Act
            DeliveryRecord record = board.RefreshDelivery(childTask.Id);

            // Assert
            var newHead = RequireOut(repo.Root, ["rev-parse", "HEAD"]);
            Assert.NotEqual(childSha, newHead);
            Assert.Equal(newHead, record.HeadSha);
            Assert.Equal("main", record.BaseBranch);
            Assert.Null(record.StackParentId);
            Assert.Null(record.StackBaseSha);
            Assert.Null(record.PendingRetargetHeadSha);
            Assert.Null(record.PendingRetargetBaseBranch);
            Assert.Equal(newHead, store.Get(childTask.Id)!.HeadSha);
            Assert.Equal(newHead, board.GetTask(childTask.Id).HeadSha);
            Assert.Equal(
                newHead,
                RequireOut(remote, ["rev-parse", "refs/heads/fleet/child"]));
            Assert.Equal(mainSha, RequireOut(repo.Root, ["rev-parse", newHead + "^"]));
            Assert.NotEqual(
                0,
                new SystemGitProbe()
                    .Run(repo.Root, "merge-base", "--is-ancestor", parentSha, newHead)
                    .ExitCode);
            Assert.Contains(
                process.ProviderCalls,
                call => call.StartsWith("gh pr edit 9 ", StringComparison.Ordinal)
                        && call.Contains("--base main", StringComparison.Ordinal));
        }
        finally
        {
            try
            {
                Directory.Delete(remote, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }

            try
            {
                Directory.Delete(template, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    private static void ScriptHeads(Harness harness, params string[] heads)
    {
        var queue = new Queue<string>(heads);
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => queue.Count > 1 ? queue.Dequeue() : queue.Peek(),
            _ => null,
        };
    }

    private static (string Parent, string Child) CancelledParentWithStackedChild(
        Harness harness,
        string provider = "github")
    {
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Cancelled, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(
            StackedDelivery(child, parent, provider: provider) with { StackBaseSha = "cut-point" });
        return (parent, child);
    }

    // Test kind: collaboration through the owned delivery process port.
    [Fact]
    public void DeliverRefusesACancelledParentCutPointOutsideTheChildHistory()
    {
        // Arrange
        using var harness = new Harness();
        Script(harness.Process, Ok("[]"));
        string child;
        (_, child) = CancelledParentWithStackedChild(harness);
        ScriptHeads(harness, "reviewed-head");
        harness.Process.GitHandler = (_, arguments) =>
            arguments[0] == "merge-base"
                ? new GitResult(1, string.Empty, string.Empty)
                : new GitResult(0, string.Empty, string.Empty);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        // Assert
        Assert.Equal("delivery_rebase_failed", error.Code);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("rebase", StringComparison.Ordinal)
                    || call.StartsWith("push", StringComparison.Ordinal));
        Assert.All(
            harness.Process.ProviderCalls,
            call => Assert.Contains("pr list", call, StringComparison.Ordinal));
    }

    // Test kind: collaboration through the owned delivery process port.
    [Fact]
    public void DeliverPinsTheRetargetLeaseToTheVerifiedRemoteTip()
    {
        // Arrange
        using var harness = new Harness();
        string parent;
        string child;
        (parent, child) = CancelledParentWithStackedChild(harness);
        ScriptHeads(harness, "reviewed-head", "rebased-head");
        harness.Process.GitHandler = (_, arguments) => arguments[0] == "ls-remote"
            ? new GitResult(0, "reviewed-head\trefs/heads/fleet/" + child + "\n", string.Empty)
            : new GitResult(0, string.Empty, string.Empty);
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "fleet/" + parent)), Ok());

        // Act
        _ = harness.Board.Deliver(child);

        // Assert
        Assert.Contains(
            $"push --force-with-lease=refs/heads/fleet/{child}:reviewed-head -u origin fleet/{child}",
            harness.Process.GitCalls);
    }

    // Test kind: collaboration through the owned delivery process port.
    [Fact]
    public void DeliverRefusesToOverwriteAnUnreviewedRemoteChildTip()
    {
        // Arrange
        using var harness = new Harness();
        string child;
        (_, child) = CancelledParentWithStackedChild(harness);
        ScriptHeads(harness, "reviewed-head", "rebased-head");
        harness.Process.GitHandler = (_, arguments) => arguments[0] == "ls-remote"
            ? new GitResult(0, "foreign-head\trefs/heads/fleet/" + child + "\n", string.Empty)
            : new GitResult(0, string.Empty, string.Empty);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        // Assert
        Assert.Equal("delivery_remote_changed", error.Code);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("push", StringComparison.Ordinal));
        Assert.Empty(harness.Process.ProviderCalls);
    }

    // Test kind: collaboration through the owned delivery process port.
    [Theory]
    [InlineData("github")]
    [InlineData("gitlab")]
    public void DeliverKeepsTheOldBaseMarkedWhenTheProviderEditFails(string provider)
    {
        // Arrange
        var gitlab = provider == "gitlab";
        using var harness = new Harness(remoteUrl: gitlab ? GitlabRemote : GithubRemote);
        string parent;
        string child;
        (parent, child) = CancelledParentWithStackedChild(harness, provider);
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => gitlab ? GitlabRemote : GithubRemote,
            "rev-parse" => "reviewed-head",
            _ => null,
        };
        Script(
            harness.Process,
            Ok(gitlab ? GitlabFind(9, baseBranch: "fleet/" + parent) : GithubFind(9, baseBranch: "fleet/" + parent)),
            Fail("boom"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        // Assert
        Assert.Equal("delivery_unsafe", error.Code);
        DeliveryRecord saved = harness.Store.Get(child)!;
        Assert.Equal("main", saved.BaseBranch);
        Assert.Null(saved.StackParentId);
        Assert.Equal("fleet/" + parent, saved.PendingBaseEditFromBranch);
    }

    // Test kind: collaboration through the owned delivery process port.
    [Theory]
    [InlineData("github", "--base main")]
    [InlineData("gitlab", "--target-branch main")]
    public void DeliverRetriesOnlyTheProviderEditAfterAFailedBaseEdit(string provider, string expectedFlag)
    {
        // Arrange
        var gitlab = provider == "gitlab";
        using var harness = new Harness(remoteUrl: gitlab ? GitlabRemote : GithubRemote);
        string parent;
        string child;
        (parent, child) = CancelledParentWithStackedChild(harness, provider);
        _ = harness.Store.Save(
            StackedDelivery(child, parent, provider: provider) with
            {
                BaseBranch = "main",
                StackParentId = null,
                StackOrder = null,
                HeadSha = "rebased-head",
                PendingBaseEditFromBranch = "fleet/" + parent,
            });
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => gitlab ? GitlabRemote : GithubRemote,
            "rev-parse" => "rebased-head",
            _ => null,
        };
        Script(harness.Process, Ok(gitlab ? GitlabFind(9) : GithubFind(9)), Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(child);

        // Assert
        Assert.Contains(expectedFlag, harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("rebase", StringComparison.Ordinal));
        Assert.Null(record.PendingBaseEditFromBranch);
        Assert.Null(harness.Store.Get(child)!.PendingBaseEditFromBranch);
    }

    // Test kind: contract test of the GitLab mapping for a cancelled-parent retarget.
    [Fact]
    public void DeliverRetargetsAGitlabChildOfACancelledParentToTheConfiguredBase()
    {
        // Arrange
        using var harness = new Harness(remoteUrl: GitlabRemote);
        string parent;
        string child;
        (parent, child) = CancelledParentWithStackedChild(harness, "gitlab");
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GitlabRemote,
            "rev-parse" => "reviewed-head",
            _ => null,
        };
        Script(harness.Process, Ok(GitlabFind(9, baseBranch: "fleet/" + parent)), Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(child);

        // Assert
        Assert.Equal("main", record.BaseBranch);
        Assert.Contains("rebase --onto origin/main cut-point", harness.Process.GitCalls);
        Assert.Contains("--target-branch main", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
    }

    // Test kind: state-based unit over the delivery command with an explicit base.
    [Fact]
    public void DeliverStoresTheRequestedBaseForAChildOfACancelledParent()
    {
        // Arrange
        using var harness = new Harness();
        string parent;
        string child;
        (parent, child) = CancelledParentWithStackedChild(harness);
        ScriptHeads(harness, "reviewed-head");
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "fleet/" + parent)), Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(child, "fleet", null, "main");

        // Assert
        Assert.Equal("main", record.BaseBranch);
        Assert.Equal("main", record.BaseBranchOverride);
        Assert.Equal("main", harness.Store.Get(child)!.BaseBranchOverride);
        Assert.Contains("--base main", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
    }

    // Test kind: state-based unit over the delivery command with an explicit base.
    [Fact]
    public void DeliverRequestsTheBaseBranchForAFirstDeliveryWithNoStoredState()
    {
        // Arrange
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, branch: null, title: "child");
        Script(harness.Process, Ok("[]"), Ok("https://github.com/acme/repo/pull/31\n"));

        // Act
        DeliveryRecord record = harness.Board.Deliver(id, "fleet", null, " release ");

        // Assert
        Assert.Equal("release", record.BaseBranch);
        Assert.Equal("release", harness.Store.Get(id)!.BaseBranchOverride);
    }

    // Test kind: state-based unit over the delivery command with a stored base.
    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void DeliverKeepsTheStoredBaseWhenNoneIsRequested(string? requested)
    {
        // Arrange
        using var harness = new Harness();
        string parent;
        string child;
        (parent, child) = CancelledParentWithStackedChild(harness);
        _ = harness.Store.Save(harness.Store.Get(child)! with { BaseBranchOverride = "release" });
        ScriptHeads(harness, "reviewed-head");
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "fleet/" + parent)), Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(child, "fleet", null, requested);

        // Assert
        Assert.Equal("release", record.BaseBranch);
        Assert.Equal("release", harness.Store.Get(child)!.BaseBranchOverride);
    }

    // Test kind: state-based unit over the delivery command with a stored base.
    [Fact]
    public void DeliverReplacesTheStoredBaseWithTheRequestedOne()
    {
        // Arrange
        using var harness = new Harness();
        string parent;
        string child;
        (parent, child) = CancelledParentWithStackedChild(harness);
        _ = harness.Store.Save(harness.Store.Get(child)! with { BaseBranchOverride = "release" });
        ScriptHeads(harness, "reviewed-head");
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "fleet/" + parent)), Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(child, "fleet", null, "main");

        // Assert
        Assert.Equal("main", record.BaseBranch);
        Assert.Equal("main", harness.Store.Get(child)!.BaseBranchOverride);
    }

    // Test kind: collaboration through the owned delivery process port.
    [Fact]
    public void MergeRetriesAnUnconfirmedBaseEditBeforeMerging()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, headSha: null, title: "child");
        _ = harness.Store.Save(
            Delivery(id, head: "child-head", review: "fleet_approved") with
            {
                Prose = Explanation,
                PendingBaseEditFromBranch = "fleet/T-9999",
            });
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        // Act
        FleetTask finished = harness.Board.MergeDelivery(id);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
        Assert.Contains("pr edit 7", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.Contains("--base main", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.Null(harness.Store.Get(id)!.PendingBaseEditFromBranch);
    }

    // Test kind: collaboration through the owned delivery process port.
    [Fact]
    public void MergeRefusesWhileTheRequestBaseIsStillUnconfirmed()
    {
        // Arrange
        using var harness = new Harness(enforceBody: true);
        var id = harness.NewTask(harness.Worktree, headSha: null, title: "child");
        _ = harness.Store.Save(
            Delivery(id, head: "child-head", review: "fleet_approved") with
            {
                Prose = Explanation,
                PendingBaseEditFromBranch = "fleet/T-9999",
            });
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: "APPROVED",
                statusCheckRollup: new object[] { Check("SUCCESS") })),
            Fail("denied"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(id));

        // Assert
        Assert.Equal("delivery_unsafe", error.Code);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains("pr merge", StringComparison.Ordinal));
        Assert.Equal("fleet/T-9999", harness.Store.Get(id)!.PendingBaseEditFromBranch);
    }

    // Test kind: collaboration through the owned delivery process port.
    [Fact]
    public void DeliverLeavesACancelledParentEvenWhenAnotherDependencyIsLive()
    {
        // Arrange
        using var harness = new Harness();
        string child;
        (_, child) = CancelledParentWithStackedChild(harness);
        var live = harness.NewTask(harness.Worktree, branch: "fleet/live-branch", status: TaskStatus.Review, title: "live");
        _ = harness.Board.AddDependency(child, live);
        ScriptHeads(harness, "reviewed-head", "rebased-head");
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "fleet/T-old")), Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(child);

        // Assert
        Assert.Equal("fleet/live-branch", record.BaseBranch);
        Assert.Equal(live, record.StackParentId);
        Assert.Contains("rebase --onto origin/fleet/live-branch cut-point", harness.Process.GitCalls);
        Assert.Contains("--base fleet/live-branch", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
    }

    // Test kind: collaboration through the owned delivery process port.
    [Fact]
    public void DeliverKeepsAnExplicitOverrideOverACancelledParent()
    {
        // Arrange
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Cancelled, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(
            StackedDelivery(child, parent) with
            {
                BaseBranch = "release",
                BaseBranchOverride = "release",
            });
        ScriptHeads(harness, "reviewed-head");
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "release")), Ok());

        // Act
        DeliveryRecord record = harness.Board.Deliver(child);

        // Assert
        Assert.Equal("release", record.BaseBranch);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("rebase", StringComparison.Ordinal));
    }

    // Test kind: collaboration through the owned delivery process port.
    [Fact]
    public void RefreshDeliveryRetargetsAChildOfACancelledParent()
    {
        // Arrange
        using var harness = new Harness();
        string parent;
        string child;
        (parent, child) = CancelledParentWithStackedChild(harness);
        _ = harness.Store.Save(Delivery(parent, head: "parent-head"));
        Script(
            harness.Process,
            Ok(GithubView(headRefOid: "parent-head")),
            Ok(GithubView()),
            Ok(),
            Ok(GithubView()));

        // Act
        DeliveryRecord record = harness.Board.RefreshDelivery(child);

        // Assert
        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Contains("rebase --onto origin/main cut-point", harness.Process.GitCalls);
        Assert.Contains("--base main", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
    }

    // Test kind: state-based unit test of the pure planner.
    [Fact]
    public void RetargetPushArgumentsPinTheLeaseOrRefuseAnUnknownTip()
    {
        // Arrange
        string?[] trusted = [null, "known"];

        // Act
        var fresh = DeliveryRetargetPlanner.RetargetPushArguments("b", null, trusted);
        var pinned = DeliveryRetargetPlanner.RetargetPushArguments("b", "known", trusted);
        FleetException error = Assert.Throws<FleetException>(
            () => DeliveryRetargetPlanner.RetargetPushArguments("b", "other", trusted));

        // Assert
        Assert.Equal(["push", "-u", "origin", "b"], fresh);
        Assert.Equal(["push", "--force-with-lease=refs/heads/b:known", "-u", "origin", "b"], pinned);
        Assert.Equal("delivery_remote_changed", error.Code);
    }

    // Test kind: state-based unit test of the pure planner.
    [Fact]
    public void ShouldRetargetFollowsACancelledRecordedParentEvenWithAnotherPlannedParent()
    {
        // Arrange
        var previous = new DeliveryRecord { TaskId = "T-1", Branch = "fleet/T-1", StackParentId = "T-2" };
        var plan = new DeliveryStackPlan("fleet/T-3", "T-3", 2, null);

        // Act
        var live = DeliveryRetargetPlanner.ShouldRetarget(previous, plan);
        var cancelled = DeliveryRetargetPlanner.ShouldRetarget(previous, plan, recordedParentCancelled: true);

        // Assert
        Assert.False(live);
        Assert.True(cancelled);
    }

    private static void SetTaskFields(
        FleetBoard board,
        string taskId,
        TaskStatus status,
        string? branch,
        string? worktree,
        string? headSha,
        string? parentId)
    {
        using FleetDbContext database = board.NewContext();
        TaskEntity entity = database.Tasks.Single(row => row.Id == taskId);
        entity.Status = status;
        entity.Branch = branch;
        entity.Worktree = worktree;
        entity.HeadSha = headSha;
        entity.ParentId = parentId;
        database.SaveChanges();
    }

    private static void AssertNoParentWrite(Harness harness)
    {
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("push", StringComparison.Ordinal)
                    || call.StartsWith("fetch", StringComparison.Ordinal)
                    || call.StartsWith("rebase", StringComparison.Ordinal));
        Assert.Empty(harness.Process.ProviderCalls);
    }

    /// <summary>
    /// A refused refresh may still read the parent and the child request, but
    /// it must never rewrite a branch or edit/create a request.
    /// </summary>
    private static void AssertNoRetargetWrite(Harness harness)
    {
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("push", StringComparison.Ordinal)
                    || call.StartsWith("fetch", StringComparison.Ordinal)
                    || call.StartsWith("rebase", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains(" edit ", StringComparison.Ordinal)
                    || call.Contains(" update ", StringComparison.Ordinal)
                    || call.Contains(" create ", StringComparison.Ordinal));
    }

    private sealed class AlwaysLockedFileSystem : IFleetFileSystem
    {
        public int CreateDirectoryCalls { get; private set; }

        public bool FileExists(string path) => false;

        public bool DirectoryExists(string path) => false;

        public string ReadAllText(string path) => throw new InvalidOperationException();

        public string ReadAllText(string path, System.Text.Encoding encoding) =>
            throw new InvalidOperationException();

        public long GetFileLength(string path) => throw new InvalidOperationException();

        public void WriteAllText(string path, string contents) => throw new InvalidOperationException();

        public void WriteAllText(string path, string contents, System.Text.Encoding encoding) =>
            throw new InvalidOperationException();

        public void AppendAllText(string path, string contents, System.Text.Encoding encoding) =>
            throw new InvalidOperationException();

        public byte[] ReadAllBytes(string path) => throw new InvalidOperationException();

        public byte[] ReadAllBytesShared(string path) => throw new InvalidOperationException();

        public void WriteAllBytes(string path, byte[] content) => throw new InvalidOperationException();

        public void Move(string source, string destination) => throw new InvalidOperationException();

        public void MoveWithoutOverwrite(string source, string destination) =>
            throw new InvalidOperationException();

        public void MoveDirectory(string source, string destination) =>
            throw new InvalidOperationException();

        public void DeleteFile(string path) => throw new InvalidOperationException();

        public void DeleteDirectory(string path, bool recursive) => throw new InvalidOperationException();

        public void CreateDirectory(string path) => CreateDirectoryCalls++;

        public string NewTemporaryPath(string prefix, string extension) =>
            throw new InvalidOperationException();

        public IReadOnlyList<string> GetFileSystemEntries(string path) =>
            throw new InvalidOperationException();

        public void CreatePrivateDirectory(string path) => CreateDirectoryCalls++;

        public Stream OpenExclusive(string path) => throw new IOException("locked");

        public int ProcessId => 0;

        public string NewLine => "\n";

        public string HomeDirectory => string.Empty;
    }

    private static DeliveryRecord Record(string taskId, int number) => new()
    {
        TaskId = taskId,
        Branch = "fleet/" + taskId,
        Provider = "github",
        BaseBranch = "main",
        PullRequestNumber = number,
        Url = $"https://github.com/acme/repo/pull/{number}",
        HeadSha = Head,
        ChecksState = "success",
        ChecksTotal = 1,
        ChecksPassing = 1,
        ReviewState = "approved",
        Approvals = 1,
        Mergeable = "MERGEABLE",
    };

    private static DeliveryRecord Delivery(
        string taskId,
        int number = 7,
        string provider = "github",
        string? head = Head,
        string checks = "success",
        string review = "approved",
        string? mergeable = "MERGEABLE",
        bool merged = false,
        string? url = null) => new()
        {
            TaskId = taskId,
            Branch = "fleet/" + taskId,
            Provider = provider,
            BaseBranch = "main",
            PullRequestNumber = number,
            Url = url ?? $"https://{provider}.example/pull/{number}",
            HeadSha = head,
            ChecksState = checks,
            ChecksTotal = 1,
            ChecksPassing = checks == "success" ? 1 : 0,
            ChecksFailing = checks == "failure" ? 1 : 0,
            ReviewState = review,
            Approvals = review is "approved" or "fleet_approved" ? 1 : 0,
            Mergeable = mergeable,
            Merged = merged,
        };

    private static DeliveryRecord StackedDelivery(
        string taskId,
        string parentId,
        string provider = "github",
        int number = 9,
        string? head = Head) => new()
        {
            TaskId = taskId,
            Branch = "fleet/" + taskId,
            Provider = provider,
            BaseBranch = "fleet/" + parentId,
            StackParentId = parentId,
            StackOrder = 2,
            PullRequestNumber = number,
            Url = $"https://{provider}.example/pull/{number}",
            HeadSha = head,
            ChecksState = "success",
            ReviewState = "approved",
            Mergeable = "MERGEABLE",
        };

    /// <summary>
    /// A child whose parent delivery already merged, so the next delivery must
    /// rebase the child onto the configured base before retargeting.
    /// </summary>
    private static string StackedChildAwaitingRetarget(Harness harness)
    {
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = harness.Store.Save(Delivery(
            parent,
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = harness.Store.Save(StackedDelivery(child, parent));
        return child;
    }

    private static int RetargetEvents(Harness harness, string taskId) =>
        harness.Board.GetTask(taskId, includeReviews: true).Events!
            .Count(item => string.Equals(item.Kind, "delivery_retargeted", StringComparison.Ordinal));

    private static string GithubView(
        string state = "OPEN",
        string? reviewDecision = null,
        string? mergedAt = null,
        object? mergeCommit = null,
        object? statusCheckRollup = null,
        object? reviews = null,
        string? url = "https://github.com/acme/repo/pull/7",
        string? headRefOid = Head,
        string? mergeable = "MERGEABLE",
        string? mergeState = "CLEAN",
        bool includeRollup = true,
        string? title = null,
        string? body = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["number"] = 7,
            ["url"] = url,
            ["state"] = state,
            ["isDraft"] = false,
            ["reviewDecision"] = reviewDecision,
            ["mergeable"] = mergeable,
            ["mergeStateStatus"] = mergeState,
            ["reviews"] = reviews,
            ["headRefOid"] = headRefOid,
            ["mergedAt"] = mergedAt,
            ["mergeCommit"] = mergeCommit,
            ["title"] = title,
            ["body"] = body,
        };
        if (includeRollup)
        {
            payload["statusCheckRollup"] = statusCheckRollup;
        }

        return JsonSerializer.Serialize(payload);
    }

    private static string GitlabView(
        string state = "opened",
        object? headPipeline = null,
        object? approvedBy = null,
        string? detailed = "mergeable",
        bool hasConflicts = false,
        string? sha = Head,
        string? webUrl = "https://gitlab.com/acme/repo/-/merge_requests/7",
        string? squashCommit = null,
        string? mergeCommit = null,
        string? mergedAt = null,
        bool includePipeline = true,
        bool includeConflicts = true,
        string? title = null,
        string? description = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["state"] = state,
            ["detailed_merge_status"] = detailed,
            ["sha"] = sha,
            ["web_url"] = webUrl,
            ["approved_by"] = approvedBy,
            ["squash_commit_sha"] = squashCommit,
            ["merge_commit_sha"] = mergeCommit,
            ["merged_at"] = mergedAt,
            ["title"] = title,
            ["description"] = description,
        };
        if (includePipeline)
        {
            payload["head_pipeline"] = headPipeline;
        }

        if (includeConflicts)
        {
            payload["has_conflicts"] = hasConflicts;
        }

        return JsonSerializer.Serialize(payload);
    }

    private static Dictionary<string, object?> Check(string? conclusion = null, string? state = null) =>
        new()
        {
            ["conclusion"] = conclusion,
            ["state"] = state,
        };

    private static Dictionary<string, object?> Review(string? login, string? state) =>
        new()
        {
            ["author"] = login is null ? null : new Dictionary<string, object?> { ["login"] = login },
            ["state"] = state,
        };

    private static Dictionary<string, object?> Pipeline(string status) =>
        new() { ["status"] = status };

    private static string GithubFind(
        int number,
        string? head = Head,
        string state = "OPEN",
        string? baseBranch = null,
        string? title = null,
        string? body = null) =>
        JsonSerializer.Serialize(new[]
        {
            new Dictionary<string, object?>
            {
                ["number"] = number,
                ["url"] = $"https://github.com/acme/repo/pull/{number}",
                ["headRefOid"] = head,
                ["state"] = state,
                ["baseRefName"] = baseBranch,
                ["title"] = title,
                ["body"] = body,
            },
        });

    private static string GitlabFind(
        int number,
        string? head = Head,
        string state = "opened",
        string? baseBranch = null,
        string? title = null,
        string? description = null) =>
        JsonSerializer.Serialize(new[]
        {
            new Dictionary<string, object?>
            {
                ["iid"] = number,
                ["web_url"] = $"https://gitlab.com/acme/repo/-/merge_requests/{number}",
                ["sha"] = head,
                ["state"] = state,
                ["target_branch"] = baseBranch,
                ["title"] = title,
                ["description"] = description,
            },
        });

    private static FleetConfig LoadUnenforced(string root)
    {
        var config = FleetConfig.Load(root, TestFiles.FileSystem);
        config.DeliveryBody.Enabled = false;
        return config;
    }

    private sealed class Harness : IDisposable
    {
        private readonly RepoFixture _repo;

        public Harness(
            string remoteUrl = GithubRemote,
            bool recordRemote = true,
            Func<string, string?>? readConfig = null,
            IDeliveryReadPort? deliveryRead = null,
            IDeliveryWritePort? deliveryWrite = null,
            IClock? clock = null,
            bool enforceBody = false)
        {
            _repo = new RepoFixture();
            if (recordRemote)
            {
                EnsureIsolatedGit(_repo.Root, "remote", "add", "origin", remoteUrl);
            }

            Config = FleetConfig.Load(_repo.Root, TestFiles.FileSystem);
            Config.DeliveryBody.Enabled = enforceBody;
            Process = new FakeDeliveryProcess
            {
                GitOutputHandler = (_, arguments) => arguments[0] switch
                {
                    "remote" => remoteUrl,
                    "rev-parse" => Head,
                    _ => null,
                },
            };
            Store = new InMemoryDeliveryStore();
            Board = new FleetBoard(
                _repo.Root,
                new FleetDbContextFactory(_repo.Root),
                clock ?? TestClocks.Real(),
                Config,
                Process,
                TestProcesses.Runner(),
                new DeliveryQueryHandler(deliveryRead ?? Store),
                new DeliveryStateCommandHandler(deliveryWrite ?? Store),
                new SystemGitProbe(),
                TestFiles.FileSystem,
                readConfig);
        }

        public string Root => _repo.Root;

        public string Worktree => _repo.Worktree;

        public FleetConfig Config { get; }

        public InMemoryDeliveryStore Store { get; }

        public FakeDeliveryProcess Process { get; }

        public FleetBoard Board { get; }

        public string NewTask(
            string? worktree,
            string? branch = "fleet/T-0001",
            string? headSha = Head,
            int reviewCount = 0,
            bool verifyRequired = false,
            TaskStatus status = TaskStatus.Review,
            string title = "delivery coverage",
            string body = "",
            IReadOnlyList<string>? touches = null,
            string? parentId = null)
        {
            FleetTask task = Board.AddTask(new AddTaskRequest
            {
                Title = title,
                Body = body,
                Acceptance = "done",
                Touches = touches,
                ReviewCount = reviewCount,
                VerifyRequired = verifyRequired,
                Ready = true,
            });
            using FleetDbContext database = Board.NewContext();
            TaskEntity entity = database.Tasks.Single(row => row.Id == task.Id);
            entity.ReviewCount = reviewCount;
            entity.Status = status;
            entity.Worktree = worktree;
            entity.Branch = branch;
            entity.HeadSha = headSha;
            entity.ParentId = parentId;
            database.SaveChanges();
            return task.Id;
        }

        public void Approve(string taskId, string? headSha = Head) =>
            Board.RecordReview(taskId, "primary", ReviewVerdict.Approve, headSha: headSha);

        public void Verify(string taskId, string? headSha = Head) =>
            Board.RecordVerification(taskId, VerificationStatus.Pass, "ok", headSha: headSha);

        public void RemoveBaseBranchMeta()
        {
            using FleetDbContext database = Board.NewContext();
            MetaEntity? meta = database.Meta.Find("base_branch");
            if (meta is not null)
            {
                database.Meta.Remove(meta);
                database.SaveChanges();
            }
        }

        public void Dispose() => _repo.Dispose();
    }

    private sealed class SequencedClock : IClock
    {
        private readonly Queue<DateTimeOffset> _values = new();

        public bool FailOnRead { get; set; }

        public void Set(params DateTimeOffset[] values)
        {
            _values.Clear();
            foreach (DateTimeOffset value in values)
            {
                _values.Enqueue(value);
            }
        }

        public DateTimeOffset UtcNow
        {
            get
            {
                if (FailOnRead)
                {
                    throw new InvalidOperationException("unexpected clock read");
                }

                return _values.Count > 0 ? _values.Dequeue() : DateTimeOffset.UnixEpoch;
            }
        }

        public void Sleep(TimeSpan duration)
        {
        }
    }

    private sealed class InMemoryDeliveryStore : IDeliveryReadPort, IDeliveryWritePort
    {
        private readonly Dictionary<string, DeliveryRecord> _records = [with(StringComparer.Ordinal)];

        public Func<string, bool> FailUpdateFor { get; set; } = _ => false;

        public DeliveryRecord? Get(string taskId) =>
            _records.TryGetValue(taskId, out DeliveryRecord? record) ? record : null;

        public IReadOnlyList<DeliveryRecord> All() => [.. _records.Values];

        public DeliveryRecord Save(DeliveryRecord record)
        {
            _records[record.TaskId] = record;
            return record;
        }

        public DeliveryRecord Update(
            string taskId,
            Func<DeliveryRecord, DeliveryRecord> change)
        {
            if (!_records.TryGetValue(taskId, out DeliveryRecord? existing))
            {
                throw new FleetException($"delivery for {taskId} not found", "delivery_missing");
            }

            DeliveryRecord updated = change(existing);
            _records[taskId] = updated;
            return updated;
        }

        public DeliveryRecord? ReadDelivery(string taskId) => Get(taskId);

        public IReadOnlyList<DeliveryRecord> ReadDeliveries() => All();

        public DeliveryRecord SaveDelivery(DeliveryRecord record) => Save(record);

        public DeliveryRecord UpdateDelivery(
            string taskId,
            Func<DeliveryRecord, DeliveryRecord> change)
        {
            if (FailUpdateFor(taskId))
            {
                throw new InvalidOperationException("delivery update exploded");
            }

            return Update(taskId, change);
        }
    }

    private sealed class RealGitFakeProvider : IDeliveryProcess
    {
        private readonly SystemDeliveryProcess _commands =
            new(new SystemProcessRunner(), new SystemGitProbe());

        public Func<string, IReadOnlyList<string>, ProcessResult> ProviderHandler { get; set; } =
            (_, _) => Ok();

        public List<string> ProviderCalls { get; } = [];

        public GitResult Git(string root, IReadOnlyList<string> arguments) =>
            IsolatedGit(root, [.. arguments]);

        public string? GitOutput(string root, IReadOnlyList<string> arguments)
        {
            GitResult result = Git(root, arguments);
            return result.ExitCode == 0 ? result.StdOut : null;
        }

        public ProcessResult Provider(string command, string root, IReadOnlyList<string> arguments)
        {
            ProviderCalls.Add($"{command} {string.Join(' ', arguments)}");
            return ProviderHandler(command, arguments);
        }

        public bool HasCommand(string command) => command == "gh" || _commands.HasCommand(command);
    }

    private sealed class FakeDeliveryProcess : IDeliveryProcess
    {
        public Func<string, IReadOnlyList<string>, GitResult> GitHandler { get; set; } =
            (_, _) => new GitResult(0, string.Empty, string.Empty);

        public Func<string, IReadOnlyList<string>, string?> GitOutputHandler { get; set; } =
            (_, _) => null;

        public Func<string, IReadOnlyList<string>, ProcessResult> ProviderHandler { get; set; } =
            (command, arguments) =>
                throw new InvalidOperationException(
                    $"unexpected {command} {string.Join(' ', arguments)}");

        public Func<string, bool> HasCommandHandler { get; set; } = _ => true;

        public List<string> GitCalls { get; } = [];

        public List<string> ProviderCalls { get; } = [];

        public GitResult Git(string root, IReadOnlyList<string> arguments)
        {
            GitCalls.Add(string.Join(' ', arguments));
            return GitHandler(root, arguments);
        }

        public string? GitOutput(string root, IReadOnlyList<string> arguments) =>
            GitOutputHandler(root, arguments);

        public ProcessResult Provider(string command, string root, IReadOnlyList<string> arguments)
        {
            ProviderCalls.Add($"{command} {string.Join(' ', arguments)}");
            return ProviderHandler(command, arguments);
        }

        public bool HasCommand(string command) => HasCommandHandler(command);
    }

    private static void Script(FakeDeliveryProcess process, params ProcessResult[] responses)
    {
        var queue = new Queue<ProcessResult>(responses);
        process.ProviderHandler = (command, arguments) =>
            queue.Count > 0
                ? queue.Dequeue()
                : throw new InvalidOperationException(
                    $"unexpected {command} {string.Join(' ', arguments)}");
    }

    private static void WriteConfig(string root, string json)
    {
        var path = Path.Combine(root, FleetRoot.FleetDir, FleetRoot.ConfigName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
    }

    private static ProcessResult Ok(string stdout = "") => new(0, stdout, string.Empty);

    private static ProcessResult Fail(string message) => new(1, string.Empty, message);

    private sealed class RepoFixture : IDisposable
    {
        private readonly string _template;

        public RepoFixture()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-delivery-coverage-" + Guid.NewGuid().ToString("N"));
            _template = CreateEmptyTemplateDirectory();
            Directory.CreateDirectory(Root);
            EnsureIsolatedGit(
                Root,
                "init",
                "-q",
                "--initial-branch=main",
                "--template=" + _template);
            EnsureIsolatedGit(Root, "config", "--local", "user.email", "fleet@example.test");
            EnsureIsolatedGit(Root, "config", "--local", "user.name", "Fleet Test");
            EnsureIsolatedGit(Root, "config", "--local", "commit.gpgsign", "false");
            EnsureIsolatedGit(Root, "config", "--local", "push.gpgSign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            EnsureIsolatedGit(Root, "add", "README.md");
            EnsureIsolatedGit(Root, "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
            Worktree = Path.Combine(Root, "worktree");
            Directory.CreateDirectory(Worktree);
        }

        public string Root { get; }

        public string Worktree { get; }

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

            try
            {
                Directory.Delete(_template, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }
}

/// <summary>
/// State-based unit tables for the pure delivery stack and retarget decisions.
/// </summary>
public sealed class DeliveryRetargetPlannerTests
{
    private const string Head = "reviewed-head";

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(null, "T-0001", false)]
    [InlineData("T-0001", "T-0001", false)]
    [InlineData("T-0001", null, true)]
    public void ShouldRetargetOnlyClearsARecordedStackParent(
        string? previousParent,
        string? plannedParent,
        bool expected)
    {
        // Arrange
        DeliveryRecord? previous = previousParent is null
            ? null
            : Delivery("T-0002") with { StackParentId = previousParent };
        var plan = new DeliveryStackPlan("main", plannedParent, plannedParent is null ? null : 2, null);

        // Act
        var actual = DeliveryRetargetPlanner.ShouldRetarget(previous, plan);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(null, false, false, false, false)]
    [InlineData("T-0001", true, false, false, false)]
    [InlineData("T-0001", false, true, false, false)]
    [InlineData("T-0001", false, false, true, false)]
    [InlineData("T-0001", false, false, false, true)]
    public void CanRetargetOnRefreshRejectsTerminalOrOverriddenRecords(
        string? parent,
        bool merged,
        bool closed,
        bool overridden,
        bool expected)
    {
        // Arrange
        DeliveryRecord record = Delivery("T-0002") with
        {
            StackParentId = parent,
            Merged = merged,
            Closed = closed,
            BaseBranchOverride = overridden ? "release" : null,
        };

        // Act
        var actual = DeliveryRetargetPlanner.CanRetargetOnRefresh(record);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(null, false, null, null, "other", false)]
    [InlineData("   ", false, null, null, "other", false)]
    [InlineData("reviewed", false, null, null, "reviewed", false)]
    [InlineData("reviewed", false, null, null, "moved", true)]
    [InlineData("reviewed", true, null, null, "moved", true)]
    [InlineData("reviewed", true, "other", null, "other", false)]
    [InlineData("reviewed", true, "other", "pending", "pending", false)]
    [InlineData("reviewed", true, "other", "pending", "moved", true)]
    public void RequireReviewedHeadAcceptsReviewedDeliveredAndPendingHeads(
        string? taskHead,
        bool previousExists,
        string? previousHead,
        string? pendingHead,
        string actual,
        bool throws)
    {
        // Arrange
        DeliveryRecord? previous = previousExists
            ? Delivery("T-0001") with
            {
                HeadSha = previousHead,
                PendingRetargetHeadSha = pendingHead,
            }
            : null;

        // Act
        Exception exception = Xunit.Record.Exception(
            () => DeliveryRetargetPlanner.RequireReviewedHead(taskHead, previous, actual));

        // Assert
        if (throws)
        {
            FleetException error = Assert.IsType<FleetException>(exception);
            Assert.Equal("candidate_moved", error.Code);
            Assert.Contains($"worktree HEAD {actual} does not match reviewed HEAD {taskHead}", error.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(exception);
        }
    }

    [Theory]
    [InlineData(null, false, null, null, null, null)]
    [InlineData("T-0001", false, null, null, "T-0001", null)]
    [InlineData("T-0001", true, "T-0001", null, "T-0001", null)]
    [InlineData("T-0001", true, "T-0001", "cut", "T-0001", "cut")]
    [InlineData("T-0001", true, "T-0001", "", "T-0001", "")]
    [InlineData("T-0001", true, "T-0002", "cut", "T-0001", null)]
    public void PlanStackBaseReusesOnlyTheSameParentsCapturedCutPoint(
        string? plannedParent,
        bool previousExists,
        string? previousParent,
        string? previousBase,
        string? expectedParent,
        string? expectedRecorded)
    {
        // Arrange
        var plan = new DeliveryStackPlan("main", plannedParent, plannedParent is null ? null : 2, null);
        DeliveryRecord? previous = previousExists
            ? Delivery("T-0002") with { StackParentId = previousParent, StackBaseSha = previousBase }
            : null;

        // Act
        StackBasePlan decision = DeliveryRetargetPlanner.PlanStackBase(plan, previous);

        // Assert
        Assert.Equal(expectedParent, decision.ParentId);
        Assert.Equal(expectedRecorded, decision.RecordedSha);
    }

    [Theory]
    [InlineData("parent-head", null, "parent-head")]
    [InlineData("parent-head", "   ", "parent-head")]
    [InlineData("parent-head", "merge-base", "merge-base")]
    public void SelectCapturedStackBaseFallsBackToTheParentHead(
        string parentHead,
        string? mergeBase,
        string expected)
    {
        // Arrange - inputs above describe the observed parent and merge base.

        // Act
        var actual = DeliveryRetargetPlanner.SelectCapturedStackBase(parentHead, mergeBase);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("fleet/T-0001", null, 1, "boom", new[] { "push", "-u", "origin", "fleet/T-0001" })]
    [InlineData("fleet/T-0001", "remote-head", 0, "", new[] { "push", "-u", "origin", "fleet/T-0001" })]
    [InlineData("fleet/T-0001", "remote-head", 1, "", new[] { "push", "--force-with-lease=refs/heads/fleet/T-0001:remote-head", "-u", "origin", "fleet/T-0001" })]
    [InlineData("fleet/T-0001", "remote-head", 2, "boom", null)]
    public void PushArgumentsLeaseOnlyWhenTheRemoteHeadIsNotAnAncestor(
        string branch,
        string? remoteHead,
        int ancestorExit,
        string ancestorDetail,
        string[]? expected)
    {
        // Arrange - inputs above describe the observed remote and ancestry.

        // Act
        string[]? actual = null;
        FleetException? error = null;
        try
        {
            actual = DeliveryRetargetPlanner.PushArguments(
                branch,
                remoteHead,
                ancestorExit,
                ancestorDetail);
        }
        catch (FleetException exception)
        {
            error = exception;
        }

        // Assert
        if (expected is null)
        {
            Assert.Null(actual);
            Assert.NotNull(error);
            Assert.Equal("delivery_remote_unreadable", error!.Code);
            Assert.Contains($"cannot compare remote head {remoteHead} with HEAD: {ancestorDetail}", error.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal(expected, actual);
        }
    }

    [Theory]
    [InlineData(1, "refs/heads/fleet/T-0001  remote\n", null, "cannot read the remote branch fleet/T-0001: boom")]
    [InlineData(0, "", null, null)]
    [InlineData(0, " \n", null, null)]
    [InlineData(0, "abc\trefs/heads/fleet/T-0001\n", "abc", null)]
    [InlineData(0, "other\trefs/heads/other\nabc  refs/heads/fleet/T-0001\n", "abc", null)]
    [InlineData(0, "abc\trefs/heads/fleet/T-0001\ndef\trefs/heads/fleet/T-0001\n", null, "cannot identify a unique remote head for fleet/T-0001")]
    [InlineData(0, "abc\trefs/heads/other\n", null, "cannot identify a unique remote head for fleet/T-0001")]
    [InlineData(0, "abc\trefs/heads/fleet/T-0001\textra\n", null, "cannot identify a unique remote head for fleet/T-0001")]
    public void ReadRemoteBranchHeadFailsClosedOnAmbiguousOutput(
        int exit,
        string stdout,
        string? expectedHead,
        string? expectedError)
    {
        // Arrange - inputs above describe one ls-remote result.

        // Act
        string? actual = null;
        FleetException? error = null;
        try
        {
            actual = DeliveryRetargetPlanner.ReadRemoteBranchHead("fleet/T-0001", exit, stdout, "boom");
        }
        catch (FleetException exception)
        {
            error = exception;
        }

        // Assert
        if (expectedError is null)
        {
            Assert.Null(error);
            Assert.Equal(expectedHead, actual);
        }
        else
        {
            Assert.Null(actual);
            Assert.NotNull(error);
            Assert.Equal("delivery_remote_unreadable", error!.Code);
            Assert.Equal(expectedError, error.Message);
        }
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("T-0001", null, "T-0001")]
    [InlineData("T-0001", "T-0001", "T-0001")]
    [InlineData("T-0001", "T-0002", null)]
    public void StackParentToCheckIgnoresMissingOverriddenOrReparentedStacks(
        string? previousParent,
        string? plannedParent,
        string? expected)
    {
        // Arrange
        DeliveryRecord? previous = previousParent is null
            ? null
            : Delivery("T-0002") with { StackParentId = previousParent };
        DeliveryStackPlan? plan = plannedParent is null
            ? null
            : new DeliveryStackPlan("main", plannedParent, 2, null);

        // Act
        var actual = DeliveryRetargetPlanner.StackParentToCheck(previous, plan);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void StackParentToCheckSkipsAnOverriddenStack()
    {
        // Arrange
        DeliveryRecord previous = Delivery("T-0001") with
        {
            StackParentId = "T-0001",
            BaseBranchOverride = "release",
        };

        // Act
        var actual = DeliveryRetargetPlanner.StackParentToCheck(previous, null);

        // Assert
        Assert.Null(actual);
    }

    [Theory]
    [InlineData(false, "none", "none", null, "has been deleted from the board", "unknown branch", "restore or reopen")]
    [InlineData(false, "none", "merged", null, null, null, null)]
    [InlineData(false, "cancelled", "none", "fleet/T-0001", null, null, null)]
    [InlineData(false, "cancelled", "open", "fleet/T-0001", null, null, null)]
    [InlineData(false, "cancelled", "closed", "fleet/T-0001", null, null, null)]
    [InlineData(false, "cancelled", "merged", null, null, null, null)]
    [InlineData(false, "done", "none", "fleet/T-0001", "has no delivery state", "fleet/T-0001", "restore or reopen")]
    [InlineData(false, "blocked", "none", "fleet/T-0001", "has no delivery state", "fleet/T-0001", "restore or reopen")]
    [InlineData(false, "review", "none", "fleet/T-0001", null, null, null)]
    [InlineData(false, "review-no-branch", "none", "fallback-base", "has no branch left", "fallback-base", "restore or reopen")]
    [InlineData(false, "review-no-branch", "open", null, "has no branch left", "fleet/T-0001", "restore or reopen")]
    [InlineData(false, "done", "closed", null, "has a closed pull/merge request that never merged", "fleet/T-0001", "restore or reopen")]
    [InlineData(false, "done", "open", null, "has no merged pull/merge request (parent status done)", "fleet/T-0001", "restore or reopen")]
    [InlineData(false, "blocked", "open", null, "has no merged pull/merge request (parent status blocked)", "fleet/T-0001", "restore or reopen")]
    [InlineData(false, "review", "open", null, null, null, null)]
    [InlineData(false, "review", "closed", null, "has a closed pull/merge request that never merged", "fleet/T-0001", "restore or reopen")]
    [InlineData(true, "none", "none", "fleet/T-0001", "has been deleted from the board", "fleet/T-0001", "restore or reopen")]
    [InlineData(true, "none", "merged", "fleet/T-0001", "has been deleted from the board", "fleet/T-0001", "refresh the child")]
    [InlineData(true, "cancelled", "none", "fleet/T-0001", "was cancelled", "fleet/T-0001", "restore or reopen")]
    [InlineData(true, "cancelled", "merged", "fleet/T-0001", "was cancelled", "fleet/T-0001", "refresh the child")]
    [InlineData(true, "review", "merged", "fleet/T-0001", null, null, null)]
    [InlineData(true, "review", "none", "fleet/T-0001", null, null, null)]
    [InlineData(true, "done", "open", "fleet/T-0001", "has no merged pull/merge request (parent status done)", "fleet/T-0001", "restore or reopen")]
    public void RequireStackParentAvailableTable(
        bool requireRetargetable,
        string parentTaskKind,
        string parentKind,
        string? previousBase,
        string? expectedDetail,
        string? expectedBranch,
        string? expectedHint)
    {
        // Arrange
        FleetTask? parentTask = ParentTask(parentTaskKind);
        DeliveryRecord? parent = parentKind == "none" ? null : Delivery("T-0001") with
        {
            Branch = "fleet/T-0001",
            Merged = parentKind == "merged",
            Closed = parentKind == "closed",
        };

        // Act
        Exception exception = Xunit.Record.Exception(
            () => DeliveryRetargetPlanner.RequireStackParentAvailable(
                "T-0002",
                "T-0001",
                previousBase,
                requireRetargetable,
                parentTask,
                parent));

        // Assert
        if (expectedDetail is null)
        {
            Assert.Null(exception);
        }
        else
        {
            FleetException error = Assert.IsType<FleetException>(exception);
            Assert.Equal("delivery_parent_unavailable", error.Code);
            Assert.Contains($"stack parent T-0001 ({expectedBranch}) of T-0002 {expectedDetail};", error.Message, StringComparison.Ordinal);
            Assert.Contains(expectedHint!, error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false, null, null, false, null)]
    [InlineData(true, "recorded-base", "parent-head", false, "recorded-base")]
    [InlineData(true, null, "parent-head", false, "parent-head")]
    [InlineData(true, "   ", "parent-head", false, "parent-head")]
    [InlineData(true, null, null, true, null)]
    [InlineData(true, "", "   ", true, null)]
    public void RetargetBaseShaUsesTheRecordedCutPointOrTheMergedParentHead(
        bool parentMerged,
        string? recorded,
        string? parentHead,
        bool throws,
        string? expected)
    {
        // Arrange
        DeliveryRecord previous = Delivery("T-0002") with { StackParentId = "T-0001", StackBaseSha = recorded };
        DeliveryRecord parent = Delivery("T-0001") with { Merged = parentMerged, HeadSha = parentHead };

        // Act
        string? actual = null;
        FleetException? error = null;
        try
        {
            actual = DeliveryRetargetPlanner.RetargetBaseSha("T-0002", "T-0001", previous, parent);
        }
        catch (FleetException exception)
        {
            error = exception;
        }

        // Assert
        if (throws)
        {
            Assert.Null(actual);
            Assert.NotNull(error);
            Assert.Equal("delivery_parent_unknown", error!.Code);
            Assert.Contains("stack parent T-0001 of T-0002 has no recorded base to rebase from", error.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal(expected, actual);
        }
    }

    [Theory]
    [InlineData(false, "recorded-base", "parent-head", null, "recorded-base")]
    [InlineData(true, null, "parent-head", null, "parent-head")]
    [InlineData(true, "recorded-base", "parent-head", "release", "none")]
    [InlineData(true, "recorded-base", "parent-head", "   ", "recorded-base")]
    public void RetargetBaseShaRebasesACancelledUnmergedParentUnlessOverridden(
        bool hasParentRecord,
        string? recorded,
        string? parentHead,
        string? baseOverride,
        string expected)
    {
        // Arrange
        DeliveryRecord previous = Delivery("T-0002") with
        {
            StackParentId = "T-0001",
            StackBaseSha = recorded,
            BaseBranchOverride = baseOverride,
        };
        DeliveryRecord? parent = hasParentRecord ? Delivery("T-0001") with { HeadSha = parentHead } : null;

        // Act
        var actual = DeliveryRetargetPlanner.RetargetBaseSha(
            "T-0002",
            "T-0001",
            previous,
            parent,
            parentCancelled: true);

        // Assert
        Assert.Equal(expected == "none" ? null : expected, actual);
    }

    [Theory]
    [InlineData("different", null, "fleet/T-0001", false, null)]
    [InlineData("same", "fleet/T-0001", "fleet/T-0001", true, null)]
    [InlineData("same", "other", "fleet/T-0001", false, "delivery_retarget_base_changed")]
    public void ShouldResumeRetargetOnlyAtThePendingHeadOnTheSameBase(
        string headCase,
        string? pendingBase,
        string baseBranch,
        bool expected,
        string? expectedErrorCode)
    {
        // Arrange
        DeliveryRecord previous = Delivery("T-0001") with
        {
            PendingRetargetHeadSha = "pending-head",
            PendingRetargetBaseBranch = pendingBase,
        };
        var head = headCase == "same" ? "pending-head" : "other-head";

        // Act
        var actual = false;
        FleetException? error = null;
        try
        {
            actual = DeliveryRetargetPlanner.ShouldResumeRetarget("T-0001", previous, baseBranch, head);
        }
        catch (FleetException exception)
        {
            error = exception;
        }

        // Assert
        if (expectedErrorCode is not null)
        {
            Assert.False(actual);
            FleetException fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal(expectedErrorCode, fleetError.Code);
            Assert.Contains("retarget was interrupted after rebasing onto a base other than fleet/T-0001", fleetError.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal(expected, actual);
        }
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, "cannot fetch main: boom")]
    public void RequireFetchFailsWithTheRebaseError(int exit, string? expectedMessage)
    {
        // Arrange - inputs above describe one git fetch result.

        // Act
        Exception exception = Xunit.Record.Exception(
            () => DeliveryRetargetPlanner.RequireFetch("main", exit, "boom"));

        // Assert
        if (expectedMessage is null)
        {
            Assert.Null(exception);
        }
        else
        {
            FleetException error = Assert.IsType<FleetException>(exception);
            Assert.Equal("delivery_rebase_failed", error.Code);
            Assert.Equal(expectedMessage, error.Message);
        }
    }

    [Theory]
    [InlineData(0, "Rebase", null)]
    [InlineData(1, "CheckBaseAncestor", null)]
    [InlineData(2, "Rebase", "cannot compare parent-head with HEAD: boom")]
    public void AfterParentAncestryMapsExitCodesToRebaseSteps(
        int exit,
        string expectedStep,
        string? expectedError)
    {
        // Arrange - inputs above describe one merge-base check.

        // Act
        var actual = (RetargetAncestry)(-1);
        FleetException? error = null;
        try
        {
            actual = DeliveryRetargetPlanner.AfterParentAncestry("parent-head", exit, "boom");
        }
        catch (FleetException exception)
        {
            error = exception;
        }

        // Assert
        if (expectedError is null)
        {
            Assert.Null(error);
            Assert.Equal(expectedStep, actual.ToString());
        }
        else
        {
            Assert.Equal((RetargetAncestry)(-1), actual);
            Assert.NotNull(error);
            Assert.Equal("delivery_rebase_failed", error!.Code);
            Assert.Equal(expectedError, error.Message);
        }
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, "cannot rebase onto main: parent-head is not in HEAD history and HEAD is not already based on the new base")]
    [InlineData(2, "cannot rebase onto main: parent-head is not in HEAD history and HEAD is not already based on the new base")]
    public void RequireBaseAncestryRequiresHeadAtTheNewBase(
        int exit,
        string? expectedError)
    {
        // Arrange - inputs above describe one ancestry check.

        // Act
        Exception exception = Xunit.Record.Exception(
            () => DeliveryRetargetPlanner.RequireBaseAncestry("main", "parent-head", exit));

        // Assert
        if (expectedError is null)
        {
            Assert.Null(exception);
        }
        else
        {
            FleetException error = Assert.IsType<FleetException>(exception);
            Assert.Equal("delivery_rebase_failed", error.Code);
            Assert.Equal(expectedError, error.Message);
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(128, true)]
    public void RebaseFailedReportsNonZeroExit(int exit, bool expected)
    {
        // Arrange - inputs above describe one git rebase result.

        // Act
        var actual = DeliveryRetargetPlanner.RebaseFailed(exit);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, "cannot rebase onto main: boom")]
    public void RequireRebaseFailsWithTheRebaseError(int exit, string? expectedMessage)
    {
        // Arrange - inputs above describe one git rebase result.

        // Act
        Exception exception = Xunit.Record.Exception(
            () => DeliveryRetargetPlanner.RequireRebase("main", exit, "boom"));

        // Assert
        if (expectedMessage is null)
        {
            Assert.Null(exception);
        }
        else
        {
            FleetException error = Assert.IsType<FleetException>(exception);
            Assert.Equal("delivery_rebase_failed", error.Code);
            Assert.Equal(expectedMessage, error.Message);
        }
    }

    [Fact]
    public void SelectRetargetDependentsKeepsOnlyOpenChildrenWithRequests()
    {
        // Arrange
        DeliveryRecord[] deliveries = new[]
        {
            Delivery("T-0002") with { StackParentId = "T-0001", PullRequestNumber = 2, Provider = "github" },
            Delivery("T-0003") with { StackParentId = "T-0001", PullRequestNumber = 3, Provider = "gitlab", Merged = true },
            Delivery("T-0004") with { StackParentId = "T-0001", PullRequestNumber = null },
            Delivery("T-0005") with { StackParentId = "T-0009", PullRequestNumber = 5 },
            Delivery("T-0006") with { StackParentId = "T-0001", PullRequestNumber = 6, Provider = "gitlab" },
        };

        // Act
        IReadOnlyList<RetargetDependent> children = DeliveryRetargetPlanner.SelectRetargetDependents(deliveries, "T-0001");

        // Assert
        Assert.Equal(
            [new RetargetDependent("T-0002", "github"), new RetargetDependent("T-0006", "gitlab")],
            children);
    }

    [Theory]
    [InlineData("review-parent", "fleet/T-0001", false, "main", null, "fleet/T-0001")]
    [InlineData("review-parent", "fleet/T-0001", false, "main", "release", "release")]
    [InlineData("done-parent", "fleet/T-0001", false, "main", null, "main")]
    [InlineData("cancelled-parent", "fleet/T-0001", false, "main", null, "main")]
    [InlineData("review-child", null, true, "main", null, "main")]
    public void DeliveryStackPlanTableResolvesParentAndOverride(
        string parentState,
        string? parentBranch,
        bool parentIsChild,
        string configuredBase,
        string? overrideBase,
        string expectedBase)
    {
        // Arrange
        var parent = new FleetTask
        {
            Id = "T-0001",
            Title = "parent",
            Status = parentState switch
            {
                "done-parent" => TaskStatus.Done,
                "cancelled-parent" => TaskStatus.Cancelled,
                _ => TaskStatus.Review,
            },
            Priority = 50,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            ReviewCount = 1,
            VerifyRequired = parentIsChild,
            Iteration = 1,
            Acceptance = "done",
            Touches = [],
            Branch = parentBranch,
            CreatedAt = "2026-01-01T00:00:00Z",
            UpdatedAt = "2026-01-01T00:00:00Z",
        };
        FleetTask task = parent with
        {
            Id = "T-0002",
            Title = "child",
            Status = TaskStatus.Review,
            ParentId = parentIsChild ? null : parent.Id,
            Branch = parentIsChild ? null : "fleet/T-0002",
        };
        var tasks = new Dictionary<string, FleetTask>
        {
            [parent.Id] = parent,
            [task.Id] = task,
        };

        // Act
        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(task, tasks, configuredBase, overrideBase);

        // Assert
        Assert.Equal(expectedBase, plan.BaseBranch);
        if (parentIsChild || parentBranch is null || parentState is "cancelled-parent" or "done-parent")
        {
            Assert.Null(plan.StackParentId);
        }
        else
        {
            Assert.Equal(parent.Id, plan.StackParentId);
        }
    }

    private static DeliveryRecord Delivery(string taskId) => new()
    {
        TaskId = taskId,
        Branch = "fleet/" + taskId,
        BaseBranch = "main",
        PullRequestNumber = 7,
        HeadSha = Head,
    };

    private static FleetTask? ParentTask(string kind)
    {
        if (kind == "none")
        {
            return null;
        }

        TaskStatus status = kind switch
        {
            "cancelled" => TaskStatus.Cancelled,
            "done" => TaskStatus.Done,
            "blocked" => TaskStatus.Blocked,
            "review" or "review-no-branch" => TaskStatus.Review,
            _ => TaskStatus.Ready,
        };
        return new FleetTask
        {
            Id = "T-0001",
            Title = "parent",
            Status = status,
            Priority = 50,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            ReviewCount = 1,
            VerifyRequired = false,
            Iteration = 1,
            Acceptance = "done",
            Touches = [],
            Branch = kind.Contains("no-branch", StringComparison.Ordinal) ? null : "fleet/T-0001",
            CreatedAt = "2026-01-01T00:00:00Z",
            UpdatedAt = "2026-01-01T00:00:00Z",
        };
    }
}

/// <summary>
/// State-based unit tables for the pure delivery merge gate and merge command
/// mapping.
/// </summary>
public sealed class DeliveryMergePolicyTests
{
    [Theory]
    [InlineData("success", 0, 0, 0, 0, null)]
    [InlineData("failure", 1, 0, 1, 0, "T-0001 delivery checks are failure: 0/1 passing, 1 failing, 0 pending")]
    [InlineData("pending", 2, 1, 0, 1, "T-0001 delivery checks are pending: 1/2 passing, 0 failing, 1 pending")]
    public void RequireChecksRequiresGreenChecks(
        string state,
        int total,
        int passing,
        int failing,
        int pending,
        string? expectedMessage)
    {
        // Arrange
        DeliveryRecord record = Record("T-0001") with
        {
            ChecksState = state,
            ChecksTotal = total,
            ChecksPassing = passing,
            ChecksFailing = failing,
            ChecksPending = pending,
        };

        // Act
        Exception exception = Xunit.Record.Exception(
            () => DeliveryMergePolicy.RequireChecks("T-0001", record));

        // Assert
        if (expectedMessage is null)
        {
            Assert.Null(exception);
        }
        else
        {
            FleetException error = Assert.IsType<FleetException>(exception);
            Assert.Equal("delivery_checks", error.Code);
            Assert.Equal(expectedMessage, error.Message);
        }
    }

    [Theory]
    [InlineData("approved", null)]
    [InlineData("fleet_approved", null)]
    [InlineData("pending", "T-0001 delivery review is pending; record an approving fleet delivery review or wait for an approved PR/MR")]
    [InlineData("changes_requested", "T-0001 delivery review is changes_requested; record an approving fleet delivery review or wait for an approved PR/MR")]
    public void RequireReviewAcceptsProviderOrFleetApproval(
        string review,
        string? expectedMessage)
    {
        // Arrange
        DeliveryRecord record = Record("T-0001") with { ReviewState = review };

        // Act
        Exception exception = Xunit.Record.Exception(
            () => DeliveryMergePolicy.RequireReview("T-0001", record));

        // Assert
        if (expectedMessage is null)
        {
            Assert.Null(exception);
        }
        else
        {
            FleetException error = Assert.IsType<FleetException>(exception);
            Assert.Equal("delivery_review", error.Code);
            Assert.Equal(expectedMessage, error.Message);
        }
    }

    [Theory]
    [InlineData("MERGEABLE", null, null)]
    [InlineData("mergeable", "DIRTY", null)]
    [InlineData("CONFLICTING", "CLEAN", "T-0001 delivery is not mergeable (CONFLICTING)")]
    [InlineData(null, "DIRTY", "T-0001 delivery is not mergeable (DIRTY)")]
    [InlineData(null, null, "T-0001 delivery is not mergeable (unknown)")]
    public void RequireMergeableReportsTheProviderMergeState(
        string? mergeable,
        string? mergeState,
        string? expectedMessage)
    {
        // Arrange
        DeliveryRecord record = Record("T-0001") with { Mergeable = mergeable, MergeState = mergeState };

        // Act
        Exception exception = Xunit.Record.Exception(
            () => DeliveryMergePolicy.RequireMergeable("T-0001", record));

        // Assert
        if (expectedMessage is null)
        {
            Assert.Null(exception);
        }
        else
        {
            FleetException error = Assert.IsType<FleetException>(exception);
            Assert.Equal("delivery_not_mergeable", error.Code);
            Assert.Equal(expectedMessage, error.Message);
        }
    }

    [Theory]
    [InlineData("main", null, "main")]
    [InlineData("main", "   ", "main")]
    [InlineData("main", " release ", " release ")]
    [InlineData(null, "release", "release")]
    public void TargetBasePrefersANonBlankOverride(
        string? baseBranch,
        string? overrideBase,
        string? expected)
    {
        // Arrange
        DeliveryRecord record = Record("T-0001") with
        {
            BaseBranch = baseBranch,
            BaseBranchOverride = overrideBase,
        };

        // Act
        var actual = DeliveryMergePolicy.TargetBase(record);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("github", 7)]
    [InlineData("gitlab", 8)]
    [InlineData("other", 9)]
    public void PlanMergeBuildsSelfContainedProviderCommands(string provider, int number)
    {
        // Arrange
        const string subject = "fix(delivery): keep squash commit messages self-contained";
        const string body = "## Summary\n\nSelf-contained commit body.";

        // Act
        MergeRequestPlan plan = DeliveryMergePolicy.PlanMerge(provider, number, subject, body);

        // Assert
        Assert.DoesNotContain(
            plan.Arguments,
            argument => argument.Contains("See pull request for details", StringComparison.OrdinalIgnoreCase));
        var id = number.ToString(CultureInfo.InvariantCulture);
        if (provider == "gitlab")
        {
            Assert.Equal("glab", plan.Command);
            Assert.Equal(
                [
                    "mr", "merge", id, "--yes", "--squash", "--squash-message",
                    subject + "\n\n" + body, "--remove-source-branch",
                ],
                plan.Arguments);
        }
        else
        {
            Assert.Equal("gh", plan.Command);
            Assert.Equal(
                [
                    "pr", "merge", id, "--squash", "--delete-branch",
                    "--subject", subject, "--body", body,
                ],
                plan.Arguments);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void PlanMergeUsesTheSubjectAloneWhenNoBodyIsAvailable(string body)
    {
        // Arrange
        const string subject = "fix(delivery): keep squash commit messages self-contained";

        // Act
        MergeRequestPlan plan = DeliveryMergePolicy.PlanMerge("gitlab", 8, subject, body);

        // Assert
        Assert.Equal(
            [
                "mr", "merge", "8", "--yes", "--squash", "--squash-message",
                subject, "--remove-source-branch",
            ],
            plan.Arguments);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "T-0001 was merged remotely but the PR/MR state is not merged yet")]
    public void RequireMergedRequiresTheRefreshedMergedState(
        bool merged,
        string? expectedMessage)
    {
        // Arrange
        DeliveryRecord record = Record("T-0001") with { Merged = merged };

        // Act
        Exception exception = Xunit.Record.Exception(
            () => DeliveryMergePolicy.RequireMerged("T-0001", record));

        // Assert
        if (expectedMessage is null)
        {
            Assert.Null(exception);
        }
        else
        {
            FleetException error = Assert.IsType<FleetException>(exception);
            Assert.Equal("delivery_not_merged", error.Code);
            Assert.Equal(expectedMessage, error.Message);
        }
    }

    private static DeliveryRecord Record(string taskId) => new()
    {
        TaskId = taskId,
        Branch = "fleet/" + taskId,
        Provider = "github",
        BaseBranch = "main",
        PullRequestNumber = 7,
        HeadSha = "reviewed-head",
    };
}

/// <summary>
/// State-based unit tables for the pure provider refresh and discovery mapping.
/// </summary>
public sealed class DeliveryRefreshMapperTests
{
    private const string Now = "2026-01-02T03:04:05Z";

    [Theory]
    [InlineData(1, "APPROVED", 3, "changes_requested")]
    [InlineData(0, "APPROVED", 2, "approved")]
    [InlineData(0, "approved", 0, "approved")]
    [InlineData(0, "CHANGES_REQUESTED", 2, "changes_requested")]
    [InlineData(0, "REVIEW_REQUIRED", 2, "pending")]
    [InlineData(0, null, 2, "approved")]
    [InlineData(0, null, 0, "pending")]
    [InlineData(0, "COMMENTED", 2, "approved")]
    [InlineData(0, "COMMENTED", 0, "pending")]
    public void GithubReviewStateTable(
        int changes,
        string? decision,
        int approvals,
        string expectedState)
    {
        // Arrange - inputs above describe one review summary.

        // Act
        var state = DeliveryRefreshMapper.GithubReviewState(decision, approvals, changes);

        // Assert
        Assert.Equal(expectedState, state);
    }

    [Theory]
    [InlineData("success", "success")]
    [InlineData("SUCCESS", "success")]
    [InlineData("failed", "failure")]
    [InlineData("running", "pending")]
    [InlineData("pending", "pending")]
    [InlineData("created", "pending")]
    [InlineData("canceled", "none")]
    [InlineData(null, "none")]
    public void GitlabChecksStateTable(string? pipeline, string expected)
    {
        // Arrange - inputs above describe one pipeline status.

        // Act
        var actual = DeliveryRefreshMapper.GitlabChecksState(pipeline);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("""{"number":1}""", "none", 0, 0, 0, 0)]
    [InlineData("""{"statusCheckRollup":{}}""", "none", 0, 0, 0, 0)]
    [InlineData("""{"statusCheckRollup":[]}""", "success", 0, 0, 0, 0)]
    [InlineData("""{"statusCheckRollup":[{"conclusion":"SUCCESS"},{"state":"neutral"},{"conclusion":"skipped"}]}""", "success", 3, 3, 0, 0)]
    [InlineData("""{"statusCheckRollup":[{"state":"PENDING"},{"conclusion":"queued"},{"conclusion":"in_progress"},{"state":"waiting"},{"state":"expected"},{}]}""", "pending", 6, 0, 0, 6)]
    [InlineData("""{"statusCheckRollup":[{"conclusion":"FAILURE"}]}""", "failure", 1, 0, 1, 0)]
    [InlineData("""{"statusCheckRollup":[{"state":"CANCELLED"},{"conclusion":"neutral"}]}""", "failure", 2, 1, 1, 0)]
    [InlineData("""{"statusCheckRollup":[{"conclusion":null,"state":"PENDING"},{"conclusion":"SUCCESS","state":"FAILURE"}]}""", "pending", 2, 1, 0, 1)]
    public void ReadChecksTable(
        string json,
        string expectedState,
        int expectedTotal,
        int expectedPassing,
        int expectedFailing,
        int expectedPending)
    {
        // Arrange
        using var document = JsonDocument.Parse(json);

        // Act
        (string State, int Total, int Passing, int Failing, int Pending) checks = DeliveryRefreshMapper.ReadChecks(document.RootElement);

        // Assert
        Assert.Equal(
            (expectedState, expectedTotal, expectedPassing, expectedFailing, expectedPending),
            checks);
    }

    [Theory]
    [InlineData("""{"number":1}""", 0, 0)]
    [InlineData("""{"reviews":{}}""", 0, 0)]
    [InlineData("""{"reviews":[]}""", 0, 0)]
    [InlineData("""{"reviews":[{"author":{"login":"a"},"state":"APPROVED"},{"author":{"login":"a"},"state":"CHANGES_REQUESTED"},{"author":{"login":"b"},"state":"APPROVED"}]}""", 1, 1)]
    [InlineData("""{"reviews":[{"author":"bad","state":"APPROVED"},{"author":{"login":"a"},"state":null},{"author":{"login":" "},"state":"APPROVED"},{"author":{"login":"b"},"state":"approved"}]}""", 1, 0)]
    public void ReadReviewsTable(string json, int expectedApprovals, int expectedChanges)
    {
        // Arrange
        using var document = JsonDocument.Parse(json);

        // Act
        (int Approvals, int ChangesRequested) reviews = DeliveryRefreshMapper.ReadReviews(document.RootElement);

        // Assert
        Assert.Equal((expectedApprovals, expectedChanges), reviews);
    }

    [Fact]
    public void MapGithubTableMapsChecksReviewsMergeabilityAndState()
    {
        // Arrange
        DeliveryRecord previous = Record();
        JsonElement json = Json("""
            {
              "url": "https://github.com/acme/repo/pull/8",
              "state": "OPEN",
              "reviewDecision": "APPROVED",
              "mergeable": "MERGEABLE",
              "mergeStateStatus": "CLEAN",
              "statusCheckRollup": [{"conclusion": "SUCCESS"}, {"state": "PENDING"}],
              "reviews": [{"author": {"login": "a"}, "state": "APPROVED"}],
              "headRefOid": "new-head",
              "mergedAt": null,
              "mergeCommit": null
            }
            """);

        // Act
        DeliveryRecord mapped = DeliveryRefreshMapper.MapGithub(json, previous, () => Now, requireOpen: true);

        // Assert
        Assert.Equal("https://github.com/acme/repo/pull/8", mapped.Url);
        Assert.Equal("new-head", mapped.HeadSha);
        Assert.Equal(("pending", 2, 1, 0, 1), (mapped.ChecksState, mapped.ChecksTotal, mapped.ChecksPassing, mapped.ChecksFailing, mapped.ChecksPending));
        Assert.Equal(("approved", 1, 0), (mapped.ReviewState, mapped.Approvals, mapped.ChangesRequested));
        Assert.Equal(("MERGEABLE", "CLEAN"), (mapped.Mergeable, mapped.MergeState));
        Assert.False(mapped.Merged);
        Assert.Null(mapped.MergedAt);
        Assert.Null(mapped.MergeSha);
        Assert.False(mapped.Closed);
    }

    [Fact]
    public void MapGithubTableMapsClosedRequestsWithoutMerging()
    {
        // Arrange
        DeliveryRecord previous = Record();
        JsonElement json = Json("""{"state":"CLOSED","mergedAt":null,"mergeCommit":null}""");

        // Act
        DeliveryRecord mapped = DeliveryRefreshMapper.MapGithub(json, previous, () => Now, requireOpen: false);

        // Assert
        Assert.True(mapped.Closed);
        Assert.False(mapped.Merged);
        Assert.Null(mapped.MergedAt);
        Assert.Null(mapped.MergeSha);
        Assert.Equal(previous.Url, mapped.Url);
        Assert.Equal(previous.HeadSha, mapped.HeadSha);
        Assert.Null(mapped.Mergeable);
        Assert.Null(mapped.MergeState);
    }

    [Fact]
    public void MapGithubTableMapsMergedAtAndMergeCommit()
    {
        // Arrange
        DeliveryRecord previous = Record();
        JsonElement json = Json("""{"state":"MERGED","mergedAt":"2026-01-01T00:00:00Z","mergeCommit":{"oid":"merge-sha"}}""");

        // Act
        DeliveryRecord mapped = DeliveryRefreshMapper.MapGithub(json, previous, () => Now, requireOpen: true);

        // Assert
        Assert.True(mapped.Merged);
        Assert.False(mapped.Closed);
        Assert.Equal("2026-01-01T00:00:00Z", mapped.MergedAt);
        Assert.Equal("merge-sha", mapped.MergeSha);
    }

    [Fact]
    public void MapGithubTableUsesNowAndIgnoresNonObjectMergeCommit()
    {
        // Arrange
        DeliveryRecord previous = Record();
        JsonElement json = Json("""{"state":"MERGED","mergedAt":null,"mergeCommit":"not-an-object"}""");

        // Act
        DeliveryRecord mapped = DeliveryRefreshMapper.MapGithub(json, previous, () => Now, requireOpen: true);

        // Assert
        Assert.True(mapped.Merged);
        Assert.Equal(Now, mapped.MergedAt);
        Assert.Null(mapped.MergeSha);
    }

    [Theory]
    [InlineData("OPEN", null)]
    [InlineData("OPENED", null)]
    [InlineData("MERGED", null)]
    [InlineData("CLOSED", "delivery_unsafe")]
    [InlineData(null, "delivery_unsafe")]
    public void MapGithubTableRequiresOpenStateOnlyWhenRequested(
        string? state,
        string? expectedCode)
    {
        // Arrange
        DeliveryRecord previous = Record();
        JsonElement json = Json($$"""{"state":{{(state is null ? "null" : JsonSerializer.Serialize(state))}}}""");

        // Act
        DeliveryRecord? mapped = null;
        Exception exception = Xunit.Record.Exception(
            () => mapped = DeliveryRefreshMapper.MapGithub(json, previous, () => Now, requireOpen: true));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(exception);
            Assert.NotNull(mapped);
        }
        else
        {
            FleetException error = Assert.IsType<FleetException>(exception);
            Assert.Equal(expectedCode, error.Code);
            Assert.Contains("is not open", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void MapGitlabTableMapsPipelineReviewMergeabilityAndState()
    {
        // Arrange
        DeliveryRecord previous = Record();
        JsonElement json = Json("""
            {
              "state": "opened",
              "head_pipeline": {"status": "success"},
              "approved_by": [{"username": "a"}, {"username": "b"}],
              "detailed_merge_status": "mergeable",
              "has_conflicts": false,
              "sha": "gitlab-head",
              "web_url": "https://gitlab.com/acme/repo/-/merge_requests/8",
              "squash_commit_sha": null,
              "merge_commit_sha": null,
              "merged_at": null
            }
            """);

        // Act
        DeliveryRecord mapped = DeliveryRefreshMapper.MapGitlab(json, previous, requireOpen: true);

        // Assert
        Assert.Equal("https://gitlab.com/acme/repo/-/merge_requests/8", mapped.Url);
        Assert.Equal("gitlab-head", mapped.HeadSha);
        Assert.Equal(("success", 1, 1, 0, 0), (mapped.ChecksState, mapped.ChecksTotal, mapped.ChecksPassing, mapped.ChecksFailing, mapped.ChecksPending));
        Assert.Equal(("approved", 2), (mapped.ReviewState, mapped.Approvals));
        Assert.Equal(("MERGEABLE", "mergeable"), (mapped.Mergeable, mapped.MergeState));
        Assert.False(mapped.Merged);
        Assert.False(mapped.Closed);
        Assert.Null(mapped.MergeSha);
        Assert.Null(mapped.MergedAt);
    }

    [Theory]
    [InlineData("""{"state":"opened","head_pipeline":{"status":"failed"},"approved_by":[]}""", "failure", 1, 0, 1, 0, 0)]
    [InlineData("""{"state":"opened","head_pipeline":{"status":"created"},"approved_by":[]}""", "pending", 1, 0, 0, 1, 0)]
    [InlineData("""{"state":"opened","head_pipeline":null,"approved_by":{}}""", "none", 0, 0, 0, 0, 0)]
    public void MapGitlabTableMapsOtherPipelineStates(
        string payload,
        string expectedState,
        int expectedTotal,
        int expectedPassing,
        int expectedFailing,
        int expectedPending,
        int expectedApprovals)
    {
        // Arrange
        DeliveryRecord previous = Record();

        // Act
        DeliveryRecord mapped = DeliveryRefreshMapper.MapGitlab(Json(payload), previous, requireOpen: false);

        // Assert
        Assert.Equal(expectedState, mapped.ChecksState);
        Assert.Equal(expectedTotal, mapped.ChecksTotal);
        Assert.Equal(expectedPassing, mapped.ChecksPassing);
        Assert.Equal(expectedFailing, mapped.ChecksFailing);
        Assert.Equal(expectedPending, mapped.ChecksPending);
        Assert.Equal(expectedApprovals, mapped.Approvals);
    }

    [Theory]
    [InlineData("mergeable", false, "MERGEABLE")]
    [InlineData("Mergeable", false, "MERGEABLE")]
    [InlineData("conflicting", true, "CONFLICTING")]
    [InlineData("mergeable", true, "CONFLICTING")]
    [InlineData("unknown", false, "UNKNOWN")]
    [InlineData(null, false, "UNKNOWN")]
    public void MapGitlabTableMapsMergeability(string? detailed, bool conflicts, string expectedMergeable)
    {
        // Arrange
        DeliveryRecord previous = Record();
        JsonElement json = Json($$"""
            {
              "state": "opened",
              "detailed_merge_status": {{(detailed is null ? "null" : JsonSerializer.Serialize(detailed))}},
              "has_conflicts": {{(conflicts ? "true" : "false")}}
            }
            """);

        // Act
        DeliveryRecord mapped = DeliveryRefreshMapper.MapGitlab(json, previous, requireOpen: false);

        // Assert
        Assert.Equal(expectedMergeable, mapped.Mergeable);
        Assert.Equal(detailed, mapped.MergeState);
    }

    [Theory]
    [InlineData("""{"state":"merged","merged_at":"2026-01-01T00:00:00Z"}""", true, "2026-01-01T00:00:00Z", null, false)]
    [InlineData("""{"state":"opened","squash_commit_sha":"squash","merge_commit_sha":"merge"}""", true, null, "squash", false)]
    [InlineData("""{"state":"opened","merge_commit_sha":"merge"}""", true, null, "merge", false)]
    [InlineData("""{"state":"closed"}""", false, null, null, true)]
    public void MapGitlabTableMapsMergedAndClosedState(
        string payload,
        bool expectedMerged,
        string? expectedMergedAt,
        string? expectedMergeSha,
        bool expectedClosed)
    {
        // Arrange
        DeliveryRecord previous = Record();

        // Act
        DeliveryRecord mapped = DeliveryRefreshMapper.MapGitlab(Json(payload), previous, requireOpen: false);

        // Assert
        Assert.Equal(expectedMerged, mapped.Merged);
        Assert.Equal(expectedMergedAt, mapped.MergedAt);
        Assert.Equal(expectedMergeSha, mapped.MergeSha);
        Assert.Equal(expectedClosed, mapped.Closed);
    }

    [Theory]
    [InlineData("opened", null)]
    [InlineData("OPENED", null)]
    [InlineData("merged", null)]
    [InlineData("closed", "delivery_unsafe")]
    [InlineData(null, "delivery_unsafe")]
    public void MapGitlabTableRequiresOpenStateOnlyWhenRequested(
        string? state,
        string? expectedCode)
    {
        // Arrange
        DeliveryRecord previous = Record();
        JsonElement json = Json($$"""{"state":{{(state is null ? "null" : JsonSerializer.Serialize(state))}}}""");

        // Act
        DeliveryRecord? mapped = null;
        Exception exception = Xunit.Record.Exception(
            () => mapped = DeliveryRefreshMapper.MapGitlab(json, previous, requireOpen: true));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(exception);
            Assert.NotNull(mapped);
        }
        else
        {
            FleetException error = Assert.IsType<FleetException>(exception);
            Assert.Equal(expectedCode, error.Code);
            Assert.Contains("is not open", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void MapGitlabTableFallsBackToPreviousUrlAndHead()
    {
        // Arrange
        DeliveryRecord previous = Record();

        // Act
        DeliveryRecord mapped = DeliveryRefreshMapper.MapGitlab(
            Json("""{"state":"opened"}"""),
            previous,
            requireOpen: false);

        // Assert
        Assert.Equal(previous.Url, mapped.Url);
        Assert.Equal(previous.HeadSha, mapped.HeadSha);
    }

    [Theory]
    [InlineData("pending", "pending", null, null, false)]
    [InlineData("approved", "pending", null, null, false)]
    [InlineData("fleet_approved", "pending", null, "other", true)]
    [InlineData("fleet_approved", "approved", "head", "other", false)]
    [InlineData("fleet_approved", "changes_requested", "head", "head", false)]
    [InlineData("fleet_approved", "pending", "head", "other", false)]
    [InlineData("fleet_blocked", "pending", null, "other", true)]
    [InlineData("fleet_blocked", "pending", "", "other", true)]
    [InlineData("fleet_blocked", "pending", "head", null, true)]
    [InlineData("fleet_blocked", "pending", "head", "head", true)]
    public void PreserveFleetReviewTable(
        string previousReview,
        string updatedReview,
        string? previousReviewHead,
        string? remoteHead,
        bool expectedPreserved)
    {
        // Arrange
        DeliveryRecord previous = Record() with
        {
            ReviewState = previousReview,
            Approvals = 2,
            ChangesRequested = 1,
            Reviewer = "reviewer",
            ReviewSummary = "summary",
            ReviewedAt = "reviewed-at",
            ReviewHeadSha = previousReviewHead,
        };
        DeliveryRecord updated = previous with
        {
            ReviewState = updatedReview,
            Approvals = 9,
            ChangesRequested = 9,
            Reviewer = "remote",
            ReviewSummary = "remote-summary",
            ReviewedAt = "remote-at",
            ReviewHeadSha = remoteHead,
            HeadSha = remoteHead,
            UpdatedAt = "updated",
        };

        // Act
        DeliveryRecord mapped = DeliveryRefreshMapper.PreserveFleetReview(updated, previous);

        // Assert
        if (expectedPreserved)
        {
            Assert.Equal(previousReview, mapped.ReviewState);
            Assert.Equal(2, mapped.Approvals);
            Assert.Equal(1, mapped.ChangesRequested);
            Assert.Equal("reviewer", mapped.Reviewer);
            Assert.Equal("summary", mapped.ReviewSummary);
            Assert.Equal("reviewed-at", mapped.ReviewedAt);
            Assert.Equal(previousReviewHead, mapped.ReviewHeadSha);
            Assert.Equal("updated", mapped.UpdatedAt);
        }
        else
        {
            Assert.Equal(updated, mapped);
        }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    public void MapGithubListReturnsNullWhenNoRequestsExist(string payload)
    {
        // Arrange
        using var document = JsonDocument.Parse(payload);

        // Act
        DeliveryRecord? result = DeliveryRefreshMapper.MapGithubList(document.RootElement, "fleet/T-0001");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public void MapGithubListMapsTheFirstOpenRequest()
    {
        // Arrange
        using var document = JsonDocument.Parse("""
            [
              {"number": 1, "url": "https://github.com/acme/repo/pull/1", "headRefOid": "old", "state": "CLOSED", "baseRefName": "main"},
              {"number": 2, "url": "https://github.com/acme/repo/pull/2", "headRefOid": "new", "state": "OPEN", "baseRefName": "dev"}
            ]
            """);

        // Act
        DeliveryRecord? open = DeliveryRefreshMapper.MapGithubList(document.RootElement, "fleet/T-0001");

        // Assert
        Assert.NotNull(open);
        Assert.Equal(string.Empty, open!.TaskId);
        Assert.Equal("fleet/T-0001", open.Branch);
        Assert.Equal("github", open.Provider);
        Assert.Equal("dev", open.BaseBranch);
        Assert.Equal(2, open.PullRequestNumber);
        Assert.Equal("https://github.com/acme/repo/pull/2", open.Url);
        Assert.Equal("new", open.HeadSha);
        Assert.Equal(("pending", "pending", "UNKNOWN"), (open.ReviewState, open.ChecksState, open.Mergeable));
    }

    [Theory]
    [InlineData("""[{"state":"CLOSED"}]""", "state CLOSED cannot be reused")]
    [InlineData("""[{"state":null}]""", "state unknown cannot be reused")]
    public void MapGithubListRejectsTerminalRequests(string payload, string expectedMessage)
    {
        // Arrange
        using var document = JsonDocument.Parse(payload);

        // Act
        Exception exception = Xunit.Record.Exception(
            () => DeliveryRefreshMapper.MapGithubList(document.RootElement, "fleet/T-0001"));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Contains(expectedMessage, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    public void MapGitlabListReturnsNullWhenNoRequestsExist(string payload)
    {
        // Arrange
        using var document = JsonDocument.Parse(payload);

        // Act
        DeliveryRecord? result = DeliveryRefreshMapper.MapGitlabList(document.RootElement, "fleet/T-0001");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public void MapGitlabListMapsTheFirstOpenRequest()
    {
        // Arrange
        using var document = JsonDocument.Parse("""
            [
              {"iid": 1, "web_url": "https://gitlab.com/acme/repo/-/merge_requests/1", "sha": "old", "state": "merged", "target_branch": "main"},
              {"iid": 2, "web_url": "https://gitlab.com/acme/repo/-/merge_requests/2", "sha": "new", "state": "OPENED", "target_branch": "dev"}
            ]
            """);

        // Act
        DeliveryRecord? open = DeliveryRefreshMapper.MapGitlabList(document.RootElement, "fleet/T-0001");

        // Assert
        Assert.NotNull(open);
        Assert.Equal(string.Empty, open!.TaskId);
        Assert.Equal("fleet/T-0001", open.Branch);
        Assert.Equal("gitlab", open.Provider);
        Assert.Equal("dev", open.BaseBranch);
        Assert.Equal(2, open.PullRequestNumber);
        Assert.Equal("https://gitlab.com/acme/repo/-/merge_requests/2", open.Url);
        Assert.Equal("new", open.HeadSha);
        Assert.Equal(("pending", "pending", "UNKNOWN"), (open.ReviewState, open.ChecksState, open.Mergeable));
    }

    [Fact]
    public void MapGitlabListRejectsTerminalRequests()
    {
        // Arrange
        using var document = JsonDocument.Parse("""[{"state":"closed"}]""");

        // Act
        Exception exception = Xunit.Record.Exception(
            () => DeliveryRefreshMapper.MapGitlabList(document.RootElement, "fleet/T-0001"));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Contains("state closed cannot be reused", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("no url here", null)]
    [InlineData("see https://github.com/acme/repo/pull/7", null)]
    [InlineData("https://github.com/acme/repo/pull/7\nbody", "https://github.com/acme/repo/pull/7")]
    [InlineData("notice\n  http://gitlab.example/mr/7  \nbody", "http://gitlab.example/mr/7")]
    [InlineData("HTTP://EXAMPLE/1", "HTTP://EXAMPLE/1")]
    public void ExtractUrlTable(string output, string? expected)
    {
        // Arrange - inputs above describe one create command output.

        // Act
        var actual = DeliveryRefreshMapper.ExtractUrl(output);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("https://github.com/acme/repo/pull/17", 17)]
    [InlineData("https://gitlab.com/acme/repo/-/merge_requests/18", 18)]
    [InlineData("https://example/no-number", null)]
    [InlineData("https://example/pull/999999999999999999999", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void NumberFromUrlTable(string? url, int? expected)
    {
        // Arrange - inputs above describe one provider URL.

        // Act
        var actual = DeliveryRefreshMapper.NumberFromUrl(url);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ParseJsonParsesValidJson()
    {
        // Arrange
        const string valid = """{"state":"OPEN"}""";

        // Act
        using JsonDocument document = DeliveryRefreshMapper.ParseJson(valid, "command");

        // Assert
        Assert.Equal("OPEN", document.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public void ParseJsonMapsInvalidJsonToProviderFailure()
    {
        // Arrange
        const string invalid = "{ not json";

        // Act
        Exception exception = Xunit.Record.Exception(
            () => DeliveryRefreshMapper.ParseJson(invalid, "gh pr view"));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("provider_failed", error.Code);
        Assert.Contains("gh pr view returned invalid JSON:", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("OPEN", true)]
    [InlineData("open", true)]
    [InlineData("OPENED", true)]
    [InlineData("opened", true)]
    [InlineData("MERGED", false)]
    [InlineData("CLOSED", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsOpenStateTable(string? state, bool expected)
    {
        // Arrange - inputs above describe one provider state.

        // Act
        var actual = DeliveryRefreshMapper.IsOpenState(state);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("OPEN", null)]
    [InlineData("opened", null)]
    [InlineData("MERGED", null)]
    [InlineData("CLOSED", "a refreshed pull/merge request in state CLOSED is not open")]
    [InlineData("", "a refreshed pull/merge request in state  is not open")]
    [InlineData(null, "a refreshed pull/merge request in state unknown is not open")]
    public void RequireOpenOrMergedTable(string? state, string? expectedMessage)
    {
        // Arrange - inputs above describe one refreshed state.

        // Act
        Exception exception = Xunit.Record.Exception(
            () => DeliveryRefreshMapper.RequireOpenOrMerged(state));

        // Assert
        if (expectedMessage is null)
        {
            Assert.Null(exception);
        }
        else
        {
            FleetException error = Assert.IsType<FleetException>(exception);
            Assert.Equal("delivery_unsafe", error.Code);
            Assert.Equal(expectedMessage, error.Message);
        }
    }

    [Theory]
    [InlineData("CLOSED", "an existing pull/merge request in state CLOSED cannot be reused")]
    [InlineData(null, "an existing pull/merge request in state unknown cannot be reused")]
    public void UnsafeRequestTableIncludesStateOrUnknown(string? state, string expectedMessage)
    {
        // Arrange - inputs above describe one terminal request state.

        // Act
        FleetException error = DeliveryRefreshMapper.UnsafeRequest(state);

        // Assert
        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Equal(expectedMessage, error.Message);
    }

    [Theory]
    [InlineData("pull request", true, false, "delivery_unsafe", "cannot confirm the pull request is open: boom", null)]
    [InlineData("merge request", true, true, "delivery_unsafe", "cannot confirm the merge request is open: boom", null)]
    [InlineData("pull request", false, true, "delivery_refresh_failed", "cannot refresh pull request state for T-0001: boom", null)]
    [InlineData("merge request", false, true, "delivery_refresh_failed", "cannot refresh merge request state for T-0001: boom", null)]
    [InlineData("pull request", false, false, null, null, "boom")]
    public void HandleProviderFailureTable(
        string label,
        bool requireOpen,
        bool failOnProviderError,
        string? expectedCode,
        string? expectedMessage,
        string? expectedLastError)
    {
        // Arrange
        DeliveryRecord record = Record();

        // Act
        DeliveryRecord? handled = null;
        Exception exception = Xunit.Record.Exception(
            () => handled = DeliveryRefreshMapper.HandleProviderFailure(
                label,
                record,
                requireOpen,
                failOnProviderError,
                "boom",
                () => Now));

        // Assert
        if (expectedCode is not null)
        {
            FleetException error = Assert.IsType<FleetException>(exception);
            Assert.Equal(expectedCode, error.Code);
            Assert.Equal(expectedMessage, error.Message);
        }
        else
        {
            Assert.Null(exception);
            Assert.NotNull(handled);
            Assert.Equal(expectedLastError, handled!.LastError);
            Assert.Equal(Now, handled.UpdatedAt);
        }
    }

    [Theory]
    [InlineData(null, "no_remote", "this repository has no origin remote")]
    [InlineData("", "no_remote", "this repository has no origin remote")]
    [InlineData("https://github.com/acme/repo.git", null, null)]
    [InlineData("git@GITHUB.com:acme/repo.git", null, null)]
    [InlineData("https://gitlab.com/acme/repo.git", null, null)]
    [InlineData("git@GITLAB.com:acme/repo.git", null, null)]
    [InlineData("https://example.com/acme/repo.git", "unsupported_remote", "unsupported origin remote: https://example.com/acme/repo.git")]
    public void MapRemoteProviderTable(string? remote, string? expectedCode, string? expectedMessage)
    {
        // Arrange - inputs above describe one origin remote URL.

        // Act
        (string Provider, string Remote)? actual = null;
        Exception exception = Xunit.Record.Exception(
            () => actual = DeliveryRefreshMapper.MapRemoteProvider(remote));

        // Assert
        if (expectedCode is not null)
        {
            FleetException error = Assert.IsType<FleetException>(exception);
            Assert.Equal(expectedCode, error.Code);
            Assert.Equal(expectedMessage, error.Message);
        }
        else
        {
            Assert.Null(exception);
            Assert.NotNull(actual);
            string provider;
            string mappedRemote;
            (provider, mappedRemote) = actual!.Value;
            Assert.Equal(
                remote!.ToLowerInvariant().Contains("github", StringComparison.Ordinal) ? "github" : "gitlab",
                provider);
            Assert.Equal(remote, mappedRemote);
        }
    }

    private static DeliveryRecord Record() => new()
    {
        TaskId = "T-0001",
        Branch = "fleet/T-0001",
        Provider = "github",
        BaseBranch = "main",
        PullRequestNumber = 7,
        Url = "https://github.com/acme/repo/pull/7",
        HeadSha = "reviewed-head",
        UpdatedAt = "old-updated",
    };

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
