using System.Security.Cryptography;
using OcFleet.Core;

namespace OcFleet.VmRunner;

internal sealed class ReceiptException(string code, string message) : VmRunnerException(code, message);

/// <summary>One artifact captured from the guest, not yet published.</summary>
internal sealed record VmCapturedFile(string Name, byte[] Content);

/// <summary>
/// Supplies the artifact batch of a run whose suites passed, while the guest still runs. Each name
/// is signed and states the artifact's role, so an implementation takes it from the host's own
/// capture step and never from a file name the guest chose.
/// </summary>
internal interface IVmBatchSource
{
    IReadOnlyList<VmCapturedFile> Capture(string runId);
}

internal sealed record VmRunRecord(
    string RunDirectory,
    string RunId,
    string Suite,
    VmPolicy Policy,
    IReadOnlyList<VmCapturedFile> Files,
    string TaskId,
    string HeadSha);

/// <summary>Write port for the signed run record. A failed publish leaves nothing behind.</summary>
internal interface IRunRecordPublisher
{
    void Publish(VmRunRecord record);
}

/// <summary>The capture ports of a run, with the task and submitted commit the host binds it to.</summary>
internal sealed record VmReceiptCapture(
    IVmBatchSource Source,
    IRunRecordPublisher Publisher,
    string TaskId,
    string HeadSha);

internal interface IReceiptStore
{
    void CreateDirectory(string path);

    void WriteNew(string path, byte[] content);

    void Move(string source, string destination);

    void Discard(string path);
}

internal sealed class FileReceiptStore : IReceiptStore
{
    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public void WriteNew(string path, byte[] content)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(content);
        stream.Flush(flushToDisk: true);
    }

    // Fails when the destination exists, so a published receipt is never overwritten.
    public void Move(string source, string destination) => Directory.Move(source, destination);

    public void Discard(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}

/// <summary>
/// Writes the receipt into a temporary sibling, verifies it with the same contract a reader uses,
/// and renames it into place in one step.
/// </summary>
internal sealed class AtomicRunRecordPublisher(ReceiptSigner signer, IReceiptStore store, IClock clock)
    : IRunRecordPublisher
{
    public const string DirectoryName = "receipt";

    public void Publish(VmRunRecord record)
    {
        // Names become paths, so they are checked before anything is written.
        if (record.Files.Any(file => !VmReceiptContract.IsArtifactName(file.Name)))
        {
            throw new ReceiptException(
                "vm_receipt_name",
                "a captured file has an unsafe or role-less name; nothing was published");
        }

        var staging = Path.Combine(record.RunDirectory, $".{DirectoryName}-{Guid.NewGuid():N}");
        try
        {
            Stage(staging, record);
            _ = VmReceiptContract.Verify(new DirectoryReceiptFiles(staging), signer.PublicPem);
            store.Move(staging, Path.Combine(record.RunDirectory, DirectoryName));
        }
        catch (FleetException exception)
        {
            throw new ReceiptException(exception.Code, $"the captured batch was rejected: {exception.Message}");
        }
        finally
        {
            store.Discard(staging);
        }
    }

    private void Stage(string staging, VmRunRecord record)
    {
        var filesDirectory = Path.Combine(staging, VmReceiptContract.FilesDirectoryName);
        store.CreateDirectory(filesDirectory);
        var files = new List<VmReceiptFile>();
        foreach (VmCapturedFile file in record.Files)
        {
            store.WriteNew(Path.Combine(filesDirectory, file.Name), file.Content);
            files.Add(new VmReceiptFile(file.Name, file.Content.Length, VmReceiptContract.Digest(file.Content)));
        }

        var selection = VmReceiptContract.Encode(new VmRunSelection(
            VmReceiptContract.SelectionSchema,
            VmReceiptContract.SelectionVersion,
            record.RunId,
            record.Policy.Driver,
            record.Policy.SelectedId,
            record.Policy.Selected,
            record.Policy.Allowed));
        store.WriteNew(Path.Combine(staging, VmReceiptContract.SelectionFileName), selection);
        var receipt = VmReceiptContract.Encode(new VmReceipt(
            VmReceiptContract.ReceiptSchema,
            VmReceiptContract.ReceiptVersion,
            record.RunId,
            record.Suite,
            record.Policy.Selected,
            clock.UtcNow,
            TeardownVerified: true,
            VmReceiptContract.Digest(selection),
            files,
            record.TaskId,
            record.HeadSha));
        store.WriteNew(Path.Combine(staging, VmReceiptContract.ReceiptFileName), receipt);
        store.WriteNew(Path.Combine(staging, VmReceiptContract.SignatureFileName), signer.Sign(receipt));
    }
}

