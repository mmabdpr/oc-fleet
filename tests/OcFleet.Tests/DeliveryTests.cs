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
    public void CommitSubjectStripsTaskIdsAndKeepsProductWords()
    {
        // Arrange
        const string title = "T-0012: Fix fleet board worktree output for T-0013";

        // Act
        var subject = FleetValues.CommitSubject(title);

        // Assert
        Assert.Equal("chore: Fix fleet board worktree output", subject);
        Assert.DoesNotContain("T-", subject, StringComparison.Ordinal);
        Assert.Contains("fleet board worktree", subject, StringComparison.Ordinal);
        Assert.DoesNotContain("[redacted]", subject, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("T-0099:")]
    public void CommitSubjectFallsBackToAConventionalSummary(string title)
    {
        // Arrange
        var input = title;

        // Act
        var subject = FleetValues.CommitSubject(input);

        // Assert
        Assert.Equal("chore: update repository", subject);
    }

    [Fact]
    public void CommitSubjectPreservesOrdinaryProductWords()
    {
        // Arrange
        const string title = "T-0099: fleet board sync";

        // Act
        var subject = FleetValues.CommitSubject(title);

        // Assert
        Assert.Equal("chore: fleet board sync", subject);
        Assert.DoesNotContain("[redacted]", subject, StringComparison.Ordinal);
    }

    [Fact]
    public void CommitSubjectCapsLongTitlesAtTheSubjectWidth()
    {
        // Arrange
        var title = "Fix " + new string('x', 200);

        // Act
        var subject = FleetValues.CommitSubject(title);

        // Assert
        Assert.True(subject.Length <= 100);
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
    public void CommitMessageKeepsProductConventionalCommitAndStripsTaskMetadata()
    {
        // Arrange
        const string title = "T-0012: Fix fleet board worktree output for T-0013";

        // Act
        var message = FleetValues.CommitMessage(title, "#24");

        // Assert
        Assert.Equal("chore: Fix fleet board worktree output (#24)", message);
        Assert.DoesNotContain("T-", message, StringComparison.Ordinal);
        Assert.Contains("fleet board worktree", message, StringComparison.Ordinal);
        Assert.DoesNotContain("[redacted]", message, StringComparison.Ordinal);
    }

    [Fact]
    public void CommitMessageKeepsDescriptiveBoardAndFleetWording()
    {
        // Arrange
        const string title = "chore: add board columns to the fleet UI";

        // Act
        var message = FleetValues.CommitMessage(title, "#24");

        // Assert
        Assert.Equal("chore: add board columns to the fleet UI (#24)", message);
        Assert.DoesNotContain("[redacted]", message, StringComparison.Ordinal);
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
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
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
        var deliveries = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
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
        DeliveryRecord? loaded = deliveries.Get("T-0001");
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
        DeliveryRecord merged = deliveries.Get("T-0001")!;
        Assert.True(merged.Merged);
        Assert.Equal("def456", merged.MergeSha);
    }

    [Fact]
    public void DeliveryBaseDefaultsToConfiguredBaseForSingleRootTask()
    {
        FleetTask task = DeliveryTask("T-0001");

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(task, new Dictionary<string, FleetTask>(), "dev");

        Assert.Equal("dev", plan.BaseBranch);
        Assert.Null(plan.StackParentId);
        Assert.Null(plan.StackOrder);
        Assert.Null(plan.BaseBranchOverride);
    }

    [Fact]
    public void DeliveryBaseUsesParentBranchWhenParentIsInReview()
    {
        FleetTask parent = DeliveryTask("T-0001", TaskStatus.Review, branch: "fleet/T-0001");
        FleetTask child = DeliveryTask("T-0002", parentId: parent.Id);
        var tasks = new Dictionary<string, FleetTask>
        {
            [parent.Id] = parent,
            [child.Id] = child,
        };

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(child, tasks, "dev");

        Assert.Equal("fleet/T-0001", plan.BaseBranch);
        Assert.Equal("T-0001", plan.StackParentId);
        Assert.Equal(2, plan.StackOrder);
    }

    [Fact]
    public void DeliveryBaseUsesInFlightDependencyBranch()
    {
        FleetTask parent = DeliveryTask("T-0001", TaskStatus.Doing, branch: "fleet/T-0001");
        FleetTask child = DeliveryTask("T-0002", deps: [parent.Id]);
        var tasks = new Dictionary<string, FleetTask>
        {
            [parent.Id] = parent,
            [child.Id] = child,
        };

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(child, tasks, "dev");

        Assert.Equal("fleet/T-0001", plan.BaseBranch);
        Assert.Equal("T-0001", plan.StackParentId);
        Assert.Equal(2, plan.StackOrder);
    }

    [Fact]
    public void DeliveryBaseIgnoresCompletedDependency()
    {
        FleetTask done = DeliveryTask("T-0001", TaskStatus.Done, branch: "fleet/T-0001");
        FleetTask child = DeliveryTask("T-0002", deps: [done.Id]);
        var tasks = new Dictionary<string, FleetTask>
        {
            [done.Id] = done,
            [child.Id] = child,
        };

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(child, tasks, "dev");

        Assert.Equal("dev", plan.BaseBranch);
        Assert.Null(plan.StackParentId);
        Assert.Null(plan.StackOrder);
    }

    [Fact]
    public void DeliveryBaseIgnoresParentWithoutBranch()
    {
        FleetTask parent = DeliveryTask("T-0001", TaskStatus.Backlog);
        FleetTask child = DeliveryTask("T-0002", parentId: parent.Id);
        var tasks = new Dictionary<string, FleetTask>
        {
            [parent.Id] = parent,
            [child.Id] = child,
        };

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(child, tasks, "dev");

        Assert.Equal("dev", plan.BaseBranch);
        Assert.Null(plan.StackParentId);
    }

    [Fact]
    public void DeliveryBaseIgnoresUnknownParentAndDependency()
    {
        FleetTask child = DeliveryTask("T-0002", parentId: "T-9999", deps: ["T-9998"]);

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(child, new Dictionary<string, FleetTask>(), "dev");

        Assert.Equal("dev", plan.BaseBranch);
        Assert.Null(plan.StackParentId);
    }

    [Fact]
    public void DeliveryBaseOverrideWinsOverStackedBase()
    {
        FleetTask parent = DeliveryTask("T-0001", TaskStatus.Review, branch: "fleet/T-0001");
        FleetTask child = DeliveryTask("T-0002", parentId: parent.Id);
        var tasks = new Dictionary<string, FleetTask>
        {
            [parent.Id] = parent,
            [child.Id] = child,
        };

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(child, tasks, "dev", "release");

        Assert.Equal("release", plan.BaseBranch);
        Assert.Equal("T-0001", plan.StackParentId);
        Assert.Equal(2, plan.StackOrder);
        Assert.Equal("release", plan.BaseBranchOverride);
    }

    [Fact]
    public void BlankDeliveryBaseOverrideFallsBackToDerivedBase()
    {
        FleetTask task = DeliveryTask("T-0001");

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(task, new Dictionary<string, FleetTask>(), "dev", "   ");

        Assert.Equal("dev", plan.BaseBranch);
        Assert.Null(plan.BaseBranchOverride);
    }

    [Fact]
    public void DeliveryBaseIgnoresSelfParentAndSelfDependencyLinks()
    {
        FleetTask task = DeliveryTask(
            "T-0002",
            TaskStatus.Review,
            parentId: "T-0002",
            branch: "fleet/T-0002",
            deps: ["T-0002"]);
        var tasks = new Dictionary<string, FleetTask> { [task.Id] = task };

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(task, tasks, "dev");

        Assert.Equal("dev", plan.BaseBranch);
        Assert.Null(plan.StackParentId);
    }

    [Fact]
    public void DeliveryBaseUsesDoneDependencyWhoseDeliveryIsNotMerged()
    {
        FleetTask dependency = DeliveryTask(
            "T-0001",
            TaskStatus.Done,
            branch: "fleet/T-0001",
            delivery: new DeliveryRecord
            {
                TaskId = "T-0001",
                Branch = "fleet/T-0001",
                Merged = false,
            });
        FleetTask child = DeliveryTask("T-0002", deps: [dependency.Id]);
        var tasks = new Dictionary<string, FleetTask>
        {
            [dependency.Id] = dependency,
            [child.Id] = child,
        };

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(child, tasks, "dev");

        Assert.Equal("fleet/T-0001", plan.BaseBranch);
        Assert.Equal("T-0001", plan.StackParentId);
        Assert.Equal(2, plan.StackOrder);
    }

    [Fact]
    public void DeliveryBaseIgnoresDependencyWhoseDeliveryMerged()
    {
        FleetTask dependency = DeliveryTask(
            "T-0001",
            TaskStatus.Review,
            branch: "fleet/T-0001",
            delivery: new DeliveryRecord
            {
                TaskId = "T-0001",
                Branch = "fleet/T-0001",
                Merged = true,
            });
        FleetTask child = DeliveryTask("T-0002", deps: [dependency.Id]);
        var tasks = new Dictionary<string, FleetTask>
        {
            [dependency.Id] = dependency,
            [child.Id] = child,
        };

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(child, tasks, "dev");

        Assert.Equal("dev", plan.BaseBranch);
        Assert.Null(plan.StackParentId);
    }

    [Fact]
    public void DeliveryBaseIgnoresCancelledStackParent()
    {
        FleetTask parent = DeliveryTask("T-0001", TaskStatus.Cancelled, branch: "fleet/T-0001");
        FleetTask child = DeliveryTask("T-0002", parentId: parent.Id);
        var tasks = new Dictionary<string, FleetTask>
        {
            [parent.Id] = parent,
            [child.Id] = child,
        };

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(child, tasks, "dev");

        Assert.Equal("dev", plan.BaseBranch);
        Assert.Null(plan.StackParentId);
    }

    [Fact]
    public void DeliveryBaseIgnoresIdleParentWithABranch()
    {
        FleetTask parent = DeliveryTask("T-0001", TaskStatus.Ready, branch: "fleet/T-0001");
        FleetTask child = DeliveryTask("T-0002", parentId: parent.Id);
        var tasks = new Dictionary<string, FleetTask>
        {
            [parent.Id] = parent,
            [child.Id] = child,
        };

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(child, tasks, "dev");

        Assert.Equal("dev", plan.BaseBranch);
        Assert.Null(plan.StackParentId);
    }

    [Fact]
    public void DeliveryBasePrefersParentLinkOverDependencies()
    {
        FleetTask parent = DeliveryTask("T-0001", TaskStatus.Review, branch: "fleet/T-0001");
        FleetTask dependency = DeliveryTask("T-0002", TaskStatus.Doing, branch: "fleet/T-0002");
        FleetTask child = DeliveryTask("T-0003", parentId: parent.Id, deps: [dependency.Id]);
        var tasks = new Dictionary<string, FleetTask>
        {
            [parent.Id] = parent,
            [dependency.Id] = dependency,
            [child.Id] = child,
        };

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(child, tasks, "dev");

        Assert.Equal("fleet/T-0001", plan.BaseBranch);
        Assert.Equal("T-0001", plan.StackParentId);
    }

    [Fact]
    public void DeliveryBaseUsesFirstEligibleDependencyInDeclarationOrder()
    {
        FleetTask first = DeliveryTask("T-0001", TaskStatus.Doing, branch: "fleet/T-0001");
        FleetTask second = DeliveryTask("T-0002", TaskStatus.Doing, branch: "fleet/T-0002");
        FleetTask child = DeliveryTask("T-0003", deps: [second.Id, first.Id]);
        var tasks = new Dictionary<string, FleetTask>
        {
            [first.Id] = first,
            [second.Id] = second,
            [child.Id] = child,
        };

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(child, tasks, "dev");

        Assert.Equal("fleet/T-0002", plan.BaseBranch);
        Assert.Equal("T-0002", plan.StackParentId);
        Assert.Equal(2, plan.StackOrder);
    }

    [Fact]
    public void DeliveryStackOrderCountsNestedStackAncestors()
    {
        FleetTask root = DeliveryTask("T-0001", TaskStatus.Review, branch: "fleet/T-0001");
        FleetTask middle = DeliveryTask("T-0002", TaskStatus.Review, parentId: root.Id, branch: "fleet/T-0002");
        FleetTask leaf = DeliveryTask("T-0003", parentId: middle.Id);
        var tasks = new Dictionary<string, FleetTask>
        {
            [root.Id] = root,
            [middle.Id] = middle,
            [leaf.Id] = leaf,
        };

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(leaf, tasks, "dev");

        Assert.Equal("fleet/T-0002", plan.BaseBranch);
        Assert.Equal("T-0002", plan.StackParentId);
        Assert.Equal(3, plan.StackOrder);
    }

    [Fact]
    public void DeliveryStackOrderStopsOnParentCycle()
    {
        FleetTask first = DeliveryTask("T-0001", TaskStatus.Review, parentId: "T-0002", branch: "fleet/T-0001");
        FleetTask second = DeliveryTask("T-0002", TaskStatus.Review, parentId: "T-0001", branch: "fleet/T-0002");
        var tasks = new Dictionary<string, FleetTask>
        {
            [first.Id] = first,
            [second.Id] = second,
        };

        DeliveryStackPlan plan = DeliveryStackPlanner.Resolve(first, tasks, "dev");

        Assert.Equal("fleet/T-0002", plan.BaseBranch);
        Assert.Equal("T-0002", plan.StackParentId);
        Assert.Equal(2, plan.StackOrder);
    }

    [Fact]
    public void DeliveryStateRoundTripsStackMetadata()
    {
        using var repo = new TestRepo();
        var deliveries = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        var record = new DeliveryRecord
        {
            TaskId = "T-0002",
            Branch = "fleet/T-0002",
            Provider = "github",
            BaseBranch = "fleet/T-0001",
            BaseBranchOverride = "release",
            StackParentId = "T-0001",
            StackOrder = 2,
            StackBaseSha = "parent-head",
        };

        _ = deliveries.Save(record);
        DeliveryRecord? loaded = deliveries.Get("T-0002");

        Assert.NotNull(loaded);
        Assert.Equal("fleet/T-0001", loaded!.BaseBranch);
        Assert.Equal("release", loaded.BaseBranchOverride);
        Assert.Equal("T-0001", loaded.StackParentId);
        Assert.Equal(2, loaded.StackOrder);
        Assert.Equal("parent-head", loaded.StackBaseSha);
    }

    [Fact]
    public void LegacyDeliveryStateWithoutStackMetadataStillLoads()
    {
        using var repo = new TestRepo();
        var path = FleetRoot.DeliveriesPath(repo.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            {
              "schema": 1,
              "tasks": [
                {
                  "task_id": "T-0001",
                  "branch": "fleet/T-0001",
                  "provider": "github",
                  "base_branch": "main",
                  "pull_request_number": 5
                }
              ]
            }
            """);

        DeliveryRecord? loaded = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem).Get("T-0001");

        Assert.NotNull(loaded);
        Assert.Equal("main", loaded!.BaseBranch);
        Assert.Null(loaded.BaseBranchOverride);
        Assert.Null(loaded.StackParentId);
        Assert.Null(loaded.StackOrder);
        Assert.Null(loaded.StackBaseSha);
    }

    [Fact]
    public void RemoteFinishRequiresMergedDelivery()
    {
        // Arrange
        using var unmergedRepo = new TestRepo();
        using var mergedRepo = new TestRepo();
        (FleetBoard Board, FleetTask Task, string? Head) unmerged = ArrangeReviewedRemoteTask(unmergedRepo.Root, "remote");
        (FleetBoard Board, FleetTask Task, string? Head) merged = ArrangeReviewedRemoteTask(mergedRepo.Root, "merged");
        _ = new FleetDeliveries(mergedRepo.Root, TestClocks.Real(), TestFiles.FileSystem).Save(new DeliveryRecord
        {
            TaskId = merged.Task.Id,
            Branch = merged.Task.Branch!,
            Provider = "github",
            BaseBranch = "main",
            PullRequestNumber = 7,
            Url = "https://github.com/example/repo/pull/7",
            HeadSha = merged.Head,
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
        var unmergedCanFinish = unmerged.Task.CanFinish;

        // Act
        (FleetBoard Board, string TaskId)[] cases =
        [
            (unmerged.Board, unmerged.Task.Id),
            (merged.Board, merged.Task.Id),
        ];
        List<(FleetTask? Result, Exception? Error)> outcomes = [];
        foreach ((FleetBoard Board, string TaskId) finishCase in cases)
        {
            FleetTask? result = null;
            Exception? error = Record.Exception(() => result = finishCase.Board.Finish(finishCase.TaskId));
            outcomes.Add((result, error));
        }

        // Assert
        Assert.False(unmergedCanFinish);
        FleetException rejected = Assert.IsType<FleetException>(outcomes[0].Error);
        Assert.Equal("delivery_incomplete", rejected.Code);
        FleetTask done = Assert.IsType<FleetTask>(outcomes[1].Result);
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
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = board.AddTask(new AddTaskRequest
        {
            Title = "review delivery",
            Acceptance = "done",
            Touches = ["src/review.cs"],
            Ready = true,
        });
        FleetTask claimed = board.ClaimNext()!;
        var head = Commit(claimed.Worktree!, "review");
        _ = board.Submit(claimed.Id, "ready", head);
        _ = board.RecordReview(claimed.Id, "primary", ReviewVerdict.Approve, summary: "local ok");

        _ = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem).Save(new DeliveryRecord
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

        DeliveryRecord reviewed = board.RecordDeliveryReview(
            claimed.Id,
            ReviewVerdict.Approve,
            "primary",
            "reviewed the delivered diff");
        Assert.Equal("fleet_approved", reviewed.ReviewState);
        Assert.Equal("primary", reviewed.Reviewer);
        Assert.Equal(head, reviewed.ReviewHeadSha);
        Assert.Equal(1, reviewed.Approvals);

        DeliveryRecord blocked = board.RecordDeliveryReview(
            claimed.Id,
            ReviewVerdict.Block,
            "secondary",
            "still wrong");
        Assert.Equal("fleet_blocked", blocked.ReviewState);
        Assert.Equal("secondary", blocked.Reviewer);
        Assert.Equal(1, blocked.ChangesRequested);
    }

    private static FleetTask DeliveryTask(
        string id,
        TaskStatus status = TaskStatus.Ready,
        string? parentId = null,
        string? branch = null,
        DeliveryRecord? delivery = null,
        string[]? deps = null) => new()
        {
            Id = id,
            Title = id,
            Status = status,
            Priority = 50,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            ReviewCount = 1,
            VerifyRequired = false,
            Iteration = 1,
            Acceptance = "done",
            Touches = ["src/file.cs"],
            ParentId = parentId,
            Branch = branch,
            Delivery = delivery,
            Deps = deps ?? [],
            CreatedAt = "2026-12-12T00:00:00Z",
            UpdatedAt = "2026-12-12T00:00:00Z",
        };

    private static (FleetBoard Board, FleetTask Task, string? Head) ArrangeReviewedRemoteTask(string root, string name)
    {
        GitRunner.Ensure(root, "remote", "add", "origin", "https://github.com/example/repo.git");
        FleetBoard board = TestBoards.Open(root);
        _ = board.AddTask(new AddTaskRequest
        {
            Title = "remote delivery",
            Acceptance = "done",
            Touches = ["src/remote.cs"],
            Ready = true,
        });
        FleetTask claimed = board.ClaimNext()!;
        var head = Commit(claimed.Worktree!, name);
        _ = board.Submit(claimed.Id, "ready", head);
        _ = board.RecordReview(claimed.Id, "primary", ReviewVerdict.Approve, summary: "ok");
        return (board, board.GetTask(claimed.Id), head);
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
            _ = FleetInitializer.Initialize(Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
            TddGateSwitch.Off(Root);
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
