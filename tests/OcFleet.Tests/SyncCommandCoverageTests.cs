using System.Reflection;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Tests in this suite are split by kind:
/// - state-based unit tests pin the read-only shape of every sync query port;
/// - collaboration tests use recording stores and providers to prove queries
///   never reach a write member and commands persist through the write port;
/// - a real-store test covers the file-backed store adapter behind the write
///   port without exercising a remote provider.
/// </summary>
public sealed class SyncCommandCoverageTests
{
    [Fact]
    public void PlanQueriesReadOnlyPortsAndReturnsPlanReadModel()
    {
        // Arrange
        FleetSyncConfig config = EnabledConfig();
        var store = new FakeQueryStore { Config = config };
        var reader = new FakeReader();
        var handler = new SyncQueryHandler(store, new FakeReaderFactory(reader), new ThrowingBoardReader());

        // Act
        SyncPlanReadModel model = handler.Plan();

        // Assert
        Assert.True(model.Plan.Discovered);
        Assert.Equal("github", model.Plan.Provider);
        Assert.Equal(0, model.Plan.LinkedCount);
        Assert.Equal(1, store.LoadConfigCalls);
    }

    [Fact]
    public void StatusProjectsConfigLinksAndStateWithoutWriting()
    {
        // Arrange
        var store = new FakeQueryStore
        {
            Config = EnabledConfig(),
            Links = new SyncLinkBook
            {
                Links =
                [
                    new SyncLink { TaskId = "T-0001", Provider = "github", RemoteId = "1", Status = "" },
                ],
            },
            State = new SyncState { LastRunAt = "2026-01-01T00:00:00Z" },
        };
        var handler = new SyncQueryHandler(
            store,
            new FakeReaderFactory(new FakeReader()),
            new ThrowingBoardReader());

        // Act
        SyncStatusReadModel model = handler.Status();

        // Assert
        Assert.True(model.Status.Config.Enabled);
        Assert.Equal(1, model.Status.LinkCount);
        Assert.Equal(1, model.Status.ByStatus["active"]);
        Assert.Equal("2026-01-01T00:00:00Z", model.Status.State.LastRunAt);
        Assert.Equal(1, store.LoadConfigCalls);
    }

    [Fact]
    public void QueryPortsExposeOnlyReadOperations()
    {
        // Arrange
        Type[] ports = new[]
        {
            typeof(ISyncQueryStore),
            typeof(ISyncRemoteReader),
            typeof(ISyncBoardReader),
            typeof(ISyncReaderFactory),
        };

        // Act
        MemberInfo[] nonReadMembers = ports
            .SelectMany(port => port.GetMembers())
            .Where(IsWriteMember)
            .ToArray();

        // Assert
        Assert.NotEmpty(ports.SelectMany(port => port.GetMembers()));
        Assert.Empty(nonReadMembers);
    }

    [Fact]
    public void QueryHandlerDependsOnlyOnReadPorts()
    {
        // Arrange
        ConstructorInfo constructor = typeof(SyncQueryHandler).GetConstructors().Single();

        // Act
        Type[] parameterTypes = constructor.GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        // Assert
        Assert.Equal(
            [typeof(ISyncQueryStore), typeof(ISyncReaderFactory), typeof(ISyncBoardReader)],
            parameterTypes);
    }

    [Fact]
    public void EnableWritesConfigAndEventThroughTheCommandPort()
    {
        // Arrange
        var store = new FakeCommandStore();
        var lockPort = new FakeLock();
        var handler = new SyncCommandHandler(
            store,
            new FakeProviderFactory(new FakeWriter()),
            new ThrowingBoardWriter(),
            new FakeClock(),
            lockPort);

        // Act
        SyncStatus status = handler.Enable(new FleetSyncConfig { Provider = "github", Mode = "plan" }, confirmed: true);

        // Assert
        Assert.NotNull(store.SavedConfig);
        Assert.True(store.SavedConfig!.Enabled);
        Assert.Equal("bidirectional", store.SavedConfig.Mode);
        SyncEvent syncEvent = Assert.Single(store.Events);
        Assert.Equal("enable", syncEvent.Kind);
        Assert.Equal("enable", syncEvent.Action);
        Assert.Equal(1, lockPort.AcquireCalls);
        Assert.True(status.Config.Enabled);
    }

