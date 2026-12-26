using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

public sealed class BoardSyncTests
{
    [Fact]
    public void DisabledConfigHasNoActionsOrWrites()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();

        SyncPlan plan = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider).Plan();

        Assert.False(plan.Enabled);
        Assert.False(plan.Discovered);
        Assert.Empty(plan.Actions);
        Assert.True(plan.RequiresConfirmation);
        Assert.Equal(0, provider.SnapshotCalls);
        Assert.Empty(TestBoards.Open(repo.Root).ListTasks());
        Assert.False(File.Exists(FleetRoot.SyncConfigPath(repo.Root)));
        Assert.False(File.Exists(FleetRoot.SyncEventsPath(repo.Root)));
    }

    [Fact]
    public void PlanRequiresConfirmationAndDoesNotMutateRemote()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("11", "import me"));

        SyncPlan plan = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider).Plan(Config());

        Assert.True(plan.RequiresConfirmation);
        Assert.True(plan.Discovered);
        Assert.False(plan.Enabled);
        Assert.Contains(plan.Actions, action => action.Action == "import_to_backlog");
        Assert.Equal(1, provider.SnapshotCalls);
        Assert.Empty(provider.Updates);
        Assert.Empty(provider.Creates);
        Assert.Empty(TestBoards.Open(repo.Root).ListTasks());
        Assert.False(File.Exists(FleetRoot.SyncConfigPath(repo.Root)));
        Assert.False(File.Exists(FleetRoot.SyncEventsPath(repo.Root)));
    }

    [Fact]
    public void EnableWithoutConfirmationThrows()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);

        FleetException rejected = Assert.Throws<FleetException>(() => service.Enable(Config(), confirmed: false));
        Assert.Equal("confirmation_required", rejected.Code);
        Assert.False(File.Exists(FleetRoot.SyncConfigPath(repo.Root)));

        SyncStatus status = service.Enable(Config(), confirmed: true);
        Assert.True(status.Config.Enabled);
        Assert.True(status.ConfigExists);
        Assert.Equal(0, provider.SnapshotCalls);
        Assert.Empty(provider.Creates);
        Assert.Empty(provider.Updates);
    }

    [Fact]
    public void ImportUnlinkedIssueCreatesBacklogTaskNotReady()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("21", "remote issue", body: "remote body"));
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);

        SyncRunResult result = service.Now();

        Assert.Equal(1, result.Imported);
        Assert.Equal(0, result.Conflicts);
        FleetTask task = Assert.Single(TestBoards.Open(repo.Root).ListTasks());
        Assert.Equal(TaskStatus.Backlog, task.Status);
        Assert.Equal("remote issue", task.Title);
        Assert.Equal("remote body", task.Body);
        Assert.DoesNotContain(task.Id, TestBoards.Open(repo.Root).ListTasks(TaskStatus.Ready).Select(item => item.Id));

        SyncLinkBook links = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem).LoadLinks();
        SyncLink link = Assert.Single(links.Links);
        Assert.Equal(task.Id, link.TaskId);
        Assert.Equal("21", link.RemoteId);
        Assert.False(string.IsNullOrWhiteSpace(link.LastFleetHash));
        Assert.False(string.IsNullOrWhiteSpace(link.LastRemoteHash));

        Assert.Contains(
            "\"kind\":\"import\"",
            File.ReadAllText(FleetRoot.SyncEventsPath(repo.Root)),
            StringComparison.Ordinal);

        SyncRunResult second = service.Now();
        Assert.Equal(0, second.Imported);
        Assert.Single(TestBoards.Open(repo.Root).ListTasks());
    }

    [Fact]
    public void ImportNewDisabledDoesNotImportRemoteIssues()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("22", "must stay remote"));
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config() with { ImportNew = false }, confirmed: true);

        SyncRunResult result = service.Now();

        Assert.Equal(0, result.Imported);
        Assert.Empty(TestBoards.Open(repo.Root).ListTasks());
        Assert.Single(provider.Items);
        Assert.Empty(new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem).LoadLinks().Links);
        Assert.Contains(result.Warnings, warning => warning.Contains("import_new is disabled", StringComparison.Ordinal));
    }

    [Fact]
    public void ExportNewCreatesRemoteOnlyWhenEnabledAndIsIdempotent()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "local issue to export",
            Body = "local body",
            Acceptance = "remote issue exists",
            Priority = 10,
        });
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config() with
        {
            ImportNew = false,
            ExportNew = true,
            Mode = "export",
        }, confirmed: true);

        SyncRunResult result = service.Now();

        Assert.Equal(0, result.Imported);
        Assert.Equal(1, result.Pushed);
        RemoteDraft created = Assert.Single(provider.Creates);
        Assert.Equal(task.Title, created.Title);
        Assert.Equal("Todo", created.Status);
        SyncLink link = Assert.Single(new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem).LoadLinks().Links);
        Assert.Equal(task.Id, link.TaskId);
        Assert.Equal("new-1", link.RemoteId);
        Assert.Contains(result.Actions, action => action.Action == "export_new");
        Assert.Contains(
            "\"kind\":\"export_new\"",
            File.ReadAllText(FleetRoot.SyncEventsPath(repo.Root)),
            StringComparison.Ordinal);

        SyncRunResult second = service.Now();
        Assert.Equal(0, second.Pushed);
        Assert.Single(provider.Creates);
    }

    [Fact]
    public void ConflictBlockPolicyBlocksFleetTaskWithoutRemoteWrite()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("42", "original title"));
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config() with { ConflictPolicy = "block" }, confirmed: true);
        _ = service.Now();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = Assert.Single(board.ListTasks());
        _ = board.UpdateTask(task.Id, new UpdateTaskRequest { Title = "local title", Actor = "test" });
        provider.Items[0] = provider.Items[0] with { Title = "remote title" };

        SyncRunResult result = service.Now();

        Assert.Equal(1, result.Conflicts);
        Assert.Empty(provider.Updates);
        Assert.Equal("remote title", provider.Items[0].Title);
        FleetTask blocked = board.GetTask(task.Id);
        Assert.Equal(TaskStatus.Blocked, blocked.Status);
        Assert.Contains("sync conflict", blocked.BlockedReason ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(
            "conflict_policy=block",
            Assert.Single(result.Actions, action => action.Action == "conflict").Reason,
            StringComparison.Ordinal);
        Assert.Equal("conflict", Assert.Single(new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem).LoadLinks().Links).Status);
    }

    [Fact]
    public void ListTasksOffsetPagesWithoutOverlap()
    {
        using var repo = new TestRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask first = board.AddTask(new AddTaskRequest { Title = "first", Priority = 10 });
        FleetTask second = board.AddTask(new AddTaskRequest { Title = "second", Priority = 20 });
        FleetTask third = board.AddTask(new AddTaskRequest { Title = "third", Priority = 30 });

        IReadOnlyList<FleetTask> pageOne = board.ListTasks(limit: 2);
        IReadOnlyList<FleetTask> pageTwo = board.ListTasks(limit: 2, offset: 2);

        Assert.Equal(new[] { third.Id, second.Id }, pageOne.Select(task => task.Id));
        Assert.Equal(new[] { first.Id }, pageTwo.Select(task => task.Id));
    }

    [Fact]
    public void LocalOnlyChangePushesMappedFields()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("31", "original title"));
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = Assert.Single(board.ListTasks());
        _ = board.UpdateTask(task.Id, new UpdateTaskRequest { Title = "local title", Actor = "test" });

        SyncRunResult result = service.Now();

        Assert.Equal(1, result.Pushed);
        Assert.Equal(0, result.Conflicts);
        RemoteDraft pushed = Assert.Single(provider.Updates);
        Assert.Equal("local title", pushed.Title);
        Assert.Equal("Todo", pushed.Status);
        Assert.Empty(provider.Creates);
    }

    [Fact]
    public void BothChangedCreatesConflictAndNoWrite()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("41", "original title"));
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = Assert.Single(board.ListTasks());
        _ = board.UpdateTask(task.Id, new UpdateTaskRequest { Title = "local title", Actor = "test" });
        provider.Items[0] = provider.Items[0] with { Title = "remote title" };

        SyncRunResult result = service.Now();

        Assert.Equal(1, result.Conflicts);
        Assert.Empty(provider.Updates);
        Assert.Equal("local title", TestBoards.Open(repo.Root).GetTask(task.Id).Title);
        Assert.Equal("remote title", provider.Items[0].Title);
        SyncLink link = Assert.Single(new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem).LoadLinks().Links);
        Assert.Equal("conflict", link.Status);
    }

    [Fact]
    public void RemoteDoneWithoutDeliveryIsConflict()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("51", "remote issue"));
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = Assert.Single(board.ListTasks());
        provider.Items[0] = provider.Items[0] with { Status = "Done" };

        SyncRunResult result = service.Now();

        Assert.Equal(1, result.Conflicts);
        Assert.Empty(provider.Updates);
        Assert.Equal(TaskStatus.Backlog, TestBoards.Open(repo.Root).GetTask(task.Id).Status);
        Assert.NotEqual(TaskStatus.Done, TestBoards.Open(repo.Root).GetTask(task.Id).Status);
    }

    [Fact]
    public void PullRequestsAreNeverImportedOrUpdated()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("55", "a pull request") with { IsPullRequest = true });
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);

        SyncRunResult result = service.Now();

        Assert.Equal(0, result.Imported);
        Assert.Equal(0, result.Pushed);
        Assert.Empty(provider.Creates);
        Assert.Empty(provider.Updates);
        Assert.Empty(TestBoards.Open(repo.Root).ListTasks());
        Assert.Contains(result.Warnings, warning => warning.Contains("pull request", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NeverDeletesOrClosesRemoteOrFleetHistory()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        provider.Items.Add(Issue("61", "remote issue"));
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(Config(), confirmed: true);
        _ = service.Now();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = Assert.Single(board.ListTasks());

        provider.Items[0] = provider.Items[0] with { IsClosed = true };
        _ = service.Now();

        Assert.Single(provider.Items);
        Assert.Empty(provider.Updates);
        Assert.Empty(provider.Creates);
        Assert.NotNull(board.GetTask(task.Id));
        Assert.False(provider.Items[0].IsPullRequest);

        provider.Items.Clear();
        SyncRunResult missing = service.Now();
        Assert.Contains(missing.Actions, action => action.Action == "remote_missing");
        Assert.Empty(provider.Updates);
        Assert.Empty(provider.Creates);
        Assert.NotNull(board.GetTask(task.Id));
        Assert.Equal(
            "remote_closed",
            Assert.Single(new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem).LoadLinks().Links).Status);
    }

    [Fact]
    public void GetTaskHydratesActiveSyncReference()
    {
        using var repo = new TestRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "linked task",
            Acceptance = "done",
        });
        var store = new FleetSyncStore(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        var link = new SyncLink
        {
            TaskId = task.Id,
            Provider = "github",
            RemoteId = "PVTI_1",
            RemoteNumber = "24",
            RemoteUrl = "https://github.com/acme/repo/issues/24",
            Status = "active",
        };
        store.SaveLinks(new SyncLinkBook { Links = [link] });

        Assert.Equal("#24", board.GetTask(task.Id).SyncReference);

        store.SaveLinks(new SyncLinkBook { Links = [link with { Status = "conflict" }] });
        Assert.Null(board.GetTask(task.Id).SyncReference);
    }

    [Fact]
    public void CorruptLinksDoNotBreakCoreBoardReads()
    {
        using var repo = new TestRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "core board remains usable",
            Acceptance = "done",
        });
        Directory.CreateDirectory(FleetRoot.SyncDir(repo.Root));
        File.WriteAllText(FleetRoot.SyncLinksPath(repo.Root), "{ not valid json");

        FleetTask loaded = board.GetTask(task.Id);

        Assert.Equal(task.Id, loaded.Id);
        Assert.Null(loaded.SyncReference);
    }

    [Fact]
    public void CorruptConfigIsSafeError()
    {
        using var repo = new TestRepo();
        var provider = new FakeProvider();
        Directory.CreateDirectory(FleetRoot.SyncDir(repo.Root));
        File.WriteAllText(FleetRoot.SyncConfigPath(repo.Root), "{ not valid json");
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);

        FleetException planError = Assert.Throws<FleetException>(() => service.Plan());
        Assert.Equal("invalid_sync", planError.Code);
        FleetException statusError = Assert.Throws<FleetException>(() => service.Status());
        Assert.Equal("invalid_sync", statusError.Code);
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

    private static RemoteItem Issue(string number, string title, string body = "") => new()
    {
        Id = number,
        Number = number,
        Title = title,
        Body = body,
        Status = "Todo",
        Url = $"https://github.com/acme/repo/issues/{number}",
    };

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

    private sealed class TestRepo : IDisposable
    {
        public TestRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-sync-" + Guid.NewGuid().ToString("N"));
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
