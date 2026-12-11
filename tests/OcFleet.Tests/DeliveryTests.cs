using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

public sealed class DeliveryTests
{
    [Fact]
    public void CommitSubjectUsesConventionalProductMessages()
    {
        Assert.Equal(
            "feat(site): add output collision guard",
            FleetValues.CommitSubject("T-0012: feat(site): add output collision guard"));
        Assert.Equal(
            "fix(site): reject colliding paths",
            FleetValues.CommitSubject("  fix(site): reject colliding paths  "));
    }

    [Fact]
    public void CommitSubjectStripsTaskIdsAndInternalMetadata()
    {
        var subject = FleetValues.CommitSubject("T-0012: Fix fleet board worktree output for T-0013");
        Assert.Equal("chore: Fix output", subject);
        Assert.DoesNotContain("T-", subject, StringComparison.Ordinal);
        Assert.DoesNotContain("fleet", subject, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("board", subject, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("worktree", subject, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CommitSubjectFallsBackToAConventionalSummary()
    {
        Assert.Equal("chore: update repository", FleetValues.CommitSubject(""));
        Assert.Equal("chore: update repository", FleetValues.CommitSubject("T-0099: fleet board"));
        Assert.True(FleetValues.CommitSubject("Fix " + new string('x', 200)).Length <= 100);
    }

    [Fact]
    public void CommitMessageAppendsLinkedRemoteIssueReference()
    {
        const string title = "fix(site): reject colliding output paths";

        Assert.Equal(title, FleetValues.CommitMessage(title, null));
        Assert.Equal(title + " (#24)", FleetValues.CommitMessage(title, "24"));
        Assert.Equal(title + " (#24)", FleetValues.CommitMessage(title, "#24"));
        Assert.Equal(title + " (#24)", FleetValues.CommitMessage(title + " (#24)", "#24"));
    }

    [Fact]
    public void CommitMessageKeepsProductConventionalCommitAndStripsFleetMetadata()
    {
        var message = FleetValues.CommitMessage(
            "T-0012: Fix fleet board worktree output for T-0013",
            "#24");

        Assert.Equal("chore: Fix output (#24)", message);
        Assert.DoesNotContain("T-", message, StringComparison.Ordinal);
        Assert.DoesNotContain("fleet", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("board", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("worktree", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CommitMessageShortensSubjectWithoutLosingReference()
    {
        var message = FleetValues.CommitMessage("fix(site): " + new string('x', 200), "24");

        Assert.True(message.Length <= FleetValues.CommitSubjectWidth);
        Assert.StartsWith("fix(site): ", message, StringComparison.Ordinal);
        Assert.EndsWith(" (#24)", message, StringComparison.Ordinal);
    }

    [Fact]
    public void SyncStoreReferenceComesFromActiveLinkAndPreservesProviderSyntax()
    {
        using var repo = new TestRepo();
        var store = new FleetSyncStore(repo.Root);
        store.SaveLinks(new SyncLinkBook
        {
            Links =
            [
                Link("T-0012", "PVTI_1", "24", "active"),
                Link("T-0013", "2", "#13", "active"),
                Link("T-0014", "3", "GH-14", "active"),
                Link("T-0015", "4", "15", "remote_closed"),
            ],
        });

        Assert.Equal("#24", store.Reference("T-0012"));
        Assert.Equal("#13", store.Reference("T-0013"));
        Assert.Equal("GH-14", store.Reference("T-0014"));
        Assert.Null(store.Reference("T-0015"));
        Assert.Null(store.Reference("T-9999"));

        static SyncLink Link(string taskId, string remoteId, string number, string status) => new()
        {
            TaskId = taskId,
            Provider = "github",
            RemoteId = remoteId,
            RemoteNumber = number,
            RemoteUrl = "https://github.com/acme/repo/issues/" + number.TrimStart('#'),
            Status = status,
        };
    }

    [Fact]
    public void DeliveryStateRoundTrips()
    {
        using var repo = new TestRepo();
        var deliveries = new FleetDeliveries(repo.Root);
        var record = new DeliveryRecord
        {
            TaskId = "T-0001",
            Branch = "fleet/T-0001",
            Provider = "github",
            BaseBranch = "main",
            PullRequestNumber = 42,
            Url = "https://github.com/example/repo/pull/42",
            HeadSha = "abc123",
            ChecksState = "success",
            ChecksTotal = 3,
            ChecksPassing = 3,
            ReviewState = "approved",
            Approvals = 1,
            Mergeable = "MERGEABLE",
        };

        _ = deliveries.Save(record);
        var loaded = deliveries.Get("T-0001");
        Assert.NotNull(loaded);
        Assert.Equal("fleet/T-0001", loaded!.Branch);
        Assert.Equal(42, loaded.PullRequestNumber);
        Assert.Equal("success", loaded.ChecksState);

        _ = deliveries.Update("T-0001", item => item with
        {
            Merged = true,
            MergedAt = "2026-12-08T00:00:00Z",
            MergeSha = "def456",
        });
        var merged = deliveries.Get("T-0001")!;
        Assert.True(merged.Merged);
        Assert.Equal("def456", merged.MergeSha);
    }

    [Fact]
    public void RemoteFinishRequiresMergedDelivery()
    {
        using var repo = new TestRepo();
        GitRunner.Ensure(repo.Root, "remote", "add", "origin", "https://github.com/example/repo.git");
        var board = FleetBoard.Open(repo.Root);
        var task = board.AddTask(new AddTaskRequest
        {
            Title = "remote delivery",
            Acceptance = "done",
            Touches = ["src/remote.cs"],
            Ready = true,
        });
        var claimed = board.ClaimNext()!;
        var head = Commit(claimed.Worktree!, "remote");
        _ = board.Submit(claimed.Id, "ready", head);
        _ = board.RecordReview(claimed.Id, "primary", ReviewVerdict.Approve, summary: "ok");
        var reviewed = board.GetTask(claimed.Id);
        Assert.False(reviewed.CanFinish);

        var rejected = Assert.Throws<FleetException>(() => board.Finish(claimed.Id));
        Assert.Equal("delivery_incomplete", rejected.Code);

        _ = new FleetDeliveries(repo.Root).Save(new DeliveryRecord
        {
            TaskId = claimed.Id,
            Branch = claimed.Branch!,
            Provider = "github",
            BaseBranch = "main",
            PullRequestNumber = 7,
            Url = "https://github.com/example/repo/pull/7",
            HeadSha = head,
            ChecksState = "success",
            ChecksTotal = 1,
            ChecksPassing = 1,
            ReviewState = "approved",
            Approvals = 1,
            Mergeable = "MERGEABLE",
            Merged = true,
            MergedAt = "2026-12-08T00:00:00Z",
            MergeSha = "merge-sha",
        });

        var done = board.Finish(claimed.Id);
        Assert.Equal(TaskStatus.Done, done.Status);
        Assert.Equal("2026-12-08T00:00:00Z", done.IntegratedAt);
        Assert.Equal("merge-sha", done.IntegrationSha);
        Assert.True(done.Delivery?.Merged);
    }

    [Fact]
    public void FleetReviewCanApproveDeliveryAtReviewedHead()
    {
        using var repo = new TestRepo();
        GitRunner.Ensure(repo.Root, "remote", "add", "origin", "https://github.com/example/repo.git");
        var board = FleetBoard.Open(repo.Root);
        var task = board.AddTask(new AddTaskRequest
        {
            Title = "review delivery",
            Acceptance = "done",
            Touches = ["src/review.cs"],
            Ready = true,
        });
        var claimed = board.ClaimNext()!;
        var head = Commit(claimed.Worktree!, "review");
        _ = board.Submit(claimed.Id, "ready", head);
        _ = board.RecordReview(claimed.Id, "primary", ReviewVerdict.Approve, summary: "local ok");

        _ = new FleetDeliveries(repo.Root).Save(new DeliveryRecord
        {
            TaskId = claimed.Id,
            Branch = claimed.Branch!,
            Provider = "github",
            BaseBranch = "main",
            PullRequestNumber = 8,
            Url = "https://github.com/example/repo/pull/8",
            HeadSha = head,
            ChecksState = "success",
            ReviewState = "pending",
            Mergeable = "MERGEABLE",
        });

        var reviewed = board.RecordDeliveryReview(
            claimed.Id,
            ReviewVerdict.Approve,
            "primary",
            "reviewed the delivered diff");
        Assert.Equal("fleet_approved", reviewed.ReviewState);
        Assert.Equal("primary", reviewed.Reviewer);
        Assert.Equal(head, reviewed.ReviewHeadSha);
        Assert.Equal(1, reviewed.Approvals);

        var blocked = board.RecordDeliveryReview(
            claimed.Id,
            ReviewVerdict.Block,
            "secondary",
            "still wrong");
        Assert.Equal("fleet_blocked", blocked.ReviewState);
        Assert.Equal("secondary", blocked.Reviewer);
        Assert.Equal(1, blocked.ChangesRequested);
    }

    private static string? Commit(string worktree, string name)
    {
        var directory = Path.GetDirectoryName(Path.Combine(worktree, "src", "x"));
        Directory.CreateDirectory(directory!);
        var file = Path.Combine(worktree, "src", name + ".cs");
        File.WriteAllText(file, "// " + name + "\n");
        GitRunner.Ensure(worktree, "add", ".");
        GitRunner.Ensure(worktree, "-c", "commit.gpgsign=false", "commit", "-q", "-m", name);
        return GitRunner.Out(worktree, ["rev-parse", "HEAD"]);
    }

    private sealed class TestRepo : IDisposable
    {
        public TestRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-delivery-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(Root);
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
