using System.Security;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Focused coverage for the remote-delivery paths. Tests are state-based
/// (records and board state in a real temporary repository), collaboration
/// (narrow delivery process and filesystem ports), or contract tests for the
/// adapters that touch the real git/filesystem boundaries.
/// </summary>
public sealed class DeliveryCoverageTests
{
    private const string Head = "reviewed-head";
    private const string GithubRemote = "https://github.com/acme/repo.git";
    private const string GitlabRemote = "https://gitlab.com/acme/repo.git";

    // ---------------------------------------------------------------- store

    [Fact]
    public void DeliveryStoreLoadsSavesReplacesAndUpdatesRecords()
    {
        using var repo = new RepoFixture();
        var store = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        Assert.Null(store.Get("T-0001"));
        Assert.Empty(store.All());

        var invalid = Assert.Throws<FleetException>(() => store.Save(new DeliveryRecord
        {
            TaskId = " ",
            Branch = "fleet/T-0001",
        }));
        Assert.Equal("invalid_params", invalid.Code);

        var first = store.Save(Record("T-0001", number: 3));
        Assert.Equal("T-0001", first.TaskId);
        Assert.Single(store.All());
        Assert.Equal(3, store.Get("T-0001")!.PullRequestNumber);

        var replaced = store.Save(Record("T-0001", number: 9));
        Assert.Equal(9, replaced.PullRequestNumber);
        Assert.Single(store.All());
        Assert.Equal(9, store.Get("T-0001")!.PullRequestNumber);

        var missing = Assert.Throws<FleetException>(
            () => store.Update("T-9999", item => item));
        Assert.Equal("delivery_missing", missing.Code);

        var updated = store.Update("T-0001", item => item with { Merged = true, MergeSha = "merge" });
        Assert.True(updated.Merged);
        Assert.Equal("merge", store.Get("T-0001")!.MergeSha);
    }

