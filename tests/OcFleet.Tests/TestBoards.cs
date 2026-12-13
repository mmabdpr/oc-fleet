using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Test composition root for boards: wires the SQLite store and attachment
/// adapter the same way the production entry points do.
/// </summary>
internal static class TestBoards
{
    public static FleetBoard Open(string root) =>
        Open(root, new FileSystemAttachmentStore(root));

    public static FleetBoard Open(string root, IAttachmentFileStore attachments)
    {
        var deliveries = new FleetDeliveries(root);
        return new(
            root,
            new SqliteBoardStore(root),
            FleetConfig.Load(root),
            attachments,
            new DeliveryQueryHandler(deliveries),
            new DeliveryStateCommandHandler(deliveries));
    }
}
