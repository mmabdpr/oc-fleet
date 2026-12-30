using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace OcFleet.Core;

/// <summary>The VM selection a run was bound to, as published next to its receipt.</summary>
public sealed record VmRunSelection(
    string Schema,
    int Version,
    string RunId,
    string Driver,
    string Base,
    string Selected,
    IReadOnlyList<string> Allowed);

/// <summary>One published artifact: its name, byte length, and lowercase SHA-256.</summary>
public sealed record VmReceiptFile(string Name, long Length, string Sha256);

/// <summary>
/// The signed statement that a run passed and its guest state was torn down. The signature covers
/// the exact bytes of <c>receipt.json</c>. The host names the task and the submitted commit the run
/// was for; the guest cannot set either.
/// </summary>
public sealed record VmReceipt(
    string Schema,
    int Version,
    string RunId,
    string Suite,
    string Vm,
    DateTimeOffset CompletedAtUtc,
    bool TeardownVerified,
    string SelectionSha256,
    IReadOnlyList<VmReceiptFile> Files,
    string TaskId,
    string HeadSha);

public enum VmReceiptEntryKind
{
    File,
    Directory,
    Other,
}

/// <summary>One entry of a receipt directory, named by its '/'-separated relative path.</summary>
public sealed record VmReceiptEntry(string Path, VmReceiptEntryKind Kind, long Length);

/// <summary>Read-only access to one published receipt directory.</summary>
public interface IVmReceiptFiles
{
    /// <summary>
    /// Lists the top-level entries and the entries of the <c>files</c> directory without
    /// following symbolic links.
    /// </summary>
    IReadOnlyList<VmReceiptEntry> List();

    /// <summary>Reads at most <paramref name="maxBytes"/> bytes; a longer file is an error.</summary>
    byte[] Read(string path, int maxBytes);
}

/// <summary>
/// Version 2 of the VM run receipt: its canonical encoding and its offline verification against a
/// pinned P-256 public key. Verification only reads through <see cref="IVmReceiptFiles"/>.
/// </summary>
public static class VmReceiptContract
{
    public const string ReceiptSchema = "oc-fleet.vm-receipt";
    public const string SelectionSchema = "oc-fleet.vm-selection";
    public const int ReceiptVersion = 2;
    public const int SelectionVersion = 1;
    public const string ReceiptFileName = "receipt.json";
    public const string SignatureFileName = "receipt.sig";
    public const string SelectionFileName = "selection.json";
    public const string FilesDirectoryName = "files";
    public const int MaxDocumentBytes = 64 * 1024;
    public const int MaxSignatureBytes = 256;
    public const int MaxFileBytes = 16 * 1024 * 1024;
    public const int MaxFiles = 32;

    private const int MaxNameLength = 64;
    private const int MaxTaskIdLength = 64;
    private const string PublicKeyLabel = "PUBLIC KEY";
    private const string P256Oid = "1.2.840.10045.3.1.7";

    private static readonly SearchValues<char> NameCharacters =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789-");