    [Fact]
    public void DeliveryStoreRejectsInvalidJsonAndTreatsNullBookAsEmpty()
    {
        using var repo = new RepoFixture();
        var path = FleetRoot.DeliveriesPath(repo.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        File.WriteAllText(path, "{ not json");
        var store = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        var invalid = Assert.Throws<FleetException>(() => store.Get("T-0001"));
        Assert.Equal("invalid_deliveries", invalid.Code);
        Assert.Contains(path, invalid.Message, StringComparison.Ordinal);

        File.WriteAllText(path, "null");
        Assert.Null(store.Get("T-0001"));
        Assert.Empty(store.All());
    }

    [Fact]
    public void DeliveryStoreFailsAfterLockContentionDeadline()
    {
        using var repo = new RepoFixture();
        var files = new AlwaysLockedFileSystem();
        var store = new FleetDeliveries(repo.Root, TestClocks.Real(), files);

        var locked = Assert.Throws<FleetException>(
            () => store.Save(Record("T-0001", number: 1)));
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

        Assert.True(process.HasCommand("git"));
        Assert.False(process.HasCommand("oc-fleet-delivery-missing-command"));

        var git = process.Git(repo.Root, ["rev-parse", "HEAD"]);
        Assert.Equal(0, git.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(git.StdOut));

        var output = process.GitOutput(repo.Root, ["rev-parse", "HEAD"]);
        Assert.False(string.IsNullOrWhiteSpace(output));

        var provider = process.Provider("git", repo.Root, ["rev-parse", "HEAD"]);
        Assert.Equal(0, provider.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(provider.StdOut));
    }

    [Fact]
    public void SystemDeliveryProcessForwardsProviderEffectsThroughTheInjectedProcessPort()
    {
        var process = new RecordingProcessRunner(new ProcessResult(0, "ok", string.Empty));
        var delivery = new SystemDeliveryProcess(process, new SystemGitProbe());

        var result = delivery.Provider("gh", "/work/repo", ["pr", "create"]);

        Assert.Equal("ok", result.StdOut);
        var call = Assert.Single(process.RunCalls);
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
        var process = new RecordingProcessRunner()
            .Resolves("gh", "/fake/gh")
            .Missing("glab");
        var delivery = new SystemDeliveryProcess(process, new SystemGitProbe());

        Assert.True(delivery.HasCommand("gh"));
        Assert.False(delivery.HasCommand("glab"));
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

        var record = harness.Board.Deliver(id);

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
        Assert.Equal(42, new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(id)!.PullRequestNumber);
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

        var record = harness.Board.Deliver(id);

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
    public void DeliverPushesAnExistingFastForwardBranchWithoutForce()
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
            _ => new GitResult(0, string.Empty, string.Empty),
        };
        Script(harness.Process, Ok(GithubFind(42)), Ok());

        var record = harness.Board.Deliver(id);

        Assert.Equal(Head, record.HeadSha);
        Assert.Contains(
            "ls-remote --heads origin " + branch,
            harness.Process.GitCalls);
        Assert.Contains(
            "merge-base --is-ancestor old-remote-head HEAD",
            harness.Process.GitCalls);
        Assert.Contains("push -u origin " + branch, harness.Process.GitCalls);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.Contains("--force-with-lease", StringComparison.Ordinal));
    }

    [Fact]
    public void DeliverPushesANewRemoteBranchWithAPlainUpstreamPush()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        var branch = "fleet/" + id;
        harness.Process.GitHandler = (_, _) => new GitResult(0, string.Empty, string.Empty);
        Script(harness.Process, Ok(GithubFind(42)), Ok());

        var record = harness.Board.Deliver(id);

        Assert.Equal(Head, record.HeadSha);
        Assert.Contains(
            "ls-remote --heads origin " + branch,
            harness.Process.GitCalls);
        Assert.Contains("push -u origin " + branch, harness.Process.GitCalls);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.Contains("merge-base", StringComparison.Ordinal));
    }

    [Fact]
    public void DeliverFailsClosedWhenTheRemoteHeadCannotBeRead()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        var branch = "fleet/" + id;
        harness.Process.GitHandler = (_, arguments) => arguments[0] == "ls-remote"
            ? new GitResult(128, string.Empty, "could not read from remote")
            : new GitResult(0, string.Empty, string.Empty);

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("delivery_remote_unreadable", error.Code);
        Assert.Contains("could not read from remote", error.Message, StringComparison.Ordinal);
        Assert.Contains(
            "ls-remote --heads origin " + branch,
            harness.Process.GitCalls);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("push", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("other-head\trefs/heads/other\n")]
    [InlineData("first-head\trefs/heads/{0}\nsecond-head\trefs/heads/{0}\n")]
    [InlineData("malformed-line-without-a-reference\n")]
    public void DeliverFailsClosedWhenTheRemoteHeadIsNotAnExactUniqueReference(string listing)
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        var branch = "fleet/" + id;
        var output = listing.Replace("{0}", branch, StringComparison.Ordinal);
        harness.Process.GitHandler = (_, arguments) => arguments[0] == "ls-remote"
            ? new GitResult(0, output, string.Empty)
            : new GitResult(0, string.Empty, string.Empty);

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("delivery_remote_unreadable", error.Code);
        Assert.Contains(branch, error.Message, StringComparison.Ordinal);
        Assert.Contains(
            "ls-remote --heads origin " + branch,
            harness.Process.GitCalls);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("push", StringComparison.Ordinal));
    }

    [Fact]
    public void DeliverFailsClosedWhenAncestryCannotBeCompared()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        var branch = "fleet/" + id;
        harness.Process.GitHandler = (_, arguments) => arguments[0] switch
        {
            "ls-remote" => new GitResult(
                0,
                "old-remote-head\trefs/heads/" + branch + "\n",
                string.Empty),
            "merge-base" => new GitResult(128, string.Empty, "fatal: bad object"),
            _ => new GitResult(0, string.Empty, string.Empty),
        };

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("delivery_remote_unreadable", error.Code);
        Assert.Contains("fatal: bad object", error.Message, StringComparison.Ordinal);
        Assert.Contains(
            "merge-base --is-ancestor old-remote-head HEAD",
            harness.Process.GitCalls);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("push", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("MERGED")]
    [InlineData("CLOSED")]
    public void DeliverRejectsAReusedGithubRequestThatIsNotOpen(string state)
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok(GithubFind(42, state: state)));

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Contains(state, error.Message, StringComparison.Ordinal);
        Assert.Single(harness.Process.ProviderCalls);
        Assert.Contains("gh pr list", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverReusesTheOpenGithubRequestBehindAClosedOne()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, branch: null, reviewCount: 1);
        harness.Approve(id);
        Script(
            harness.Process,
            Ok("""
                [
                  {"number":40,"url":"https://github.com/acme/repo/pull/40","headRefOid":"reviewed-head","state":"CLOSED"},
                  {"number":41,"url":"https://github.com/acme/repo/pull/41","headRefOid":"reviewed-head","state":"OPEN"}
                ]
                """),
            Ok());

        var record = harness.Board.Deliver(id);

        Assert.Equal(41, record.PullRequestNumber);
        Assert.Equal("https://github.com/acme/repo/pull/41", record.Url);
        Assert.Equal(41, new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(id)!.PullRequestNumber);
        Assert.Contains("--limit 100", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
        Assert.DoesNotContain("gh pr edit 40", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.Contains("gh pr edit 41", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverCreatesGithubPullRequestWhenNoneExists()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        Script(
            harness.Process,
            Ok("[]"),
            Ok("https://github.com/acme/repo/pull/12\n"));

        var record = harness.Board.Deliver(id);

        Assert.Equal(12, record.PullRequestNumber);
        Assert.Equal("https://github.com/acme/repo/pull/12", record.Url);
        Assert.Contains("gh pr create", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.Contains("--base main", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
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

        var record = harness.Board.Deliver(child);

        Assert.Equal("fleet/" + parent, record.BaseBranch);
        Assert.Equal(parent, record.StackParentId);
        Assert.Equal(2, record.StackOrder);
        Assert.Null(record.BaseBranchOverride);
        Assert.Contains(
            "--base fleet/" + parent,
            harness.Process.ProviderCalls[1],
            StringComparison.Ordinal);
        var saved = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!;
        Assert.Equal("fleet/" + parent, saved.BaseBranch);
        Assert.Equal(parent, saved.StackParentId);
        Assert.Equal(2, saved.StackOrder);
    }

    [Fact]
    public void DeliverDoesNotStackOnAClosedUnmergedParent()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            Delivery(parent, head: "parent-head") with { Closed = true });
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        Script(
            harness.Process,
            Ok("[]"),
            Ok("https://github.com/acme/repo/pull/33\n"));

        var record = harness.Board.Deliver(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Null(record.StackOrder);
        Assert.Contains("--base main", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.DoesNotContain(
            "--base fleet/" + parent,
            harness.Process.ProviderCalls[1],
            StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverStacksChildRequestOnUnmergedDependencyBranch()
    {
        using var harness = new Harness();
        var dependency = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "dependency");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child");
        _ = harness.Board.AddDependency(child, dependency);
        Script(
            harness.Process,
            Ok("[]"),
            Ok("https://github.com/acme/repo/pull/32\n"));

        var record = harness.Board.Deliver(child);

        Assert.Equal("fleet/T-0001", record.BaseBranch);
        Assert.Equal(dependency, record.StackParentId);
        Assert.Equal(2, record.StackOrder);
        Assert.Contains(
            "--base fleet/T-0001",
            harness.Process.ProviderCalls[1],
            StringComparison.Ordinal);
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

        var record = harness.Board.Deliver(child);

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
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(
            parent,
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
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

        var record = harness.Board.Deliver(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Null(record.StackOrder);
        Assert.Equal("rebased-head", record.HeadSha);
        Assert.Contains("fetch origin main", harness.Process.GitCalls);
        Assert.Contains("merge-base --is-ancestor parent-head HEAD", harness.Process.GitCalls);
        Assert.Contains("rebase --onto origin/main parent-head", harness.Process.GitCalls);
        Assert.Contains(
            "push --force-with-lease -u origin fleet/" + child,
            harness.Process.GitCalls);
        Assert.Contains("--base main", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        var saved = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!;
        Assert.Equal("main", saved.BaseBranch);
        Assert.Null(saved.StackParentId);
        Assert.Equal("rebased-head", saved.HeadSha);
        Assert.Equal("rebased-head", harness.Board.GetTask(child).HeadSha);
    }

    [Fact]
    public void DeliverRecordsTheRebasedHeadAndBaseBeforeTheRetargetPush()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(
            parent,
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        var head = Head;
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => head,
            _ => null,
        };
        harness.Process.GitHandler = (_, arguments) =>
        {
            if (arguments[0] == "rebase")
            {
                head = "rebased-head";
            }

            return arguments[0] == "push"
                ? new GitResult(1, string.Empty, "remote rejected")
                : new GitResult(0, string.Empty, string.Empty);
        };
        Script(harness.Process);

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        Assert.Equal("delivery_push_failed", error.Code);
        var saved = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!;
        Assert.Equal("rebased-head", saved.PendingRetargetHeadSha);
        Assert.Equal("main", saved.PendingRetargetBaseBranch);
        Assert.Equal(Head, saved.HeadSha);
        Assert.Equal(parent, saved.StackParentId);
        Assert.Equal(0, RetargetEvents(harness, child));
    }

    [Fact]
    public void DeliverResumesAnInterruptedRetargetWithoutReplayingTheRebase()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(
            parent,
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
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

        var record = harness.Board.Deliver(child);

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
            "push --force-with-lease -u origin fleet/" + child,
            harness.Process.GitCalls);
        Assert.Contains("--base main", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.Equal(1, RetargetEvents(harness, child));
        var saved = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!;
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
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        harness.Process.GitHandler = (_, arguments) =>
            arguments[0] == "merge-base" && arguments[2] == "parent-head"
                ? new GitResult(1, string.Empty, string.Empty)
                : new GitResult(0, string.Empty, string.Empty);
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "main")), Ok());

        var record = harness.Board.Deliver(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Contains("merge-base --is-ancestor origin/main HEAD", harness.Process.GitCalls);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("rebase --onto", StringComparison.Ordinal));
        Assert.Contains(
            "push --force-with-lease -u origin fleet/" + child,
            harness.Process.GitCalls);
    }

    [Fact]
    public void DeliverUsesAnExplicitBaseOverride()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Review, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(new DeliveryRecord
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

        var record = harness.Board.Deliver(child);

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
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head"));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(harness.Process, Ok(GithubFind(9)), Ok());

        var record = harness.Board.Deliver(child);

        Assert.Equal("fleet/" + parent, record.BaseBranch);
        Assert.Equal(parent, record.StackParentId);
        Assert.DoesNotContain("--base", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverRerunsAtTheHeadItAlreadyDelivered()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent, head: "rebased-head"));
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => "rebased-head",
            _ => null,
        };
        harness.Process.GitHandler = (_, arguments) =>
            arguments[0] == "merge-base" && arguments[2] == "parent-head"
                ? new GitResult(1, string.Empty, string.Empty)
                : new GitResult(0, string.Empty, string.Empty);
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "main")), Ok());

        var record = harness.Board.Deliver(child);

        Assert.Equal("rebased-head", record.HeadSha);
        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
    }

    [Fact]
    public void DeliverRecordsTheParentHeadAsTheChildStackBase()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Review, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head"));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "fleet/" + parent)), Ok());

        var record = harness.Board.Deliver(child);

        Assert.Equal(parent, record.StackParentId);
        Assert.Equal("parent-head", record.StackBaseSha);
    }

    [Fact]
    public void DeliverCapturesTheStackBaseAsTheMergeBaseOfTheRetargetedParentHead()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Review, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-new-head"));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        var mergeBaseCalls = new List<string>();
        harness.Process.GitOutputHandler = (_, arguments) =>
        {
            switch (arguments[0])
            {
                case "remote":
                    return GithubRemote;
                case "merge-base":
                    mergeBaseCalls.Add(string.Join(' ', arguments));
                    return "parent-old-head";
                case "rev-parse":
                    return Head;
                default:
                    return null;
            }
        };
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "fleet/" + parent)), Ok());

        var record = harness.Board.Deliver(child);

        Assert.Equal("parent-old-head", record.StackBaseSha);
        Assert.Equal(["merge-base parent-new-head HEAD"], mergeBaseCalls);
    }

    [Fact]
    public void DeliverReusesTheRecordedStackBaseWhenTheParentHeadMoves()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Review, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-new-head"));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(new DeliveryRecord
        {
            TaskId = child,
            Branch = "fleet/" + child,
            Provider = "github",
            BaseBranch = "fleet/" + parent,
            StackParentId = parent,
            StackOrder = 2,
            StackBaseSha = "parent-head",
            PullRequestNumber = 9,
            Url = "https://github.com/acme/repo/pull/9",
            HeadSha = Head,
        });
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "fleet/" + parent)), Ok());

        var record = harness.Board.Deliver(child);

        Assert.Equal(parent, record.StackParentId);
        Assert.Equal("parent-head", record.StackBaseSha);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
    }

    [Fact]
    public void DeliverRecapturesTheStackBaseWhenTheChildStackParentChanges()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Review, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head"));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(new DeliveryRecord
        {
            TaskId = child,
            Branch = "fleet/" + child,
            Provider = "github",
            BaseBranch = "fleet/T-9999",
            StackParentId = "T-9999",
            StackOrder = 2,
            StackBaseSha = "old-parent-head",
            PullRequestNumber = 9,
            Url = "https://github.com/acme/repo/pull/9",
            HeadSha = Head,
        });
        Script(harness.Process, Ok(GithubFind(9, baseBranch: "fleet/" + parent)), Ok());

        var record = harness.Board.Deliver(child);

        Assert.Equal(parent, record.StackParentId);
        Assert.Equal("parent-head", record.StackBaseSha);
    }

    [Fact]
    public void DeliverRetargetsAnOverriddenStackAfterTheParentMerges()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(
            parent,
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(new DeliveryRecord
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

        var record = harness.Board.Deliver(child);

        Assert.Equal("dev", record.BaseBranch);
        Assert.Equal("dev", record.BaseBranchOverride);
        Assert.Null(record.StackParentId);
        Assert.Null(record.StackOrder);
        Assert.Equal("rebased-head", record.HeadSha);
        Assert.Contains("fetch origin dev", harness.Process.GitCalls);
        Assert.Contains("rebase --onto origin/dev parent-head", harness.Process.GitCalls);
        Assert.Contains(
            "push --force-with-lease -u origin fleet/" + child,
            harness.Process.GitCalls);
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    [Fact]
    public void DeliverRebasesAGrandchildFromItsRecordedStackBase()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "middle");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(
            parent,
            head: "middle-new-head",
            merged: true));
        var grandchild = harness.NewTask(
            harness.Worktree,
            branch: null,
            title: "leaf",
            parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(new DeliveryRecord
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

        var record = harness.Board.Deliver(grandchild);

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
    public void DeliverFailsClosedWhenTheParentHeadIsMissingAndTheBaseIsNotAncestor()
    {
        using var harness = new Harness();
        var child = StackedChildAwaitingRetarget(harness);
        harness.Process.GitHandler = (_, arguments) =>
            arguments[0] == "merge-base"
                ? new GitResult(1, string.Empty, string.Empty)
                : new GitResult(0, string.Empty, string.Empty);

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        Assert.Equal("delivery_rebase_failed", error.Code);
        Assert.Contains("not in HEAD history", error.Message, StringComparison.Ordinal);
        Assert.Contains("merge-base --is-ancestor parent-head HEAD", harness.Process.GitCalls);
        Assert.Contains("merge-base --is-ancestor origin/main HEAD", harness.Process.GitCalls);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("rebase --onto", StringComparison.Ordinal)
                    || call.StartsWith("push", StringComparison.Ordinal));
    }

    [Fact]
    public void DeliverPersistsTheRetargetedStateBeforeTheProviderEditFails()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(
            parent,
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        var heads = new Queue<string>([Head, "rebased-head"]);
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => heads.Dequeue(),
            _ => null,
        };
        Script(
            harness.Process,
            Ok(GithubFind(9, baseBranch: "fleet/" + parent)),
            Fail("edit failed"));

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        Assert.Equal("delivery_unsafe", error.Code);
        var saved = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!;
        Assert.Equal("main", saved.BaseBranch);
        Assert.Null(saved.StackParentId);
        Assert.Null(saved.StackOrder);
        Assert.Null(saved.StackBaseSha);
        Assert.Equal("rebased-head", saved.HeadSha);
        Assert.Equal("rebased-head", harness.Board.GetTask(child).HeadSha);
        Assert.Equal(
            1,
            harness.Process.GitCalls.Count(
                call => call == "push --force-with-lease -u origin fleet/" + child));
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    [Fact]
    public void DeliverRerunAfterARetargetDoesNotRepeatIt()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(
            parent,
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        var headCalls = 0;
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => headCalls++ == 0 ? Head : "rebased-head",
            _ => null,
        };
        Script(
            harness.Process,
            Ok(GithubFind(9, baseBranch: "fleet/" + parent)),
            Ok(),
            Ok(GithubFind(9, baseBranch: "main")),
            Ok());
        _ = harness.Board.Deliver(child);
        var providerCallsAfterFirst = harness.Process.ProviderCalls.Count;

        var record = harness.Board.Deliver(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Equal("rebased-head", record.HeadSha);
        Assert.Equal(2, providerCallsAfterFirst);
        Assert.Equal(2, harness.Process.ProviderCalls.Count - providerCallsAfterFirst);
        Assert.Equal(
            1,
            harness.Process.GitCalls.Count(
                call => call == "push --force-with-lease -u origin fleet/" + child));
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    [Fact]
    public void StatusSummaryIncludesDeliveryBaseAndStackMetadata()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));

        var pending = Assert.Single(harness.Board.StatusSummary().DeliveryPending);

        Assert.Equal("fleet/" + parent, pending.BaseBranch);
        Assert.Equal(parent, pending.StackParentId);
        Assert.Equal(2, pending.StackOrder);
    }

    [Fact]
    public void DeliverFailsWhenStackParentTaskIsMissing()
    {
        using var harness = new Harness();
        var child = harness.NewTask(harness.Worktree, branch: null, title: "orphan stack");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            StackedDelivery(child, "T-9999") with { BaseBranch = null });

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        Assert.Equal("delivery_parent_unavailable", error.Code);
        Assert.Contains("T-9999", error.Message, StringComparison.Ordinal);
        Assert.Contains("unknown branch", error.Message, StringComparison.Ordinal);
        Assert.Contains("deleted", error.Message, StringComparison.Ordinal);
        Assert.Contains("base branch override", error.Message, StringComparison.Ordinal);
        AssertNoParentWrite(harness);
    }

    [Fact]
    public void DeliverFailsWhenStackParentDeliveryIsMissing()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Blocked, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        Assert.Equal("delivery_parent_unavailable", error.Code);
        Assert.Contains(parent, error.Message, StringComparison.Ordinal);
        Assert.Contains("no delivery state", error.Message, StringComparison.Ordinal);
        AssertNoParentWrite(harness);
    }

    [Fact]
    public void DeliverFailsWhenStackParentWasCancelled()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(
            harness.Worktree,
            status: TaskStatus.Cancelled,
            title: "cancelled parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head"));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        Assert.Equal("delivery_parent_unavailable", error.Code);
        Assert.Contains(parent, error.Message, StringComparison.Ordinal);
        Assert.Contains("cancelled", error.Message, StringComparison.Ordinal);
        AssertNoParentWrite(harness);
    }

    [Fact]
    public void DeliverFailsWhenStackParentBranchIsGone()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(
            harness.Worktree,
            status: TaskStatus.Blocked,
            branch: null,
            title: "parent without a branch");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head"));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        Assert.Equal("delivery_parent_unavailable", error.Code);
        Assert.Contains(parent, error.Message, StringComparison.Ordinal);
        Assert.Contains("no branch left", error.Message, StringComparison.Ordinal);
        AssertNoParentWrite(harness);
    }

    [Fact]
    public void DeliverFailsWhenStackParentRequestWasClosedWithoutMerging()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(
            harness.Worktree,
            status: TaskStatus.Blocked,
            title: "closed parent request");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            Delivery(parent, head: "parent-head") with { Closed = true });
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        Assert.Equal("delivery_parent_unavailable", error.Code);
        Assert.Contains(parent, error.Message, StringComparison.Ordinal);
        Assert.Contains("closed pull/merge request", error.Message, StringComparison.Ordinal);
        Assert.Contains("never merged", error.Message, StringComparison.Ordinal);
        AssertNoParentWrite(harness);
    }

    [Fact]
    public void DeliverFailsWhenMergedStackParentHasNoRecordedHead()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: null, merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        Assert.Equal("delivery_parent_unknown", error.Code);
        Assert.DoesNotContain("fetch", harness.Process.GitCalls);
    }

    [Fact]
    public void DeliverFailsWhenStackParentLostItsDeliveryRecord()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Ready, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        Assert.Equal("delivery_parent_unknown", error.Code);
        Assert.Contains(parent, error.Message, StringComparison.Ordinal);
        Assert.Contains("no delivery state", error.Message, StringComparison.Ordinal);
        AssertNoParentWrite(harness);
    }

    [Fact]
    public void DeliverFailsWhenTheNewBaseCannotBeFetched()
    {
        using var harness = new Harness();
        var child = StackedChildAwaitingRetarget(harness);
        harness.Process.GitHandler = (_, arguments) =>
            arguments[0] == "fetch"
                ? new GitResult(1, string.Empty, "no such remote")
                : new GitResult(0, string.Empty, string.Empty);

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        Assert.Equal("delivery_rebase_failed", error.Code);
        Assert.Contains("no such remote", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverFailsWhenAncestryCannotBeChecked()
    {
        using var harness = new Harness();
        var child = StackedChildAwaitingRetarget(harness);
        harness.Process.GitHandler = (_, arguments) =>
            arguments[0] == "merge-base"
                ? new GitResult(2, string.Empty, "bad revision")
                : new GitResult(0, string.Empty, string.Empty);

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

        Assert.Equal("delivery_rebase_failed", error.Code);
        Assert.Contains("bad revision", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverAbortsAFailedRebaseAndFailsClosed()
    {
        using var harness = new Harness();
        var child = StackedChildAwaitingRetarget(harness);
        harness.Process.GitHandler = (_, arguments) =>
            arguments[0] == "rebase" && arguments[1] != "--abort"
                ? new GitResult(1, string.Empty, "conflict")
                : new GitResult(0, string.Empty, string.Empty);

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(child));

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
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(
            parent,
            provider: "gitlab",
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent, provider: "gitlab"));
        Script(
            harness.Process,
            Ok(GitlabFind(9, baseBranch: "fleet/" + parent)),
            Ok());

        var record = harness.Board.Deliver(child);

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
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()),
            Ok(),
            Ok(GithubView()));

        var record = harness.Board.RefreshDelivery(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Null(record.StackOrder);
        Assert.Null(record.StackBaseSha);
        Assert.Equal(Head, record.HeadSha);
        var saved = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!;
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
            "push --force-with-lease -u origin fleet/" + child,
            harness.Process.GitCalls);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr create", StringComparison.Ordinal));
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryRetargetsAGitlabChildAfterItsParentMerges()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(
            parent,
            provider: "gitlab",
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent, provider: "gitlab"));
        Script(
            harness.Process,
            Ok(GitlabView(state: "merged", sha: "parent-head")),
            Ok(GitlabView()),
            Ok(),
            Ok(GitlabView()));

        var record = harness.Board.RefreshDelivery(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Contains("glab mr view 7", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.Contains("glab mr view 9", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.Contains("glab mr update 9", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
        Assert.Contains("--target-branch main", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryRerunAfterARetargetDoesNotRepeatIt()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent) with
        {
            BaseBranch = "main",
            StackParentId = null,
            StackOrder = null,
        });
        Script(harness.Process, Ok(GithubView()));

        var record = harness.Board.RefreshDelivery(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Single(harness.Process.ProviderCalls);
        Assert.Contains("gh pr view 9", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains(" edit ", StringComparison.Ordinal)
                    || call.Contains(" create ", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("fetch", StringComparison.Ordinal)
                    || call.StartsWith("rebase", StringComparison.Ordinal)
                    || call.StartsWith("push", StringComparison.Ordinal));
        Assert.Equal(0, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryDoesNotRetargetAChildWhoseParentIsStillOpen()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Review, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head"));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(harness.Process, Ok(GithubView()), Ok(GithubView()));

        var record = harness.Board.RefreshDelivery(child);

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
    public void RefreshDeliveryFailsWhenAChildParentRequestWasClosedWithoutMerging()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Review, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            Delivery(parent, head: "parent-head") with { Closed = true });
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(harness.Process, Ok(GithubView(state: "CLOSED")));

        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(child));

        Assert.Equal("delivery_parent_unavailable", error.Code);
        Assert.Contains(parent, error.Message, StringComparison.Ordinal);
        Assert.Contains("closed pull/merge request", error.Message, StringComparison.Ordinal);
        Assert.Contains("never merged", error.Message, StringComparison.Ordinal);
        Assert.Single(harness.Process.ProviderCalls);
        Assert.Contains("gh pr view 7", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains(" edit ", StringComparison.Ordinal)
                    || call.Contains(" create ", StringComparison.Ordinal));
        AssertNoRetargetWrite(harness);
    }

    [Fact]
    public void RefreshDeliveryFailsWhenAChildParentTaskIsMissing()
    {
        using var harness = new Harness();
        var child = harness.NewTask(harness.Worktree, branch: null, title: "orphan stack");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, "T-9999"));

        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(child));

        Assert.Equal("delivery_parent_unavailable", error.Code);
        Assert.Contains("T-9999", error.Message, StringComparison.Ordinal);
        Assert.Contains("deleted", error.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Process.ProviderCalls);
        AssertNoRetargetWrite(harness);
    }

    [Fact]
    public void RefreshDeliveryFailsWhenAChildParentBranchIsGone()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(
            harness.Worktree,
            status: TaskStatus.Blocked,
            branch: null,
            title: "parent without a branch");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head"));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(harness.Process, Ok(GithubView()));

        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(child));

        Assert.Equal("delivery_parent_unavailable", error.Code);
        Assert.Contains("no branch left", error.Message, StringComparison.Ordinal);
        Assert.Single(harness.Process.ProviderCalls);
        AssertNoRetargetWrite(harness);
    }

    [Fact]
    public void RefreshDeliveryRetargetsAChildWhoseMergedParentTaskIsGone()
    {
        using var harness = new Harness();
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, "T-9999"));
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery("T-9999", head: "parent-head", merged: true));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()),
            Ok(),
            Ok(GithubView()));

        var record = harness.Board.RefreshDelivery(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Contains("gh pr edit 9", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
        Assert.Contains("--base main", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
        Assert.Contains("rebase --onto origin/main parent-head", harness.Process.GitCalls);
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryDoesNotRetargetAnAlreadyMergedChildRequest()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            StackedDelivery(child, parent) with { Merged = true });
        Script(harness.Process, Ok(GithubView(state: "MERGED", headRefOid: "parent-head")));

        var record = harness.Board.RefreshDelivery(child);

        Assert.True(record.Merged);
        Assert.Equal("fleet/" + parent, record.BaseBranch);
        Assert.Equal(parent, record.StackParentId);
        Assert.Single(harness.Process.ProviderCalls);
        Assert.Contains("gh pr view 9", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        AssertNoRetargetWrite(harness);
    }

    [Fact]
    public void RefreshDeliveryDoesNotRetargetAClosedChildRequest()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            StackedDelivery(child, parent) with { Closed = true });
        Script(harness.Process, Ok(GithubView(state: "CLOSED")));

        var record = harness.Board.RefreshDelivery(child);

        Assert.True(record.Closed);
        Assert.Equal("fleet/" + parent, record.BaseBranch);
        Assert.Single(harness.Process.ProviderCalls);
        AssertNoRetargetWrite(harness);
    }

    [Fact]
    public void RefreshDeliveryLeavesAnOutOfBandMergedChildRequestAlone()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView(state: "MERGED", headRefOid: Head)));

        var record = harness.Board.RefreshDelivery(child);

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
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView(state: "CLOSED")));

        var record = harness.Board.RefreshDelivery(child);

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
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            StackedDelivery(child, parent) with { StackBaseSha = "cut-point" });
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()),
            Ok(),
            Ok(GithubView()));

        var record = harness.Board.RefreshDelivery(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Contains("merge-base --is-ancestor cut-point HEAD", harness.Process.GitCalls);
        Assert.Contains("rebase --onto origin/main cut-point", harness.Process.GitCalls);
        Assert.DoesNotContain("rebase --onto origin/main parent-head", harness.Process.GitCalls);
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryIsIdempotentAcrossTwoConsecutiveRetargets()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()),
            Ok(),
            Ok(GithubView()),
            Ok(GithubView()));
        _ = harness.Board.RefreshDelivery(child);

        // The first refresh is fixture setup; the second call is the assertion subject.
        var second = harness.Board.RefreshDelivery(child);

        Assert.Equal("main", second.BaseBranch);
        Assert.Null(second.StackParentId);
        Assert.Equal(1, harness.Process.GitCalls.Count(call => call.StartsWith("fetch", StringComparison.Ordinal)));
        Assert.Equal(1, harness.Process.GitCalls.Count(call => call.StartsWith("rebase", StringComparison.Ordinal)));
        Assert.Equal(1, harness.Process.GitCalls.Count(call => call.StartsWith("push", StringComparison.Ordinal)));
        Assert.Equal(5, harness.Process.ProviderCalls.Count);
        Assert.Contains("gh pr view 9", harness.Process.ProviderCalls[4], StringComparison.Ordinal);
        Assert.Equal(
            1,
            harness.Process.ProviderCalls.Count(call => call.Contains("gh pr edit", StringComparison.Ordinal)));
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryRefusesAnUnreviewedWorktreeHeadBeforeWriting()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        var defaultOutput = harness.Process.GitOutputHandler;
        harness.Process.GitOutputHandler = (root, arguments) =>
            arguments[0] == "rev-parse" ? "unreviewed-head" : defaultOutput(root, arguments);
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()));

        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(child));

        Assert.Equal("candidate_moved", error.Code);
        Assert.Equal(Head, harness.Board.GetTask(child).HeadSha);
        var saved = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!;
        Assert.Equal(Head, saved.HeadSha);
        Assert.Equal(parent, saved.StackParentId);
        Assert.Equal(0, RetargetEvents(harness, child));
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
        AssertNoRetargetWrite(harness);
    }

    [Fact]
    public void RefreshDeliveryRetargetsWhenTheWorktreeMatchesTheDeliveredHead()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(
            harness.Worktree,
            branch: null,
            headSha: "old-reviewed-head",
            title: "child",
            parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()),
            Ok(),
            Ok(GithubView()));

        var record = harness.Board.RefreshDelivery(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryRetargetsAChildWithoutAReviewedHead()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(
            harness.Worktree,
            branch: null,
            headSha: null,
            title: "child",
            parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()),
            Ok(),
            Ok(GithubView()));

        var record = harness.Board.RefreshDelivery(child);

        Assert.Equal("main", record.BaseBranch);
        Assert.Null(record.StackParentId);
        Assert.Equal(1, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryDoesNotRetargetAChildWithAnExplicitBaseOverride()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent) with
        {
            BaseBranch = "release",
            BaseBranchOverride = "release",
        });
        Script(harness.Process, Ok(GithubView()));

        var record = harness.Board.RefreshDelivery(child);

        Assert.Equal("release", record.BaseBranch);
        Assert.Equal("release", record.BaseBranchOverride);
        Assert.Equal(parent, record.StackParentId);
        Assert.Single(harness.Process.ProviderCalls);
        AssertNoRetargetWrite(harness);
    }

    [Fact]
    public void RefreshDeliveryFailsWhenAStackedChildHasNoWorktreeToRetarget()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(null, branch: null, title: "child");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()));

        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(child));

        Assert.Equal("no_worktree", error.Code);
        Assert.Empty(harness.Process.GitCalls);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
    }

    [Fact]
    public void RefreshDeliveryFailsWhenTheStackedChildWorktreeIsMissing()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(
            Path.Combine(harness.Root, "removed-worktree"),
            branch: null,
            title: "child");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()));

        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(child));

        Assert.Equal("no_worktree", error.Code);
        Assert.Empty(harness.Process.GitCalls);
    }

    [Fact]
    public void RefreshDeliveryFailsWhenTheStackedChildWorktreeIsDirty()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        harness.Process.GitHandler = (_, arguments) =>
            arguments[0] == "status"
                ? new GitResult(0, " M src/file.cs", string.Empty)
                : new GitResult(0, string.Empty, string.Empty);
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()));

        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(child));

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
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        harness.Process.GitHandler = (_, arguments) =>
            arguments[0] == "push"
                ? new GitResult(1, string.Empty, "remote rejected")
                : new GitResult(0, string.Empty, string.Empty);
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()));

        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(child));

        Assert.Equal("delivery_push_failed", error.Code);
        Assert.Contains("remote rejected", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
        Assert.Equal(0, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryRecordsTheRebasedHeadWhenTheRetargetPushFails()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        var head = Head;
        harness.Process.GitOutputHandler = (_, arguments) => arguments[0] switch
        {
            "remote" => GithubRemote,
            "rev-parse" => head,
            _ => null,
        };
        harness.Process.GitHandler = (_, arguments) =>
        {
            if (arguments[0] == "rebase")
            {
                head = "rebased-head";
            }

            return arguments[0] == "push"
                ? new GitResult(1, string.Empty, "remote rejected")
                : new GitResult(0, string.Empty, string.Empty);
        };
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()));

        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(child));

        Assert.Equal("delivery_push_failed", error.Code);
        var saved = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!;
        Assert.Equal("rebased-head", saved.PendingRetargetHeadSha);
        Assert.Equal("main", saved.PendingRetargetBaseBranch);
        Assert.Equal(Head, saved.HeadSha);
        Assert.Equal(parent, saved.StackParentId);
        Assert.Equal(0, RetargetEvents(harness, child));
    }

    [Fact]
    public void RefreshDeliveryResumesAnInterruptedRetargetFromItsRebasedHead()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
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

        var record = harness.Board.RefreshDelivery(child);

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
        var saved = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!;
        Assert.Null(saved.PendingRetargetHeadSha);
        Assert.Null(saved.PendingRetargetBaseBranch);
    }

    [Fact]
    public void RefreshDeliveryRefusesAnInterruptedRetargetWhenTheBaseChanged()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(
            parent,
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            StackedDelivery(child, parent) with
            {
                PendingRetargetHeadSha = "rebased-head",
                PendingRetargetBaseBranch = "fleet/" + parent,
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
            Ok(GithubView()));

        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(child));

        Assert.Equal("delivery_retarget_base_changed", error.Code);
        Assert.Contains("main", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.Process.GitCalls,
            call => call.StartsWith("fetch", StringComparison.Ordinal)
                    || call.StartsWith("rebase", StringComparison.Ordinal)
                    || call.StartsWith("push", StringComparison.Ordinal));
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
        Assert.Equal(0, RetargetEvents(harness, child));
        var saved = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!;
        Assert.Equal("rebased-head", saved.PendingRetargetHeadSha);
        Assert.Equal("fleet/" + parent, saved.PendingRetargetBaseBranch);
        Assert.Equal(parent, saved.StackParentId);
    }

    [Fact]
    public void RefreshDeliveryKeepsTheStackWhenTheRetargetProviderEditFails()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, status: TaskStatus.Doing, title: "parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")),
            Ok(GithubView()),
            Fail("edit failed"));

        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(child));

        Assert.Equal("delivery_unsafe", error.Code);
        var saved = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!;
        Assert.Equal("fleet/" + parent, saved.BaseBranch);
        Assert.Equal(parent, saved.StackParentId);
        Assert.Equal(2, saved.StackOrder);
        Assert.Equal(0, RetargetEvents(harness, child));
    }

    [Fact]
    public void MergeDeliveryRetargetsDeliveredChildToConfiguredBase()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", review: "fleet_approved"));
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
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
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")),
            Ok(GithubFind(9, baseBranch: "fleet/" + parent)),
            Ok());

        var finished = harness.Board.MergeDelivery(parent);

        Assert.Equal(TaskStatus.Done, finished.Status);
        var retargeted = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!;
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
        using (var database = harness.Board.NewContext())
        {
            var entity = database.Tasks.Single(row => row.Id == child);
            entity.Worktree = null;
            database.SaveChanges();
        }

        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", review: "fleet_approved"));
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        var finished = harness.Board.MergeDelivery(parent);

        Assert.Equal(TaskStatus.Done, finished.Status);
        var failed = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!;
        Assert.Contains("no worktree", failed.LastError, StringComparison.Ordinal);
        Assert.Equal("fleet/" + parent, failed.BaseBranch);
    }

    [Fact]
    public void MergeDeliveryRecordsUnexpectedChildRetargetFailuresWithoutFailingTheMerge()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head", review: "fleet_approved"));
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        harness.Process.GitHandler = (_, arguments) =>
            arguments[0] == "status"
                ? throw new InvalidOperationException("git status exploded")
                : new GitResult(0, string.Empty, string.Empty);
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        var finished = harness.Board.MergeDelivery(parent);

        Assert.Equal(TaskStatus.Done, finished.Status);
        var failed = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!;
        Assert.Contains("git status exploded", failed.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public void MergeDeliveryKeepsTheParentMergedWhenTheChildFailureCannotBeRecorded()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, headSha: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            Delivery(parent, head: "parent-head", review: "fleet_approved"));
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        var deliveriesPath = FleetRoot.DeliveriesPath(harness.Root);
        harness.Process.GitHandler = (_, arguments) =>
        {
            if (arguments[0] == "status")
            {
                File.WriteAllText(deliveriesPath, "{ not valid json");
                throw new InvalidOperationException("child delivery exploded");
            }

            return new GitResult(0, string.Empty, string.Empty);
        };
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        var finished = harness.Board.MergeDelivery(parent);

        Assert.Equal(TaskStatus.Done, finished.Status);
    }

    [Fact]
    public void MergeDeliverySurfacesAChildFailureThatCannotBeRecorded()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, headSha: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            Delivery(parent, head: "parent-head", review: "fleet_approved"));
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        var deliveriesPath = FleetRoot.DeliveriesPath(harness.Root);
        harness.Process.GitHandler = (_, arguments) =>
        {
            if (arguments[0] == "status")
            {
                File.WriteAllText(deliveriesPath, "{ not valid json");
                throw new InvalidOperationException("child delivery exploded");
            }

            return new GitResult(0, string.Empty, string.Empty);
        };
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        _ = harness.Board.MergeDelivery(parent);

        using var database = harness.Board.NewContext();
        var surfaced = Assert.Single(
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
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            Delivery(parent, head: "parent-head", review: "fleet_approved"));
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        var deliveriesPath = FleetRoot.DeliveriesPath(harness.Root);
        var boardPath = FleetRoot.BoardPath(harness.Root);
        harness.Process.GitHandler = (_, arguments) =>
        {
            if (arguments[0] == "status")
            {
                File.WriteAllText(deliveriesPath, "{ not valid json");
                SqliteConnection.ClearAllPools();
                File.Delete(boardPath);
                throw new InvalidOperationException("child delivery exploded");
            }

            return new GitResult(0, string.Empty, string.Empty);
        };
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        var finished = harness.Board.MergeDelivery(parent);

        Assert.Equal(TaskStatus.Done, finished.Status);
    }

    [Theory]
    [InlineData("blocked", "no merged pull/merge request")]
    [InlineData("cancelled", "was cancelled")]
    [InlineData("deleted", "has been deleted")]
    public void MergeDeliveryFailsWhenStackParentIsUnavailable(string parentState, string detail)
    {
        using var harness = new Harness();
        string child;
        if (parentState == "deleted")
        {
            child = harness.NewTask(harness.Worktree, headSha: null, title: "child");
            _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, "T-9999"));
        }
        else
        {
            var parent = harness.NewTask(
                harness.Worktree,
                status: TaskStatus.Ready,
                headSha: null,
                title: "parent");
            child = harness.NewTask(harness.Worktree, headSha: null, title: "child", parentId: parent);
            _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head"));
            _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
            if (parentState == "blocked")
            {
                _ = harness.Board.BlockTask(parent, "parent is blocked");
            }
            else
            {
                _ = harness.Board.CancelTask(parent, "parent is obsolete");
            }
        }

        if (parentState == "deleted")
        {
            Script(
                harness.Process,
                Ok(GithubView(
                    statusCheckRollup: new object[] { Check("SUCCESS") },
                    reviewDecision: "APPROVED")));
        }
        else
        {
            Script(
                harness.Process,
                Ok(GithubView(
                    statusCheckRollup: new object[] { Check("SUCCESS") },
                    reviewDecision: "APPROVED")),
                Ok(GithubView()));
        }

        var error = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(child));

        Assert.Equal("delivery_parent_unavailable", error.Code);
        Assert.Contains(detail, error.Message, StringComparison.Ordinal);
        Assert.Contains("gh pr view", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        if (parentState == "deleted")
        {
            Assert.Single(harness.Process.ProviderCalls);
        }
        else
        {
            Assert.Equal(2, harness.Process.ProviderCalls.Count);
            Assert.Contains("gh pr view 7", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        }

        Assert.Equal(TaskStatus.Review, harness.Board.GetTask(child).Status);
    }

    [Fact]
    public void MergeDeliveryFailsWhenAMergedStackParentTaskWasDeleted()
    {
        using var harness = new Harness();
        var child = harness.NewTask(harness.Worktree, headSha: null, title: "child");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, "T-9999"));
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            Delivery("T-9999", head: "parent-head", merged: true));
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")));

        var error = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(child));

        Assert.Equal("delivery_parent_unavailable", error.Code);
        Assert.Contains("has been deleted", error.Message, StringComparison.Ordinal);
        Assert.Contains(
            "refresh the child so the retarget moves it onto the configured base",
            error.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain("restore or reopen", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
        Assert.Contains("gh pr view 9", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.Contains("gh pr view 7", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr merge", StringComparison.Ordinal));
        Assert.Equal(TaskStatus.Review, harness.Board.GetTask(child).Status);
    }

    [Fact]
    public void MergeDeliveryFailsWhenAMergedStackParentTaskWasCancelled()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(
            harness.Worktree,
            status: TaskStatus.Ready,
            headSha: null,
            title: "parent");
        var child = harness.NewTask(harness.Worktree, headSha: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            Delivery(parent, head: "parent-head", merged: true));
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        _ = harness.Board.CancelTask(parent, "parent is obsolete");
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(GithubView(state: "MERGED", headRefOid: "parent-head")));

        var error = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(child));

        Assert.Equal("delivery_parent_unavailable", error.Code);
        Assert.Contains("was cancelled", error.Message, StringComparison.Ordinal);
        Assert.Contains(
            "refresh the child so the retarget moves it onto the configured base",
            error.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain("restore or reopen", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
        Assert.Contains("gh pr view 9", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.Contains("gh pr view 7", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr merge", StringComparison.Ordinal));
        Assert.Equal(TaskStatus.Review, harness.Board.GetTask(child).Status);
    }

    [Fact]
    public void RefreshDeliveryPersistsGithubClosedUnmergedState()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, head: "reviewed-head"));
        Script(harness.Process, Ok(GithubView(state: "CLOSED")));

        var refreshed = harness.Board.RefreshDelivery(id);

        Assert.False(refreshed.Merged);
        Assert.True(refreshed.Closed);
        Assert.True(new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(id)!.Closed);
    }

    [Fact]
    public void RefreshDeliveryPersistsGitlabClosedUnmergedState()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, provider: "gitlab"));
        Script(harness.Process, Ok(GitlabView(state: "closed")));

        var refreshed = harness.Board.RefreshDelivery(id);

        Assert.False(refreshed.Merged);
        Assert.True(refreshed.Closed);
        Assert.True(new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(id)!.Closed);
    }

    [Fact]
    public void MergeDeliveryRefreshesAnExternallyClosedStackParentBeforeTheMergeGuard()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, headSha: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head"));
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(GithubView(state: "CLOSED")));

        var error = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(child));

        Assert.Equal("delivery_parent_unavailable", error.Code);
        Assert.Contains("closed pull/merge request", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
        Assert.Contains("gh pr view 9", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.Contains("gh pr view 7", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr merge", StringComparison.Ordinal));
        Assert.Equal(TaskStatus.Review, harness.Board.GetTask(child).Status);
    }

    [Fact]
    public void MergeDeliveryFailsWhenTheStackParentRefreshFails()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, headSha: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head"));
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Fail("gh: could not resolve to a pull request"));

        var error = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(child));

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
    public void MergeDeliveryFailsWhenTheGitlabStackParentRefreshFails()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, headSha: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            Delivery(parent, provider: "gitlab", head: "parent-head"));
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            StackedDelivery(child, parent, provider: "gitlab"));
        Script(
            harness.Process,
            Ok(GitlabView(
                headPipeline: new { status = "success" },
                approvedBy: new object[] { new { username = "reviewer" } })),
            Fail("glab: could not resolve the merge request"));

        var error = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(child));

        Assert.Equal("delivery_refresh_failed", error.Code);
        Assert.Equal(2, harness.Process.ProviderCalls.Count);
        Assert.Contains("glab mr view 9", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.Contains("glab mr view 7", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains("glab mr merge", StringComparison.Ordinal));
        Assert.Equal(TaskStatus.Review, harness.Board.GetTask(child).Status);
    }

    [Fact]
    public void MergeDeliveryReconcilesADirectlySetBaseOverrideBeforeMerging()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(harness.Worktree, headSha: null, title: "parent");
        var child = harness.NewTask(harness.Worktree, headSha: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head"));
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(
            StackedDelivery(child, parent) with { BaseBranchOverride = "release" });
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        var finished = harness.Board.MergeDelivery(child);

        Assert.Equal(TaskStatus.Done, finished.Status);
        Assert.Contains(
            harness.Process.ProviderCalls,
            call => call.Contains("gh pr edit 9", StringComparison.Ordinal)
                    && call.Contains("--base release", StringComparison.Ordinal));
        Assert.Equal("release", new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(child)!.BaseBranch);
    }

    [Fact]
    public void DeliverWithExplicitBaseOverrideSkipsUnavailableParentGuard()
    {
        using var harness = new Harness();
        var parent = harness.NewTask(
            harness.Worktree,
            status: TaskStatus.Cancelled,
            title: "cancelled parent");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(parent, head: "parent-head"));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(new DeliveryRecord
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

        var record = harness.Board.Deliver(child);

        Assert.Equal("release", record.BaseBranch);
        Assert.Equal("release", record.BaseBranchOverride);
        Assert.Contains("--base release", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverPublishesSanitizedStructuredBodyInsteadOfRawTaskBody()
    {
        using var harness = new Harness();
        harness.Config.ReviewModels.Primary = "provider-alpha/artifact-42";
        var id = harness.NewTask(
            harness.Worktree,
            title: "delivery coverage provider-alpha/artifact-42",
            body: "internal body leaks provider-alpha/artifact-42",
            touches: ["src/feature.cs"]);
        Script(
            harness.Process,
            Ok("[]"),
            Ok("https://github.com/acme/repo/pull/13\n"));

        _ = harness.Board.Deliver(id);

        var call = harness.Process.ProviderCalls[1];
        Assert.DoesNotContain("provider-alpha", call, StringComparison.Ordinal);
        Assert.DoesNotContain("artifact-42", call, StringComparison.Ordinal);
        Assert.DoesNotContain("internal body", call, StringComparison.Ordinal);
        Assert.Contains("## Summary", call, StringComparison.Ordinal);
        Assert.Contains("## Changes", call, StringComparison.Ordinal);
        Assert.Contains("## Verification", call, StringComparison.Ordinal);
        Assert.Contains("## Risk", call, StringComparison.Ordinal);
        Assert.Contains("src/feature.cs", call, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverRedactsDigitlessTaggedProviderModelFromTheTitle()
    {
        using var harness = new Harness();
        var id = harness.NewTask(
            harness.Worktree,
            title: "use provider-alpha/artifact#tag-a for delivery",
            touches: ["src/feature.cs"]);
        Script(
            harness.Process,
            Ok("[]"),
            Ok("https://github.com/acme/repo/pull/15\n"));

        _ = harness.Board.Deliver(id);

        var call = harness.Process.ProviderCalls[1];
        Assert.DoesNotContain("provider-alpha", call, StringComparison.Ordinal);
        Assert.DoesNotContain("artifact#tag-a", call, StringComparison.Ordinal);
        Assert.DoesNotContain("tag-a", call, StringComparison.Ordinal);
        Assert.Contains(PublicDelivery.Redaction, call, StringComparison.Ordinal);
        Assert.Contains("## Summary", call, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverRewritesReusedRequestsWithLegacyConfigModelValues()
    {
        using var harness = new Harness();
        WriteConfig(
            harness.Root,
            """
            {
              "schema": 1,
              "review_models": {
                "alpha": "vendor-beta/model-two#tag-b",
                "gamma": "artifact-name"
              },
              "agent_models": {
                "worker": "worker-model"
              }
            }
            """);
        var id = harness.NewTask(
            harness.Worktree,
            title: "raise model-two and artifact-name and worker-model",
            body: "internal body leaks vendor-beta/model-two#tag-b",
            touches: ["src/feature.cs"]);
        Script(
            harness.Process,
            Ok("""
                [{"number":41,"url":"https://github.com/acme/repo/pull/41","headRefOid":"reviewed-head","state":"OPEN"}]
                """),
            Ok());

        _ = harness.Board.Deliver(id);

        var call = harness.Process.ProviderCalls[1];
        Assert.Contains("gh pr edit 41", call, StringComparison.Ordinal);
        Assert.Contains("--title", call, StringComparison.Ordinal);
        Assert.Contains("--body", call, StringComparison.Ordinal);
        Assert.DoesNotContain("model-two", call, StringComparison.Ordinal);
        Assert.DoesNotContain("artifact-name", call, StringComparison.Ordinal);
        Assert.DoesNotContain("worker-model", call, StringComparison.Ordinal);
        Assert.DoesNotContain("vendor-beta", call, StringComparison.Ordinal);
        Assert.DoesNotContain("internal body", call, StringComparison.Ordinal);
        Assert.Contains("## Summary", call, StringComparison.Ordinal);
        Assert.Contains("## Changes", call, StringComparison.Ordinal);
        Assert.Contains("## Verification", call, StringComparison.Ordinal);
        Assert.Contains("## Risk", call, StringComparison.Ordinal);
        Assert.Contains("src/feature.cs", call, StringComparison.Ordinal);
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

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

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

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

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

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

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

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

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

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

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

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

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

        var error = Assert.Throws<InvalidOperationException>(() => harness.Board.Deliver(id));

        Assert.Equal("unexpected config failure", error.Message);
        Assert.Empty(harness.Process.ProviderCalls);
        Assert.Empty(harness.Process.GitCalls);
    }

    [Fact]
    public void MergeDeliverySanitizesTheSquashSubjectWithLegacyConfigValues()
    {
        using var harness = new Harness();
        WriteConfig(
            harness.Root,
            """{"schema":1,"review_models":{"alpha":"artifact-name"}}""");
        var id = harness.NewTask(
            harness.Worktree,
            headSha: null,
            title: "raise artifact-name and provider-alpha/artifact#tag-a in delivery");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, review: "fleet_approved"));
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        _ = harness.Board.MergeDelivery(id);

        var call = harness.Process.ProviderCalls[2];
        Assert.DoesNotContain("artifact-name", call, StringComparison.Ordinal);
        Assert.DoesNotContain("provider-alpha", call, StringComparison.Ordinal);
        Assert.DoesNotContain("tag-a", call, StringComparison.Ordinal);
        Assert.Contains("--subject", call, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverReusesExistingGitlabMergeRequest()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree, branch: "fleet/custom");
        Script(
            harness.Process,
            Ok("""
                [{"iid":7,"web_url":"https://gitlab.com/acme/repo/-/merge_requests/7","sha":"reviewed-head","state":"opened"}]
                """),
            Ok());

        var record = harness.Board.Deliver(id);

        Assert.Equal("gitlab", record.Provider);
        Assert.Equal("fleet/custom", record.Branch);
        Assert.Equal(7, record.PullRequestNumber);
        Assert.Equal("https://gitlab.com/acme/repo/-/merge_requests/7", record.Url);
        Assert.Contains("glab mr list", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.Contains("glab mr update 7", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverRewritesReusedGitlabRequestsWithSanitizedTitleAndBody()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(
            harness.Worktree,
            title: "T-0042: raise provider-alpha/artifact-42",
            body: "internal body leaks fleet/T-0042 and ses_synthetic1234",
            touches: ["src/feature.cs"]);
        Script(harness.Process, Ok(GitlabFind(51)), Ok());

        _ = harness.Board.Deliver(id);

        var call = harness.Process.ProviderCalls[1];
        Assert.Contains("glab mr update 51", call, StringComparison.Ordinal);
        Assert.Contains("--title", call, StringComparison.Ordinal);
        Assert.Contains("--description", call, StringComparison.Ordinal);
        Assert.Contains("## Summary", call, StringComparison.Ordinal);
        Assert.Contains("## Changes", call, StringComparison.Ordinal);
        Assert.Contains("src/feature.cs", call, StringComparison.Ordinal);
        Assert.DoesNotContain("T-0042", call, StringComparison.Ordinal);
        Assert.DoesNotContain("provider-alpha", call, StringComparison.Ordinal);
        Assert.DoesNotContain("artifact-42", call, StringComparison.Ordinal);
        Assert.DoesNotContain("internal body", call, StringComparison.Ordinal);
        Assert.DoesNotContain("ses_synthetic", call, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("merged")]
    public void DeliverRejectsATerminalGitlabMergeRequest(string state)
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree, branch: "fleet/custom");
        Script(harness.Process, Ok(GitlabFind(51, state: state)));

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Contains(state, error.Message, StringComparison.Ordinal);
        Assert.Single(harness.Process.ProviderCalls);
        Assert.Contains("glab mr list", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.Contains("--state all", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains("mr update", StringComparison.Ordinal)
                    || call.Contains("mr create", StringComparison.Ordinal));
    }

    [Fact]
    public void DeliverUsesTheFirstOpenGitlabMergeRequestWhenEarlierResultsAreTerminal()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree, branch: "fleet/custom");
        Script(
            harness.Process,
            Ok("""
                [{"iid":41,"web_url":"https://gitlab.com/acme/repo/-/merge_requests/41","sha":"old-head","state":"closed"},
                 {"iid":42,"web_url":"https://gitlab.com/acme/repo/-/merge_requests/42","sha":"reviewed-head","state":"opened"}]
                """),
            Ok());

        var record = harness.Board.Deliver(id);

        Assert.Equal(42, record.PullRequestNumber);
        Assert.Equal("https://gitlab.com/acme/repo/-/merge_requests/42", record.Url);
        Assert.Contains("glab mr update 42", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains("mr update 41", StringComparison.Ordinal));
    }

    [Fact]
    public void DeliverCreatesGitlabMergeRequestWhenNoneExists()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree);
        Script(
            harness.Process,
            Ok("[]"),
            Ok("https://gitlab.com/acme/repo/-/merge_requests/8"));

        var record = harness.Board.Deliver(id);

        Assert.Equal(8, record.PullRequestNumber);
        Assert.Equal("https://gitlab.com/acme/repo/-/merge_requests/8", record.Url);
        Assert.Contains("glab mr create", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
        Assert.Contains("--target-branch main", harness.Process.ProviderCalls[1], StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverPublishesSanitizedStructuredBodyToGitlab()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(
            harness.Worktree,
            title: "delivery coverage",
            body: "internal body leaks fleet/T-0042 and ses_synthetic1234");
        Script(
            harness.Process,
            Ok("[]"),
            Ok("https://gitlab.com/acme/repo/-/merge_requests/14"));

        _ = harness.Board.Deliver(id);

        var call = harness.Process.ProviderCalls[1];
        Assert.DoesNotContain("internal body", call, StringComparison.Ordinal);
        Assert.DoesNotContain("ses_synthetic", call, StringComparison.Ordinal);
        Assert.Contains("--description", call, StringComparison.Ordinal);
        Assert.Contains("## Summary", call, StringComparison.Ordinal);
        Assert.Contains("## Risk", call, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverRejectsTaskOutsideReview()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, status: TaskStatus.Ready);

        var invalid = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("invalid_state", invalid.Code);
        Assert.Contains(id, invalid.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverRejectsIncompleteReviewsAndVerification()
    {
        using var harness = new Harness();
        var unapproved = harness.NewTask(harness.Worktree, reviewCount: 1);
        var reviewError = Assert.Throws<FleetException>(() => harness.Board.Deliver(unapproved));
        Assert.Equal("review_incomplete", reviewError.Code);

        var unverified = harness.NewTask(harness.Worktree, verifyRequired: true);
        var verifyError = Assert.Throws<FleetException>(() => harness.Board.Deliver(unverified));
        Assert.Equal("verify_incomplete", verifyError.Code);

        harness.Verify(unverified);
        Script(
            harness.Process,
            Ok("""
                [{"number":9,"url":"https://github.com/acme/repo/pull/9","headRefOid":"reviewed-head","state":"OPEN"}]
                """),
            Ok());
        Assert.Equal(9, harness.Board.Deliver(unverified).PullRequestNumber);
    }

    [Fact]
    public void DeliverRequiresARepositoryRemote()
    {
        using var harness = new Harness(recordRemote: false);
        var id = harness.NewTask(harness.Worktree);

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("no_remote", error.Code);
    }

    [Fact]
    public void DeliverRequiresARemoteUrlFromGit()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        harness.Process.GitOutputHandler = (_, arguments) =>
            arguments[0] == "remote" ? null : Head;

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("no_remote", error.Code);
    }

    [Fact]
    public void DeliverRejectsUnsupportedRemotes()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        harness.Process.GitOutputHandler = (_, arguments) =>
            arguments[0] == "remote" ? "https://example.com/acme/repo.git" : Head;

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("unsupported_remote", error.Code);
        Assert.Contains("example.com", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverRequiresAnExistingWorktree()
    {
        using var harness = new Harness();
        var missing = harness.NewTask(worktree: null);
        var blank = harness.NewTask(worktree: "  ");
        var absent = harness.NewTask(worktree: Path.Combine(harness.Root, "absent"));

        Assert.Equal(
            "no_worktree",
            Assert.Throws<FleetException>(() => harness.Board.Deliver(missing)).Code);
        Assert.Equal(
            "no_worktree",
            Assert.Throws<FleetException>(() => harness.Board.Deliver(blank)).Code);
        Assert.Equal(
            "no_worktree",
            Assert.Throws<FleetException>(() => harness.Board.Deliver(absent)).Code);
    }

    [Fact]
    public void DeliverRejectsDirtyWorktrees()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        harness.Process.GitHandler = (_, arguments) => arguments[0] == "status"
            ? new GitResult(0, " M src/file.cs", string.Empty)
            : new GitResult(0, string.Empty, string.Empty);

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("dirty_worktree", error.Code);
    }

    [Fact]
    public void DeliverFailsWhenHeadCannotBeRead()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        harness.Process.GitOutputHandler = (_, arguments) =>
            arguments[0] == "remote" ? GithubRemote : null;

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("git_failed", error.Code);
    }

    [Fact]
    public void DeliverRejectsAWorktreeThatMovedAfterReview()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        harness.Process.GitOutputHandler = (_, arguments) =>
            arguments[0] == "remote" ? GithubRemote : "moved-head";

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("candidate_moved", error.Code);
        Assert.Contains("moved-head", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverFailsWhenThePushFails()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        harness.Process.GitHandler = (_, arguments) => arguments[0] == "push"
            ? new GitResult(1, string.Empty, "denied")
            : new GitResult(0, string.Empty, string.Empty);

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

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

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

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

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("provider_missing", error.Code);
        Assert.Contains("glab", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverFallsBackToAnExistingGithubPullRequestWhenCreateFails()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        Script(
            harness.Process,
            Ok("[]"),
            Fail("create exploded"),
            Ok("""
                [{"number":77,"url":"https://github.com/acme/repo/pull/77","headRefOid":"reviewed-head","state":"OPEN"}]
                """),
            Ok());

        var record = harness.Board.Deliver(id);

        Assert.Equal(77, record.PullRequestNumber);
    }

    [Fact]
    public void DeliverFailsWhenGithubCreateFailsWithoutAnExistingRequest()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("[]"), Fail("create exploded"), Ok("[]"));

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("delivery_create_failed", error.Code);
        Assert.Contains("create exploded", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverFallsBackToAnExistingGithubPullRequestWhenCreateReturnsNoUrl()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        Script(
            harness.Process,
            Ok("[]"),
            Ok("no url in output"),
            Ok("""
                [{"number":78,"url":"https://github.com/acme/repo/pull/78","headRefOid":"reviewed-head","state":"OPEN"}]
                """),
            Ok());

        Assert.Equal(78, harness.Board.Deliver(id).PullRequestNumber);
    }

    [Fact]
    public void DeliverFallsBackWhenCreateReturnsAUrlWithoutAUsablePullRequestNumber()
    {
        using var harness = new Harness();
        var unnumbered = harness.NewTask(harness.Worktree, title: "unnumbered");
        Script(
            harness.Process,
            Ok("[]"),
            Ok("https://github.com/acme/repo/compare/main"),
            Ok("""
                [{"number":79,"url":"https://github.com/acme/repo/pull/79","headRefOid":"reviewed-head","state":"OPEN"}]
                """),
            Ok());
        Assert.Equal(79, harness.Board.Deliver(unnumbered).PullRequestNumber);

        var overflowing = harness.NewTask(harness.Worktree, title: "overflowing");
        Script(
            harness.Process,
            Ok("[]"),
            Ok("https://github.com/acme/repo/pull/99999999999999"),
            Ok("""
                [{"number":80,"url":"https://github.com/acme/repo/pull/80","headRefOid":"reviewed-head","state":"OPEN"}]
                """),
            Ok());
        Assert.Equal(80, harness.Board.Deliver(overflowing).PullRequestNumber);
    }

    [Fact]
    public void DeliverFailsWhenGithubCreateReturnsNoUrlOrExistingRequest()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("[]"), Ok("no url in output"), Ok("[]"));

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("delivery_create_failed", error.Code);
        Assert.Contains("did not return a pull request URL", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverFallsBackToAnExistingGitlabMergeRequestWhenCreateFails()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree);
        Script(
            harness.Process,
            Ok("[]"),
            Fail("create exploded"),
            Ok("""
                [{"iid":17,"web_url":"https://gitlab.com/acme/repo/-/merge_requests/17","sha":"reviewed-head","state":"opened"}]
                """),
            Ok());

        Assert.Equal(17, harness.Board.Deliver(id).PullRequestNumber);
    }

    [Fact]
    public void DeliverFailsWhenGitlabCreateFailsWithoutAnExistingRequest()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("[]"), Fail("create exploded"), Ok("[]"));

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("delivery_create_failed", error.Code);
        Assert.Contains("create exploded", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverFallsBackToAnExistingGitlabMergeRequestWhenCreateReturnsNoUrl()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree);
        Script(
            harness.Process,
            Ok("[]"),
            Ok("no url in output"),
            Ok("""
                [{"iid":18,"web_url":"https://gitlab.com/acme/repo/-/merge_requests/18","sha":"reviewed-head","state":"opened"}]
                """),
            Ok());

        Assert.Equal(18, harness.Board.Deliver(id).PullRequestNumber);
    }

    [Fact]
    public void DeliverFailsWhenGitlabCreateReturnsNoUrlOrExistingRequest()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("[]"), Ok("no url in output"), Ok("[]"));

        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(id));

        Assert.Equal("delivery_create_failed", error.Code);
        Assert.Contains("did not return a merge request URL", error.Message, StringComparison.Ordinal);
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

        Assert.Equal("trunk", harness.Board.Deliver(id).BaseBranch);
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

        Assert.Equal("main", harness.Board.Deliver(id).BaseBranch);
    }

    [Fact]
    public void DeliverHandlesGithubListFailuresAndEmptyBodies()
    {
        using var harness = new Harness();
        var failed = harness.NewTask(harness.Worktree);
        Script(harness.Process, Fail("list failed"), Ok("https://github.com/acme/repo/pull/21"));
        Assert.Equal(21, harness.Board.Deliver(failed).PullRequestNumber);

        var notArray = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("{}"), Ok("https://github.com/acme/repo/pull/22"));
        Assert.Equal(22, harness.Board.Deliver(notArray).PullRequestNumber);

        var malformed = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("not json"), Ok("https://github.com/acme/repo/pull/23"));
        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(malformed));
        Assert.Equal("provider_failed", error.Code);
        Assert.Contains("gh pr list", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverHandlesGitlabListFailuresAndEmptyBodies()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var failed = harness.NewTask(harness.Worktree);
        Script(harness.Process, Fail("list failed"), Ok("https://gitlab.com/acme/repo/-/merge_requests/31"));
        Assert.Equal(31, harness.Board.Deliver(failed).PullRequestNumber);

        var notArray = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("{}"), Ok("https://gitlab.com/acme/repo/-/merge_requests/32"));
        Assert.Equal(32, harness.Board.Deliver(notArray).PullRequestNumber);

        var malformed = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("not json"), Ok("https://gitlab.com/acme/repo/-/merge_requests/33"));
        var error = Assert.Throws<FleetException>(() => harness.Board.Deliver(malformed));
        Assert.Equal("provider_failed", error.Code);
        Assert.Contains("glab mr list", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverFailsClosedWhenAReusedRequestHasNoNumber()
    {
        using var harness = new Harness();
        var missingNumber = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("""[{"state":"OPEN"}]"""));
        var absent = Assert.Throws<FleetException>(() => harness.Board.Deliver(missingNumber));
        Assert.Equal("delivery_unsafe", absent.Code);
        Assert.Contains("without a number", absent.Message, StringComparison.Ordinal);

        var scalarItem = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("[\"scalar\"]"));
        Assert.Equal(
            "delivery_unsafe",
            Assert.Throws<FleetException>(() => harness.Board.Deliver(scalarItem)).Code);

        var nonStringFields = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("""[{"number":99999999999999,"url":7,"headRefOid":false,"state":"OPEN"}]"""));
        Assert.Equal(
            "delivery_unsafe",
            Assert.Throws<FleetException>(() => harness.Board.Deliver(nonStringFields)).Code);
    }

    // ------------------------------------------------------------- refresh

    [Fact]
    public void RefreshDeliveryGithubCollectsChecksAndReviews()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, checks: "pending", review: "pending"));
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[]
                {
                    Check("SUCCESS"),
                    Check("NEUTRAL"),
                    Check("SKIPPED"),
                    Check("PENDING"),
                    Check(null, "QUEUED"),
                    Check(null, "IN_PROGRESS"),
                    Check(null, "WAITING"),
                    Check(null, "EXPECTED"),
                    Check(null, "SUCCESS"),
                    Check("FAILURE"),
                    Check(),
                },
                reviews: new object[]
                {
                    Review("alice", "APPROVED"),
                    Review("bob", "CHANGES_REQUESTED"),
                    Review(null, "APPROVED"),
                    Review("carol", null),
                    Review("alice", "APPROVED"),
                },
                reviewDecision: "APPROVED")));

        var record = harness.Board.RefreshDelivery(id);

        Assert.Equal("failure", record.ChecksState);
        Assert.Equal(11, record.ChecksTotal);
        Assert.Equal(4, record.ChecksPassing);
        Assert.Equal(1, record.ChecksFailing);
        Assert.Equal(6, record.ChecksPending);
        Assert.Equal("changes_requested", record.ReviewState);
        Assert.Equal(1, record.Approvals);
        Assert.Equal(1, record.ChangesRequested);
        Assert.Equal("MERGEABLE", record.Mergeable);
        Assert.Equal("CLEAN", record.MergeState);
        Assert.False(record.Merged);
        Assert.Null(record.LastError);
        Assert.Equal("failure", new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(id)!.ChecksState);
    }

    [Fact]
    public void RefreshDeliveryGithubMapsPendingOnlyChecks()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, checks: "pending", review: "pending"));
        Script(
            harness.Process,
            Ok(GithubView(statusCheckRollup: new object[] { Check(null, "QUEUED") })));

        var record = harness.Board.RefreshDelivery(id);

        Assert.Equal("pending", record.ChecksState);
        Assert.Equal(1, record.ChecksTotal);
        Assert.Equal(0, record.ChecksPassing);
        Assert.Equal(0, record.ChecksFailing);
        Assert.Equal(1, record.ChecksPending);
    }

    [Theory]
    [InlineData("APPROVED", false, "approved")]
    [InlineData("CHANGES_REQUESTED", false, "changes_requested")]
    [InlineData("REVIEW_REQUIRED", false, "pending")]
    [InlineData(null, true, "approved")]
    [InlineData(null, false, "pending")]
    public void RefreshDeliveryGithubMapsReviewDecisions(
        string? decision,
        bool hasApproval,
        string expected)
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, review: "pending"));
        Script(
            harness.Process,
            Ok(GithubView(
                reviewDecision: decision,
                reviews: hasApproval
                    ? new object[] { Review("alice", "APPROVED") }
                    : null)));

        Assert.Equal(expected, harness.Board.RefreshDelivery(id).ReviewState);
    }

    [Fact]
    public void RefreshDeliveryGithubHandlesMissingOrMalformedRollupAndReviews()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, review: "pending"));
        Script(
            harness.Process,
            Ok(GithubView(
                includeRollup: false,
                statusCheckRollup: new { not = "an array" },
                reviews: new { not = "an array" })));

        var record = harness.Board.RefreshDelivery(id);

        Assert.Equal("none", record.ChecksState);
        Assert.Equal(0, record.ChecksTotal);
        Assert.Equal("pending", record.ReviewState);
        Assert.Equal(0, record.Approvals);
        Assert.Equal(0, record.ChangesRequested);
    }

    [Fact]
    public void RefreshDeliveryGithubPreservesAFleetReviewAtTheSameHead()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        var previous = Delivery(id, review: "fleet_approved") with
        {
            Approvals = 2,
            ChangesRequested = 0,
            Reviewer = "primary",
            ReviewSummary = "looks good",
            ReviewedAt = "2026-01-01T00:00:00Z",
            ReviewHeadSha = Head,
        };
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(previous);
        Script(harness.Process, Ok(GithubView(reviewDecision: null, reviews: null)));

        var record = harness.Board.RefreshDelivery(id);

        Assert.Equal("fleet_approved", record.ReviewState);
        Assert.Equal(2, record.Approvals);
        Assert.Equal("primary", record.Reviewer);
        Assert.Equal("looks good", record.ReviewSummary);
        Assert.Equal("2026-01-01T00:00:00Z", record.ReviewedAt);
        Assert.Equal(Head, record.ReviewHeadSha);
    }

    [Fact]
    public void RefreshDeliveryGithubPreservesABlockedFleetReviewAtTheSameHead()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, review: "fleet_blocked") with
        {
            ChangesRequested = 1,
            Reviewer = "secondary",
            ReviewHeadSha = Head,
        });
        Script(harness.Process, Ok(GithubView(reviewDecision: null, reviews: null)));

        var record = harness.Board.RefreshDelivery(id);

        Assert.Equal("fleet_blocked", record.ReviewState);
        Assert.Equal(1, record.ChangesRequested);
        Assert.Equal("secondary", record.Reviewer);
    }

    [Fact]
    public void RefreshDeliveryGithubDropsTheFleetReviewWhenTheRemoteDecisionOrHeadChanges()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, review: "fleet_approved") with
        {
            ReviewHeadSha = Head,
        });
        Script(harness.Process, Ok(GithubView(reviewDecision: "APPROVED")));
        Assert.Equal("approved", harness.Board.RefreshDelivery(id).ReviewState);

        var moved = harness.NewTask(harness.Worktree, title: "moved");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(moved, review: "fleet_approved") with
        {
            ReviewHeadSha = Head,
        });
        Script(harness.Process, Ok(GithubView(headRefOid: "different-head")));
        Assert.Equal("pending", harness.Board.RefreshDelivery(moved).ReviewState);
    }

    [Fact]
    public void RefreshDeliveryGithubDetectsMergedRequests()
    {
        using var harness = new Harness();
        var byState = harness.NewTask(harness.Worktree, title: "state");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(byState));
        Script(harness.Process, Ok(GithubView(state: "MERGED", mergedAt: null)));
        var mergedByState = harness.Board.RefreshDelivery(byState);
        Assert.True(mergedByState.Merged);
        Assert.NotNull(mergedByState.MergedAt);
        Assert.Null(mergedByState.MergeSha);

        var byTimestamp = harness.NewTask(harness.Worktree, title: "timestamp");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(byTimestamp));
        Script(
            harness.Process,
            Ok(GithubView(
                state: "OPEN",
                mergedAt: "2026-02-03T04:05:06Z",
                mergeCommit: null)));
        var mergedByTime = harness.Board.RefreshDelivery(byTimestamp);
        Assert.True(mergedByTime.Merged);
        Assert.Equal("2026-02-03T04:05:06Z", mergedByTime.MergedAt);

        var byCommit = harness.NewTask(harness.Worktree, title: "commit");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(byCommit));
        Script(
            harness.Process,
            Ok(GithubView(
                state: "OPEN",
                mergeCommit: new Dictionary<string, object?> { ["oid"] = "merge-sha" })));
        var mergedBySha = harness.Board.RefreshDelivery(byCommit);
        Assert.True(mergedBySha.Merged);
        Assert.Equal("merge-sha", mergedBySha.MergeSha);

        var notMerged = harness.NewTask(harness.Worktree, title: "open");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(notMerged));
        Script(harness.Process, Ok(GithubView(state: "OPEN", mergeCommit: 42)));
        var open = harness.Board.RefreshDelivery(notMerged);
        Assert.False(open.Merged);
        Assert.Null(open.MergedAt);
        Assert.Null(open.MergeSha);
    }

    [Fact]
    public void RefreshDeliveryGithubKeepsPreviousUrlAndHeadWhenTheRemoteOmitsThem()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(
            id,
            url: "https://github.com/acme/repo/pull/7"));
        Script(harness.Process, Ok(GithubView(url: null, headRefOid: null)));

        var record = harness.Board.RefreshDelivery(id);

        Assert.Equal("https://github.com/acme/repo/pull/7", record.Url);
        Assert.Equal(Head, record.HeadSha);
    }

    [Fact]
    public void RefreshDeliveryGithubRecordsProviderFailures()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id));
        Script(harness.Process, Fail("github is offline"));

        var record = harness.Board.RefreshDelivery(id);

        Assert.Null(record.LastError);
        Assert.Equal("success", record.ChecksState);
        Assert.NotNull(record.UpdatedAt);
    }

    [Fact]
    public void RefreshDeliveryGithubRejectsInvalidJson()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id));
        Script(harness.Process, Ok("not json"));

        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(id));

        Assert.Equal("provider_failed", error.Code);
        Assert.Contains("gh pr view", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RefreshDeliveryGitlabCollectsPipelineAndReview()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, provider: "gitlab"));
        Script(
            harness.Process,
            Ok(GitlabView(
                headPipeline: Pipeline("success"),
                approvedBy: new object[] { new Dictionary<string, object?> { ["username"] = "alice" } })));

        var record = harness.Board.RefreshDelivery(id);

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

    [Theory]
    [InlineData("success", "success", 1, 1, 0, 0)]
    [InlineData("failed", "failure", 1, 0, 1, 0)]
    [InlineData("running", "pending", 1, 0, 0, 1)]
    [InlineData("pending", "pending", 1, 0, 0, 1)]
    [InlineData("created", "pending", 1, 0, 0, 1)]
    [InlineData("skipped", "none", 0, 0, 0, 0)]
    [InlineData(null, "none", 0, 0, 0, 0)]
    public void RefreshDeliveryGitlabMapsPipelineStates(
        string? status,
        string expectedState,
        int total,
        int passing,
        int failing,
        int pending)
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, provider: "gitlab"));
        Script(
            harness.Process,
            Ok(GitlabView(
                headPipeline: status is null ? null : Pipeline(status),
                approvedBy: null)));

        var record = harness.Board.RefreshDelivery(id);

        Assert.Equal(expectedState, record.ChecksState);
        Assert.Equal(total, record.ChecksTotal);
        Assert.Equal(passing, record.ChecksPassing);
        Assert.Equal(failing, record.ChecksFailing);
        Assert.Equal(pending, record.ChecksPending);
        Assert.Equal("pending", record.ReviewState);
    }

    [Fact]
    public void RefreshDeliveryGitlabHandlesMissingOrMalformedPipelineAndApprovals()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var missing = harness.NewTask(harness.Worktree, title: "missing");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(missing, provider: "gitlab"));
        Script(harness.Process, Ok(GitlabView(includePipeline: false, approvedBy: new { not = "array" })));
        var missingRecord = harness.Board.RefreshDelivery(missing);
        Assert.Equal("none", missingRecord.ChecksState);
        Assert.Equal(0, missingRecord.Approvals);

        var malformed = harness.NewTask(harness.Worktree, title: "malformed");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(malformed, provider: "gitlab"));
        Script(harness.Process, Ok(GitlabView(headPipeline: 12, approvedBy: null)));
        Assert.Equal("none", harness.Board.RefreshDelivery(malformed).ChecksState);
    }

    [Fact]
    public void RefreshDeliveryGitlabMapsMergeAndConflictState()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var byState = harness.NewTask(harness.Worktree, title: "state");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(byState, provider: "gitlab"));
        Script(harness.Process, Ok(GitlabView(state: "merged", mergedAt: "2026-03-04T05:06:07Z")));
        var merged = harness.Board.RefreshDelivery(byState);
        Assert.True(merged.Merged);
        Assert.Equal("2026-03-04T05:06:07Z", merged.MergedAt);

        var bySquash = harness.NewTask(harness.Worktree, title: "squash");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(bySquash, provider: "gitlab"));
        Script(harness.Process, Ok(GitlabView(squashCommit: "squash-sha")));
        var squash = harness.Board.RefreshDelivery(bySquash);
        Assert.True(squash.Merged);
        Assert.Equal("squash-sha", squash.MergeSha);

        var byMerge = harness.NewTask(harness.Worktree, title: "merge");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(byMerge, provider: "gitlab"));
        Script(harness.Process, Ok(GitlabView(mergeCommit: "merge-sha")));
        Assert.Equal("merge-sha", harness.Board.RefreshDelivery(byMerge).MergeSha);

        var conflicting = harness.NewTask(harness.Worktree, title: "conflict");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(conflicting, provider: "gitlab"));
        Script(harness.Process, Ok(GitlabView(hasConflicts: true)));
        Assert.Equal("CONFLICTING", harness.Board.RefreshDelivery(conflicting).Mergeable);

        var unknown = harness.NewTask(harness.Worktree, title: "unknown");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(unknown, provider: "gitlab"));
        Script(harness.Process, Ok(GitlabView(detailed: "checking")));
        Assert.Equal("UNKNOWN", harness.Board.RefreshDelivery(unknown).Mergeable);

        var fallback = harness.NewTask(harness.Worktree, title: "fallback");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(
            fallback,
            provider: "gitlab",
            url: "https://gitlab.com/acme/repo/-/merge_requests/7"));
        Script(harness.Process, Ok(GitlabView(sha: null, webUrl: null)));
        var kept = harness.Board.RefreshDelivery(fallback);
        Assert.Equal(Head, kept.HeadSha);
        Assert.Equal("https://gitlab.com/acme/repo/-/merge_requests/7", kept.Url);

        var noConflictField = harness.NewTask(harness.Worktree, title: "no-conflict-field");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(noConflictField, provider: "gitlab"));
        Script(harness.Process, Ok(GitlabView(includeConflicts: false)));
        Assert.Equal("MERGEABLE", harness.Board.RefreshDelivery(noConflictField).Mergeable);

        var noDetail = harness.NewTask(harness.Worktree, title: "no-detail");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(noDetail, provider: "gitlab"));
        Script(harness.Process, Ok(GitlabView(detailed: null)));
        var undetailed = harness.Board.RefreshDelivery(noDetail);
        Assert.Equal("UNKNOWN", undetailed.Mergeable);
        Assert.Null(undetailed.MergeState);
    }

    [Fact]
    public void RefreshDeliveryGitlabRecordsProviderFailuresAndInvalidJson()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var failed = harness.NewTask(harness.Worktree, title: "failed");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(failed, provider: "gitlab"));
        Script(harness.Process, Fail("gitlab is offline"));
        var failedRecord = harness.Board.RefreshDelivery(failed);
        Assert.Null(failedRecord.LastError);
        Assert.Equal("success", failedRecord.ChecksState);

        var malformed = harness.NewTask(harness.Worktree, title: "malformed");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(malformed, provider: "gitlab"));
        Script(harness.Process, Ok("not json"));
        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(malformed));
        Assert.Equal("provider_failed", error.Code);
        Assert.Contains("glab mr view", error.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------ discover

    [Fact]
    public void RefreshDeliveryDiscoversGithubAndGitlabRequests()
    {
        using var github = new Harness();
        var githubTask = github.NewTask(github.Worktree, branch: null, headSha: Head);
        Script(
            github.Process,
            Ok(GithubFind(15, head: null)),
            Ok(GithubView(reviewDecision: "APPROVED")));
        var githubRecord = github.Board.RefreshDelivery(githubTask);
        Assert.Equal(githubTask, githubRecord.TaskId);
        Assert.Equal("fleet/" + githubTask, githubRecord.Branch);
        Assert.Equal("github", githubRecord.Provider);
        Assert.Equal("main", githubRecord.BaseBranch);
        Assert.Equal(Head, githubRecord.HeadSha);
        Assert.NotNull(githubRecord.PushedAt);
        Assert.Equal(15, new FleetDeliveries(github.Root, TestClocks.Real(), TestFiles.FileSystem).Get(githubTask)!.PullRequestNumber);

        using var gitlab = new Harness(remoteUrl: GitlabRemote);
        var gitlabTask = gitlab.NewTask(gitlab.Worktree, branch: "fleet/custom", headSha: "gitlab-head");
        Script(gitlab.Process, Ok(GitlabFind(16)), Ok(GitlabView(sha: "gitlab-head")));
        var gitlabRecord = gitlab.Board.RefreshDelivery(gitlabTask);
        Assert.Equal("fleet/custom", gitlabRecord.Branch);
        Assert.Equal("gitlab", gitlabRecord.Provider);
        Assert.Equal("gitlab-head", gitlabRecord.HeadSha);
        Assert.Equal(16, gitlabRecord.PullRequestNumber);
    }

    [Fact]
    public void RefreshDeliveryDiscoversTheConfiguredBaseBranch()
    {
        using var harness = new Harness();
        harness.Config.BaseBranch = "dev";
        harness.RemoveBaseBranchMeta();
        var task = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok(GithubFind(17)), Ok(GithubView()));

        var record = harness.Board.RefreshDelivery(task);

        Assert.Equal("dev", record.BaseBranch);
        Assert.Equal("dev", new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(task)!.BaseBranch);
    }

    [Fact]
    public void RefreshDeliveryResolvesAMissingBaseBranchToTheConfiguredBranch()
    {
        using var harness = new Harness();
        harness.Config.BaseBranch = "dev";
        harness.RemoveBaseBranchMeta();
        var task = harness.NewTask(harness.Worktree);
        var path = FleetRoot.DeliveriesPath(harness.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $$"""
            {
              "schema": 1,
              "tasks": [
                {
                  "task_id": "{{task}}",
                  "branch": "fleet/{{task}}",
                  "provider": "github",
                  "pull_request_number": 7,
                  "url": "https://github.com/acme/repo/pull/7",
                  "head_sha": "reviewed-head",
                  "checks_state": "success",
                  "review_state": "approved",
                  "mergeable": "MERGEABLE"
                }
              ]
            }
            """);
        Script(harness.Process, Ok(GithubView()));

        var record = harness.Board.RefreshDelivery(task);

        Assert.Equal("dev", record.BaseBranch);
        Assert.Equal("dev", new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(task)!.BaseBranch);
        Assert.Equal(7, record.PullRequestNumber);
        Assert.Equal(Head, record.HeadSha);
    }

    [Fact]
    public void RefreshDeliveryDiscoverRequiresARemoteAndAnOpenRequest()
    {
        using var noRemote = new Harness(recordRemote: false);
        var noRemoteTask = noRemote.NewTask(noRemote.Worktree);
        Assert.Equal(
            "no_remote",
            Assert.Throws<FleetException>(() => noRemote.Board.RefreshDelivery(noRemoteTask)).Code);

        using var harness = new Harness();
        var task = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("[]"));
        var missing = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(task));
        Assert.Equal("delivery_missing", missing.Code);
        Assert.Contains("fleet/T-0001", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RefreshDeliveryRequiresADiscoveredPullRequestNumber()
    {
        using var harness = new Harness();
        var task = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok("""
            [{"url":"https://github.com/acme/repo/pull/1","headRefOid":"reviewed-head","state":"OPEN"}]
            """));

        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(task));

        Assert.Equal("delivery_incomplete", error.Code);
        Assert.Contains(task, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RefreshDeliveryRequiresAStoredPullRequestNumber()
    {
        using var harness = new Harness();
        var task = harness.NewTask(harness.Worktree);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(task) with { PullRequestNumber = null });

        var error = Assert.Throws<FleetException>(() => harness.Board.RefreshDelivery(task));

        Assert.Equal("delivery_incomplete", error.Code);
    }

    // ----------------------------------------------------- delivery review

    [Fact]
    public void RecordDeliveryReviewValidatesReviewerAndTaskState()
    {
        using var harness = new Harness();
        var reviewTask = harness.NewTask(harness.Worktree);
        var reviewer = Assert.Throws<FleetException>(
            () => harness.Board.RecordDeliveryReview(reviewTask, ReviewVerdict.Approve, " "));
        Assert.Equal("invalid_params", reviewer.Code);

        var readyTask = harness.NewTask(harness.Worktree, status: TaskStatus.Ready, title: "ready");
        var state = Assert.Throws<FleetException>(
            () => harness.Board.RecordDeliveryReview(readyTask, ReviewVerdict.Approve, "primary"));
        Assert.Equal("invalid_state", state.Code);
    }

    [Fact]
    public void RecordDeliveryReviewDiscoversAMissingDelivery()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        Script(harness.Process, Ok(GithubFind(19)), Ok(GithubView()));

        var record = harness.Board.RecordDeliveryReview(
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
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, merged: true));

        var record = harness.Board.RecordDeliveryReview(id, ReviewVerdict.Block, "secondary");

        Assert.True(record.Merged);
        Assert.Equal("approved", record.ReviewState);
        Assert.Empty(harness.Process.ProviderCalls);
    }

    [Fact]
    public void RecordDeliveryReviewRequiresAHeadAndAStableWorktree()
    {
        using var harness = new Harness();
        var missingHead = harness.NewTask(harness.Worktree, headSha: null, title: "no head");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(missingHead, head: null));
        var missing = Assert.Throws<FleetException>(
            () => harness.Board.RecordDeliveryReview(missingHead, ReviewVerdict.Approve, "primary"));
        Assert.Equal("delivery_incomplete", missing.Code);

        var moved = harness.NewTask(harness.Worktree, headSha: "new-head", title: "moved");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(moved, head: "old-head"));
        var candidate = Assert.Throws<FleetException>(
            () => harness.Board.RecordDeliveryReview(moved, ReviewVerdict.Approve, "primary"));
        Assert.Equal("candidate_moved", candidate.Code);
    }

    [Fact]
    public void RecordDeliveryReviewFallsBackToTheTaskHead()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, head: null));

        var record = harness.Board.RecordDeliveryReview(id, ReviewVerdict.Approve, "primary");

        Assert.Equal(Head, record.ReviewHeadSha);
        Assert.Equal("fleet_approved", record.ReviewState);
    }

    [Fact]
    public void RecordDeliveryReviewCountsApprovalsAndBlocks()
    {
        using var harness = new Harness();
        var approved = harness.NewTask(harness.Worktree, title: "approved");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(approved) with { Approvals = 2 });
        var kept = harness.Board.RecordDeliveryReview(approved, ReviewVerdict.Approve, "primary");
        Assert.Equal(2, kept.Approvals);
        Assert.Equal(0, kept.ChangesRequested);

        var blocked = harness.NewTask(harness.Worktree, title: "blocked");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(blocked));
        var record = harness.Board.RecordDeliveryReview(
            blocked,
            ReviewVerdict.Block,
            "secondary",
            "still wrong");
        Assert.Equal("fleet_blocked", record.ReviewState);
        Assert.Equal(1, record.ChangesRequested);
        Assert.Equal("still wrong", record.ReviewSummary);
    }

    [Fact]
    public void RecordDeliveryReviewWritesThroughTheInjectedDeliveryWritePort()
    {
        // Arrange
        var read = new RecordingDeliveryReadPort();
        var write = new RecordingDeliveryWritePort();
        using var harness = new Harness(deliveryRead: read, deliveryWrite: write);
        var id = harness.NewTask(harness.Worktree);
        read.Delivery = Delivery(id);

        // Act
        var record = harness.Board.RecordDeliveryReview(id, ReviewVerdict.Approve, "primary");

        // Assert
        Assert.NotNull(write.Saved);
        Assert.Equal(id, write.Saved!.TaskId);
        Assert.Equal("fleet_approved", write.Saved.ReviewState);
        Assert.Equal("primary", write.Saved.Reviewer);
        Assert.Equal(Head, write.Saved.ReviewHeadSha);
        Assert.Equal("fleet_approved", record.ReviewState);
    }

    // -------------------------------------------------------------- merge

    [Fact]
    public void MergeDeliveryFinishesAnAlreadyMergedRequest()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, merged: true));
        Script(harness.Process, Ok(GithubView(state: "MERGED")));

        var task = harness.Board.MergeDelivery(id);

        Assert.Equal(TaskStatus.Done, task.Status);
        Assert.True(task.Delivery!.Merged);
        Assert.Single(harness.Process.ProviderCalls);
    }

    [Fact]
    public void MergeDeliveryRequiresGreenChecksAndAnApprovedReview()
    {
        using var harness = new Harness();
        var failing = harness.NewTask(harness.Worktree, headSha: null, title: "failing");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(failing, checks: "pending"));
        Script(
            harness.Process,
            Ok(GithubView(statusCheckRollup: new object[] { Check("FAILURE") })));
        var checks = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(failing));
        Assert.Equal("delivery_checks", checks.Code);
        Assert.Contains("0/1 passing", checks.Message, StringComparison.Ordinal);

        var pending = harness.NewTask(harness.Worktree, headSha: null, title: "pending");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(pending, review: "pending"));
        Script(
            harness.Process,
            Ok(GithubView(statusCheckRollup: new object[] { Check("SUCCESS") })));
        var review = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(pending));
        Assert.Equal("delivery_review", review.Code);
    }

    [Fact]
    public void MergeDeliveryRejectsARequestThatIsNotMergeable()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, mergeable: "UNKNOWN"));
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED",
                mergeable: "UNKNOWN")));

        var error = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(id));

        Assert.Equal("delivery_not_mergeable", error.Code);
        Assert.Contains("UNKNOWN", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MergeDeliveryReportsTheProviderMergeStateWhenMergeableIsMissing()
    {
        using var harness = new Harness();
        var blocked = harness.NewTask(harness.Worktree, headSha: null, title: "blocked");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(blocked, mergeable: null));
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED",
                mergeable: null,
                mergeState: "BLOCKED")));
        var blockedError = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(blocked));
        Assert.Equal("delivery_not_mergeable", blockedError.Code);
        Assert.Contains("BLOCKED", blockedError.Message, StringComparison.Ordinal);

        var unknown = harness.NewTask(harness.Worktree, headSha: null, title: "unknown");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(unknown, mergeable: null));
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED",
                mergeable: null,
                mergeState: null)));
        var unknownError = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(unknown));
        Assert.Equal("delivery_not_mergeable", unknownError.Code);
        Assert.Contains("unknown", unknownError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MergeDeliveryMergesAndFinishesGithubRequests()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, review: "fleet_approved"));
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        var task = harness.Board.MergeDelivery(id);

        Assert.Equal(TaskStatus.Done, task.Status);
        Assert.Contains(
            "gh pr merge 7 --squash --delete-branch",
            harness.Process.ProviderCalls[2],
            StringComparison.Ordinal);
        Assert.Contains("--subject", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
        Assert.Equal(4, harness.Process.ProviderCalls.Count);
    }

    [Fact]
    public void MergeDeliverySanitizesTheSquashSubject()
    {
        using var harness = new Harness();
        harness.Config.ReviewModels.Primary = "provider-alpha/artifact-42";
        var id = harness.NewTask(
            harness.Worktree,
            headSha: null,
            title: "provider-alpha/artifact-42 delivery coverage");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, review: "fleet_approved"));
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        _ = harness.Board.MergeDelivery(id);

        var edit = harness.Process.ProviderCalls[1];
        Assert.Contains("gh pr edit 7", edit, StringComparison.Ordinal);
        Assert.Contains("--body", edit, StringComparison.Ordinal);
        Assert.DoesNotContain("provider-alpha", edit, StringComparison.Ordinal);
        Assert.DoesNotContain("artifact-42", edit, StringComparison.Ordinal);

        var merge = harness.Process.ProviderCalls[2];
        Assert.DoesNotContain("provider-alpha", merge, StringComparison.Ordinal);
        Assert.DoesNotContain("artifact-42", merge, StringComparison.Ordinal);
        Assert.Contains("--subject", merge, StringComparison.Ordinal);
    }

    [Fact]
    public void MergeDeliveryAcceptsLowercaseMergeableAndApprovedReview()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, mergeable: "mergeable"));
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED",
                mergeable: "mergeable")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "MERGED")));

        Assert.Equal(TaskStatus.Done, harness.Board.MergeDelivery(id).Status);
    }

    [Fact]
    public void MergeDeliveryMergesAndFinishesGitlabRequests()
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, provider: "gitlab"));
        Script(
            harness.Process,
            Ok(GitlabView(
                headPipeline: Pipeline("success"),
                approvedBy: new object[] { new Dictionary<string, object?> { ["username"] = "alice" } })),
            Ok(),
            Ok(),
            Ok(GitlabView(state: "merged")));

        var task = harness.Board.MergeDelivery(id);

        Assert.Equal(TaskStatus.Done, task.Status);
        Assert.Contains(
            "glab mr merge 7 --yes --squash",
            harness.Process.ProviderCalls[2],
            StringComparison.Ordinal);
        Assert.Contains("--remove-source-branch", harness.Process.ProviderCalls[2], StringComparison.Ordinal);
    }

    [Fact]
    public void MergeDeliveryRecordsMergeCommandFailures()
    {
        using var harness = new Harness();
        var github = harness.NewTask(harness.Worktree, headSha: null, title: "github");
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(github));
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(),
            Fail("merge exploded"));
        var githubError = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(github));
        Assert.Equal("delivery_merge_failed", githubError.Code);
        Assert.Contains(
            "merge exploded",
            new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(github)!.LastError,
            StringComparison.Ordinal);

        using var gitlabHarness = new Harness(remoteUrl: GitlabRemote);
        var gitlab = gitlabHarness.NewTask(gitlabHarness.Worktree, headSha: null);
        _ = new FleetDeliveries(gitlabHarness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(gitlab, provider: "gitlab"));
        Script(
            gitlabHarness.Process,
            Ok(GitlabView(
                headPipeline: Pipeline("success"),
                approvedBy: new object[] { new Dictionary<string, object?> { ["username"] = "alice" } })),
            Ok(),
            Fail("merge exploded"));
        var gitlabError = Assert.Throws<FleetException>(() => gitlabHarness.Board.MergeDelivery(gitlab));
        Assert.Equal("delivery_merge_failed", gitlabError.Code);
        Assert.Contains(
            "merge exploded",
            new FleetDeliveries(gitlabHarness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(gitlab)!.LastError,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("closed")]
    [InlineData(null)]
    public void MergeDeliveryRejectsARequestThatIsNotOpenBeforeAnyWrite(string? state)
    {
        using var harness = new Harness(remoteUrl: GitlabRemote);
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, provider: "gitlab"));
        var view = state is null
            ? """
              {"detailed_merge_status":"mergeable","sha":"reviewed-head",
               "web_url":"https://gitlab.com/acme/repo/-/merge_requests/7",
               "approved_by":[],"has_conflicts":false}
              """
            : GitlabView(
                state: state,
                headPipeline: Pipeline("success"),
                approvedBy: new object[] { new Dictionary<string, object?> { ["username"] = "alice" } });
        Script(harness.Process, Ok(view));

        var error = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(id));

        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Contains(state ?? "unknown", error.Message, StringComparison.Ordinal);
        Assert.Single(harness.Process.ProviderCalls);
        Assert.Contains("glab mr view", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains("mr update", StringComparison.Ordinal)
                    || call.Contains("mr merge", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(GithubRemote)]
    [InlineData(GitlabRemote)]
    public void MergeDeliveryFailsClosedWhenTheRefreshCommandFails(string remote)
    {
        using var harness = new Harness(remoteUrl: remote);
        var id = harness.NewTask(harness.Worktree, headSha: null);
        var provider = remote == GitlabRemote ? "gitlab" : "github";
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id, provider: provider));
        Script(harness.Process, Fail("provider is offline"));

        var error = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(id));

        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Contains("provider is offline", error.Message, StringComparison.Ordinal);
        Assert.Single(harness.Process.ProviderCalls);
        Assert.Contains("view", harness.Process.ProviderCalls[0], StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.Process.ProviderCalls,
            call => call.Contains(" edit ", StringComparison.Ordinal)
                    || call.Contains(" update ", StringComparison.Ordinal)
                    || call.Contains(" merge ", StringComparison.Ordinal));
        Assert.Null(new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Get(id)!.LastError);
    }

    [Fact]
    public void MergeDeliveryRequiresTheRemoteToReportMergedAfterTheCommand()
    {
        using var harness = new Harness();
        var id = harness.NewTask(harness.Worktree, headSha: null);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(id));
        Script(
            harness.Process,
            Ok(GithubView(
                statusCheckRollup: new object[] { Check("SUCCESS") },
                reviewDecision: "APPROVED")),
            Ok(),
            Ok(),
            Ok(GithubView(state: "OPEN")));

        var error = Assert.Throws<FleetException>(() => harness.Board.MergeDelivery(id));

        Assert.Equal("delivery_not_merged", error.Code);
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

        public void Move(string source, string destination) => throw new InvalidOperationException();

        public void DeleteFile(string path) => throw new InvalidOperationException();

        public void DeleteDirectory(string path, bool recursive) => throw new InvalidOperationException();

        public void CreateDirectory(string path) => CreateDirectoryCalls++;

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
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(Delivery(
            parent,
            head: "parent-head",
            merged: true));
        var child = harness.NewTask(harness.Worktree, branch: null, title: "child", parentId: parent);
        _ = new FleetDeliveries(harness.Root, TestClocks.Real(), TestFiles.FileSystem).Save(StackedDelivery(child, parent));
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
        bool includeRollup = true)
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
        bool includeConflicts = true)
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
        string? baseBranch = null) =>
        JsonSerializer.Serialize(new[]
        {
            new Dictionary<string, object?>
            {
                ["number"] = number,
                ["url"] = $"https://github.com/acme/repo/pull/{number}",
                ["headRefOid"] = head,
                ["state"] = state,
                ["baseRefName"] = baseBranch,
            },
        });

    private static string GitlabFind(
        int number,
        string? head = Head,
        string state = "opened",
        string? baseBranch = null) =>
        JsonSerializer.Serialize(new[]
        {
            new Dictionary<string, object?>
            {
                ["iid"] = number,
                ["web_url"] = $"https://gitlab.com/acme/repo/-/merge_requests/{number}",
                ["sha"] = head,
                ["state"] = state,
                ["target_branch"] = baseBranch,
            },
        });

    private sealed class Harness : IDisposable
    {
        private readonly RepoFixture _repo;

        public Harness(
            string remoteUrl = GithubRemote,
            bool recordRemote = true,
            Func<string, string?>? readConfig = null,
            IDeliveryReadPort? deliveryRead = null,
            IDeliveryWritePort? deliveryWrite = null)
        {
            _repo = new RepoFixture();
            if (recordRemote)
            {
                GitRunner.Ensure(_repo.Root, "remote", "add", "origin", remoteUrl);
            }

            Config = FleetConfig.Load(_repo.Root, TestFiles.FileSystem);
            Process = new FakeDeliveryProcess
            {
                GitOutputHandler = (_, arguments) => arguments[0] switch
                {
                    "remote" => remoteUrl,
                    "rev-parse" => Head,
                    _ => null,
                },
            };
            var deliveries = new FleetDeliveries(_repo.Root, TestClocks.Real(), TestFiles.FileSystem);
            Board = new FleetBoard(
                _repo.Root,
                new FleetDbContextFactory(_repo.Root),
                TestClocks.Real(),
                Config,
                Process,
                TestProcesses.Runner(),
                new DeliveryQueryHandler(deliveryRead ?? deliveries),
                new DeliveryStateCommandHandler(deliveryWrite ?? deliveries),
                new SystemGitProbe(),
                TestFiles.FileSystem,
                readConfig);
        }

        public string Root => _repo.Root;

        public string Worktree => _repo.Worktree;

        public FleetConfig Config { get; }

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
            var task = Board.AddTask(new AddTaskRequest
            {
                Title = title,
                Body = body,
                Acceptance = "done",
                Touches = touches,
                ReviewCount = reviewCount,
                VerifyRequired = verifyRequired,
                Ready = true,
            });
            using var database = Board.NewContext();
            var entity = database.Tasks.Single(row => row.Id == task.Id);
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
            using var database = Board.NewContext();
            var meta = database.Meta.Find("base_branch");
            if (meta is not null)
            {
                database.Meta.Remove(meta);
                database.SaveChanges();
            }
        }

        public void Dispose() => _repo.Dispose();
    }

    private sealed class RecordingDeliveryReadPort : IDeliveryReadPort
    {
        public DeliveryRecord? Delivery { get; set; }

        public IReadOnlyList<DeliveryRecord> Deliveries { get; set; } = [];

        public DeliveryRecord? ReadDelivery(string taskId) => Delivery;

        public IReadOnlyList<DeliveryRecord> ReadDeliveries() => Deliveries;
    }

    private sealed class RecordingDeliveryWritePort : IDeliveryWritePort
    {
        public DeliveryRecord? Saved { get; private set; }

        public DeliveryRecord SaveDelivery(DeliveryRecord record)
        {
            Saved = record;
            return record;
        }

        public DeliveryRecord UpdateDelivery(
            string taskId,
            Func<DeliveryRecord, DeliveryRecord> change)
        {
            var existing = Saved ?? new DeliveryRecord { TaskId = taskId, Branch = "fleet/" + taskId };
            Saved = change(existing);
            return Saved;
        }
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
        public RepoFixture()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-delivery-coverage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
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
        }
    }
}
