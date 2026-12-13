using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration tests for <see cref="FleetSyncService"/>. The board and sync
/// store are real (temp git repo plus SQLite); only the remote provider is a
/// narrow fake so no CLI or network is involved.
/// </summary>
public sealed class SyncCoverageTests
{
    [Fact]
    public void PlanWithoutInjectedProviderUsesDefaultAdapterForDisabledConfig()
    {
        using var repo = new TestRepo();

        var plan = TestBoards.SyncService(repo.Root, new SystemGitProbe()).Plan();

        Assert.Equal("github", plan.Provider);
        Assert.False(plan.Enabled);
        Assert.False(plan.Discovered);
        Assert.True(plan.RequiresConfirmation);
        Assert.Contains(plan.Warnings, warning => warning.Contains("sync is disabled", StringComparison.Ordinal));
    }

    [Fact]
    public void PlanMissingBoardReportsErrorAndSkipsSnapshot()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider
        {
            Board = new RemoteBoard
            {
                Provider = "github",
                Exists = false,
                Error = "remote exploded",
            },
        };

        var plan = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider).Plan(Config());

        Assert.False(plan.Discovered);
        Assert.True(plan.RequiresConfirmation);
        Assert.Contains("remote exploded", plan.Warnings);
        Assert.Contains(plan.Warnings, warning => warning.Contains("remote board is unavailable", StringComparison.Ordinal));
        Assert.Equal(0, provider.SnapshotCalls);
    }

    [Fact]
    public void PlanMissingBoardWithoutErrorUsesFallbackWarning()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider
        {
            Board = new RemoteBoard { Provider = "github", Exists = false },
        };

        var plan = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider).Plan(Config());

        Assert.False(plan.Discovered);
        Assert.Equal(["remote board is unavailable; no import or export is possible"], plan.Warnings);
        Assert.Equal(0, provider.SnapshotCalls);
    }

    [Fact]
    public void PlanEmptyRemoteBoardHasNoActions()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();

        var plan = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider).Plan(Config());

        Assert.True(plan.Discovered);
        Assert.Empty(plan.Actions);
        Assert.Empty(plan.Warnings);
        Assert.Equal(0, plan.RemoteCount);
        Assert.Equal(0, plan.LinkedCount);
    }

    [Fact]
    public void PlanCoversEveryLinkedItemOutcome()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        for (var index = 101; index <= 111; index++)
        {
            provider.Items.Add(Issue(index.ToString(System.Globalization.CultureInfo.InvariantCulture), $"issue {index}"));
        }

        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();

        var board = TestBoards.Open(repo.Root);
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        var links = store.LoadLinks();
        var taskIds = links.Links.ToDictionary(link => link.RemoteId, link => link.TaskId, StringComparer.Ordinal);

        provider.Items.RemoveAll(item => item.Id == "101");
        Replace(provider, "102", item => item with { IsPullRequest = true });
        Replace(provider, "103", item => item with { IsClosed = true });
        links.Links[Index(links, "104")] = links.Links[Index(links, "104")] with { TaskId = "T-9999" };
        Replace(provider, "105", item => item with { Status = "Done" });
        links.Links[Index(links, "106")] = links.Links[Index(links, "106")] with
        {
            LastFleetHash = null,
            LastRemoteHash = null,
        };
        _ = board.UpdateTask(taskIds["107"], new UpdateTaskRequest { Title = "local issue 107", Actor = "test" });
        Replace(provider, "107", item => item with { Title = "remote issue 107" });
        Replace(provider, "108", item => item with { Title = "remote issue 108" });
        _ = board.UpdateTask(taskIds["109"], new UpdateTaskRequest { Title = "local issue 109", Actor = "test" });
        SaveMergedDelivery(repo.Root, taskIds["110"]);
        Replace(provider, "110", item => item with { Status = "Done" });
        Replace(provider, "111", item => item with { Status = "  " });
        links.Links.Add(new SyncLink
        {
            TaskId = taskIds["101"],
            Provider = "gitlab",
            RemoteId = "999",
            Status = "active",
        });
        store.SaveLinks(links);

        var plan = service.Plan(Config() with { ImportNew = false, ExportNew = false });

        Assert.True(plan.Discovered);
        Assert.Equal(10, plan.RemoteCount);
        Assert.Equal(11, plan.LinkedCount);
        Assert.Contains(plan.Actions, action => action.Action == "remote_missing" && action.RemoteId == "101");
        Assert.Contains(
            plan.Actions,
            action => action.Action == "noop"
                      && action.RemoteId == "102"
                      && action.Reason.Contains("pull requests", StringComparison.Ordinal));
        Assert.Contains(
            plan.Actions,
            action => action.Action == "noop"
                      && action.RemoteId == "103"
                      && action.Reason.Contains("closed", StringComparison.Ordinal));
        Assert.Contains(
            plan.Actions,
            action => action.Action == "noop"
                      && action.RemoteId == "104"
                      && action.Reason.Contains("local task is missing", StringComparison.Ordinal));
        Assert.Contains(plan.Actions, action => action.Action == "conflict" && action.RemoteId == "105");
        Assert.Contains(
            plan.Actions,
            action => action.Action == "noop"
                      && action.RemoteId == "106"
                      && action.Reason.Contains("baseline pending", StringComparison.Ordinal));
        Assert.Contains(plan.Actions, action => action.Action == "conflict" && action.RemoteId == "107");
        Assert.Contains(plan.Actions, action => action.Action == "conflict" && action.RemoteId == "108");
        Assert.Contains(plan.Actions, action => action.Action == "export_local" && action.RemoteId == "109");
        Assert.Contains(plan.Actions, action => action.Action == "pull_remote" && action.RemoteId == "110");
        Assert.Contains(
            plan.Actions,
            action => action.Action == "noop" && action.RemoteId == "111" && action.Reason == "in sync");
        Assert.DoesNotContain(plan.Actions, action => action.RemoteId == "999");
        Assert.Empty(provider.Creates);
        Assert.Empty(provider.Updates);
    }

    [Fact]
    public void PlanImportModeImportsUnlinkedItemsAndDisablesExport()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("201", "linked issue"));
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config() with { Mode = "import" }, confirmed: true);
        _ = service.Now();

        var board = TestBoards.Open(repo.Root);
        var task = Assert.Single(board.ListTasks());
        _ = board.UpdateTask(task.Id, new UpdateTaskRequest { Title = "local change", Actor = "test" });
        provider.Items.Add(Issue("202", "unlinked issue"));
        provider.Items.Add(Issue("203", "unlinked pull request") with { IsPullRequest = true });
        provider.Items.Add(Issue("204", "unlinked closed issue") with { IsClosed = true });

        var plan = service.Plan(Config() with { Mode = "import", ImportNew = true, ExportNew = true });

        Assert.Contains(plan.Actions, action => action.Action == "import_to_backlog" && action.RemoteId == "202");
        Assert.DoesNotContain(plan.Actions, action => action.RemoteId == "203");
        Assert.DoesNotContain(plan.Actions, action => action.RemoteId == "204");
        Assert.Contains(
            plan.Actions,
            action => action.Action == "noop"
                      && action.RemoteId == "201"
                      && action.Reason.Contains("export is disabled by import mode", StringComparison.Ordinal));
        Assert.Contains(plan.Warnings, warning => warning.Contains("export is disabled by import mode", StringComparison.Ordinal));
        Assert.Contains(plan.Warnings, warning => warning.Contains("export_new is ignored", StringComparison.Ordinal));
    }

    [Fact]
    public void PlanExportModeListsOnlyEligibleUnlinkedTasks()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        var board = TestBoards.Open(repo.Root);
        var eligible = board.AddTask(new AddTaskRequest { Title = "eligible", Acceptance = "done" });
        var cancelled = board.AddTask(new AddTaskRequest { Title = "cancelled", Acceptance = "done" });
        _ = board.CancelTask(cancelled.Id, "obsolete");
        var archived = board.AddTask(new AddTaskRequest { Title = "archived", Acceptance = "done" });
        _ = board.CancelTask(archived.Id, "obsolete");
        _ = board.ArchiveTask(archived.Id, "finished");
        var done = board.AddTask(new AddTaskRequest { Title = "done", Acceptance = "done" });
        SetStatus(repo.Root, done.Id, TaskStatus.Done);
        var linked = board.AddTask(new AddTaskRequest { Title = "linked", Acceptance = "done" });
        provider.Items.Add(Issue("301", "linked issue"));
        new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem).SaveLinks(new SyncLinkBook
        {
            Links =
            [
                new SyncLink
                {
                    TaskId = linked.Id,
                    Provider = "github",
                    RemoteId = "301",
                    RemoteNumber = "301",
                    Status = "active",
                },
            ],
        });

        var plan = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider).Plan(Config() with
        {
            ImportNew = false,
            ExportNew = true,
            Mode = "export",
        });

        var exported = plan.Actions.Where(action => action.Action == "export_new").ToList();
        var exportedTask = Assert.Single(exported);
        Assert.Equal(eligible.Id, exportedTask.TaskId);
        Assert.DoesNotContain(exported, action => action.TaskId == cancelled.Id);
        Assert.DoesNotContain(exported, action => action.TaskId == archived.Id);
        Assert.DoesNotContain(exported, action => action.TaskId == done.Id);
        Assert.DoesNotContain(exported, action => action.TaskId == linked.Id);
        Assert.Contains(plan.Warnings, warning => warning.Contains("import is disabled by export mode", StringComparison.Ordinal));
    }

    [Fact]
    public void PlanWarnsWhenCloseRemoteOnDoneIsAcceptedButIgnored()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();

        var plan = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider).Plan(Config() with { CloseRemoteOnDone = true });

        Assert.Contains(plan.Warnings, warning => warning.Contains("close_remote_on_done", StringComparison.Ordinal));
    }

    [Fact]
    public void PlanConflictPolicyChangesReasonAndToleratesNull()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("410", "policy issue"));
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();
        var board = TestBoards.Open(repo.Root);
        var task = Assert.Single(board.ListTasks());
        _ = board.UpdateTask(task.Id, new UpdateTaskRequest { Title = "local change", Actor = "test" });
        Replace(provider, "410", item => item with { Title = "remote change" });

        var blocking = service.Plan(Config() with { ConflictPolicy = "block" });
        var blockingAction = Assert.Single(blocking.Actions, action => action.Action == "conflict");
        Assert.Contains("conflict_policy=block", blockingAction.Reason, StringComparison.Ordinal);
        Assert.Contains(blocking.Warnings, warning => warning.Contains("conflict_policy=block", StringComparison.Ordinal));

        var fallback = service.Plan(Config() with { ConflictPolicy = null! });
        var fallbackAction = Assert.Single(fallback.Actions, action => action.Action == "conflict");
        Assert.Contains("conflict_policy=skip", fallbackAction.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void StatusGroupsBlankLinkStatusAsActive()
    {
        using var repo = new TestRepo();
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        store.SaveLinks(new SyncLinkBook
        {
            Links =
            [
                new SyncLink { TaskId = "T-0001", Provider = "github", RemoteId = "1", Status = " " },
                new SyncLink { TaskId = "T-0002", Provider = "github", RemoteId = "2", Status = "conflict" },
            ],
        });

        var status = TestBoards.SyncService(repo.Root, new SystemGitProbe(), new FakeProvider()).Status();

        Assert.False(status.ConfigExists);
        Assert.Equal(2, status.LinkCount);
        Assert.Equal(1, status.ByStatus["active"]);
        Assert.Equal(1, status.ByStatus["conflict"]);
    }

    [Fact]
    public void EnableNormalizesProviderModeMappingAndPolicy()
    {
        using var repo = new TestRepo();
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), new FakeProvider());
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [" Backlog "] = " Inbox ",
            ["ready"] = "   ",
            ["doing"] = null!,
            ["  "] = "ignored",
        };

        var status = service.Enable(
            new FleetSyncConfig
            {
                Provider = " GitHub ",
                Mode = " PLAN ",
                Board = null!,
                Mapping = mapping,
                ConflictPolicy = null!,
            },
            confirmed: true);

        Assert.True(status.Config.Enabled);
        Assert.True(status.ConfigExists);
        Assert.Equal("github", status.Config.Provider);
        Assert.Equal("bidirectional", status.Config.Mode);
        Assert.Equal("skip", status.Config.ConflictPolicy);
        Assert.NotNull(status.Config.Board);
        Assert.Equal("Inbox", status.Config.Mapping["backlog"]);
        Assert.Equal("Todo", status.Config.Mapping["ready"]);
        Assert.Equal("In Progress", status.Config.Mapping["doing"]);
        Assert.Equal("Blocked", status.Config.Mapping["blocked"]);
        Assert.DoesNotContain(string.Empty, status.Config.Mapping.Keys);
    }

    [Fact]
    public void EnableFillsDefaultMappingForEmptyMappingAndBlankProvider()
    {
        using var repo = new TestRepo();
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), new FakeProvider());

        var status = service.Enable(
            Config() with
            {
                Provider = "  ",
                Mapping = [],
                ConflictPolicy = "skip",
            },
            confirmed: true);

        Assert.Equal("github", status.Config.Provider);
        Assert.Equal("bidirectional", status.Config.Mode);
        Assert.Equal(FleetSyncConfig.DefaultMapping().Count, status.Config.Mapping.Count);
        Assert.Equal("Todo", status.Config.Mapping["backlog"]);
        Assert.Equal("Done", status.Config.Mapping["done"]);
    }

    [Theory]
    [InlineData(null, "bidirectional")]
    [InlineData("", "bidirectional")]
    [InlineData("bidirectional", "bidirectional")]
    [InlineData("PLAN", "bidirectional")]
    [InlineData("pull", "import")]
    [InlineData("import", "import")]
    [InlineData("push", "export")]
    [InlineData("export", "export")]
    public void EnableAcceptsEveryModeAlias(string? mode, string expected)
    {
        using var repo = new TestRepo();
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), new FakeProvider());

        var status = service.Enable(Config() with { Mode = mode! }, confirmed: true);

        Assert.Equal(expected, status.Config.Mode);
    }

    [Fact]
    public void EnableRejectsUnsupportedProviderModeAndPolicy()
    {
        using var repo = new TestRepo();
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), new FakeProvider());

        var provider = Assert.Throws<FleetException>(() =>
            service.Enable(Config() with { Provider = "bitbucket" }, confirmed: true));
        Assert.Equal("sync_unsupported", provider.Code);

        var mode = Assert.Throws<FleetException>(() =>
            service.Enable(Config() with { Mode = "sideways" }, confirmed: true));
        Assert.Equal("invalid_params", mode.Code);

        var policy = Assert.Throws<FleetException>(() =>
            service.Enable(Config() with { ConflictPolicy = "warn" }, confirmed: true));
        Assert.Equal("invalid_params", policy.Code);

        Assert.False(File.Exists(FleetRoot.SyncConfigPath(repo.Root)));
    }

    [Fact]
    public void NowThrowsWhenSyncIsDisabled()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();

        var error = Assert.Throws<FleetException>(() => TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider).Now());

        Assert.Equal("sync_disabled", error.Code);
        Assert.Contains("sync is disabled", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, provider.SnapshotCalls);
    }

    [Fact]
    public async Task NowThrowsWhenAnotherProcessDisablesSyncWhileWaitingForTheLock()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        store.SaveConfig(Config() with { Enabled = true });
        using var syncLock = new HandshakeSyncLock(store);
        var service = TestBoards.SyncService(repo.Root, provider, syncLock, new SystemGitProbe());

        var pending = Task.Run(() => service.Now());
        Assert.True(syncLock.Waiting.Wait(TimeSpan.FromSeconds(30)), "sync never reached the lock handshake");

        store.SaveConfig(Config() with { Enabled = false });
        syncLock.Proceed.Set();

        var error = await Assert.ThrowsAsync<FleetException>(() => pending);
        Assert.Equal("sync_disabled", error.Code);
        Assert.Contains("another process", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, provider.SnapshotCalls);
    }

    [Fact]
    public void NowThrowsWhenRemoteBoardIsMissing()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);

        provider.Board = new RemoteBoard { Provider = "github", Exists = false };
        var fallback = Assert.Throws<FleetException>(() => service.Now());
        Assert.Equal("sync_board_missing", fallback.Code);
        Assert.Contains("remote board is unavailable", fallback.Message, StringComparison.Ordinal);

        provider.Board = new RemoteBoard { Provider = "github", Exists = false, Error = "no board here" };
        var explicitError = Assert.Throws<FleetException>(() => service.Now());
        Assert.Equal("sync_board_missing", explicitError.Code);
        Assert.Contains("no board here", explicitError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NowDryRunPlansWithoutWritingOrTakingTheLock()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("401", "remote dry run"));
        var board = TestBoards.Open(repo.Root);
        _ = board.AddTask(new AddTaskRequest { Title = "local dry run", Acceptance = "done" });
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config() with { ExportNew = true }, confirmed: true);

        using var held = new FileStream(
            FleetRoot.SyncLockPath(repo.Root),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);
        var result = service.Now(dryRun: true);

        Assert.Equal(1, result.Imported);
        Assert.Equal(1, result.Pushed);
        Assert.Contains(result.Actions, action => action.Action == "import_to_backlog");
        Assert.Contains(result.Actions, action => action.Action == "export_new");
        Assert.Single(board.ListTasks());
        Assert.Empty(provider.Creates);
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        Assert.Empty(store.LoadLinks().Links);
        Assert.Null(store.LoadState().LastRunAt);
    }

    [Fact]
    public void NowRecordsRemoteMissingOnceAndKeepsFleetTask()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("402", "about to vanish"));
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();
        provider.Items.Clear();
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        var dry = service.Now(dryRun: true);
        Assert.Contains(dry.Actions, action => action.Action == "remote_missing");
        Assert.Equal("active", Assert.Single(store.LoadLinks().Links).Status);

        var real = service.Now();
        Assert.Contains(real.Actions, action => action.Action == "remote_missing");
        Assert.Equal("remote_closed", Assert.Single(store.LoadLinks().Links).Status);
        var events = File.ReadAllLines(FleetRoot.SyncEventsPath(repo.Root));
        Assert.Single(events, line => line.Contains("\"kind\":\"remote_missing\"", StringComparison.Ordinal));

        _ = service.Now();
        Assert.Single(events, line => line.Contains("\"kind\":\"remote_missing\"", StringComparison.Ordinal));
        Assert.Single(TestBoards.Open(repo.Root).ListTasks());
    }

    [Fact]
    public void NowSkipsPullRequestsWithoutWriting()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("403", "becomes a pull request"));
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();
        Replace(provider, "403", item => item with { IsPullRequest = true });

        var result = service.Now();

        Assert.Contains(
            result.Actions,
            action => action.Action == "noop" && action.Reason.Contains("pull requests are not synced", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning.Contains("pull request", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(provider.Updates);
        Assert.Equal("active", Assert.Single(new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem).LoadLinks().Links).Status);
    }

    [Fact]
    public void NowMarksStaleLinkAndSkipsRepeatedly()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("404", "stale link"));
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        store.SaveLinks(new SyncLinkBook
        {
            Links =
            [
                new SyncLink { TaskId = "T-9999", Provider = "github", RemoteId = "404", RemoteNumber = "404" },
            ],
        });
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config() with { ImportNew = false }, confirmed: true);

        var dry = service.Now(dryRun: true);
        Assert.Contains(dry.Actions, action => action.Reason.Contains("local task is missing", StringComparison.Ordinal));
        Assert.Equal("active", Assert.Single(store.LoadLinks().Links).Status);

        _ = service.Now();
        Assert.Equal("stale", Assert.Single(store.LoadLinks().Links).Status);

        var repeated = service.Now();
        Assert.Contains(repeated.Actions, action => action.Reason.Contains("local task is missing", StringComparison.Ordinal));
        Assert.Equal("stale", Assert.Single(store.LoadLinks().Links).Status);
    }

    [Fact]
    public void NowEstablishesBaselineWithoutWritingAndRecordsBothHashes()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("405", "baseline issue"));
        var board = TestBoards.Open(repo.Root);
        var task = board.AddTask(new AddTaskRequest { Title = "baseline issue", Acceptance = "done" });
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        store.SaveLinks(new SyncLinkBook
        {
            Links =
            [
                new SyncLink { TaskId = task.Id, Provider = "github", RemoteId = "405", RemoteNumber = "405" },
                new SyncLink
                {
                    TaskId = task.Id,
                    Provider = "github",
                    RemoteId = "405",
                    RemoteNumber = "405",
                    LastFleetHash = "stale-fleet-hash",
                },
            ],
        });
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config() with { ImportNew = false }, confirmed: true);

        var dry = service.Now(dryRun: true);
        Assert.Equal(2, dry.Actions.Count(action => action.Reason.Contains("baseline established", StringComparison.Ordinal)));
        var untouched = store.LoadLinks().Links;
        Assert.Null(untouched[0].LastFleetHash);
        Assert.Equal("stale-fleet-hash", untouched[1].LastFleetHash);

        _ = service.Now();
        var linked = store.LoadLinks().Links;
        Assert.Equal(2, linked.Count);
        Assert.All(linked, link =>
        {
            Assert.False(string.IsNullOrWhiteSpace(link.LastFleetHash));
            Assert.False(string.IsNullOrWhiteSpace(link.LastRemoteHash));
            Assert.Equal("active", link.Status);
            Assert.NotNull(link.LastSyncedAt);
        });

        var settled = service.Now();
        Assert.Equal(2, settled.Actions.Count(action => action.Reason == "in sync"));
    }

    [Fact]
    public void NowPullsRemoteDoneWhenDeliveryIsMerged()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("406", "pull me"));
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();
        var task = Assert.Single(TestBoards.Open(repo.Root).ListTasks());
        SaveMergedDelivery(repo.Root, task.Id);
        Replace(provider, "406", item => item with { Status = "Done" });
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        var dry = service.Now(dryRun: true);
        Assert.Equal(1, dry.Pulled);
        Assert.Contains(dry.Actions, action => action.Action == "pull_remote");
        Assert.Equal("Todo", Assert.Single(store.LoadLinks().Links).RemoteColumn);

        var real = service.Now();
        Assert.Equal(1, real.Pulled);
        var link = Assert.Single(store.LoadLinks().Links);
        Assert.Equal("Done", link.RemoteColumn);
        Assert.Equal("active", link.Status);
        Assert.Empty(provider.Updates);
        var state = store.LoadState();
        Assert.NotNull(state.LastRunAt);
        Assert.Contains("pulled=1", state.LastResult, StringComparison.Ordinal);
    }

    [Fact]
    public void NowExportsDoneTaskAndConflictsWhenRemoteRenamesAfterwards()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("407", "done task"));
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();
        var task = Assert.Single(TestBoards.Open(repo.Root).ListTasks());
        SetStatus(repo.Root, task.Id, TaskStatus.Done);

        var pushed = service.Now();
        Assert.Equal(1, pushed.Pushed);
        var update = Assert.Single(provider.Updates);
        Assert.Equal("Done", update.Status);
        provider.Updates.Clear();

        Replace(provider, "407", item => item with { Title = "renamed remote" });
        var conflict = service.Now();
        Assert.Equal(1, conflict.Conflicts);
        Assert.Contains(
            conflict.Actions,
            action => action.Action == "conflict"
                      && action.Reason.Contains("remote changed while Fleet did not", StringComparison.Ordinal));
        Assert.Empty(provider.Updates);

        var plan = service.Plan(Config());
        Assert.Contains(
            plan.Actions,
            action => action.Action == "conflict" && action.RemoteId == "407");
    }

    [Fact]
    public void NowImportModeSkipsExportAndWarns()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("408", "import mode issue"));
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config() with { Mode = "import", ExportNew = true }, confirmed: true);
        _ = service.Now();
        var board = TestBoards.Open(repo.Root);
        var task = Assert.Single(board.ListTasks());
        _ = board.UpdateTask(task.Id, new UpdateTaskRequest { Title = "local change", Actor = "test" });

        var result = service.Now();

        Assert.Contains(
            result.Actions,
            action => action.Action == "noop"
                      && action.Reason.Contains("export is disabled by import mode", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning.Contains("export is disabled by import mode", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning.Contains("export_new is ignored", StringComparison.Ordinal));
        Assert.Empty(provider.Updates);
        Assert.Empty(provider.Creates);
    }

    [Fact]
    public void NowExportNewOnlyCreatesRemoteItemsForEligibleTasks()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("409", "linked issue"));
        var board = TestBoards.Open(repo.Root);
        var eligible = board.AddTask(new AddTaskRequest { Title = "eligible", Acceptance = "done" });
        var cancelled = board.AddTask(new AddTaskRequest { Title = "cancelled", Acceptance = "done" });
        _ = board.CancelTask(cancelled.Id, "obsolete");
        var archived = board.AddTask(new AddTaskRequest { Title = "archived", Acceptance = "done" });
        _ = board.CancelTask(archived.Id, "obsolete");
        _ = board.ArchiveTask(archived.Id, "finished");
        var done = board.AddTask(new AddTaskRequest { Title = "done", Acceptance = "done" });
        SetStatus(repo.Root, done.Id, TaskStatus.Done);
        var linked = board.AddTask(new AddTaskRequest { Title = "linked", Acceptance = "done" });
        new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem).SaveLinks(new SyncLinkBook
        {
            Links =
            [
                new SyncLink
                {
                    TaskId = linked.Id,
                    Provider = "github",
                    RemoteId = "409",
                    RemoteNumber = "409",
                    Status = "active",
                },
            ],
        });
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config() with { ImportNew = false, ExportNew = true, Mode = "export" }, confirmed: true);

        var result = service.Now();

        Assert.Equal(1, result.Pushed);
        var created = Assert.Single(provider.Creates);
        Assert.Equal(eligible.Title, created.Title);
        Assert.Equal("Todo", created.Status);
        var links = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem).LoadLinks().Links;
        Assert.Contains(links, link => link.TaskId == eligible.Id);
        Assert.Contains(links, link => link.TaskId == linked.Id);
        Assert.DoesNotContain(links, link => link.TaskId == cancelled.Id);
        Assert.DoesNotContain(links, link => link.TaskId == archived.Id);
        Assert.DoesNotContain(links, link => link.TaskId == done.Id);
    }

    [Fact]
    public void NowExportsCancelledLinkedTaskWithoutChangingRemoteColumn()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("411", "cancelled export"));
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();
        var task = Assert.Single(TestBoards.Open(repo.Root).ListTasks());
        _ = TestBoards.Open(repo.Root).CancelTask(task.Id, "obsolete");

        var result = service.Now();

        Assert.Equal(1, result.Pushed);
        var update = Assert.Single(provider.Updates);
        Assert.Equal("Todo", update.Status);
    }

    [Fact]
    public void DisableTurnsSyncOffAndRecordsEvent()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        var service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);

        var status = service.Disable();

        Assert.True(status.ConfigExists);
        Assert.False(status.Config.Enabled);
        Assert.Contains(
            "\"kind\":\"disable\"",
            File.ReadAllText(FleetRoot.SyncEventsPath(repo.Root)),
            StringComparison.Ordinal);
        Assert.Equal(0, provider.SnapshotCalls);
    }

    private static FleetSyncConfig Config() => new()
    {
        Enabled = false,
        Provider = "github",
        Mode = "bidirectional",
        Board = new SyncBoardRef
        {
            Owner = "acme",
            Repo = "repo",
            Number = 1,
            Name = "Fleet",
        },
        ImportNew = true,
    };

    private static RemoteItem Issue(string id, string title) => new()
    {
        Id = id,
        Number = id,
        Title = title,
        Body = "remote body " + id,
        Status = "Todo",
        Url = "https://github.com/acme/repo/issues/" + id,
    };

    private static int Index(SyncLinkBook links, string remoteId) =>
        links.Links.FindIndex(link => string.Equals(link.RemoteId, remoteId, StringComparison.Ordinal));

    private static void Replace(FakeProvider provider, string id, Func<RemoteItem, RemoteItem> change)
    {
        var index = provider.Items.FindIndex(item => string.Equals(item.Id, id, StringComparison.Ordinal));
        provider.Items[index] = change(provider.Items[index]);
    }

    private static void SetStatus(string root, string taskId, TaskStatus status)
    {
        using var database = new FleetDbContextFactory(root).Create();
        var entity = database.Tasks.Single(task => task.Id == taskId);
        entity.Status = status;
        entity.UpdatedAt = FleetTime.Format(DateTimeOffset.UtcNow);
        database.SaveChanges();
    }

    private static void SaveMergedDelivery(string root, string taskId) =>
        new FleetDeliveries(root, TestClocks.Real(), TestFiles.FileSystem).Save(new DeliveryRecord
        {
            TaskId = taskId,
            Branch = "fleet/" + taskId,
            BaseBranch = "main",
            PullRequestNumber = 7,
            Url = "https://example.test/pull/7",
            HeadSha = "abc123",
            ChecksState = "success",
            ReviewState = "approved",
            Approvals = 1,
            Mergeable = "MERGEABLE",
            Merged = true,
            MergedAt = "2026-12-10T00:00:00Z",
            MergeSha = "merge-sha",
        });

    private sealed class FakeProvider : IKanbanProvider
    {
        public string Name => "github";

        public RemoteBoard Board { get; set; } = new()
        {
            Provider = "github",
            Exists = true,
            Name = "Fleet",
            Url = "https://github.com/acme/repo",
            Owner = "acme",
            Repo = "acme/repo",
            Number = 1,
        };

        public List<RemoteItem> Items { get; } = [];

        public List<RemoteDraft> Updates { get; } = [];

        public List<RemoteDraft> Creates { get; } = [];

        public int SnapshotCalls { get; private set; }

        public RemoteBoard Discover(FleetSyncConfig config) => Board;

        public IReadOnlyList<RemoteItem> Snapshot(FleetSyncConfig config, RemoteBoard board)
        {
            SnapshotCalls++;
            return [.. Items];
        }

        public RemoteItem Create(FleetSyncConfig config, RemoteBoard board, RemoteDraft draft)
        {
            Creates.Add(draft);
            var item = new RemoteItem
            {
                Id = $"new-{Creates.Count}",
                Number = $"new-{Creates.Count}",
                Title = draft.Title,
                Body = draft.Body,
                Status = draft.Status,
                Labels = draft.Labels,
            };
            Items.Add(item);
            return item;
        }

        public void Update(FleetSyncConfig config, RemoteBoard board, RemoteItem item, RemoteDraft draft)
        {
            Updates.Add(draft);
            var index = Items.FindIndex(candidate => string.Equals(candidate.Id, item.Id, StringComparison.Ordinal));
            if (index >= 0)
            {
                Items[index] = Items[index] with
                {
                    Title = draft.Title,
                    Status = draft.Status,
                    Labels = draft.Labels,
                };
            }
        }
    }

    private sealed class HandshakeSyncLock(FleetSyncStore store) : ISyncLock, IDisposable
    {
        public ManualResetEventSlim Waiting { get; } = new();

        public ManualResetEventSlim Proceed { get; } = new();

        public IDisposable Acquire()
        {
            Waiting.Set();
            if (!Proceed.Wait(TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException("the lock handshake was never released");
            }

            return store.AcquireLock();
        }

        public void Dispose()
        {
            Waiting.Dispose();
            Proceed.Dispose();
        }
    }

    private sealed class TestRepo : IDisposable
    {
        public TestRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-sync-coverage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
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