    [Fact]
    public void DisableWritesDisabledConfigAndEventThroughTheCommandPort()
    {
        // Arrange
        var store = new FakeCommandStore { Config = EnabledConfig() };
        var lockPort = new FakeLock();
        var handler = new SyncCommandHandler(
            store,
            new FakeProviderFactory(new FakeWriter()),
            new ThrowingBoardWriter(),
            new FakeClock(),
            lockPort);

        // Act
        SyncStatus status = handler.Disable();

        // Assert
        Assert.NotNull(store.SavedConfig);
        Assert.False(store.SavedConfig!.Enabled);
        SyncEvent syncEvent = Assert.Single(store.Events);
        Assert.Equal("disable", syncEvent.Kind);
        Assert.Equal(1, lockPort.AcquireCalls);
        Assert.False(status.Config.Enabled);
    }

    [Fact]
    public void CommandHandlerDependsOnlyOnWritePortsAndCoordination()
    {
        // Arrange
        ConstructorInfo constructor = typeof(SyncCommandHandler).GetConstructors().Single();

        // Act
        Type[] parameterTypes = constructor.GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        // Assert
        Assert.Equal(
            [
                typeof(ISyncCommandStore),
                typeof(ISyncWriterFactory),
                typeof(ISyncBoardWriter),
                typeof(IClock),
                typeof(ISyncLock),
            ],
            parameterTypes);
    }

    [Fact]
    public void ProviderFactoryBuildsGithubReadersAndWriters()
    {
        // Arrange
        using var temp = new TempDir();
        var factory = new SyncProviderFactory(temp.Root, new SystemGitProbe(), TestProcesses.Runner(), TestClocks.Real());

        // Act
        ISyncRemoteReader reader = factory.CreateReader("github");
        ISyncRemoteWriter writer = factory.CreateWriter("github");

        // Assert
        Assert.Equal("github", reader.Name);
        Assert.Equal("github", writer.Name);
    }

    [Fact]
    public void StoreAccessExposesTheExclusiveSyncLock()
    {
        // Arrange
        using var temp = new TempDir();
        var access = new SyncStoreAccess(new FleetSyncStore(temp.Root, TestClocks.Real(), TestFiles.FileSystem));

        // Act
        using (access.AcquireLock())
        {
            // Assert
            Assert.True(File.Exists(FleetRoot.SyncLockPath(temp.Root)));
        }
    }

    private static FleetSyncConfig EnabledConfig() => new()
    {
        Enabled = true,
        Provider = "github",
        Mode = "bidirectional",
        Board = new SyncBoardRef { Owner = "acme", Repo = "repo", Number = 1 },
    };

    private static bool IsWriteMember(MemberInfo member)
    {
        if (member is MethodInfo { Name: "CreateReader" })
        {
            return false;
        }

        return member.Name.StartsWith("Save", StringComparison.Ordinal)
               || member.Name.StartsWith("Append", StringComparison.Ordinal)
               || member.Name.StartsWith("Create", StringComparison.Ordinal)
               || member.Name.StartsWith("Update", StringComparison.Ordinal)
               || member.Name.StartsWith("Add", StringComparison.Ordinal)
               || member.Name.StartsWith("Block", StringComparison.Ordinal)
               || member.Name is "AcquireLock";
    }

    private sealed class FakeQueryStore : ISyncQueryStore
    {
        public bool HasConfig { get; init; } = true;

        public FleetSyncConfig Config { get; init; } = new();

        public SyncLinkBook Links { get; init; } = new();

        public SyncState State { get; init; } = new();

        public int LoadConfigCalls { get; private set; }

        public FleetSyncConfig LoadConfig()
        {
            LoadConfigCalls++;
            return Config;
        }

        public SyncLinkBook LoadLinks() => Links;

        public SyncState LoadState() => State;
    }

    private sealed class FakeCommandStore : ISyncCommandStore
    {
        public bool HasConfig => SavedConfig is not null;

