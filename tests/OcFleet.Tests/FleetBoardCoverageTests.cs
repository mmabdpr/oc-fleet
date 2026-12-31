using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// State-based coverage for the core board paths. Every test drives a real
/// SQLite board in a temporary directory; archive, delivery, and config files
/// are written through their real adapters. Pure policy helpers are exercised
/// directly as state-based microtests.
/// </summary>
public sealed class FleetBoardCoverageTests
{
    // --------------------------------------------------------------- add task

    [Fact]
    public void AddTaskRejectsBlankTitlesAndUnknownReferences()
    {
        using var fixture = new BoardFixture();

        FleetException blank = Assert.Throws<FleetException>(
            () => fixture.Board.AddTask(new AddTaskRequest { Title = "   " }));
        Assert.Equal("invalid_task", blank.Code);

        FleetException parent = Assert.Throws<FleetException>(
            () => fixture.Board.AddTask(new AddTaskRequest { Title = "child", ParentId = "T-9999" }));
        Assert.Equal("unknown_task", parent.Code);

        FleetException dependency = Assert.Throws<FleetException>(
            () => fixture.Board.AddTask(new AddTaskRequest { Title = "child", DependsOn = ["T-9999"] }));
        Assert.Equal("unknown_task", dependency.Code);
    }

    [Fact]
    public void AddTaskDerivesReviewDefaultsAndHonorsOverrides()
    {
        using var fixture = new BoardFixture();

        FleetTask trivial = fixture.Board.AddTask(new AddTaskRequest { Title = "trivial", Risk = TaskRisk.Trivial });
        Assert.Equal(0, trivial.ReviewCount);
        Assert.False(trivial.VerifyRequired);

        FleetTask standard = fixture.Board.AddTask(new AddTaskRequest { Title = "standard" });
        Assert.Equal(1, standard.ReviewCount);
        Assert.False(standard.VerifyRequired);

        FleetTask risky = fixture.Board.AddTask(new AddTaskRequest { Title = "risky", Risk = TaskRisk.Risky });
        Assert.Equal(2, risky.ReviewCount);
        Assert.True(risky.VerifyRequired);

        FleetTask overridden = fixture.Board.AddTask(new AddTaskRequest
        {
            Title = "overridden",
            Risk = TaskRisk.Risky,
            ReviewCount = 9,
            VerifyRequired = false,
        });
        Assert.Equal(2, overridden.ReviewCount);
        Assert.False(overridden.VerifyRequired);

        FleetTask clamped = fixture.Board.AddTask(new AddTaskRequest { Title = "clamped", ReviewCount = -5 });
        Assert.Equal(1, clamped.ReviewCount);

        FleetTask iteration = fixture.Board.AddTask(new AddTaskRequest { Title = "iteration", Iteration = 7 });
        Assert.Equal(7, iteration.Iteration);

        FleetTask ready = fixture.Board.AddTask(new AddTaskRequest
        {
            Title = "ready",
            Acceptance = "done",
            Size = TaskSize.Xs,
            Ready = true,
        });
        Assert.Equal(TaskStatus.Ready, ready.Status);

        FleetTask backlog = fixture.Board.AddTask(new AddTaskRequest { Title = "backlog" });
        Assert.Equal(TaskStatus.Backlog, backlog.Status);
        Assert.Equal(1, backlog.Iteration);
    }

    [Fact]
    public void AddTaskReadyRequiresAcceptanceAndAThinSlice()
    {
        using var fixture = new BoardFixture();

        FleetException missing = Assert.Throws<FleetException>(
            () => fixture.Board.AddTask(new AddTaskRequest { Title = "ready", Ready = true }));
        Assert.Equal("not_refined", missing.Code);

        FleetException large = Assert.Throws<FleetException>(() => fixture.Board.AddTask(new AddTaskRequest
        {
            Title = "large",
            Acceptance = "done",
            Size = TaskSize.L,
            Ready = true,
        }));
        Assert.Equal("too_large", large.Code);
    }

    [Fact]
    public void AddTaskSeedsIdentifiersAndIterationWhenMetaIsMissing()
    {
        using var fixture = new BoardFixture(seedMeta: false);

        FleetTask first = fixture.Board.AddTask(new AddTaskRequest { Title = "first" });
        Assert.Equal("T-0001", first.Id);
        Assert.Equal(1, first.Iteration);

        FleetTask second = fixture.Board.AddTask(new AddTaskRequest { Title = "second" });
        Assert.Equal("T-0002", second.Id);
    }

    [Fact]
    public void AddTaskLinksParentsAndDependencies()
    {
        using var fixture = new BoardFixture();
        FleetTask parent = fixture.Board.AddTask(new AddTaskRequest { Title = "parent" });
        FleetTask dependency = fixture.Board.AddTask(new AddTaskRequest { Title = "dependency" });

        FleetTask child = fixture.Board.AddTask(new AddTaskRequest
        {
            Title = "child",
            ParentId = parent.Id,
            DependsOn = [dependency.Id],
        });

        Assert.Equal(parent.Id, child.ParentId);
        Assert.Equal([dependency.Id], child.Deps);
        Assert.Equal(1, child.Iteration);
    }

    // ------------------------------------------------------------ update task

    [Fact]
    public void UpdateTaskRejectsUnknownTasksAndBlankTitles()
    {
        using var fixture = new BoardFixture();

        FleetException unknown = Assert.Throws<FleetException>(
            () => fixture.Board.UpdateTask("T-9999", new UpdateTaskRequest { Priority = 1 }));
        Assert.Equal("unknown_task", unknown.Code);

        FleetTask task = fixture.Board.AddTask(new AddTaskRequest { Title = "task" });
        FleetException blank = Assert.Throws<FleetException>(
            () => fixture.Board.UpdateTask(task.Id, new UpdateTaskRequest { Title = "   " }));
        Assert.Equal("invalid_params", blank.Code);

        FleetTask unchanged = fixture.Board.UpdateTask(task.Id, new UpdateTaskRequest());
        Assert.Equal("task", unchanged.Title);
    }

    [Fact]
    public void UpdateTaskAppliesEveryFieldAndKeepsOmittedOnes()
    {
        using var fixture = new BoardFixture();
        FleetTask task = fixture.Board.AddTask(new AddTaskRequest
        {
            Title = "old",
            Acceptance = "old acceptance",
            Body = "old body",
            Touches = ["old"],
            Priority = 10,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            Iteration = 1,
            ReviewCount = 1,
        });

        FleetTask updated = fixture.Board.UpdateTask(task.Id, new UpdateTaskRequest
        {
            Title = " new ",
            Acceptance = " accept ",
            Touches = ["a", " b "],
            Size = TaskSize.M,
            Risk = TaskRisk.Risky,
            Priority = 9,
            Iteration = 4,
            ReviewCount = 5,
            VerifyRequired = true,
            Body = "body",
        });

        Assert.Equal("new", updated.Title);
        Assert.Equal("accept", updated.Acceptance);
        Assert.Equal(["a", "b"], updated.Touches);
        Assert.Equal(TaskSize.M, updated.Size);
        Assert.Equal(TaskRisk.Risky, updated.Risk);
        Assert.Equal(9, updated.Priority);
        Assert.Equal(4, updated.Iteration);
        Assert.Equal(2, updated.ReviewCount);
        Assert.True(updated.VerifyRequired);
        Assert.Equal("body", updated.Body);

        FleetTask titleOnly = fixture.Board.UpdateTask(task.Id, new UpdateTaskRequest { Title = "renamed" });
        Assert.Equal("renamed", titleOnly.Title);
        Assert.Equal("accept", titleOnly.Acceptance);
        Assert.Equal(["a", "b"], titleOnly.Touches);
        Assert.Equal(TaskSize.M, titleOnly.Size);
        Assert.Equal(TaskRisk.Risky, titleOnly.Risk);
        Assert.Equal(9, titleOnly.Priority);
        Assert.Equal(4, titleOnly.Iteration);
        Assert.Equal(2, titleOnly.ReviewCount);
        Assert.True(titleOnly.VerifyRequired);
        Assert.Equal("body", titleOnly.Body);
    }

