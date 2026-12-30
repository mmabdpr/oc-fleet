namespace OcFleet.Core;

/// <summary>
/// The source of the pinned public key that stored run receipts are checked against. The pin is
/// supplied by the composition root and is never read from the board or from a backup archive.
/// </summary>
public interface IVmReceiptPin
{
    /// <summary>Returns the PEM public key, or null when no pin is configured.</summary>
    string? ReadPublicPem();
}

/// <summary>The pin of a composition that configures none, so every stored receipt is rejected.</summary>
internal sealed class AbsentVmReceiptPin : IVmReceiptPin
{
    public string? ReadPublicPem() => null;
}

/// <summary>A signed receipt to store with one image attachment of a task.</summary>
public sealed record SaveVmReceiptRequest
{
    public required string TaskId { get; init; }
    public required string AttachmentId { get; init; }

    /// <summary>The name under which the receipt lists the attached image.</summary>
    public required string ArtifactName { get; init; }

    public required byte[] Receipt { get; init; }
    public required byte[] Signature { get; init; }
    public required byte[] Selection { get; init; }
    public string Actor { get; init; } = "fleet";
}

/// <summary>One row of the receipt table.</summary>
internal sealed record StoredVmReceipt(
    string AttachmentId,
    string TaskId,
    string ArtifactName,
    string HeadSha,
    byte[] Receipt,
    byte[] Signature,
    byte[] Selection);

internal static class VmReceiptRows
{
    internal const string Table = "attachment_vm_receipts";

    internal const string CreateTableSql =
        """
        CREATE TABLE IF NOT EXISTS "attachment_vm_receipts" (
            "attachment_id" TEXT NOT NULL PRIMARY KEY,
            "task_id" TEXT NOT NULL,
            "artifact_name" TEXT NOT NULL,
            "head_sha" TEXT NOT NULL,
            "receipt" BLOB NOT NULL,
            "signature" BLOB NOT NULL,
            "selection" BLOB NOT NULL
        )
        """;

    // SQLite drops IF NOT EXISTS from the stored schema text; staged restore validates against it.
    internal static string CanonicalTableSql =>
        CreateTableSql.Replace("IF NOT EXISTS ", string.Empty, StringComparison.Ordinal);

    internal const string SelectSql =
        """
        SELECT "attachment_id", "task_id", "artifact_name", "head_sha", "receipt", "signature", "selection"
        FROM "attachment_vm_receipts"
        """;

    /// <summary>
    /// Verifies the signed documents against the pin and requires them to name the row's task,
    /// head commit, and artifact, with the attached bytes as that artifact.
    /// </summary>
    internal static void Require(StoredVmReceipt row, byte[] content, IVmReceiptPin pin)
    {
        VmReceipt receipt = VmReceiptContract.Verify(
            row.Receipt,
            row.Signature,
            row.Selection,
            pin.ReadPublicPem() ?? string.Empty);
        if (!string.Equals(receipt.TaskId, row.TaskId, StringComparison.Ordinal)
            || !string.Equals(receipt.HeadSha, row.HeadSha, StringComparison.Ordinal))
        {
            throw new FleetException(
                "the receipt was signed for another task or head commit",
                "vm_receipt_binding");
        }

        VmReceiptContract.RequireArtifact(receipt, row.ArtifactName, content);
    }
}
