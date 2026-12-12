using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Test composition root for boards: wires the SQLite store and attachment
/// adapter the same way the production entry points do.
/// </summary>
internal static class TestBoards
{
    public static FleetBoard Open(string root) =>
        new(
            root,
            new SqliteBoardStore(root),
            FleetConfig.Load(root),
            new FileSystemAttachmentStore(root));

    public static FleetBoard Open(string root, IAttachmentFileStore attachments) =>
        new(root, new SqliteBoardStore(root), FleetConfig.Load(root), attachments);
}
