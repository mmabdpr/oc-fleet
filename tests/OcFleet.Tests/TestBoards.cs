using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Test composition root for boards: wires the SQLite store and attachment
/// adapter the same way the production entry points do.
/// </summary>
internal static class TestBoards
{
    public static FleetBoard Open(string root) =>
        Open(root, new FileSystemAttachmentStore(root), new SystemGitProbe());

    public static FleetBoard Open(string root, IAttachmentFileStore attachments) =>
        Open(root, attachments, new SystemGitProbe());

    public static FleetBoard Open(string root, IGit git) =>
        Open(root, new FileSystemAttachmentStore(root), git);

    public static FleetBoard Open(string root, IFleetFileSystem fileSystem)
    {
        var processes = new SystemProcessRunner();
        return Open(
            root,
            new FileSystemAttachmentStore(root),
            new SystemGitProbe(),
            new SystemDeliveryProcess(processes, new SystemGitProbe()),
            processes,
            fileSystem);
    }

    public static FleetBoard Open(string root, IAttachmentFileStore attachments, IGit git)
    {
        var processes = new SystemProcessRunner();
        return Open(
            root,
            attachments,
            git,
            new SystemDeliveryProcess(processes, new SystemGitProbe()),
            processes);
    }

    public static FleetBoard Open(
        string root,
        IAttachmentFileStore attachments,
        IGit git,
        IDeliveryProcess deliveryProcess,
        IProcessRunner processes) =>
        Open(root, attachments, git, deliveryProcess, processes, TestFiles.FileSystem);

    public static FleetBoard Open(
        string root,
        IAttachmentFileStore attachments,
        IGit git,
        IDeliveryProcess deliveryProcess,
        IProcessRunner processes,
        IFleetFileSystem fileSystem)
    {
        IClock clock = TestClocks.Real();
        var deliveries = new FleetDeliveries(root, clock, fileSystem);
        return new(
            root,
            new SqliteBoardStore(root),
            clock,
            FleetConfig.Load(root, fileSystem),
            attachments,
            deliveryProcess,
            processes,
            new DeliveryQueryHandler(deliveries),
            new DeliveryStateCommandHandler(deliveries),
            git,
            fileSystem);
    }

    public static SqliteBoardSource Source(IGit git)
    {
        var processes = new SystemProcessRunner();
        return new SqliteBoardSource(
            git,
            processes,
            new SystemDeliveryProcess(processes, git),
            TestFiles.FileSystem,
            TestClocks.Real());
    }

    public static FleetSyncService SyncService(
        string root,
        IGit git,
        IKanbanProvider? provider = null)
    {
        var processes = new SystemProcessRunner();
        return new FleetSyncService(
            root,
            TestClocks.Real(),
            git,
            processes,
            new SystemDeliveryProcess(processes, git),
            TestFiles.FileSystem,
            provider);
    }

    public static FleetSyncService SyncService(
        string root,
        IKanbanProvider provider,
        ISyncLock syncLock,
        IGit git)
    {
        var processes = new SystemProcessRunner();
        return new FleetSyncService(
            root,
            TestClocks.Real(),
            provider,
            syncLock,
            git,
            processes,
            new SystemDeliveryProcess(processes, git),
            TestFiles.FileSystem);
    }
}

internal static class TestProcesses
{
    public static IProcessRunner Runner() => new SystemProcessRunner();
}