/// <summary>
/// The publication step of one run: it captures only after the suites passed and publishes only
/// after collection and teardown succeeded.
/// </summary>
internal sealed class ReceiptStep(VmReceiptCapture? capture, string runDirectory, string runId, string suite, VmPolicy policy)
{
    private IReadOnlyList<VmCapturedFile>? _batch;

    public bool Collected { get; set; }

    public string? Error { get; private set; }

    public void Capture(string? primaryError)
    {
        if (primaryError is null)
        {
            _batch = capture?.Source.Capture(runId);
        }
    }

    public void Publish(bool teardownVerified, List<string> logLines)
    {
        // A batch exists only when capture was configured and every earlier step returned normally.
        if (capture is null || _batch is null || !Collected || !teardownVerified)
        {
            return;
        }

        try
        {
            capture.Publisher.Publish(
                new VmRunRecord(runDirectory, runId, suite, policy, _batch, capture.TaskId, capture.HeadSha));
            logLines.Add("receipt=published");
        }
        catch (Exception exception) when (exception
            is VmRunnerException or IOException or UnauthorizedAccessException or CryptographicException)
        {
            Error = $"cannot publish the run receipt: {exception.Message}";
        }
    }
}

/// <summary>Holds the runner-only P-256 private key.</summary>
internal sealed class ReceiptSigner
{
    public const string KeyVariable = "OC_FLEET_VM_SIGNING_KEY";

    private const int MaxKeyBytes = 16 * 1024;
    private const UnixFileMode OwnerModes = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly string _privatePem;

    private ReceiptSigner(string privatePem, string publicPem)
    {
        _privatePem = privatePem;
        PublicPem = publicPem;
    }

    public string PublicPem { get; }

    public static ReceiptSigner Load(string path, IReadOnlyList<string> forbiddenDirectories, bool isWindows = false)
    {
        try
        {
            RequirePrivateLocation(path, forbiddenDirectories);
            RequireOwnerOnly(path, isWindows);
            var pem = System.Text.Encoding.UTF8.GetString(BoundedFile.Read(path, MaxKeyBytes));
            using ECDsa key = ImportPrivateKey(pem);
            return new ReceiptSigner(pem, key.ExportSubjectPublicKeyInfoPem());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FleetException)
        {
            throw Reject("cannot be read as a non-empty key file");
        }
    }

    public byte[] Sign(byte[] content)
    {
        using ECDsa key = ImportPrivateKey(_privatePem);
        return key.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    private static void RequirePrivateLocation(string path, IReadOnlyList<string> forbiddenDirectories)
    {
        if (!Path.IsPathFullyQualified(path) || new FileInfo(path).LinkTarget is not null)
        {
            throw Reject("must be an absolute path that is not a symbolic link");
        }

        if (forbiddenDirectories.Any(directory => CanonicalPath.IsWithin(path, directory)))
        {
            throw Reject("must be outside the project and workspace directories");
        }
    }

    private static void RequireOwnerOnly(string path, bool isWindows)
    {
        if (OperatingSystem.IsWindows() || isWindows)
        {
            return;
        }

        if ((File.GetUnixFileMode(path) & ~OwnerModes) != UnixFileMode.None)
        {
            throw Reject("must be accessible to its owner only (chmod 600)");
        }
    }

    private static ECDsa ImportPrivateKey(string pem)
    {
        var key = ECDsa.Create();
        try
        {
            if (PemEncoding.TryFind(pem, out PemFields fields) && pem[fields.Label] is "PRIVATE KEY" or "EC PRIVATE KEY")
            {
                key.ImportFromPem(pem);
                if (VmReceiptContract.IsP256(key))
                {
                    return key;
                }
            }
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
            key.Dispose();
            throw Reject("is not a readable private key");
        }

        key.Dispose();
        throw Reject("is not an unencrypted P-256 private key");
    }

    private static ReceiptException Reject(string problem) =>
        new("vm_receipt_key", $"the signing key named by {KeyVariable} {problem}");
}

/// <summary>
/// The offline read path: it loads the pin and verifies a receipt directory. It starts no process,
/// reads no policy, takes no lock, and writes nothing.
/// </summary>
internal static class ReceiptVerification
{
    public static VmReceipt Verify(string directory, string pinPath, string currentDirectory)
    {
        var receiptDirectory = Path.GetFullPath(directory, currentDirectory);
        var pin = Path.GetFullPath(pinPath, currentDirectory);
        List<string> forbidden = [receiptDirectory];
        var checkout = EnclosingCheckout(currentDirectory);
        if (checkout is not null)
        {
            forbidden.Add(checkout);
        }

        return VmReceiptContract.Verify(
            new DirectoryReceiptFiles(receiptDirectory),
            new FileVmReceiptPin(pin, forbidden).ReadPublicPem()!);
    }

    private static string? EnclosingCheckout(string start)
    {
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            var marker = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(marker) || File.Exists(marker))
            {
                return directory.FullName;
            }
        }

        return null;
    }
}