    [Fact]
    public void UpdateTaskRiskDefaultsWhenReviewFieldsAreOmitted()
    {
        using var fixture = new BoardFixture();
        FleetTask task = fixture.Board.AddTask(new AddTaskRequest { Title = "task", Risk = TaskRisk.Risky });

        FleetTask trivial = fixture.Board.UpdateTask(task.Id, new UpdateTaskRequest { Risk = TaskRisk.Trivial });
        Assert.Equal(0, trivial.ReviewCount);
        Assert.False(trivial.VerifyRequired);

        FleetTask standard = fixture.Board.UpdateTask(task.Id, new UpdateTaskRequest { Risk = TaskRisk.Standard });
        Assert.Equal(1, standard.ReviewCount);
        Assert.False(standard.VerifyRequired);

        FleetTask risky = fixture.Board.UpdateTask(task.Id, new UpdateTaskRequest { Risk = TaskRisk.Risky });
        Assert.Equal(2, risky.ReviewCount);
        Assert.True(risky.VerifyRequired);

        FleetTask explicitReview = fixture.Board.UpdateTask(
            task.Id,
            new UpdateTaskRequest { Risk = TaskRisk.Trivial, ReviewCount = 2 });
        Assert.Equal(2, explicitReview.ReviewCount);
        Assert.True(explicitReview.VerifyRequired);

        FleetTask explicitVerify = fixture.Board.UpdateTask(
            task.Id,
            new UpdateTaskRequest { Risk = TaskRisk.Risky, VerifyRequired = false });
        Assert.Equal(2, explicitVerify.ReviewCount);
        Assert.False(explicitVerify.VerifyRequired);
    }

    // ----------------------------------------------------------------- refine

    [Fact]
    public void RefineUpdatesFieldsWithoutPromotingWhenNotReady()
    {
        using var fixture = new BoardFixture();
        FleetTask task = fixture.Board.AddTask(new AddTaskRequest { Title = "task", Acceptance = "done" });

        FleetTask refined = fixture.Board.Refine(
            task.Id,
            ready: false,
            changes: new UpdateTaskRequest { Title = "renamed" });

        Assert.Equal(TaskStatus.Backlog, refined.Status);
        Assert.Equal("renamed", refined.Title);
    }

    [Fact]
    public void RefinePromotesBacklogTasksAndKeepsReadyTasksReady()
    {
        using var fixture = new BoardFixture();
        FleetTask task = fixture.Board.AddTask(new AddTaskRequest { Title = "task", Acceptance = "done" });

        FleetTask promoted = fixture.Board.Refine(task.Id, actor: "worker");
        Assert.Equal(TaskStatus.Ready, promoted.Status);

        FleetTask again = fixture.Board.Refine(task.Id);
        Assert.Equal(TaskStatus.Ready, again.Status);

        FleetException unknown = Assert.Throws<FleetException>(() => fixture.Board.Refine("T-9999"));
        Assert.Equal("unknown_task", unknown.Code);
    }

    [Fact]
    public void RefineRejectsTasksWithoutAcceptance()
    {
        using var fixture = new BoardFixture();
        FleetTask task = fixture.Board.AddTask(new AddTaskRequest { Title = "task" });

        FleetException error = Assert.Throws<FleetException>(() => fixture.Board.Refine(task.Id));
        Assert.Equal("not_refined", error.Code);
    }

    // ----------------------------------------------------------- dependencies

    // Test kind: state-based contract test over the real SQLite board.
    [Fact]
    public void AddDependencyAddsEdge()
    {
        using var fixture = new BoardFixture();
        FleetTask first = fixture.Board.AddTask(new AddTaskRequest { Title = "first" });
        FleetTask second = fixture.Board.AddTask(new AddTaskRequest { Title = "second" });

        FleetTask linked = fixture.Board.AddDependency(first.Id, second.Id, "tester");

        Assert.Equal([second.Id], linked.Deps);
    }

    // Test kind: state-based contract test over the real SQLite board.
    [Fact]
    public void AddDependencyDuplicateKeepsSingleEdge()
    {
        using var fixture = new BoardFixture();
        FleetTask first = fixture.Board.AddTask(new AddTaskRequest { Title = "first" });
        FleetTask second = fixture.Board.AddTask(new AddTaskRequest { Title = "second" });
        fixture.SeedDependency(first.Id, second.Id);

        FleetTask duplicate = fixture.Board.AddDependency(first.Id, second.Id);

        Assert.Equal([second.Id], duplicate.Deps);
        using FleetDbContext database = fixture.Factory.Create();
        Assert.Single(
            database.Dependencies
                .Where(dependency => dependency.TaskId == first.Id && dependency.DependsOn == second.Id)
                .ToList());
    }

