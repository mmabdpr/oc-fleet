using System.Security.Cryptography;
using System.Text;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests of the version 2 VM run receipt contract, over an in-memory receipt
/// directory. No filesystem, process, or virtual machine is involved.
/// </summary>
public sealed class VmReceiptTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1];
    private const string Head = "0123456789abcdef0123456789abcdef01234567";

    private sealed class MemoryReceipt : IVmReceiptFiles, IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public VmRunSelection Selection { get; set; } = new(
            VmReceiptContract.SelectionSchema, 1, "run-1", "tart", "ui-base", "selected-vm", ["selected-vm"]);

        public VmReceipt Receipt { get; set; } = new(
            VmReceiptContract.ReceiptSchema,
            2,
            "run-1",
            "e2e",
            "selected-vm",
            new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero),
            true,
            string.Empty,
            [new VmReceiptFile("after-panel.png", Png.Length, VmReceiptContract.Digest(Png))],
            "T-0001",
            Head);

        public Dictionary<string, byte[]> Content { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, VmReceiptEntry> Entries { get; } = new(StringComparer.Ordinal);

        public string Pin => _key.ExportSubjectPublicKeyInfoPem();

        public string PrivatePem => _key.ExportPkcs8PrivateKeyPem();

        /// <summary>Encodes and signs the current selection and receipt.</summary>
        public MemoryReceipt Seal()
        {
            var selection = VmReceiptContract.Encode(Selection);
            Put(VmReceiptContract.SelectionFileName, selection);
            Sign(VmReceiptContract.Encode(Receipt with { SelectionSha256 = VmReceiptContract.Digest(selection) }));
            Put("files/after-panel.png", Png);
            Entries["files"] = new VmReceiptEntry("files", VmReceiptEntryKind.Directory, 0);
            return this;
        }

        public string ReceiptText() => Encoding.UTF8.GetString(Content[VmReceiptContract.ReceiptFileName]);

        public void Sign(byte[] receipt)
        {
            Put(VmReceiptContract.ReceiptFileName, receipt);
            Put(
                VmReceiptContract.SignatureFileName,
                _key.SignData(receipt, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        }

        public void Put(string path, byte[] content)
        {
            Content[path] = content;
            Entries[path] = new VmReceiptEntry(path, VmReceiptEntryKind.File, content.Length);
        }

        public IReadOnlyList<VmReceiptEntry> List() => [.. Entries.Values];

        public byte[] Read(string path, int maxBytes) => Content[path];

        public void Dispose() => _key.Dispose();
    }

    private static string? Code(MemoryReceipt receipt, string? pin = null) =>
        Assert.IsType<FleetException>(
            Record.Exception(() => VmReceiptContract.Verify(receipt, pin ?? receipt.Pin))).Code;

    [Fact]
    public void ASignedConsistentReceiptIsReturned()
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();

        // Act
        VmReceipt verified = VmReceiptContract.Verify(receipt, receipt.Pin);

        // Assert
        Assert.Equal(("run-1", "e2e", "selected-vm"), (verified.RunId, verified.Suite, verified.Vm));
        Assert.Equal("after-panel.png", Assert.Single(verified.Files).Name);
        Assert.Equal(("T-0001", Head), (verified.TaskId, verified.HeadSha));
    }

    [Theory]
    [InlineData(4, 40)]
    [InlineData(62, 64)]
    public void AWellFormedBindingIsAccepted(int digits, int headLength)
    {
        // Arrange
        using var receipt = new MemoryReceipt();
        receipt.Receipt = receipt.Receipt with { TaskId = "T-" + new string('0', digits), HeadSha = new string('a', headLength) };
        receipt.Seal();

        // Act
        VmReceipt verified = VmReceiptContract.Verify(receipt, receipt.Pin);

        // Assert
        Assert.Equal(headLength, verified.HeadSha.Length);
    }

    [Theory]
    [InlineData("", Head)]
    [InlineData("T-001", Head)]
    [InlineData("t-0001", Head)]
    [InlineData("T-00a1", Head)]
    [InlineData("T-0001", "")]
    [InlineData("T-0001", "0123456789abcdef0123456789abcdef0123456")]
    [InlineData("T-0001", "0123456789ABCDEF0123456789ABCDEF01234567")]
    [InlineData("T-0001", "g123456789abcdef0123456789abcdef01234567")]
    public void ASignedMalformedBindingIsRefused(string taskId, string headSha)
    {
        // Arrange
        using var receipt = new MemoryReceipt();
        receipt.Receipt = receipt.Receipt with { TaskId = taskId, HeadSha = headSha };
        receipt.Seal();

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_binding", code);
    }

    // 63 digits make a 65-character ID, one over the limit.
    [Fact]
    public void AnOverlongTaskIdIsRefused()
    {
        // Arrange
        using var receipt = new MemoryReceipt();
        receipt.Receipt = receipt.Receipt with { TaskId = "T-" + new string('0', 63) };
        receipt.Seal();

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_binding", code);
    }

    [Theory]
    [InlineData("T-0001", "T-0002")]
    [InlineData(Head, "1123456789abcdef0123456789abcdef01234567")]
    public void AnEditedBindingBreaksTheSignature(string original, string edited)
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();
        receipt.Put(
            VmReceiptContract.ReceiptFileName,
            Encoding.UTF8.GetBytes(receipt.ReceiptText().Replace(original, edited, StringComparison.Ordinal)));

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_signature", code);
    }

    [Theory]
    [InlineData("not a key")]
    [InlineData("-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----\n")]
    public void AnUnreadablePinIsRefused(string pin)
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();

        // Act
        var code = Code(receipt, pin);

        // Assert
        Assert.Equal("vm_receipt_pin", code);
    }

    [Fact]
    public void APrivateKeyIsNotAcceptedAsAPin()
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();

        // Act
        var code = Code(receipt, receipt.PrivatePem);

        // Assert
        Assert.Equal("vm_receipt_pin", code);
    }

    [Fact]
    public void APinOnAnotherCurveIsRefused()
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var pin = other.ExportSubjectPublicKeyInfoPem();

        // Act
        var code = Code(receipt, pin);

        // Assert
        Assert.Equal("vm_receipt_pin", code);
    }

    [Fact]
    public void AReceiptSignedByAnotherKeyIsRefused()
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pin = other.ExportSubjectPublicKeyInfoPem();

        // Act
        var code = Code(receipt, pin);

        // Assert
        Assert.Equal("vm_receipt_signature", code);
    }

    [Fact]
    public void EditedReceiptBytesAreRefused()
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();
        receipt.Put(
            VmReceiptContract.ReceiptFileName,
            Encoding.UTF8.GetBytes(receipt.ReceiptText().Replace("\"e2e\"", "\"all\"", StringComparison.Ordinal)));

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_signature", code);
    }

    [Theory]
    [InlineData("{", "{\"extra\":1,")]
    [InlineData("{", "{\"runId\":\"run-1\",")]
    [InlineData("\"suite\":\"e2e\"", "\"suite\":null")]
    [InlineData("\"suite\":\"e2e\",", "")]
    [InlineData("\"version\":2", "\"version\":1")]
    [InlineData(",\"taskId\":\"T-0001\"", "")]
    [InlineData("\"taskId\":\"T-0001\"", "\"taskId\":null")]
    [InlineData(",\"headSha\":\"" + Head + "\"", "")]
    [InlineData("\"headSha\":\"" + Head + "\"", "\"headSha\":null")]
    [InlineData("oc-fleet.vm-receipt", "oc-fleet.other")]
    public void ASignedReceiptOutsideTheStrictSchemaIsRefused(string find, string replace)
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();
        var text = receipt.ReceiptText();
        var index = text.IndexOf(find, StringComparison.Ordinal);
        receipt.Sign(Encoding.UTF8.GetBytes(text.Remove(index, find.Length).Insert(index, replace)));

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_schema", code);
    }

    // Test kind: contract test: no shipped producer emits version 1, so it has no reader.
    [Fact]
    public void ASignedVersionOneReceiptIsRefused()
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();
        var selection = receipt.Content[VmReceiptContract.SelectionFileName];
        receipt.Sign(Encoding.UTF8.GetBytes(
            $$"""{"schema":"oc-fleet.vm-receipt","version":1,"runId":"run-1","suite":"e2e","vm":"selected-vm","completedAtUtc":"2026-01-01T12:00:00+00:00","teardownVerified":true,"selectionSha256":"{{VmReceiptContract.Digest(selection)}}","files":[{"name":"panel.png","length":{{Png.Length}},"sha256":"{{VmReceiptContract.Digest(Png)}}"}]}"""));

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_schema", code);
    }

    [Fact]
    public void ASignedNullDocumentIsRefused()
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();
        receipt.Sign("null"u8.ToArray());

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_schema", code);
    }

    [Theory]
    [InlineData("oc-fleet.other", 1)]
    [InlineData(VmReceiptContract.SelectionSchema, 2)]
    public void ASelectionOfAnUnknownSchemaIsRefused(string schema, int version)
    {
        // Arrange
        using var receipt = new MemoryReceipt();
        receipt.Selection = receipt.Selection with { Schema = schema, Version = version };
        receipt.Seal();

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_schema", code);
    }

    [Fact]
    public void ANullAllowlistEntryIsRefused()
    {
        // Arrange
        using var receipt = new MemoryReceipt();
        receipt.Selection = receipt.Selection with { Allowed = ["selected-vm", null!] };
        receipt.Seal();

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_schema", code);
    }

    [Fact]
    public void AnAlteredSelectionIsRefused()
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();
        receipt.Put(
            VmReceiptContract.SelectionFileName,
            VmReceiptContract.Encode(receipt.Selection with { Base = "another-base" }));

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_selection", code);
    }

    [Fact]
    public void AReceiptWithoutAVerifiedTeardownIsRefused()
    {
        // Arrange
        using var receipt = new MemoryReceipt();
        receipt.Receipt = receipt.Receipt with { TeardownVerified = false };
        receipt.Seal();

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_teardown", code);
    }

    [Theory]
    [InlineData("run-2", "selected-vm", "selected-vm")]
    [InlineData("run-1", "other-vm", "selected-vm")]
    [InlineData("run-1", "selected-vm", "other-vm")]
    public void AReceiptNotBoundToItsSelectionIsRefused(string runId, string vm, string allowed)
    {
        // Arrange
        using var receipt = new MemoryReceipt();
        receipt.Receipt = receipt.Receipt with { RunId = runId, Vm = vm };
        receipt.Selection = receipt.Selection with { Allowed = [allowed] };
        receipt.Seal();

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_mismatch", code);
    }

    [Theory]
    [InlineData("receipt.json")]
    [InlineData("receipt.sig")]
    [InlineData("selection.json")]
    [InlineData("files/after-panel.png")]
    public void AMissingFileIsRefused(string path)
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();
        receipt.Entries.Remove(path);

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_missing", code);
    }

    [Theory]
    [InlineData("receipt.json", 0)]
    [InlineData("receipt.sig", VmReceiptContract.MaxSignatureBytes + 1)]
    [InlineData("selection.json", VmReceiptContract.MaxDocumentBytes + 1)]
    [InlineData("files/after-panel.png", VmReceiptContract.MaxFileBytes + 1)]
    public void AnEmptyOrOversizedFileIsRefused(string path, int length)
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();
        receipt.Entries[path] = new VmReceiptEntry(path, VmReceiptEntryKind.File, length);

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_size", code);
    }

    [Theory]
    [InlineData("files/after-panel.png", VmReceiptEntryKind.Other)]
    [InlineData("files", VmReceiptEntryKind.File)]
    [InlineData("receipt.json", VmReceiptEntryKind.Directory)]
    public void ALinkOrMistypedEntryIsRefused(string path, VmReceiptEntryKind kind)
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();
        receipt.Entries[path] = new VmReceiptEntry(path, kind, 1);

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_unsafe_entry", code);
    }

    [Theory]
    [InlineData("files/extra.png")]
    [InlineData("run.log")]
    public void AnUnlistedFileIsRefused(string path)
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();
        receipt.Put(path, Png);

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_unexpected", code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(VmReceiptContract.MaxFiles + 1)]
    public void AFileCountOutsideTheBoundsIsRefused(int count)
    {
        // Arrange
        using var receipt = new MemoryReceipt();
        receipt.Receipt = receipt.Receipt with
        {
            Files = [.. Enumerable.Range(0, count).Select(index => new VmReceiptFile($"after-{index}.png", 1, "0"))],
        };
        receipt.Seal();

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_files", code);
    }

    [Theory]
    [InlineData("../after.png")]
    [InlineData("after.log")]
    [InlineData("-after.png")]
    [InlineData("After.png")]
    [InlineData("after-Panel.png")]
    [InlineData(".png")]
    [InlineData("panel.png")]
    [InlineData("panel-before.png")]
    [InlineData("after-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png")]
    public void AnUnsafeListedNameIsRefused(string name)
    {
        // Arrange
        using var receipt = new MemoryReceipt();
        receipt.Receipt = receipt.Receipt with { Files = [new VmReceiptFile(name, 1, "0")] };
        receipt.Seal();

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_name", code);
    }

    [Fact]
    public void ARepeatedListedNameIsRefused()
    {
        // Arrange
        using var receipt = new MemoryReceipt();
        receipt.Receipt = receipt.Receipt with { Files = [receipt.Receipt.Files[0], receipt.Receipt.Files[0]] };
        receipt.Seal();

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_name", code);
    }

    [Fact]
    public void ANullListedFileIsRefused()
    {
        // Arrange
        using var receipt = new MemoryReceipt();
        receipt.Receipt = receipt.Receipt with { Files = [null!] };
        receipt.Seal();

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_name", code);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(9)]
    public void TamperedFileBytesAreRefused(byte last)
    {
        // Arrange
        using MemoryReceipt receipt = new MemoryReceipt().Seal();
        receipt.Put("files/after-panel.png", last == 2 ? [.. Png[..^1], last] : [.. Png, last]);

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_digest", code);
    }

    [Fact]
    public void ASignedDiagnosticRenamedToPngIsRefused()
    {
        // Arrange
        var log = "host diagnostics"u8.ToArray();
        using var receipt = new MemoryReceipt();
        receipt.Receipt = receipt.Receipt with
        {
            Files = [new VmReceiptFile("after-panel.png", log.Length, VmReceiptContract.Digest(log))],
        };
        receipt.Seal();
        receipt.Put("files/after-panel.png", log);

        // Act
        var code = Code(receipt);

        // Assert
        Assert.Equal("vm_receipt_content", code);
    }
}
