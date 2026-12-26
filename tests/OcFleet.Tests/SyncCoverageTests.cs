using System.Security.Cryptography;
using System.Text;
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

        SyncPlan plan = TestBoards.SyncService(repo.Root, new SystemGitProbe()).Plan();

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

        SyncPlan plan = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider).Plan(Config());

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

        SyncPlan plan = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider).Plan(Config());

        Assert.False(plan.Discovered);
        Assert.Equal(["remote board is unavailable; no import or export is possible"], plan.Warnings);
        Assert.Equal(0, provider.SnapshotCalls);
    }

    [Fact]
    public void PlanEmptyRemoteBoardHasNoActions()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();

        SyncPlan plan = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider).Plan(Config());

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

        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();

        FleetBoard board = TestBoards.Open(repo.Root);
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        SyncLinkBook links = store.LoadLinks();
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

        SyncPlan plan = service.Plan(Config() with { ImportNew = false, ExportNew = false });

        Assert.True(plan.Discovered);
        Assert.Equal(10, plan.RemoteCount);
        Assert.Equal(11, plan.LinkedCount);
        Assert.Contains(plan.Actions, action => IsAction(action, "remote_missing", "101"));
        Assert.Contains(plan.Actions, action => IsNoopContaining(action, "102", "pull requests"));
        Assert.Contains(plan.Actions, action => IsNoopContaining(action, "103", "closed"));
        Assert.Contains(plan.Actions, action => IsNoopContaining(action, "104", "local task is missing"));
        Assert.Contains(plan.Actions, action => IsAction(action, "conflict", "105"));
        Assert.Contains(plan.Actions, action => IsNoopContaining(action, "106", "baseline pending"));
        Assert.Contains(plan.Actions, action => IsAction(action, "conflict", "107"));
        Assert.Contains(plan.Actions, action => IsAction(action, "conflict", "108"));
        Assert.Contains(plan.Actions, action => IsAction(action, "export_local", "109"));
        Assert.Contains(plan.Actions, action => IsAction(action, "pull_remote", "110"));
        Assert.Contains(plan.Actions, action => IsNoopInSync(action, "111"));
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
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config() with { Mode = "import" }, confirmed: true);
        _ = service.Now();

        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = Assert.Single(board.ListTasks());
        _ = board.UpdateTask(task.Id, new UpdateTaskRequest { Title = "local change", Actor = "test" });
        provider.Items.Add(Issue("202", "unlinked issue"));
        provider.Items.Add(Issue("203", "unlinked pull request") with { IsPullRequest = true });
        provider.Items.Add(Issue("204", "unlinked closed issue") with { IsClosed = true });

        SyncPlan plan = service.Plan(Config() with { Mode = "import", ImportNew = true, ExportNew = true });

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
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask eligible = board.AddTask(new AddTaskRequest { Title = "eligible", Acceptance = "done" });
        FleetTask cancelled = board.AddTask(new AddTaskRequest { Title = "cancelled", Acceptance = "done" });
        _ = board.CancelTask(cancelled.Id, "obsolete");
        FleetTask archived = board.AddTask(new AddTaskRequest { Title = "archived", Acceptance = "done" });
        _ = board.CancelTask(archived.Id, "obsolete");
        _ = board.ArchiveTask(archived.Id, "finished");
        FleetTask done = board.AddTask(new AddTaskRequest { Title = "done", Acceptance = "done" });
        SetStatus(repo.Root, done.Id, TaskStatus.Done);
        FleetTask linked = board.AddTask(new AddTaskRequest { Title = "linked", Acceptance = "done" });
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

        SyncPlan plan = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider).Plan(Config() with
        {
            ImportNew = false,
            ExportNew = true,
            Mode = "export",
        });

        var exported = plan.Actions.Where(action => action.Action == "export_new").ToList();
        SyncAction exportedTask = Assert.Single(exported);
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

        SyncPlan plan = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider).Plan(Config() with { CloseRemoteOnDone = true });

        Assert.Contains(plan.Warnings, warning => warning.Contains("close_remote_on_done", StringComparison.Ordinal));
    }

    [Fact]
    public void PlanConflictPolicyChangesReasonAndToleratesNull()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("410", "policy issue"));
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = Assert.Single(board.ListTasks());
        _ = board.UpdateTask(task.Id, new UpdateTaskRequest { Title = "local change", Actor = "test" });
        Replace(provider, "410", item => item with { Title = "remote change" });

        SyncPlan blocking = service.Plan(Config() with { ConflictPolicy = "block" });
        SyncAction blockingAction = Assert.Single(blocking.Actions, action => action.Action == "conflict");
        Assert.Contains("conflict_policy=block", blockingAction.Reason, StringComparison.Ordinal);
        Assert.Contains(blocking.Warnings, warning => warning.Contains("conflict_policy=block", StringComparison.Ordinal));

        SyncPlan fallback = service.Plan(Config() with { ConflictPolicy = null! });
        SyncAction fallbackAction = Assert.Single(fallback.Actions, action => action.Action == "conflict");
        Assert.Contains("conflict_policy=skip", fallbackAction.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void PlanConflictsWhenRemoteDoneAndTaskIsAlreadyDoneWithoutDelivery()
    {
        // Arrange
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("606", "already done") with { Status = "Done" });
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "already done", Acceptance = "done" });
        SetStatus(repo.Root, task.Id, TaskStatus.Done);
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        SyncLink initial = ActiveLink(task.Id, "606", "already done", "already done") with
        {
            LastFleetHash = Hash("already done", "Done"),
        };
        store.SaveLinks(new SyncLinkBook { Links = [initial] });
        store.SaveConfig(Config() with { Enabled = true });
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);

        // Act
        SyncPlan plan = service.Plan(Config());

        // Assert
        SyncAction action = Assert.Single(plan.Actions, candidate => candidate.Action == "conflict");
        Assert.Equal("606", action.RemoteId);
        Assert.Contains("remote changed while Fleet did not", action.Reason, StringComparison.Ordinal);
        Assert.Empty(provider.Updates);
        Assert.Empty(provider.Creates);
        SyncLink persisted = Assert.Single(store.LoadLinks().Links);
        Assert.Equal("active", persisted.Status);
        Assert.Equal(initial.LastRemoteHash, persisted.LastRemoteHash);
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

        SyncStatus status = TestBoards.SyncService(repo.Root, new SystemGitProbe(), new FakeProvider()).Status();

        Assert.False(status.ConfigExists);
        Assert.Equal(2, status.LinkCount);
        Assert.Equal(1, status.ByStatus["active"]);
        Assert.Equal(1, status.ByStatus["conflict"]);
    }

    [Fact]
    public void EnableNormalizesProviderModeMappingAndPolicy()
    {
        using var repo = new TestRepo();
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), new FakeProvider());
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [" Backlog "] = " Inbox ",
            ["ready"] = "   ",
            ["doing"] = null!,
            ["  "] = "ignored",
        };

        SyncStatus status = service.Enable(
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
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), new FakeProvider());

        SyncStatus status = service.Enable(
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
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), new FakeProvider());

        SyncStatus status = service.Enable(Config() with { Mode = mode! }, confirmed: true);

        Assert.Equal(expected, status.Config.Mode);
    }

    [Fact]
    public void EnableRejectsUnsupportedProviderModeAndPolicy()
    {
        using var repo = new TestRepo();
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), new FakeProvider());

        FleetException provider = Assert.Throws<FleetException>(() =>
            service.Enable(Config() with { Provider = "bitbucket" }, confirmed: true));
        Assert.Equal("sync_unsupported", provider.Code);

        FleetException mode = Assert.Throws<FleetException>(() =>
            service.Enable(Config() with { Mode = "sideways" }, confirmed: true));
        Assert.Equal("invalid_params", mode.Code);

        FleetException policy = Assert.Throws<FleetException>(() =>
            service.Enable(Config() with { ConflictPolicy = "warn" }, confirmed: true));
        Assert.Equal("invalid_params", policy.Code);

        Assert.False(File.Exists(FleetRoot.SyncConfigPath(repo.Root)));
    }

    [Fact]
    public void NowThrowsWhenSyncIsDisabled()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();

        FleetException error = Assert.Throws<FleetException>(() => TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider).Now());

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
        FleetSyncService service = TestBoards.SyncService(repo.Root, provider, syncLock, new SystemGitProbe());

        Task<SyncRunResult> pending = Task.Run(() => service.Now());
        Assert.True(syncLock.Waiting.Wait(TimeSpan.FromSeconds(30)), "sync never reached the lock handshake");

        store.SaveConfig(Config() with { Enabled = false });
        syncLock.Proceed.Set();

        FleetException error = await Assert.ThrowsAsync<FleetException>(() => pending);
        Assert.Equal("sync_disabled", error.Code);
        Assert.Contains("another process", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, provider.SnapshotCalls);
    }

    [Fact]
    public void NowThrowsWhenRemoteBoardIsMissing()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);

        provider.Board = new RemoteBoard { Provider = "github", Exists = false };
        FleetException fallback = Assert.Throws<FleetException>(() => service.Now());
        Assert.Equal("sync_board_missing", fallback.Code);
        Assert.Contains("remote board is unavailable", fallback.Message, StringComparison.Ordinal);

        provider.Board = new RemoteBoard { Provider = "github", Exists = false, Error = "no board here" };
        FleetException explicitError = Assert.Throws<FleetException>(() => service.Now());
        Assert.Equal("sync_board_missing", explicitError.Code);
        Assert.Contains("no board here", explicitError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NowDryRunPlansWithoutWritingOrTakingTheLock()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("401", "remote dry run"));
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = board.AddTask(new AddTaskRequest { Title = "local dry run", Acceptance = "done" });
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config() with { ExportNew = true }, confirmed: true);

        using var held = new FileStream(
            FleetRoot.SyncLockPath(repo.Root),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);
        SyncRunResult result = service.Now(dryRun: true);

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
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();
        provider.Items.Clear();
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        SyncRunResult dry = service.Now(dryRun: true);
        Assert.Contains(dry.Actions, action => action.Action == "remote_missing");
        Assert.Equal("active", Assert.Single(store.LoadLinks().Links).Status);

        SyncRunResult real = service.Now();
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
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();
        Replace(provider, "403", item => item with { IsPullRequest = true });

        SyncRunResult result = service.Now();

        Assert.Contains(
            result.Actions,
            action => action.Action == "noop" && action.Reason.Contains("pull requests are not synced", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning.Contains("pull request", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(provider.Updates);
        Assert.Equal("active", Assert.Single(new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem).LoadLinks().Links).Status);
    }

    [Fact]
    public void NowImportModeSkipsExportAndWarns()
    {
        // Arrange
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("501", "remote title"));
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "local title", Acceptance = "done" });
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        SyncLink initial = ActiveLink(task.Id, "501", "old title", "remote title");
        store.SaveLinks(new SyncLinkBook { Links = [initial] });
        store.SaveConfig(Config() with { Enabled = true, Mode = "import", ExportNew = true });
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);

        // Act
        SyncRunResult result = service.Now();

        // Assert
        Assert.Contains(
            result.Actions,
            action => action.Action == "noop"
                      && action.TaskId == task.Id
                      && action.Reason.Contains("export is disabled by import mode", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning.Contains("export is disabled by import mode", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning.Contains("export_new is ignored", StringComparison.Ordinal));
        Assert.Empty(provider.Updates);
        Assert.Empty(provider.Creates);
        SyncLink persisted = Assert.Single(store.LoadLinks().Links);
        Assert.Equal("active", persisted.Status);
        Assert.Equal(initial.LastFleetHash, persisted.LastFleetHash);
        Assert.Equal(initial.LastRemoteHash, persisted.LastRemoteHash);
        Assert.Equal("Todo", persisted.RemoteColumn);
        SyncState state = store.LoadState();
        Assert.NotNull(state.LastRunAt);
        Assert.Equal("imported=0 pushed=0 pulled=0 conflicts=0 skipped=1", state.LastResult);
    }

    [Fact]
    public void NowExportNewCreatesOnlyEligibleRemoteItems()
    {
        // Arrange
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("409", "linked"));
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask eligible = board.AddTask(new AddTaskRequest { Title = "eligible", Acceptance = "done" });
        FleetTask cancelled = board.AddTask(new AddTaskRequest { Title = "cancelled", Acceptance = "done" });
        _ = board.CancelTask(cancelled.Id, "obsolete");
        FleetTask done = board.AddTask(new AddTaskRequest { Title = "done", Acceptance = "done" });
        SetStatus(repo.Root, done.Id, TaskStatus.Done);
        FleetTask linked = board.AddTask(new AddTaskRequest { Title = "linked", Acceptance = "done" });
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        SyncLink linkedLink = ActiveLink(linked.Id, "409", "linked", "linked");
        store.SaveLinks(new SyncLinkBook { Links = [linkedLink] });
        store.SaveConfig(Config() with { Enabled = true, ImportNew = false, ExportNew = true, Mode = "export" });
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);

        // Act
        SyncRunResult result = service.Now();

        // Assert
        Assert.Equal(1, result.Pushed);
        RemoteDraft created = Assert.Single(provider.Creates);
        Assert.Equal(eligible.Title, created.Title);
        Assert.Equal("Todo", created.Status);
        Assert.Empty(provider.Updates);
        List<SyncLink> links = store.LoadLinks().Links;
        SyncLink createdLink = Assert.Single(links, link => link.TaskId == eligible.Id);
        Assert.Equal("new-1", createdLink.RemoteId);
        Assert.Equal("github", createdLink.Provider);
        Assert.Equal("Todo", createdLink.RemoteColumn);
        Assert.Equal("active", createdLink.Status);
        Assert.Equal(Hash("eligible", "Todo"), createdLink.LastFleetHash);
        Assert.Equal(Hash("eligible", "Todo"), createdLink.LastRemoteHash);
        Assert.NotNull(createdLink.LastSyncedAt);
        Assert.DoesNotContain(links, link => link.TaskId == cancelled.Id);
        Assert.DoesNotContain(links, link => link.TaskId == done.Id);
        SyncLink persistedLinked = Assert.Single(links, link => link.TaskId == linked.Id);
        Assert.Equal(linkedLink.LastFleetHash, persistedLinked.LastFleetHash);
        Assert.Equal(linkedLink.LastRemoteHash, persistedLinked.LastRemoteHash);
        Assert.Equal("active", persistedLinked.Status);
        SyncState state = store.LoadState();
        Assert.NotNull(state.LastRunAt);
        Assert.Equal("imported=0 pushed=1 pulled=0 conflicts=0 skipped=2", state.LastResult);
    }

    [Theory]
    [InlineData(true, "active", "active")]
    [InlineData(false, "active", "stale")]
    [InlineData(false, "stale", "stale")]
    public void NowMarksStaleLinkOnce(bool dryRun, string initialStatus, string expectedStatus)
    {
        // Arrange
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("404", "stale link"));
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        store.SaveLinks(new SyncLinkBook
        {
            Links =
            [
                new SyncLink
                {
                    TaskId = "T-9999",
                    Provider = "github",
                    RemoteId = "404",
                    RemoteNumber = "404",
                    Status = initialStatus,
                },
            ],
        });
        store.SaveConfig(Config() with { Enabled = true, ImportNew = false });
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);

        // Act
        SyncRunResult result = service.Now(dryRun);

        // Assert
        Assert.Contains(
            result.Actions,
            action => action.Action == "noop"
                      && action.Reason.Contains("local task is missing", StringComparison.Ordinal));
        Assert.Empty(provider.Updates);
        Assert.Empty(provider.Creates);
        SyncLink persisted = Assert.Single(store.LoadLinks().Links);
        Assert.Equal(expectedStatus, persisted.Status);
        Assert.Equal("T-9999", persisted.TaskId);
        SyncState state = store.LoadState();
        if (dryRun)
        {
            Assert.Null(state.LastRunAt);
            Assert.Null(state.LastResult);
        }
        else
        {
            Assert.NotNull(state.LastRunAt);
            Assert.Equal("imported=0 pushed=0 pulled=0 conflicts=0 skipped=1", state.LastResult);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NowPullsRemoteDoneOnlyWhenDeliveryIsMerged(bool dryRun)
    {
        // Arrange
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("601", "pull me") with { Status = "Done" });
        provider.Items.Add(Issue("602", "blocked me") with { Status = "Done" });
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask merged = board.AddTask(new AddTaskRequest { Title = "pull me", Acceptance = "done" });
        FleetTask unmerged = board.AddTask(new AddTaskRequest { Title = "blocked me", Acceptance = "done" });
        SaveDelivery(repo.Root, merged.Id, merged: true);
        SaveDelivery(repo.Root, unmerged.Id, merged: false);
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        SyncLink mergedLink = ActiveLink(merged.Id, "601", "pull me", "pull me");
        SyncLink unmergedLink = ActiveLink(unmerged.Id, "602", "blocked me", "blocked me");
        store.SaveLinks(new SyncLinkBook { Links = [mergedLink, unmergedLink] });
        store.SaveConfig(Config() with { Enabled = true });
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);

        // Act
        SyncRunResult result = service.Now(dryRun);

        // Assert
        Assert.Equal(1, result.Pulled);
        Assert.Equal(1, result.Conflicts);
        Assert.Contains(result.Actions, action => action.Action == "pull_remote" && action.TaskId == merged.Id);
        Assert.Contains(result.Actions, action => action.Action == "conflict" && action.TaskId == unmerged.Id);
        Assert.Empty(provider.Updates);
        Assert.Empty(provider.Creates);
        List<SyncLink> links = store.LoadLinks().Links;
        if (dryRun)
        {
            Assert.Equal([mergedLink, unmergedLink], links);
            SyncState state = store.LoadState();
            Assert.Null(state.LastRunAt);
            Assert.Null(state.LastResult);
            Assert.Equal(0, state.Conflicts);
        }
        else
        {
            SyncLink pulled = Assert.Single(links, link => link.TaskId == merged.Id);
            Assert.Equal("active", pulled.Status);
            Assert.Equal("Done", pulled.RemoteColumn);
            Assert.Equal(mergedLink.LastFleetHash, pulled.LastFleetHash);
            Assert.Equal(Hash("pull me", "Done"), pulled.LastRemoteHash);
            Assert.NotNull(pulled.LastSyncedAt);
            SyncLink conflicted = Assert.Single(links, link => link.TaskId == unmerged.Id);
            Assert.Equal("conflict", conflicted.Status);
            Assert.Equal("Done", conflicted.RemoteColumn);
            Assert.Equal(unmergedLink.LastFleetHash, conflicted.LastFleetHash);
            Assert.Equal(unmergedLink.LastRemoteHash, conflicted.LastRemoteHash);
            Assert.Null(conflicted.LastSyncedAt);
            SyncState state = store.LoadState();
            Assert.NotNull(state.LastRunAt);
            Assert.Equal(1, state.Conflicts);
            Assert.Equal("imported=0 pushed=0 pulled=1 conflicts=1 skipped=0", state.LastResult);
        }
    }

    [Fact]
    public void NowConflictsWhenOnlyRemoteChanged()
    {
        // Arrange
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("603", "remote changed"));
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "local title", Acceptance = "done" });
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        SyncLink initial = ActiveLink(task.Id, "603", "local title", "original remote");
        store.SaveLinks(new SyncLinkBook { Links = [initial] });
        store.SaveConfig(Config() with { Enabled = true });
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);

        // Act
        SyncRunResult result = service.Now();

        // Assert
        Assert.Equal(1, result.Conflicts);
        Assert.Contains(
            result.Actions,
            action => action.Action == "conflict"
                      && action.TaskId == task.Id
                      && action.Reason.Contains("remote changed while Fleet did not", StringComparison.Ordinal));
        Assert.Empty(provider.Updates);
        Assert.Empty(provider.Creates);
        SyncLink persisted = Assert.Single(store.LoadLinks().Links);
        Assert.Equal("conflict", persisted.Status);
        Assert.Equal("Todo", persisted.RemoteColumn);
        Assert.Equal(initial.LastFleetHash, persisted.LastFleetHash);
        Assert.Equal(initial.LastRemoteHash, persisted.LastRemoteHash);
        Assert.Null(persisted.LastSyncedAt);
        SyncState state = store.LoadState();
        Assert.Equal(1, state.Conflicts);
        Assert.Equal("imported=0 pushed=0 pulled=0 conflicts=1 skipped=0", state.LastResult);
        Assert.Contains(
            File.ReadAllLines(FleetRoot.SyncEventsPath(repo.Root)),
            line => line.Contains("\"kind\":\"conflict\"", StringComparison.Ordinal)
                    && line.Contains("remote changed while Fleet did not", StringComparison.Ordinal));
    }

    [Fact]
    public void NowExportsCancelledLinkedTaskWithoutChangingRemoteColumn()
    {
        // Arrange
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("604", "cancelled export"));
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "cancelled export", Acceptance = "done" });
        _ = board.CancelTask(task.Id, "obsolete");
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        SyncLink initial = ActiveLink(task.Id, "604", "cancelled export", "cancelled export");
        store.SaveLinks(new SyncLinkBook { Links = [initial] });
        store.SaveConfig(Config() with { Enabled = true });
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);

        // Act
        SyncRunResult result = service.Now();

        // Assert
        Assert.Equal(1, result.Pushed);
        Assert.Equal(0, result.Conflicts);
        RemoteDraft update = Assert.Single(provider.Updates);
        Assert.Equal("cancelled export", update.Title);
        Assert.Equal("Todo", update.Status);
        SyncLink persisted = Assert.Single(store.LoadLinks().Links);
        Assert.Equal("active", persisted.Status);
        Assert.Equal("Todo", persisted.RemoteColumn);
        Assert.Equal(Hash("cancelled export", ""), persisted.LastFleetHash);
        Assert.Equal(Hash("cancelled export", "Todo"), persisted.LastRemoteHash);
        Assert.NotNull(persisted.LastSyncedAt);
        SyncState state = store.LoadState();
        Assert.Equal("imported=0 pushed=1 pulled=0 conflicts=0 skipped=0", state.LastResult);
    }

    [Fact]
    public void NowDryRunExportLocalLeavesRemoteAndLinksUnchanged()
    {
        // Arrange
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("609", "dry export"));
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "dry export", Acceptance = "done" });
        _ = board.CancelTask(task.Id, "obsolete");
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        SyncLink initial = ActiveLink(task.Id, "609", "dry export", "dry export");
        store.SaveLinks(new SyncLinkBook { Links = [initial] });
        store.SaveConfig(Config() with { Enabled = true });
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);

        // Act
        SyncRunResult result = service.Now(dryRun: true);

        // Assert
        Assert.Equal(1, result.Pushed);
        Assert.Contains(
            result.Actions,
            action => action.Action == "export_local" && action.TaskId == task.Id);
        Assert.Empty(provider.Updates);
        Assert.Equal([initial], store.LoadLinks().Links);
        SyncState state = store.LoadState();
        Assert.Null(state.LastRunAt);
        Assert.Null(state.LastResult);
        Assert.Equal(0, state.Conflicts);
    }

    [Fact]
    public void NowExportsLinkedTaskWithMappedStatus()
    {
        // Arrange
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("607", "done export"));
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "done export", Acceptance = "done" });
        SetStatus(repo.Root, task.Id, TaskStatus.Done);
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        SyncLink initial = ActiveLink(task.Id, "607", "done export", "done export");
        store.SaveLinks(new SyncLinkBook { Links = [initial] });
        store.SaveConfig(Config() with { Enabled = true });
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);

        // Act
        SyncRunResult result = service.Now();

        // Assert
        Assert.Equal(1, result.Pushed);
        RemoteDraft update = Assert.Single(provider.Updates);
        Assert.Equal("Done", update.Status);
        SyncLink persisted = Assert.Single(store.LoadLinks().Links);
        Assert.Equal("active", persisted.Status);
        Assert.Equal("Done", persisted.RemoteColumn);
        Assert.Equal(Hash("done export", "Done"), persisted.LastFleetHash);
        Assert.Equal(Hash("done export", "Done"), persisted.LastRemoteHash);
        Assert.NotNull(persisted.LastSyncedAt);
        SyncState state = store.LoadState();
        Assert.Equal("imported=0 pushed=1 pulled=0 conflicts=0 skipped=0", state.LastResult);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NowEstablishesBaselineWithoutWritingAndPersistsHashes(bool dryRun)
    {
        // Arrange
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("605", "baseline issue"));
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "baseline issue", Acceptance = "done" });
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        store.SaveLinks(new SyncLinkBook
        {
            Links =
            [
                new SyncLink
                {
                    TaskId = task.Id,
                    Provider = "github",
                    RemoteId = "605",
                    RemoteNumber = "605",
                    Status = "active",
                    LastFleetHash = "stale-fleet-hash",
                },
            ],
        });
        store.SaveConfig(Config() with { Enabled = true, ImportNew = false });
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);

        // Act
        SyncRunResult result = service.Now(dryRun);

        // Assert
        Assert.Contains(
            result.Actions,
            action => action.Action == "noop"
                      && action.TaskId == task.Id
                      && action.Reason == "baseline established; no write");
        Assert.Empty(provider.Updates);
        Assert.Empty(provider.Creates);
        SyncLink persisted = Assert.Single(store.LoadLinks().Links);
        Assert.Equal("active", persisted.Status);
        if (dryRun)
        {
            Assert.Equal("stale-fleet-hash", persisted.LastFleetHash);
            Assert.Null(persisted.LastRemoteHash);
            Assert.Null(persisted.LastSyncedAt);
            SyncState state = store.LoadState();
            Assert.Null(state.LastRunAt);
            Assert.Null(state.LastResult);
        }
        else
        {
            Assert.Equal(Hash("baseline issue", "Todo"), persisted.LastFleetHash);
            Assert.Equal(Hash("baseline issue", "Todo"), persisted.LastRemoteHash);
            Assert.Equal("Todo", persisted.RemoteColumn);
            Assert.NotNull(persisted.LastSyncedAt);
            SyncState state = store.LoadState();
            Assert.NotNull(state.LastRunAt);
            Assert.Equal("imported=0 pushed=0 pulled=0 conflicts=0 skipped=1", state.LastResult);
        }
    }

    [Fact]
    public void DisableTurnsSyncOffAndRecordsEvent()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);

        SyncStatus status = service.Disable();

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
        using FleetDbContext database = new FleetDbContextFactory(root).Create();
        TaskEntity entity = database.Tasks.Single(task => task.Id == taskId);
        entity.Status = status;
        entity.UpdatedAt = FleetTime.Format(DateTimeOffset.UtcNow);
        database.SaveChanges();
    }

    private static string Hash(string title, string column)
    {
        var text = $"{title.Trim()}\u001f{SyncMapping.Normalize(column)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static SyncLink ActiveLink(string taskId, string remoteId, string localTitle, string remoteTitle) => new()
    {
        TaskId = taskId,
        Provider = "github",
        RemoteId = remoteId,
        RemoteNumber = remoteId,
        RemoteColumn = "Todo",
        Status = "active",
        LastFleetHash = Hash(localTitle, "Todo"),
        LastRemoteHash = Hash(remoteTitle, "Todo"),
    };

    private static void SaveMergedDelivery(string root, string taskId) => SaveDelivery(root, taskId, merged: true);

    private static void SaveDelivery(string root, string taskId, bool merged) =>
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
            Merged = merged,
            MergedAt = merged ? "2026-12-10T00:00:00Z" : null,
            MergeSha = merged ? "merge-sha" : null,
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

    private static bool IsAction(SyncAction action, string kind, string remoteId) =>
        action.Action == kind && action.RemoteId == remoteId;

    private static bool IsNoopContaining(SyncAction action, string remoteId, string reason) =>
        action.Action == "noop"
        && action.RemoteId == remoteId
        && action.Reason.Contains(reason, StringComparison.Ordinal);

    private static bool IsNoopInSync(SyncAction action, string remoteId) =>
        action.Action == "noop" && action.RemoteId == remoteId && action.Reason == "in sync";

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

/// <summary>
/// State-based unit tests for the pure sync policy in <see cref="SyncRules"/>.
/// </summary>
public sealed class SyncRulesTests
{
    [Theory]
    [InlineData(null, null, false)]
    [InlineData("fleet-hash", "remote-hash", true)]
    [InlineData("fleet-hash", null, false)]
    [InlineData(null, "remote-hash", false)]
    [InlineData("fleet-hash", "", false)]
    [InlineData("", "remote-hash", false)]
    [InlineData("   ", "remote-hash", false)]
    [InlineData("fleet-hash", "  \t ", false)]
    public void HasBaselineRequiresBothNonWhitespaceHashes(string? fleetHash, string? remoteHash, bool expected)
    {
        // Arrange
        var link = new SyncLink
        {
            TaskId = "T-0001",
            Provider = "github",
            RemoteId = "1",
            LastFleetHash = fleetHash,
            LastRemoteHash = remoteHash,
        };

        // Act
        var actual = SyncRules.HasBaseline(link);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("block", "reason; conflict_policy=block")]
    [InlineData(" BLOCK ", "reason; conflict_policy=block")]
    [InlineData("skip", "reason; conflict_policy=skip")]
    [InlineData(null, "reason; conflict_policy=skip")]
    public void ConflictReasonAppendsNormalizedPolicy(string? policy, string expected)
    {
        // Arrange
        var config = new FleetSyncConfig { ConflictPolicy = policy! };

        // Act
        var actual = SyncRules.ConflictReason(config, "reason");

        // Assert
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ExportCandidatesExcludeLinkedDoneAndCancelledTasks()
    {
        // Arrange
        var board = new FakeBoardReader
        {
            Tasks =
            [
                TaskFor("T-0001", TaskStatus.Backlog),
                TaskFor("T-0002", TaskStatus.Ready),
                TaskFor("T-0003", TaskStatus.Done),
                TaskFor("T-0004", TaskStatus.Cancelled),
                TaskFor("T-0005", TaskStatus.Blocked),
            ],
        };
        var linkedTaskIds = new HashSet<string>(StringComparer.Ordinal) { "T-0002" };

        // Act
        var candidates = SyncRules.ExportCandidates(board, linkedTaskIds).Select(task => task.Id).ToArray();

        // Assert
        Assert.Equal(["T-0001", "T-0005"], candidates);
    }

    [Fact]
    public void ExportCandidatesOrderByPriorityCreatedAtThenId()
    {
        // Arrange
        var board = new FakeBoardReader
        {
            Tasks =
            [
                TaskFor("T-0005", TaskStatus.Backlog, priority: 20, createdAt: "2026-01-01T00:00:00Z"),
                TaskFor("T-0004", TaskStatus.Backlog, priority: 10, createdAt: "2026-01-03T00:00:00Z"),
                TaskFor("T-0003", TaskStatus.Backlog, priority: 10, createdAt: "2026-01-02T00:00:00Z"),
                TaskFor("T-0002", TaskStatus.Backlog, priority: 10, createdAt: "2026-01-01T00:00:00Z"),
                TaskFor("T-0001", TaskStatus.Backlog, priority: 10, createdAt: "2026-01-01T00:00:00Z"),
            ],
        };

        // Act
        var candidates = SyncRules.ExportCandidates(board, []).Select(task => task.Id).ToArray();

        // Assert
        Assert.Equal(["T-0005", "T-0001", "T-0002", "T-0003", "T-0004"], candidates);
    }

    [Theory]
    [InlineData("github", "github", true)]
    [InlineData("GitHub", "github", true)]
    [InlineData("GITLAB", "gitlab", true)]
    [InlineData("gitlab", "github", false)]
    [InlineData(null, "github", false)]
    [InlineData("", "github", false)]
    public void SameProviderIgnoresCase(string? linkProvider, string provider, bool expected)
    {
        // Arrange
        // The provider pair and expected result are supplied by InlineData.

        // Act
        var actual = SyncRules.SameProvider(linkProvider, provider);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void FleetHashUsesMappedColumnAndTrimsTitle()
    {
        // Arrange
        var config = new FleetSyncConfig
        {
            Mapping = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["backlog"] = " Inbox ",
            },
        };
        FleetTask task = TaskFor("T-0001", TaskStatus.Backlog, title: "  Local issue  ");

        // Act
        var hash = SyncRules.FleetHash(config, task);

        // Assert
        Assert.Equal("e969cacd092e2af2d0f89eaa3bca314a6f4acaadecc609fd23da169213d78ba4", hash);
    }

    [Theory]
    [InlineData("Done", "ca63856acfb4edd538ef9bf63e3d68bc5b596f9879fe26cefa90465c7e0f16ae")]
    [InlineData("  In Progress  ", "36c70ebc082237a1fabad84a7c4374ea2ba9047f2721d93fd3e290058f1e223f")]
    [InlineData("", "5260ae1a056515782f28a0990b1aa928dba473c7183ab0d84194b9809c8ed37e")]
    [InlineData("   ", "5260ae1a056515782f28a0990b1aa928dba473c7183ab0d84194b9809c8ed37e")]
    public void RemoteHashUsesStatusOrDefaultMappedColumn(string status, string expected)
    {
        // Arrange
        var config = new FleetSyncConfig
        {
            Mapping = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["backlog"] = "Inbox",
            },
        };
        var item = new RemoteItem { Id = "1", Title = "  Issue  ", Status = status };

        // Act
        var hash = SyncRules.RemoteHash(config, item);

        // Assert
        Assert.Equal(expected, hash);
    }

    private static FleetTask TaskFor(
        string id,
        TaskStatus status,
        string title = "task",
        int priority = 50,
        string createdAt = "2026-01-01T00:00:00Z") => new()
        {
            Id = id,
            Title = title,
            Status = status,
            Priority = priority,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            ReviewCount = 1,
            VerifyRequired = false,
            Iteration = 1,
            Acceptance = "done",
            Touches = [],
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
        };

    private sealed class FakeBoardReader : ISyncBoardReader
    {
        public IReadOnlyList<FleetTask> Tasks { get; init; } = [];

        public FleetTask GetTask(
            string taskId,
            bool includeReviews = false,
            bool includeAttachments = false) =>
            throw new InvalidOperationException("the export rule must not read a single task");

        public IReadOnlyList<FleetTask> ListTasks(
            TaskStatus? status = null,
            bool readyOnly = false,
            int? limit = null,
            bool includeArchived = false,
            int? offset = null) => Tasks;
    }
}