    // Test kind: state-based contract test over the real SQLite board.
    [Fact]
    public void AddDependencyRejectsSelfDependencyWithCyclePath()
    {
        using var fixture = new BoardFixture();
        FleetTask first = fixture.Board.AddTask(new AddTaskRequest { Title = "first" });

        FleetException self = Assert.Throws<FleetException>(
            () => fixture.Board.AddDependency(first.Id, first.Id));

        Assert.Equal("dependency_cycle", self.Code);
        Assert.Contains($"{first.Id} -> {first.Id}", self.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based contract test over the real SQLite board.
    [Fact]
    public void AddDependencyRejectsUnknownTask()
    {
        using var fixture = new BoardFixture();
        FleetTask second = fixture.Board.AddTask(new AddTaskRequest { Title = "second" });

        FleetException unknownTask = Assert.Throws<FleetException>(
            () => fixture.Board.AddDependency("T-9999", second.Id));

        Assert.Equal("unknown_task", unknownTask.Code);
    }

    // Test kind: state-based contract test over the real SQLite board.
    [Fact]
    public void AddDependencyRejectsUnknownDependency()
    {
        using var fixture = new BoardFixture();
        FleetTask first = fixture.Board.AddTask(new AddTaskRequest { Title = "first" });

        FleetException unknownDependency = Assert.Throws<FleetException>(
            () => fixture.Board.AddDependency(first.Id, "T-9999"));

        Assert.Equal("unknown_task", unknownDependency.Code);
    }

    // Test kind: state-based contract test over the real SQLite board.
    [Fact]
    public void AddDependencyRejectsTransitiveCycleWithPath()
    {
        using var fixture = new BoardFixture();
        FleetTask a = fixture.Board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = fixture.Board.AddTask(new AddTaskRequest { Title = "b" });
        FleetTask c = fixture.Board.AddTask(new AddTaskRequest { Title = "c" });
        fixture.SeedDependency(a.Id, b.Id);
        fixture.SeedDependency(b.Id, c.Id);

        FleetException cycle = Assert.Throws<FleetException>(
            () => fixture.Board.AddDependency(c.Id, a.Id));

        Assert.Equal("dependency_cycle", cycle.Code);
        Assert.Contains(
            $"{a.Id} -> {b.Id} -> {c.Id} -> {a.Id}",
            cycle.Message,
            StringComparison.Ordinal);
    }

    // Test kind: state-based contract test over the real SQLite board.
    [Fact]
    public void AddDependencyAcceptsDiamondDag()
    {
        using var fixture = new BoardFixture();
        FleetTask a = fixture.Board.AddTask(new AddTaskRequest { Title = "a" });
        FleetTask b = fixture.Board.AddTask(new AddTaskRequest { Title = "b" });
        FleetTask c = fixture.Board.AddTask(new AddTaskRequest { Title = "c" });
        FleetTask d = fixture.Board.AddTask(new AddTaskRequest { Title = "d" });
        FleetTask x = fixture.Board.AddTask(new AddTaskRequest { Title = "x" });
        fixture.SeedDependency(a.Id, b.Id);
        fixture.SeedDependency(b.Id, c.Id);
        fixture.SeedDependency(a.Id, c.Id);
        fixture.SeedDependency(b.Id, d.Id);
        fixture.SeedDependency(c.Id, d.Id);

        FleetTask linked = fixture.Board.AddDependency(x.Id, a.Id);

        Assert.Equal([a.Id], linked.Deps);
    }

    // ------------------------------------------------------------ list / read

    [Fact]
    public void ListTasksFiltersArchivesStatusReadyLimitAndOffset()
    {
        using var fixture = new BoardFixture();
        fixture.SeedTask("T-0100", TaskStatus.Backlog, priority: 50, createdAt: "2026-01-01T00:00:00Z");
        fixture.SeedTask("T-0101", TaskStatus.Ready, priority: 10, createdAt: "2026-01-02T00:00:00Z");
        fixture.SeedTask("T-0102", TaskStatus.Ready, priority: 20, createdAt: "2026-01-03T00:00:00Z");
        fixture.SeedTask("T-0103", TaskStatus.Done, priority: 30, createdAt: "2026-01-04T00:00:00Z");
        fixture.Archive("T-0100", TaskStatus.Backlog);

        IReadOnlyList<FleetTask> active = fixture.Board.ListTasks();
        Assert.Equal(3, active.Count);
        Assert.DoesNotContain(active, task => task.Id == "T-0100");

        IReadOnlyList<FleetTask> withArchived = fixture.Board.ListTasks(includeArchived: true);
        Assert.Equal(4, withArchived.Count);
        Assert.NotNull(withArchived.Single(task => task.Id == "T-0100").ArchivedAt);
        Assert.Null(withArchived.Single(task => task.Id == "T-0101").ArchivedAt);

        Assert.Equal(2, fixture.Board.ListTasks(status: TaskStatus.Ready).Count);
        Assert.Equal(2, fixture.Board.ListTasks(readyOnly: true).Count);
        Assert.Single(fixture.Board.ListTasks(limit: 1));
        Assert.Equal(2, fixture.Board.ListTasks(offset: 1).Count);
        Assert.Single(fixture.Board.ListTasks(limit: 1, offset: 1));
    }

    [Fact]
    public void ListTasksOnEmptyBoardReturnsNothingEvenWithArchivesRequested()
    {
        using var fixture = new BoardFixture();

        Assert.Empty(fixture.Board.ListTasks(includeArchived: true));
    }

    [Fact]
    public void GetTaskIncludesReviewsVerificationsAndEventsOnDemand()
    {
        using var fixture = new BoardFixture();
        fixture.SeedTask("T-0200", TaskStatus.Review, headSha: "head");
        fixture.AddReview("T-0200", "primary", ReviewVerdict.Approve, "head");
        fixture.AddVerification("T-0200", VerificationStatus.Pass, "head");
        fixture.AddEvent("T-0200", "submitted");

        FleetTask bare = fixture.Board.GetTask("T-0200");
        Assert.Null(bare.Reviews);
        Assert.Equal(1, bare.Approvals);
        Assert.True(bare.Verified);
        Assert.True(bare.CanFinish);

        FleetTask full = fixture.Board.GetTask("T-0200", includeReviews: true);
        Assert.Single(full.Reviews!);
        Assert.Single(full.Verifications!);
        Assert.Single(full.Events!);

        fixture.SeedTask("T-0201", TaskStatus.Review);
        fixture.AddReview("T-0201", "primary", ReviewVerdict.Block, null);
        FleetTask unheaded = fixture.Board.GetTask("T-0201");
        Assert.Equal(0, unheaded.Approvals);
        Assert.Equal(1, unheaded.BlockCount);

        fixture.SeedTask("T-0202", TaskStatus.Review, headSha: "head-2");
        fixture.AddReview("T-0202", "primary", ReviewVerdict.Approve, null);
        fixture.AddReview("T-0202", "secondary", ReviewVerdict.Block, "other");
        FleetTask mixed = fixture.Board.GetTask("T-0202");
        Assert.Equal(1, mixed.Approvals);
        Assert.Equal(1, mixed.ReviewTotal);
        Assert.Equal(0, mixed.BlockCount);
    }

    // ------------------------------------------------------------ status view

    [Fact]
    public void StatusSummaryReportsCountsCapacityReviewsDeliveriesAndLeases()
    {
        using var fixture = new BoardFixture();

        fixture.SeedTask(
            "T-0300",
            TaskStatus.Doing,
            size: TaskSize.S,
            leaseUntil: "2020-01-01T00:00:00Z",
            owner: "worker",
            ownerSession: "session",
            touchesJson: "[\"src/a.cs\"]",
            createdAt: "2026-01-01T00:00:00Z");
        fixture.SeedTask(
            "T-0301",
            TaskStatus.Doing,
            size: TaskSize.M,
            leaseUntil: "2999-01-01T00:00:00Z",
            touchesJson: "[\"docs/**\"]",
            createdAt: "2026-01-02T00:00:00Z");
        fixture.SeedTask("T-0325", TaskStatus.Doing, createdAt: "2026-01-02T12:00:00Z");
        fixture.SeedTask("T-0302", TaskStatus.Ready, touchesJson: "[\"lib/x.cs\"]", createdAt: "2026-01-03T00:00:00Z");
        fixture.SeedTask("T-0303", TaskStatus.Ready, touchesJson: "[\"src/a.cs\"]", createdAt: "2026-01-04T00:00:00Z");
        fixture.SeedTask("T-0304", TaskStatus.Ready, attempts: 3, createdAt: "2026-01-05T00:00:00Z");
        fixture.SeedTask("T-0305", TaskStatus.Ready, createdAt: "2026-01-06T00:00:00Z");
        fixture.SeedDependency("T-0305", "T-0306");
        fixture.SeedTask("T-0306", TaskStatus.Backlog, createdAt: "2026-01-07T00:00:00Z");
        fixture.SeedTask("T-0307", TaskStatus.Ready, createdAt: "2026-01-08T00:00:00Z");
        fixture.SeedDependency("T-0307", "T-0319");

        fixture.SeedTask(
            "T-0310",
            TaskStatus.Review,
            reviewCount: 2,
            headSha: "head-1",
            createdAt: "2026-01-10T00:00:00Z");
        fixture.AddReview("T-0310", "primary", ReviewVerdict.Approve, "head-1");
        fixture.AddReview("T-0310", "secondary", ReviewVerdict.ApproveWithNotes, null);
        fixture.AddReview("T-0310", "fallback", ReviewVerdict.Block, "head-1");
        fixture.AddReview("T-0310", "extra", ReviewVerdict.Insufficient, "head-1");
        fixture.Deliver("T-0310", number: 1, merged: true, url: "https://example.test/pr/1");

        fixture.SeedTask(
            "T-0311",
            TaskStatus.Review,
            reviewCount: 2,
            headSha: "head-2",
            createdAt: "2026-01-11T00:00:00Z");
        fixture.AddReview("T-0311", "primary", ReviewVerdict.Approve, "head-2");
        fixture.Deliver(
            "T-0311",
            number: 7,
            merged: false,
            url: "https://example.test/pr/7",
            checksState: "passing",
            checksTotal: 3,
            checksPassing: 2,
            checksFailing: 1,
            checksPending: 0,
            reviewState: "pending",
            approvals: 1,
            changesRequested: 0,
            mergeable: "true",
            mergeState: "clean");

        fixture.SeedTask(
            "T-0312",
            TaskStatus.Review,
            verifyRequired: true,
            headSha: "head-3",
            createdAt: "2026-01-12T00:00:00Z");
        fixture.Deliver("T-0312", number: null, merged: false);

        fixture.SeedTask(
            "T-0313",
            TaskStatus.Review,
            verifyRequired: true,
            headSha: "head-4",
            createdAt: "2026-01-13T00:00:00Z");
        fixture.AddReview("T-0313", "primary", ReviewVerdict.Approve, "head-4");
        fixture.AddVerification("T-0313", VerificationStatus.Pass, "head-4");

        fixture.SeedTask(
            "T-0314",
            TaskStatus.Review,
            verifyRequired: true,
            headSha: "head-5",
            createdAt: "2026-01-14T00:00:00Z");
        fixture.AddReview("T-0314", "primary", ReviewVerdict.Approve, "head-5");
        fixture.AddVerification("T-0314", VerificationStatus.Pass, null);

        fixture.SeedTask(
            "T-0315",
            TaskStatus.Review,
            verifyRequired: true,
            createdAt: "2026-01-15T00:00:00Z");
        fixture.AddReview("T-0315", "primary", ReviewVerdict.Block, null);
        fixture.AddVerification("T-0315", VerificationStatus.Pass, "any");

        fixture.SeedTask(
            "T-0316",
            TaskStatus.Review,
            verifyRequired: true,
            headSha: "head-7",
            createdAt: "2026-01-16T00:00:00Z");
        fixture.AddReview("T-0316", "primary", ReviewVerdict.Approve, "head-7");
        fixture.AddVerification("T-0316", VerificationStatus.Pass, "other");

        fixture.SeedTask(
            "T-0317",
            TaskStatus.Review,
            headSha: "head-8",
            createdAt: "2026-01-17T00:00:00Z");
        fixture.AddReview("T-0317", "primary", ReviewVerdict.Block, "head-8");
        fixture.AddReview("T-0317", "secondary", ReviewVerdict.Insufficient, "head-8");

        fixture.SeedTask(
            "T-0318",
            TaskStatus.Done,
            completedAt: "2026-01-20T00:00:00Z",
            createdAt: "2026-01-20T00:00:00Z");
        fixture.SeedTask(
            "T-0323",
            TaskStatus.Done,
            completedAt: "2026-01-19T00:00:00Z",
            createdAt: "2026-01-19T00:00:00Z");
        fixture.SeedTask(
            "T-0319",
            TaskStatus.Done,
            integratedAt: "2026-01-21T00:00:00Z",
            completedAt: "2026-01-21T00:00:00Z",
            createdAt: "2026-01-21T00:00:00Z");
        fixture.SeedTask("T-0320", TaskStatus.Backlog, acceptance: string.Empty, createdAt: "2026-01-22T00:00:00Z");
        fixture.SeedTask(
            "T-0321",
            TaskStatus.Blocked,
            blockedReason: "needs a decision",
            createdAt: "2026-01-23T00:00:00Z");
        fixture.SeedTask(
            "T-0324",
            TaskStatus.Blocked,
            blockedReason: "waiting on upstream",
            createdAt: "2026-01-23T12:00:00Z");
        fixture.SeedTask("T-0322", TaskStatus.Cancelled, createdAt: "2026-01-24T00:00:00Z");

        BoardStatus status = fixture.Board.StatusSummary();

        Assert.Equal(2, status.Counts.Backlog);
        Assert.Equal(5, status.Counts.Ready);
        Assert.Equal(3, status.Counts.Doing);
        Assert.Equal(8, status.Counts.Review);
        Assert.Equal(3, status.Counts.Done);
        Assert.Equal(2, status.Counts.Blocked);
        Assert.Equal(1, status.Counts.Cancelled);

        Assert.Equal("fixed", status.Wip.Mode);
        Assert.Equal(3, status.Wip.Doing);
        Assert.Equal(8, status.Wip.Max);
        Assert.Equal(8, status.Wip.Review);
        Assert.Equal(3, status.Wip.Load);
        Assert.Equal(8, status.Wip.MaxLoad);
        Assert.NotNull(status.Capacity);
        Assert.False(status.Capacity!.HardBlock);

        Assert.Equal(3, status.InFlight.Count);
        Assert.True(status.InFlight.Single(task => task.Id == "T-0300").LeaseExpired);
        Assert.False(status.InFlight.Single(task => task.Id == "T-0301").LeaseExpired);
        Assert.False(status.InFlight.Single(task => task.Id == "T-0325").LeaseExpired);
        Assert.Equal(["T-0300"], status.ExpiredLeases);

        Assert.Equal(5, status.ReviewsPending.Count);
        ReviewPendingTask verificationPending = status.ReviewsPending.Single(task => task.Id == "T-0312");
        Assert.Equal(0, verificationPending.Approvals);
        Assert.Equal(1, verificationPending.Required);
        Assert.False(verificationPending.Verified);
        Assert.True(verificationPending.VerifyRequired);
        Assert.Equal("head-3", verificationPending.HeadSha);
        Assert.True(status.ReviewsPending.Single(task => task.Id == "T-0315").Verified);
        Assert.DoesNotContain(status.ReviewsPending, task => task.Id == "T-0310");
        Assert.DoesNotContain(status.ReviewsPending, task => task.Id == "T-0313");
        Assert.DoesNotContain(status.ReviewsPending, task => task.Id == "T-0314");

        DeliveryPendingTask pendingDelivery = Assert.Single(status.DeliveryPending);
        Assert.Equal("T-0311", pendingDelivery.Id);
        Assert.Equal("https://example.test/pr/7", pendingDelivery.Url);
        Assert.Equal("passing", pendingDelivery.ChecksState);
        Assert.Equal(3, pendingDelivery.ChecksTotal);
        Assert.Equal(2, pendingDelivery.ChecksPassing);
        Assert.Equal(1, pendingDelivery.ChecksFailing);
        Assert.Equal(0, pendingDelivery.ChecksPending);
        Assert.Equal("pending", pendingDelivery.ReviewState);
        Assert.Equal(1, pendingDelivery.Approvals);
        Assert.Equal(0, pendingDelivery.ChangesRequested);
        Assert.Equal("true", pendingDelivery.Mergeable);
        Assert.Equal("clean", pendingDelivery.MergeState);

        Assert.Equal(4, status.Ready.Count);
        Assert.DoesNotContain(status.Ready, task => task.Id == "T-0305");
        Assert.True(status.Ready.Single(task => task.Id == "T-0302").Claimable);
        Assert.False(status.Ready.Single(task => task.Id == "T-0303").Claimable);
        Assert.False(status.Ready.Single(task => task.Id == "T-0304").Claimable);
        ReadyTask dependentReady = status.Ready.Single(task => task.Id == "T-0307");
        Assert.Equal(["T-0319"], dependentReady.Deps);
        Assert.True(dependentReady.Claimable);

        Assert.Equal(2, status.Blocked.Count);
        Assert.Equal("T-0321", status.Blocked.Single(task => task.Id == "T-0321").Id);
        Assert.Equal("needs a decision", status.Blocked.Single(task => task.Id == "T-0321").Reason);
        Assert.Equal("waiting on upstream", status.Blocked.Single(task => task.Id == "T-0324").Reason);

        Assert.Equal(2, status.DoneUnintegrated.Count);
        Assert.Contains(status.DoneUnintegrated, task => task.Id == "T-0318");
        Assert.Contains(status.DoneUnintegrated, task => task.Id == "T-0323");

        Assert.True(status.NeedsTick);
        Assert.Contains(status.Reasons, reason => reason.Contains("5 task(s) awaiting", StringComparison.Ordinal));
        Assert.Contains(status.Reasons, reason => reason.Contains("1 pull request(s)", StringComparison.Ordinal));
        Assert.Contains(status.Reasons, reason => reason.Contains("2 finished task(s)", StringComparison.Ordinal));
        Assert.Contains(status.Reasons, reason => reason.Contains("2 ready task(s)", StringComparison.Ordinal));
        Assert.Contains(status.Reasons, reason => reason.Contains("1 expired lease(s)", StringComparison.Ordinal));
    }

    [Fact]
    public void StatusSummaryReportsBacklogTasksThatNeedRefinementOnlyWhenIdle()
    {
        using var idle = new BoardFixture();
        idle.SeedTask("T-0400", TaskStatus.Backlog, acceptance: string.Empty);

        BoardStatus status = idle.Board.StatusSummary();
        Assert.Contains(
            status.Reasons,
            reason => reason.Contains("1 backlog task(s) lack acceptance criteria", StringComparison.Ordinal));

        using var full = new BoardFixture(wipDoing: 1);
        full.SeedTask("T-0401", TaskStatus.Backlog, acceptance: string.Empty);
        full.SeedTask("T-0402", TaskStatus.Doing, leaseUntil: "2999-01-01T00:00:00Z");

        BoardStatus busy = full.Board.StatusSummary();
        Assert.DoesNotContain(
            busy.Reasons,
            reason => reason.Contains("lack acceptance criteria", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------ board tasks

    [Fact]
    public void BoardTasksHydratesDependenciesReviewsDeliveriesAndLeases()
    {
        using var fixture = new BoardFixture();
        fixture.SeedTask("T-0500", TaskStatus.Ready, priority: 10, createdAt: "2026-01-01T00:00:00Z");
        fixture.SeedDependency("T-0500", "T-0501");
        fixture.SeedTask(
            "T-0501",
            TaskStatus.Done,
            priority: 15,
            integratedAt: "2026-01-02T00:00:00Z",
            createdAt: "2026-01-02T00:00:00Z");
        fixture.SeedTask(
            "T-0502",
            TaskStatus.Doing,
            priority: 20,
            leaseUntil: "2020-01-01T00:00:00Z",
            createdAt: "2026-01-03T00:00:00Z");
        fixture.SeedTask(
            "T-0503",
            TaskStatus.Doing,
            priority: 30,
            leaseUntil: "2999-01-01T00:00:00Z",
            createdAt: "2026-01-04T00:00:00Z");
        fixture.SeedTask("T-0504", TaskStatus.Doing, priority: 40, createdAt: "2026-01-05T00:00:00Z");
        fixture.SeedTask(
            "T-0505",
            TaskStatus.Review,
            priority: 50,
            headSha: "head",
            createdAt: "2026-01-06T00:00:00Z");
        fixture.AddReview("T-0505", "primary", ReviewVerdict.Approve, "head");
        fixture.Deliver("T-0505", number: 9, merged: true);
        fixture.SeedTask("T-0506", TaskStatus.Cancelled, priority: 60, createdAt: "2026-01-07T00:00:00Z");
        fixture.Archive("T-0506", TaskStatus.Cancelled);

        IReadOnlyList<BoardTask> tasks = fixture.Board.BoardTasks();

        Assert.Equal(6, tasks.Count);
        Assert.DoesNotContain(tasks, task => task.Id == "T-0506");
        Assert.Equal(["T-0501"], tasks.Single(task => task.Id == "T-0500").Deps);
        Assert.Equal(1, tasks.Single(task => task.Id == "T-0505").Approvals);
        Assert.Equal(9, tasks.Single(task => task.Id == "T-0505").Delivery!.PullRequestNumber);
        Assert.True(tasks.Single(task => task.Id == "T-0502").LeaseExpired);
        Assert.False(tasks.Single(task => task.Id == "T-0503").LeaseExpired);
        Assert.False(tasks.Single(task => task.Id == "T-0504").LeaseExpired);
        Assert.NotNull(tasks.Single(task => task.Id == "T-0501").IntegratedAt);
        Assert.Null(tasks.Single(task => task.Id == "T-0500").IntegratedAt);
    }

    [Fact]
    public void BoardTasksOnEmptyBoardReturnsNothing()
    {
        using var fixture = new BoardFixture();

        Assert.Empty(fixture.Board.BoardTasks());
    }

    [Theory]
    [InlineData("alpha,beta")]
    [InlineData("")]
    public void BoardTasksProjectsTheTagsAddedWithATask(string csv)
    {
        // Arrange
        var added = csv.Split(',', StringSplitOptions.RemoveEmptyEntries);
        using var fixture = new BoardFixture();
        _ = fixture.Board.AddTask(new AddTaskRequest { Title = "card", Tags = added });

        // Act
        IReadOnlyList<BoardTask> tasks = fixture.Board.BoardTasks();

        // Assert
        Assert.Equal(added, Assert.Single(tasks).Tags);
    }

    [Theory]
    [InlineData(TaskStatus.Done, true)]
    [InlineData(TaskStatus.Cancelled, true)]
    [InlineData(TaskStatus.Backlog, false)]
    [InlineData(TaskStatus.Ready, false)]
    [InlineData(TaskStatus.Doing, false)]
    [InlineData(TaskStatus.Review, false)]
    [InlineData(TaskStatus.Blocked, false)]
    public void GetTaskTreatsOnlyDoneAndCancelledDependenciesAsDone(
        TaskStatus dependencyStatus,
        bool expected)
    {
        // Arrange
        using var fixture = new BoardFixture();
        fixture.SeedTask("T-0800", TaskStatus.Ready);
        fixture.SeedDependency("T-0800", "T-0801");
        fixture.SeedTask("T-0801", dependencyStatus);

        // Act
        FleetTask dependent = fixture.Board.GetTask("T-0800");

        // Assert
        Assert.Equal(expected, dependent.DepsDone);
    }

    [Theory]
    [InlineData(TaskStatus.Done, true)]
    [InlineData(TaskStatus.Cancelled, true)]
    [InlineData(TaskStatus.Backlog, false)]
    [InlineData(TaskStatus.Ready, false)]
    [InlineData(TaskStatus.Doing, false)]
    [InlineData(TaskStatus.Review, false)]
    [InlineData(TaskStatus.Blocked, false)]
    public void StatusSummaryReportsReadyTasksClaimableOnlyWhenDependenciesAreSatisfied(
        TaskStatus dependencyStatus,
        bool expected)
    {
        // Arrange
        using var fixture = new BoardFixture();
        fixture.SeedTask("T-0810", TaskStatus.Ready);
        fixture.SeedDependency("T-0810", "T-0811");
        fixture.SeedTask("T-0811", dependencyStatus);

        // Act
        BoardStatus status = fixture.Board.StatusSummary();

        // Assert
        if (expected)
        {
            Assert.True(status.Ready.Single(task => task.Id == "T-0810").Claimable);
        }
        else
        {
            Assert.DoesNotContain(status.Ready, task => task.Id == "T-0810");
        }
    }

    [Fact]
    public void ListTasksTreatsCancelledDependenciesAsSatisfiedAndActiveOnesAsUnmet()
    {
        // Arrange
        using var fixture = new BoardFixture();
        fixture.SeedTask("T-0820", TaskStatus.Ready);
        fixture.SeedDependency("T-0820", "T-0821");
        fixture.SeedTask("T-0821", TaskStatus.Cancelled);
        fixture.SeedTask("T-0822", TaskStatus.Ready);
        fixture.SeedDependency("T-0822", "T-0823");
        fixture.SeedTask("T-0823", TaskStatus.Blocked);

        // Act
        IReadOnlyList<FleetTask> tasks = fixture.Board.ListTasks();

        // Assert
        Assert.True(tasks.Single(task => task.Id == "T-0820").DepsDone);
        Assert.False(tasks.Single(task => task.Id == "T-0822").DepsDone);
    }

    [Fact]
    public void ListTasksHydratesApprovalsVerificationAndFinishReadiness()
    {
        using var fixture = new BoardFixture();

        fixture.SeedTask(
            "T-0600",
            TaskStatus.Review,
            verifyRequired: true,
            headSha: "h1",
            createdAt: "2026-01-01T00:00:00Z");
        fixture.AddReview("T-0600", "primary", ReviewVerdict.Approve, "h1");
        fixture.AddVerification("T-0600", VerificationStatus.Pass, null);

        fixture.SeedTask(
            "T-0601",
            TaskStatus.Review,
            verifyRequired: true,
            headSha: "h2",
            createdAt: "2026-01-02T00:00:00Z");
        fixture.AddVerification("T-0601", VerificationStatus.Fail, "h2");

        fixture.SeedTask("T-0602", TaskStatus.Ready, createdAt: "2026-01-03T00:00:00Z");

        fixture.SeedTask(
            "T-0603",
            TaskStatus.Review,
            verifyRequired: true,
            headSha: "h3",
            createdAt: "2026-01-04T00:00:00Z");
        fixture.AddReview("T-0603", "primary", ReviewVerdict.Approve, "h3");
        fixture.AddVerification("T-0603", VerificationStatus.Pass, "other");

        fixture.SeedTask(
            "T-0604",
            TaskStatus.Review,
            verifyRequired: true,
            createdAt: "2026-01-05T00:00:00Z");
        fixture.AddReview("T-0604", "primary", ReviewVerdict.ApproveWithNotes, null);
        fixture.AddVerification("T-0604", VerificationStatus.Pass, "any");

        fixture.SeedTask(
            "T-0605",
            TaskStatus.Review,
            headSha: "h5",
            createdAt: "2026-01-06T00:00:00Z");
        fixture.AddReview("T-0605", "primary", ReviewVerdict.Block, "h5");

        fixture.SeedTask(
            "T-0606",
            TaskStatus.Review,
            headSha: "h6",
            createdAt: "2026-01-07T00:00:00Z");
        fixture.AddReview("T-0606", "primary", ReviewVerdict.Insufficient, "h6");

        fixture.SeedTask(
            "T-0607",
            TaskStatus.Review,
            headSha: "h7",
            createdAt: "2026-01-08T00:00:00Z");
        fixture.AddReview("T-0607", "primary", ReviewVerdict.Approve, "h7");

        fixture.SeedTask(
            "T-0608",
            TaskStatus.Doing,
            leaseUntil: "2020-01-01T00:00:00Z",
            createdAt: "2026-01-09T00:00:00Z");
        fixture.SeedTask(
            "T-0609",
            TaskStatus.Doing,
            leaseUntil: "2999-01-01T00:00:00Z",
            createdAt: "2026-01-10T00:00:00Z");

        IReadOnlyList<FleetTask> tasks = fixture.Board.ListTasks();

        FleetTask verified = tasks.Single(task => task.Id == "T-0600");
        Assert.Equal(1, verified.Approvals);
        Assert.True(verified.Verified);
        Assert.True(verified.CanFinish);

        FleetTask unapproved = tasks.Single(task => task.Id == "T-0601");
        Assert.Equal(0, unapproved.Approvals);
        Assert.False(unapproved.Verified);
        Assert.False(unapproved.CanFinish);

        Assert.False(tasks.Single(task => task.Id == "T-0602").CanFinish);

        FleetTask staleVerification = tasks.Single(task => task.Id == "T-0603");
        Assert.False(staleVerification.Verified);
        Assert.False(staleVerification.CanFinish);

        FleetTask unheaded = tasks.Single(task => task.Id == "T-0604");
        Assert.True(unheaded.Verified);
        Assert.True(unheaded.CanFinish);

        FleetTask blocked = tasks.Single(task => task.Id == "T-0605");
        Assert.Equal(0, blocked.Approvals);
        Assert.Equal(1, blocked.BlockCount);
        Assert.False(blocked.CanFinish);

        FleetTask insufficient = tasks.Single(task => task.Id == "T-0606");
        Assert.Equal(0, insufficient.Approvals);
        Assert.Equal(1, insufficient.ReviewTotal);
        Assert.False(insufficient.CanFinish);

        Assert.True(tasks.Single(task => task.Id == "T-0607").CanFinish);
        Assert.True(tasks.Single(task => task.Id == "T-0608").LeaseExpired);
        Assert.False(tasks.Single(task => task.Id == "T-0609").LeaseExpired);
        Assert.False(tasks.Single(task => task.Id == "T-0602").LeaseExpired);
    }

    // -------------------------------------------------------------- policies

    [Fact]
    public void RiskDefaultsMapEveryDefinedAndUndefinedRisk()
    {
        Assert.Equal((0, false), FleetBoard.RiskDefaults(TaskRisk.Trivial));
        Assert.Equal((1, false), FleetBoard.RiskDefaults(TaskRisk.Standard));
        Assert.Equal((2, true), FleetBoard.RiskDefaults(TaskRisk.Risky));
        Assert.Equal((1, false), FleetBoard.RiskDefaults((TaskRisk)99));
    }

    [Fact]
    public void RequireTaskReturnsTheEntityAndRejectsMissingIds()
    {
        using var fixture = new BoardFixture();
        fixture.SeedTask("T-0700", TaskStatus.Ready);
        using FleetDbContext database = fixture.Factory.Create();

        Assert.Equal("T-0700", FleetBoard.RequireTask(database, "T-0700").Id);

        FleetException error = Assert.Throws<FleetException>(() => FleetBoard.RequireTask(database, "T-9999"));
        Assert.Equal("unknown_task", error.Code);
    }

    [Fact]
    public void ValidateReadyRequiresAcceptanceAndRejectsLargeTasks()
    {
        FleetBoard.ValidateReady("done", TaskSize.Xs);

        FleetException missing = Assert.Throws<FleetException>(() => FleetBoard.ValidateReady("  ", TaskSize.S));
        Assert.Equal("not_refined", missing.Code);

        FleetException large = Assert.Throws<FleetException>(() => FleetBoard.ValidateReady("done", TaskSize.L));
        Assert.Equal("too_large", large.Code);
    }

    [Fact]
    public void ClaimReasonExplainsEveryBlocker()
    {
        CapacityPlan auto = Plan("auto", maxTasks: 4, maxLoad: 4, load: 0);
        FleetBoard.ActiveWork[] active = new[] { new FleetBoard.ActiveWork("T-0002", TaskSize.S, ["src/a.cs"]) };

        Assert.Equal(
            "status is doing",
            FleetBoard.ClaimReason("T-0001", TaskStatus.Doing, true, 0, TaskSize.S, [], [], auto, 3));
        Assert.Equal(
            "dependencies must be done or cancelled",
            FleetBoard.ClaimReason("T-0001", TaskStatus.Ready, false, 0, TaskSize.S, [], [], auto, 3));
        Assert.Equal(
            "retry limit reached",
            FleetBoard.ClaimReason("T-0001", TaskStatus.Ready, true, 3, TaskSize.S, [], [], auto, 3));
        Assert.Equal(
            "paused",
            FleetBoard.ClaimReason(
                "T-0001",
                TaskStatus.Ready,
                true,
                0,
                TaskSize.S,
                [],
                [],
                auto with { HardBlock = true, Reason = "paused" },
                3));

        Assert.Equal(
            "capacity limit reached (1/1)",
            FleetBoard.ClaimReason(
                "T-0001",
                TaskStatus.Ready,
                true,
                0,
                TaskSize.S,
                [],
                active,
                Plan("fixed", maxTasks: 1, maxLoad: 1, load: 1),
                3));
        Assert.Null(FleetBoard.ClaimReason(
            "T-0001",
            TaskStatus.Ready,
            true,
            0,
            TaskSize.S,
            [],
            active,
            Plan("fixed", maxTasks: 2, maxLoad: 2, load: 1),
            3));

        Assert.Null(FleetBoard.ClaimReason("T-0001", TaskStatus.Ready, true, 0, TaskSize.S, [], [], auto, 3));
        Assert.Equal(
            "capacity budget reached (load 4+2/4)",
            FleetBoard.ClaimReason(
                "T-0001",
                TaskStatus.Ready,
                true,
                0,
                TaskSize.M,
                [],
                active,
                auto with { Load = 4, MaxLoad = 4 },
                3));
        Assert.Null(FleetBoard.ClaimReason(
            "T-0001",
            TaskStatus.Ready,
            true,
            0,
            TaskSize.S,
            [],
            active,
            auto with { Load = 0, MaxLoad = 4 },
            3));

        Assert.Equal(
            "touches overlap with active task T-0002",
            FleetBoard.ClaimReason("T-0001", TaskStatus.Ready, true, 0, TaskSize.S, ["src"], active, auto, 3));
        Assert.Null(FleetBoard.ClaimReason(
            "T-0002",
            TaskStatus.Ready,
            true,
            0,
            TaskSize.S,
            ["src"],
            active,
            auto,
            3));
        Assert.Null(FleetBoard.ClaimReason(
            "T-0001",
            TaskStatus.Ready,
            true,
            0,
            TaskSize.S,
            ["docs"],
            active,
            auto,
            3));
    }

    [Fact]
    public void ClaimReasonInstanceOverloadUsesTheTaskState()
    {
        using var fixture = new BoardFixture();
        FleetTask task = fixture.Board.AddTask(new AddTaskRequest
        {
            Title = "ready",
            Acceptance = "done",
            Ready = true,
        });

        Assert.Null(fixture.Board.ClaimReason(task, [], Plan("fixed", maxTasks: 4, maxLoad: 4, load: 0)));
    }

    [Fact]
    public void ActiveWorkItemsReadsDoingTasksWithOrWithoutAnOwnedContext()
    {
        using var fixture = new BoardFixture();
        fixture.SeedTask("T-0800", TaskStatus.Doing, size: TaskSize.M, touchesJson: "[\"src/a.cs\"]");
        fixture.SeedTask("T-0801", TaskStatus.Ready, touchesJson: "[\"docs\"]");

        IReadOnlyList<FleetBoard.ActiveWork> owned = fixture.Board.ActiveWorkItems();
        FleetBoard.ActiveWork work = Assert.Single(owned);
        Assert.Equal("T-0800", work.Id);
        Assert.Equal(TaskSize.M, work.Size);
        Assert.Equal(["src/a.cs"], work.Touches);

        using FleetDbContext database = fixture.Factory.Create();
        Assert.Equal("T-0800", Assert.Single(fixture.Board.ActiveWorkItems(database)).Id);
    }

    [Fact]
    public void BacklogRefinementReasonRequiresIdleClaimableCapacity()
    {
        CapacityPlan plan = Plan("fixed", maxTasks: 4, maxLoad: 4, load: 0);

        Assert.False(FleetBoard.ShouldReportBacklogRefinement(0, 0, 0, plan));
        Assert.False(FleetBoard.ShouldReportBacklogRefinement(1, 1, 0, plan));
        Assert.False(FleetBoard.ShouldReportBacklogRefinement(1, 0, 0, plan with { HardBlock = true }));
        Assert.True(FleetBoard.ShouldReportBacklogRefinement(1, 0, 0, plan));
        Assert.True(FleetBoard.ShouldReportBacklogRefinement(1, 0, 1, plan with { Load = 0, MaxLoad = 4 }));
        Assert.False(FleetBoard.ShouldReportBacklogRefinement(1, 0, 1, plan with { Load = 4, MaxLoad = 4 }));
    }

    [Fact]
    public void WriteWithRetryRetriesBusyErrorsAndPropagatesOthers()
    {
        var calls = 0;
        Assert.Equal(7, FleetBoard.WriteWithRetry(TestClocks.Real(), () =>
        {
            calls++;
            return 7;
        }));
        Assert.Equal(1, calls);

        calls = 0;
        var value = FleetBoard.WriteWithRetry(TestClocks.Real(), () =>
        {
            calls++;
            if (calls < 3)
            {
                throw new SqliteException("busy", 5);
            }

            return 42;
        });
        Assert.Equal(42, value);
        Assert.Equal(3, calls);

        calls = 0;
        var databaseValue = FleetBoard.WriteWithRetry(TestClocks.Real(), () =>
        {
            calls++;
            if (calls == 1)
            {
                throw new DbUpdateException("busy", new SqliteException("locked", 6));
            }

            return 9;
        });
        Assert.Equal(9, databaseValue);

        calls = 0;
        var databaseBusy = FleetBoard.WriteWithRetry(TestClocks.Real(), () =>
        {
            calls++;
            if (calls == 1)
            {
                throw new DbUpdateException("busy", new SqliteException("busy", 5));
            }

            return 3;
        });
        Assert.Equal(3, databaseBusy);

        Assert.Throws<InvalidOperationException>(
            () => FleetBoard.WriteWithRetry<int>(TestClocks.Real(), () => throw new InvalidOperationException("boom")));
        Assert.Throws<DbUpdateException>(
            () => FleetBoard.WriteWithRetry<int>(TestClocks.Real(),
                () => throw new DbUpdateException("boom", new InvalidOperationException())));
        Assert.Throws<DbUpdateException>(
            () => FleetBoard.WriteWithRetry<int>(TestClocks.Real(),
                () => throw new DbUpdateException("boom", new SqliteException("constraint", 19))));
        Assert.Throws<SqliteException>(
            () => FleetBoard.WriteWithRetry<int>(TestClocks.Real(), () => throw new SqliteException("constraint", 19)));
    }

    [Fact]
    public void WriteWithRetryGivesUpAfterTheRetryBudget()
    {
        var calls = 0;
        SqliteException error = Assert.Throws<SqliteException>(() => FleetBoard.WriteWithRetry<int>(TestClocks.Real(), () =>
        {
            calls++;
            throw new SqliteException("busy", 5);
        }));

        Assert.Equal(5, error.SqliteErrorCode);
        Assert.Equal(8, calls);
    }

    [Fact]
    public void BoardExposesRootConfigDatabaseAndInternalCollaborators()
    {
        using var fixture = new BoardFixture(wipDoing: 3);

        Assert.Equal(fixture.Root, fixture.Board.Root);
        Assert.Equal(3, fixture.Board.Config.Wip.Doing);
        Assert.Equal(FleetRoot.BoardPath(fixture.Root), fixture.Board.DatabasePath);
        Assert.Equal(3, fixture.Board.Configuration.Wip.Doing);
        Assert.Equal(fixture.Board.DatabasePath, fixture.Board.Contexts.DatabasePath);
        using FleetDbContext context = fixture.Board.NewContext();
        Assert.NotNull(context);
        Assert.False(fixture.Board.HasRemote);
    }

    private static CapacityPlan Plan(string mode, int maxTasks, int maxLoad, int load) => new()
    {
        Mode = mode,
        MaxTasks = maxTasks,
        MaxLoad = maxLoad,
        Load = load,
        Reason = "capacity paused",
        Snapshot = new CapacitySnapshot
        {
            ProcessorCount = 1,
            MemoryBytes = 1,
            FreeDiskBytes = 1,
            TrackedFiles = 0,
        },
    };

    private sealed class BoardFixture : IDisposable
    {
        public BoardFixture(int wipDoing = 8, bool seedMeta = true)
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-board-coverage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Config = new FleetConfig { Wip = new WipConfig { Doing = wipDoing } };
            Config.Save(Root, TestFiles.FileSystem);
            Factory = new FleetDbContextFactory(Root, create: true);
            Factory.EnsureCreated();
            if (seedMeta)
            {
                using FleetDbContext database = Factory.Create();
                database.SetMeta("next_task", "1");
                database.SetMeta("current_iteration", "1");
                database.SaveChanges();
            }

            Board = TestBoards.Open(Root);
        }

        public string Root { get; }

        public FleetConfig Config { get; }

        public FleetDbContextFactory Factory { get; }

        public FleetBoard Board { get; }

        public void SeedTask(
            string id,
            TaskStatus status,
            string title = "task",
            string acceptance = "done",
            TaskSize size = TaskSize.S,
            TaskRisk risk = TaskRisk.Standard,
            int priority = 50,
            int reviewCount = 1,
            bool verifyRequired = false,
            string? headSha = null,
            int attempts = 0,
            string? leaseUntil = null,
            string? blockedReason = null,
            string? integratedAt = null,
            string? owner = null,
            string? ownerSession = null,
            string touchesJson = "[]",
            string? completedAt = null,
            string? parentId = null,
            string createdAt = "2026-01-01T00:00:00Z")
        {
            using FleetDbContext database = Factory.Create();
            database.Tasks.Add(new TaskEntity
            {
                Id = id,
                Title = title,
                Status = status,
                Priority = priority,
                Size = size,
                Risk = risk,
                ReviewCount = reviewCount,
                VerifyRequired = verifyRequired,
                Iteration = 1,
                Acceptance = acceptance,
                TouchesJson = touchesJson,
                ParentId = parentId,
                Owner = owner,
                OwnerSession = ownerSession,
                LeaseUntil = leaseUntil,
                HeadSha = headSha,
                Attempts = attempts,
                BlockedReason = blockedReason,
                IntegratedAt = integratedAt,
                CreatedAt = createdAt,
                UpdatedAt = createdAt,
                CompletedAt = completedAt,
            });
            database.SaveChanges();
        }

        public void SeedDependency(string taskId, string dependsOn)
        {
            using FleetDbContext database = Factory.Create();
            database.Dependencies.Add(new DependencyEntity { TaskId = taskId, DependsOn = dependsOn });
            database.SaveChanges();
        }

        public void AddReview(string taskId, string family, ReviewVerdict verdict, string? headSha)
        {
            using FleetDbContext database = Factory.Create();
            database.Reviews.Add(new ReviewEntity
            {
                TaskId = taskId,
                At = FleetTime.Format(DateTimeOffset.UtcNow),
                ModelFamily = family,
                Verdict = verdict,
                HeadSha = headSha,
            });
            database.SaveChanges();
        }

        public void AddVerification(string taskId, VerificationStatus status, string? headSha)
        {
            using FleetDbContext database = Factory.Create();
            database.Verifications.Add(new VerificationEntity
            {
                TaskId = taskId,
                At = FleetTime.Format(DateTimeOffset.UtcNow),
                Status = status,
                HeadSha = headSha,
            });
            database.SaveChanges();
        }

        public void AddEvent(string taskId, string kind)
        {
            using FleetDbContext database = Factory.Create();
            database.Events.Add(new EventEntity
            {
                TaskId = taskId,
                At = FleetTime.Format(DateTimeOffset.UtcNow),
                Kind = kind,
                Actor = "tester",
                DataJson = "{}",
            });
            database.SaveChanges();
        }

        public void Deliver(
            string taskId,
            int? number,
            bool merged,
            string? url = null,
            string checksState = "pending",
            int checksTotal = 0,
            int checksPassing = 0,
            int checksFailing = 0,
            int checksPending = 0,
            string reviewState = "pending",
            int approvals = 0,
            int changesRequested = 0,
            string? mergeable = null,
            string? mergeState = null)
        {
            _ = new FleetDeliveries(Root, TestClocks.Real(), TestFiles.FileSystem).Save(new DeliveryRecord
            {
                TaskId = taskId,
                Branch = $"fleet/{taskId}",
                PullRequestNumber = number,
                Url = url,
                Merged = merged,
                ChecksState = checksState,
                ChecksTotal = checksTotal,
                ChecksPassing = checksPassing,
                ChecksFailing = checksFailing,
                ChecksPending = checksPending,
                ReviewState = reviewState,
                Approvals = approvals,
                ChangesRequested = changesRequested,
                Mergeable = mergeable,
                MergeState = mergeState,
            });
        }

        public void Archive(string taskId, TaskStatus previousStatus)
        {
            _ = new FleetArchives(Root, TestClocks.Real(), TestFiles.FileSystem).Archive(taskId, previousStatus, "cleanup", "tester");
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
            catch (UnauthorizedAccessException)
            {
                // Best effort cleanup.
            }
        }
    }
}