        public FleetSyncConfig Config { get; init; } = new();

        public FleetSyncConfig? SavedConfig { get; private set; }

        public List<SyncEvent> Events { get; } = [];

        public FleetSyncConfig LoadConfig() => SavedConfig ?? Config;

        public SyncLinkBook LoadLinks() => new();

        public SyncState LoadState() => new();

        public void SaveConfig(FleetSyncConfig config) => SavedConfig = config;

        public void SaveLinks(SyncLinkBook book)
        {
        }

        public void SaveState(SyncState state)
        {
        }

        public void AppendEvent(SyncEvent syncEvent) => Events.Add(syncEvent);

        public IDisposable AcquireLock() => new NoopDisposable();
    }

    private sealed class FakeReader : ISyncRemoteReader
    {
        public string Name => "github";

        public RemoteBoard Discover(FleetSyncConfig config) =>
            new() { Provider = Name, Exists = true };

        public IReadOnlyList<RemoteItem> Snapshot(FleetSyncConfig config, RemoteBoard board) => [];
    }

    private sealed class FakeWriter : ISyncRemoteWriter
    {
        public string Name => "github";

        public RemoteBoard Discover(FleetSyncConfig config) =>
            new() { Provider = Name, Exists = true };

        public IReadOnlyList<RemoteItem> Snapshot(FleetSyncConfig config, RemoteBoard board) => [];

        public RemoteItem Create(FleetSyncConfig config, RemoteBoard board, RemoteDraft draft) =>
            throw new InvalidOperationException("the test must not create remote items");

        public void Update(FleetSyncConfig config, RemoteBoard board, RemoteItem item, RemoteDraft draft) =>
            throw new InvalidOperationException("the test must not update remote items");
    }

    private sealed class FakeReaderFactory(ISyncRemoteReader reader) : ISyncReaderFactory
    {
        public ISyncRemoteReader CreateReader(string provider) => reader;
    }

    private sealed class FakeProviderFactory(ISyncRemoteReader reader) : ISyncWriterFactory
    {
        public ISyncRemoteReader CreateReader(string provider) => reader;

        public ISyncRemoteWriter CreateWriter(string provider) =>
            reader as ISyncRemoteWriter
            ?? throw new InvalidOperationException("the test needs a writer for this command");
    }

    private sealed class ThrowingBoardReader : ISyncBoardReader
    {
        public FleetTask GetTask(
            string taskId,
            bool includeReviews = false,
            bool includeAttachments = false) =>
            throw new InvalidOperationException("the query must not read tasks without a link");

        public IReadOnlyList<FleetTask> ListTasks(
            TaskStatus? status = null,
            bool readyOnly = false,
            int? limit = null,
            bool includeArchived = false,
            int? offset = null) =>
            throw new InvalidOperationException("the query must not list tasks when export_new is disabled");
    }

    private sealed class ThrowingBoardWriter : ISyncBoardWriter
    {
        public FleetTask GetTask(
            string taskId,
            bool includeReviews = false,
            bool includeAttachments = false) =>
            throw new InvalidOperationException("the command must not read tasks");

        public IReadOnlyList<FleetTask> ListTasks(
            TaskStatus? status = null,
            bool readyOnly = false,
            int? limit = null,
            bool includeArchived = false,
            int? offset = null) =>
            throw new InvalidOperationException("the command must not list tasks");

        public FleetTask AddTask(AddTaskRequest request) =>
            throw new InvalidOperationException("the command must not add tasks");

        public FleetTask BlockTask(string taskId, string reason, string actor) =>
            throw new InvalidOperationException("the command must not block tasks");
    }

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public void Sleep(TimeSpan duration)
        {
        }
    }

    private sealed class FakeLock : ISyncLock
    {
        public int AcquireCalls { get; private set; }

        public IDisposable Acquire()
        {
            AcquireCalls++;
            return new NoopDisposable();
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-sync-command-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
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
                // A leftover temporary directory is harmless.
            }
            catch (UnauthorizedAccessException)
            {
                // A leftover temporary directory is harmless.
            }
        }
    }
}