    private static readonly SearchValues<char> HexCharacters = SearchValues.Create("0123456789abcdef");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Strict)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static byte[] Encode(VmReceipt receipt) => JsonSerializer.SerializeToUtf8Bytes(receipt, Json);

    public static byte[] Encode(VmRunSelection selection) => JsonSerializer.SerializeToUtf8Bytes(selection, Json);

    public static string Digest(ReadOnlySpan<byte> content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>
    /// True for a lowercase PNG file name made of letters, digits, and inner hyphens that starts
    /// with its role, <c>before</c> or <c>after</c>. Anything else, including logs and other
    /// diagnostics, is not a publishable artifact.
    /// </summary>
    public static bool IsArtifactName(string name) =>
        name.Length <= MaxNameLength
        && (name.StartsWith("before", StringComparison.Ordinal) || name.StartsWith("after", StringComparison.Ordinal))
        && name.EndsWith(".png", StringComparison.Ordinal)
        && name.AsSpan(0, name.Length - 4).IndexOfAnyExcept(NameCharacters) < 0;

    /// <summary>True for <c>T-</c> followed by at least four ASCII digits, at most 64 characters.</summary>
    public static bool IsTaskId(string value) =>
        value.Length is >= 6 and <= MaxTaskIdLength
        && value.StartsWith("T-", StringComparison.Ordinal)
        && value.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0;

    private static bool IsHeadSha(string value) =>
        value.Length is 40 or 64 && value.AsSpan().IndexOfAnyExcept(HexCharacters) < 0;

    /// <summary>
    /// Verifies the directory against the pinned public key and returns the signed receipt.
    /// Every rejection is a <see cref="FleetException"/> with a stable <c>vm_receipt_*</c> code.
    /// </summary>
    public static VmReceipt Verify(IVmReceiptFiles files, string publicPem)
    {
        using ECDsa key = ImportPin(publicPem);
        Dictionary<string, VmReceiptEntry> entries = Index(files.List());
        var receiptBytes = ReadEntry(files, entries, ReceiptFileName, MaxDocumentBytes);
        var signature = ReadEntry(files, entries, SignatureFileName, MaxSignatureBytes);
        VmReceipt receipt = VerifySigned(
            key,
            receiptBytes,
            signature,
            () => ReadEntry(files, entries, SelectionFileName, MaxDocumentBytes));
        RequireExactFiles(entries, receipt.Files);
        foreach (VmReceiptFile file in receipt.Files)
        {
            RequireContent(files, entries, file);
        }

        return receipt;
    }

    /// <summary>
    /// Verifies the three signed documents of a run without its directory. It proves nothing about
    /// any artifact bytes until <see cref="RequireArtifact"/> matches them against the result.
    /// </summary>
    public static VmReceipt Verify(byte[] receipt, byte[] signature, byte[] selection, string publicPem)
    {
        using ECDsa key = ImportPin(publicPem);
        RequireSize(ReceiptFileName, receipt.Length, MaxDocumentBytes);
        RequireSize(SignatureFileName, signature.Length, MaxSignatureBytes);
        RequireSize(SelectionFileName, selection.Length, MaxDocumentBytes);
        VmReceipt verified = VerifySigned(key, receipt, signature, () => selection);
        _ = RequireFileNames(verified.Files);
        return verified;
    }

    /// <summary>
    /// Requires <paramref name="content"/> to be the PNG artifact that a verified receipt lists
    /// under <paramref name="name"/>.
    /// </summary>
    public static void RequireArtifact(VmReceipt receipt, string name, byte[] content)
    {
        VmReceiptFile file = receipt.Files.FirstOrDefault(
                listed => string.Equals(listed.Name, name, StringComparison.Ordinal))
            ?? throw Reject("vm_receipt_name", $"the receipt does not list '{name}'");
        RequireBytes(file, content);
    }

    private static VmReceipt VerifySigned(
        ECDsa key,
        byte[] receiptBytes,
        byte[] signature,
        Func<byte[]> readSelection)
    {
        if (!key.VerifyData(receiptBytes, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
        {
            throw Reject("vm_receipt_signature", "the receipt signature does not match the pinned key");
        }

        VmReceipt receipt = Decode<VmReceipt>(receiptBytes, ReceiptFileName);
        RequireSchema(receipt.Schema, ReceiptSchema, receipt.Version, ReceiptVersion);
        RequireBinding(receipt);
        var selectionBytes = readSelection();
        if (!string.Equals(Digest(selectionBytes), receipt.SelectionSha256, StringComparison.Ordinal))
        {
            throw Reject("vm_receipt_selection", "the selection does not match its signed digest");
        }

        VmRunSelection selection = Decode<VmRunSelection>(selectionBytes, SelectionFileName);
        RequireSchema(selection.Schema, SelectionSchema, selection.Version, SelectionVersion);
        if (selection.Allowed.Any(name => name is null))
        {
            throw Reject("vm_receipt_schema", "the allowlist contains a null entry");
        }

        RequireConsistent(receipt, selection);
        return receipt;
    }

    private static ECDsa ImportPin(string publicPem)
    {
        // Only a public key may be a pin: a private key would also import and verify.
        if (!PemEncoding.TryFind(publicPem, out PemFields fields)
            || !publicPem.AsSpan()[fields.Label].SequenceEqual(PublicKeyLabel))
        {
            throw Reject("vm_receipt_pin", "the pin is not a PEM public key");
        }

        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(publicPem);
            if (IsP256(key))
            {
                return key;
            }
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
            key.Dispose();
            throw Reject("vm_receipt_pin", "the pin cannot be read as an elliptic curve public key");
        }

        key.Dispose();
        throw Reject("vm_receipt_pin", "the pin is not a P-256 public key");
    }

    /// <summary>True when the key is on the NIST P-256 curve.</summary>
    public static bool IsP256(ECDsa key) =>
        string.Equals(key.ExportParameters(false).Curve.Oid.Value, P256Oid, StringComparison.Ordinal);

    private static Dictionary<string, VmReceiptEntry> Index(IReadOnlyList<VmReceiptEntry> listed)
    {
        var entries = new Dictionary<string, VmReceiptEntry>(StringComparer.Ordinal);
        foreach (VmReceiptEntry entry in listed)
        {
            var expected = entry.Path == FilesDirectoryName ? VmReceiptEntryKind.Directory : VmReceiptEntryKind.File;
            if (entry.Kind != expected)
            {
                throw Reject("vm_receipt_unsafe_entry", $"'{entry.Path}' is a link or has the wrong type");
            }

            entries[entry.Path] = entry;
        }

        return entries;
    }

    private static byte[] ReadEntry(
        IVmReceiptFiles files,
        Dictionary<string, VmReceiptEntry> entries,
        string path,
        int maxBytes)
    {
        if (!entries.TryGetValue(path, out VmReceiptEntry? entry))
        {
            throw Reject("vm_receipt_missing", $"'{path}' is missing");
        }

        // An empty entry is rejected before it is opened: a named pipe also reports no length.
        RequireSize(path, entry.Length, maxBytes);
        return files.Read(path, maxBytes);
    }

    private static void RequireSize(string path, long length, int maxBytes)
    {
        if (length <= 0 || length > maxBytes)
        {
            throw Reject("vm_receipt_size", $"'{path}' is empty or larger than {maxBytes} bytes");
        }
    }

    private static T Decode<T>(byte[] content, string name)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(content, Json)
                ?? throw Reject("vm_receipt_schema", $"'{name}' is null");
        }
        catch (JsonException)
        {
            throw Reject(
                "vm_receipt_schema",
                $"'{name}' is not strict JSON of its version (unknown, duplicate, missing, null, or mistyped field)");
        }
    }

    private static void RequireSchema(string schema, string expected, int version, int expectedVersion)
    {
        if (!string.Equals(schema, expected, StringComparison.Ordinal) || version != expectedVersion)
        {
            throw Reject("vm_receipt_schema", $"expected schema '{expected}' version {expectedVersion}");
        }
    }

    private static void RequireBinding(VmReceipt receipt)
    {
        if (!IsTaskId(receipt.TaskId) || !IsHeadSha(receipt.HeadSha))
        {
            throw Reject("vm_receipt_binding", "the receipt does not name a well-formed task and head commit");
        }
    }

    private static void RequireConsistent(VmReceipt receipt, VmRunSelection selection)
    {
        if (!receipt.TeardownVerified)
        {
            throw Reject("vm_receipt_teardown", "the receipt does not attest a verified teardown");
        }

        var bound = string.Equals(receipt.RunId, selection.RunId, StringComparison.Ordinal)
            && string.Equals(receipt.Vm, selection.Selected, StringComparison.Ordinal)
            && selection.Allowed.Contains(selection.Selected, StringComparer.Ordinal);
        if (!bound)
        {
            throw Reject("vm_receipt_mismatch", "the receipt and the selection do not describe the same run and VM");
        }
    }

    private static void RequireExactFiles(
        Dictionary<string, VmReceiptEntry> entries,
        IReadOnlyList<VmReceiptFile> files)
    {
        HashSet<string> expected = RequireFileNames(files);
        var extra = entries.Keys.FirstOrDefault(path => !expected.Contains(path));
        if (extra is not null)
        {
            throw Reject("vm_receipt_unexpected", $"'{extra}' is not listed in the receipt");
        }
    }

    /// <summary>Returns every path a directory with these listed files may hold.</summary>
    private static HashSet<string> RequireFileNames(IReadOnlyList<VmReceiptFile> files)
    {
        if (files.Count is 0 or > MaxFiles)
        {
            throw Reject("vm_receipt_files", $"a receipt lists between 1 and {MaxFiles} files");
        }

        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            ReceiptFileName,
            SignatureFileName,
            SelectionFileName,
            FilesDirectoryName,
        };
        foreach (VmReceiptFile? file in files)
        {
            if (file is null || !IsArtifactName(file.Name) || !expected.Add($"{FilesDirectoryName}/{file.Name}"))
            {
                throw Reject("vm_receipt_name", "a listed file name is missing, unsafe, or repeated");
            }
        }

        return expected;
    }

    private static void RequireContent(
        IVmReceiptFiles files,
        Dictionary<string, VmReceiptEntry> entries,
        VmReceiptFile file)
    {
        RequireBytes(file, ReadEntry(files, entries, $"{FilesDirectoryName}/{file.Name}", MaxFileBytes));
    }

    private static void RequireBytes(VmReceiptFile file, byte[] content)
    {
        if (content.Length != file.Length || !string.Equals(Digest(content), file.Sha256, StringComparison.Ordinal))
        {
            throw Reject("vm_receipt_digest", $"'{file.Name}' does not match its signed length and digest");
        }

        if (!content.AsSpan().StartsWith(PngSignature))
        {
            throw Reject("vm_receipt_content", $"'{file.Name}' is not a PNG image");
        }
    }

    private static FleetException Reject(string code, string message) => new(message, code);
}
