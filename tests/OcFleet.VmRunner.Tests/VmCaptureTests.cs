using System.Security.Cryptography;
using System.Text;
using OcFleet.Core;

namespace OcFleet.VmRunner.Tests;

/// <summary>
/// Publication tests: collaboration tests of when a run publishes its receipt, and contract tests
/// of the publisher, key loading, and reader over the real filesystem.
/// </summary>
public sealed class VmCaptureTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1];
    private static readonly VmPolicy Policy = new("tart", "selected-vm", "ui-test-base", ["selected-vm"]);
    private const string Head = "0123456789abcdef0123456789abcdef01234567";

    private sealed class StubSource(Func<IReadOnlyList<VmCapturedFile>> capture) : IVmBatchSource
    {
        public IReadOnlyList<VmCapturedFile> Capture(string runId) => capture();
    }

    private sealed class SpyPublisher(Action<VmRunRecord> publish) : IRunRecordPublisher
    {
        public void Publish(VmRunRecord record) => publish(record);
    }

    /// <summary>Failure double: the real store, failing at one chosen step.</summary>
    private sealed class FailingStore(string failOn) : IReceiptStore
    {
        private readonly FileReceiptStore _inner = new();

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void WriteNew(string path, byte[] content)
        {
            ThrowOn(Path.GetFileName(path));
            _inner.WriteNew(path, content);
        }

        public void Move(string source, string destination)
        {
            ThrowOn("move");
            _inner.Move(source, destination);
        }

        public void Discard(string path) => _inner.Discard(path);

        private void ThrowOn(string step)
        {
            if (step == failOn)
            {
                throw new IOException("disk full");
            }
        }
    }

    private sealed class RunFixture : IDisposable
    {
        public TestWorkspace Workspace { get; } = new();
        public FakeVmDriver Driver { get; } = new();
        public FakeRunLock RunLock { get; } = new();
        public StringWriter Error { get; } = new();
        public List<string> Events { get; } = [];
        public List<VmRunRecord> Published { get; } = [];
        public Func<IReadOnlyList<VmCapturedFile>> Capture { get; set; } = () => [new VmCapturedFile("after-panel.png", Png)];
        public Action PublishBehavior { get; set; } = () => { };
        public Func<ExecCommand, ProcessResult?> Override { get; set; } = _ => null;

        public RunFixture()
        {
            Driver.ExecuteHandler = command => Override(command) ?? Execute(command);
            Driver.StopCallback = () => Events.Add("stop");
        }

        public string RunLog => File.ReadAllText(Workspace.PathFor("artifacts/run-001/run.log"));

        public int Run(bool keep = false)
        {
            var receipts = new VmReceiptCapture(
                new StubSource(() => Capture()),
                new SpyPublisher(record =>
                {
                    Events.Add($"publish:cleared={RunLock.Cleared}");
                    PublishBehavior();
                    Published.Add(record);
                }),
                "T-0001",
                Head);
            var service = new VmRunnerService(
                new PolicyGuard(new FakePolicyStore(PolicyResult.Success(Policy))),
                (_, _, _, _) => Driver,
                _ => new FakeAuditLog(),
                RunLock,
                new FakeRunIdSource(),
                new FakeWaiter(),
                new StringWriter(),
                Error,
                readyAttempts: 3,
                channelAttempts: 3,
                receipts: receipts);
            return service.Run(new VmRunRequest(
                Workspace.Root,
                Workspace.PathFor("workspace"),
                "e2e",
                Workspace.PathFor("artifacts"),
                "/tmp/guest",
                keep,
                false,
                string.Empty,
                false));
        }

        private static ProcessResult Execute(ExecCommand command)
        {
            var text = string.Join(' ', command.Arguments) switch
            {
                "id -u" => command.AsRoot ? "0\n" : "501\n",
                "sh -c command -v node" => "/usr/bin/node\n",
                "/usr/bin/node --version" => "v26.15.1\n",
                _ => "ok",
            };
            return new ProcessResult(0, Encoding.UTF8.GetBytes(text), []);
        }

        public void Dispose() => Workspace.Dispose();
    }

    private static bool IsSuiteCommand(ExecCommand command) => command.Arguments.Contains("test:e2e");

    // Test kind: collaboration test between runner orchestration and owned ports.
    [Fact]
    public void APassingRunPublishesAfterTeardownAndBeforeTheVmStops()
    {
        // Arrange
        using var fixture = new RunFixture();

        // Act
        var exit = fixture.Run();

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["publish:cleared=1", "stop"], fixture.Events);
        VmRunRecord record = Assert.Single(fixture.Published);
        Assert.Equal(("run-001", "e2e", "selected-vm"), (record.RunId, record.Suite, record.Policy.Selected));
        Assert.Contains("receipt=published", fixture.RunLog, StringComparison.Ordinal);
    }

    // Test kind: collaboration test: the binding comes from the host, whatever the guest prints.
    [Fact]
    public void GuestOutputCannotSetTheTaskOrTheHead()
    {
        // Arrange
        using var fixture = new RunFixture
        {
            Override = command => IsSuiteCommand(command)
                ? new ProcessResult(0, Encoding.UTF8.GetBytes("{\"taskId\":\"T-9999\",\"headSha\":\"f\"}"), [])
                : null,
        };

        // Act
        _ = fixture.Run();

        // Assert
        VmRunRecord record = Assert.Single(fixture.Published);
        Assert.Equal(("T-0001", Head), (record.TaskId, record.HeadSha));
    }

    // Test kind: collaboration test.
    [Fact]
    public void AKeptRunPublishesWithoutStoppingTheVm()
    {
        // Arrange
        using var fixture = new RunFixture();

        // Act
        var exit = fixture.Run(keep: true);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["publish:cleared=1"], fixture.Events);
    }

    // Test kind: collaboration test with a failing suite.
    [Fact]
    public void AFailedSuitePublishesNothing()
    {
        // Arrange
        using var fixture = new RunFixture
        {
            Override = command => IsSuiteCommand(command) ? new ProcessResult(1, [], []) : null,
        };

        // Act
        var exit = fixture.Run();

        // Assert
        Assert.Equal(1, exit);
        Assert.Empty(fixture.Published);
    }

    // Test kind: collaboration test with a crash double outside the handled failure types.
    [Fact]
    public void AnUnexpectedSuiteCrashPublishesNothing()
    {
        // Arrange
        using var fixture = new RunFixture
        {
            Override = command => IsSuiteCommand(command) ? throw new InvalidOperationException("crash") : null,
        };

        // Act
        var crash = Record.Exception(() => fixture.Run());

        // Assert
        Assert.IsType<InvalidOperationException>(crash);
        Assert.Empty(fixture.Published);
        Assert.Equal(["stop"], fixture.Events);
    }

    // Test kind: collaboration test with a failing capture source.
    [Fact]
    public void AFailedCaptureFailsTheRunAndPublishesNothing()
    {
        // Arrange
        using var fixture = new RunFixture { Capture = () => throw new DriverUnavailableException("no capture") };

        // Act
        var exit = fixture.Run();

        // Assert
        Assert.Equal(1, exit);
        Assert.Empty(fixture.Published);
    }

    // Test kind: collaboration test with unverified teardown.
    [Fact]
    public void AFailedTeardownPublishesNothing()
    {
        // Arrange
        using var fixture = new RunFixture();
        fixture.RunLock.FailClear = true;

        // Act
        var exit = fixture.Run();

        // Assert
        Assert.Equal(1, exit);
        Assert.Empty(fixture.Published);
    }

    // Test kind: collaboration test with a failing artifact collection.
    [Fact]
    public void AFailedCollectionPublishesNothing()
    {
        // Arrange
        using var fixture = new RunFixture();
        fixture.Driver.PathExistsHandler = () => true;
        fixture.Driver.CopyOutError = new IOException("copy failed");

        // Act
        var exit = fixture.Run();

        // Assert
        Assert.Equal(1, exit);
        Assert.Empty(fixture.Published);
    }

    // Test kind: collaboration test with a failing publisher.
    [Fact]
    public void APublishFailureFailsTheRunAndStillStopsTheVm()
    {
        // Arrange
        using var fixture = new RunFixture { PublishBehavior = () => throw new IOException("disk full") };

        // Act
        var exit = fixture.Run();

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal("stop", fixture.Events[^1]);
        Assert.Contains("cannot publish the run receipt: disk full", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("receipt_error=", fixture.RunLog, StringComparison.Ordinal);
    }

    private sealed class PublishFixture : IDisposable
    {
        public TestWorkspace Workspace { get; } = new();
        public TestWorkspace Keys { get; } = new();

        public PublishFixture()
        {
            RunDirectory = Workspace.PathFor("run");
            Directory.CreateDirectory(RunDirectory);
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            PublicPem = key.ExportSubjectPublicKeyInfoPem();
            KeyPath = WriteKey("key.pem", key.ExportPkcs8PrivateKeyPem());
        }

        public string RunDirectory { get; }
        public string PublicPem { get; }
        public string KeyPath { get; }
        public string ReceiptDirectory => Path.Combine(RunDirectory, "receipt");

        public string WriteKey(string name, string content)
        {
            var path = Keys.PathFor(name);
            File.WriteAllText(path, content);
            OwnerOnly(path);
            return path;
        }

        public AtomicRunRecordPublisher Publisher(IReceiptStore? store = null) =>
            new(ReceiptSigner.Load(KeyPath, [Workspace.Root]), store ?? new FileReceiptStore(), new FakeClock());

        public VmRunRecord Record(params VmCapturedFile[] files) => new(
            RunDirectory,
            "run-001",
            "e2e",
            Policy,
            files.Length == 0 ? [new VmCapturedFile("after-panel.png", Png)] : files,
            "T-0001",
            Head);

        public string[] RunEntries() =>
            Directory.GetFileSystemEntries(RunDirectory).Select(path => Path.GetFileName(path)!).ToArray();

        public void Dispose()
        {
            Workspace.Dispose();
            Keys.Dispose();
        }

        private static void OwnerOnly(string path)
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    private static string? Code(Exception? exception) => exception switch
    {
        VmRunnerException runner => runner.Code,
        FleetException fleet => fleet.Code,
        _ => null,
    };

    // Test kind: contract test from the publisher to the Core reader over the real filesystem.
    [Fact]
    public void APublishedReceiptIsAcceptedByTheReader()
    {
        // Arrange
        using var fixture = new PublishFixture();
        AtomicRunRecordPublisher publisher = fixture.Publisher();
        publisher.Publish(fixture.Record());

        // Act
        VmReceipt receipt = VmReceiptContract.Verify(
            new DirectoryReceiptFiles(fixture.ReceiptDirectory), fixture.PublicPem);

        // Assert
        Assert.Equal("run-001", receipt.RunId);
        Assert.Equal(new FakeClock().UtcNow, receipt.CompletedAtUtc);
        Assert.Equal(("T-0001", Head), (receipt.TaskId, receipt.HeadSha));
        Assert.Equal(["receipt"], fixture.RunEntries());
    }

    // Test kind: contract test with a crash double for each write step.
    [Theory]
    [InlineData("after-panel.png")]
    [InlineData("receipt.json")]
    [InlineData("receipt.sig")]
    [InlineData("move")]
    public void AFailedPublishLeavesNothingBehind(string step)
    {
        // Arrange
        using var fixture = new PublishFixture();
        AtomicRunRecordPublisher publisher = fixture.Publisher(new FailingStore(step));

        // Act
        var failure = Record.Exception(() => publisher.Publish(fixture.Record()));

        // Assert
        Assert.IsType<IOException>(failure);
        Assert.Empty(fixture.RunEntries());
    }

    // Test kind: contract test of the no-overwrite guarantee.
    [Fact]
    public void AnExistingReceiptIsNeverOverwritten()
    {
        // Arrange
        using var fixture = new PublishFixture();
        AtomicRunRecordPublisher publisher = fixture.Publisher();
        publisher.Publish(fixture.Record());
        var original = File.ReadAllBytes(Path.Combine(fixture.ReceiptDirectory, "receipt.json"));

        // Act
        var failure = Record.Exception(
            () => publisher.Publish(fixture.Record(new VmCapturedFile("before-panel.png", Png))));

        // Assert
        Assert.IsType<IOException>(failure);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(fixture.ReceiptDirectory, "receipt.json")));
        Assert.Equal(["receipt"], fixture.RunEntries());
    }

    // Test kind: contract test of batch rejection.
    [Theory]
    [InlineData("../escape.png", "vm_receipt_name")]
    [InlineData("run.log", "vm_receipt_name")]
    [InlineData("panel.png", "vm_receipt_name")]
    public void AnUnsafeCapturedNameIsRefusedBeforeAnyWrite(string name, string expected)
    {
        // Arrange
        using var fixture = new PublishFixture();
        AtomicRunRecordPublisher publisher = fixture.Publisher();

        // Act
        var failure = Record.Exception(() => publisher.Publish(fixture.Record(new VmCapturedFile(name, Png))));

        // Assert
        Assert.Equal(expected, Code(failure));
        Assert.Empty(fixture.RunEntries());
    }

    // Test kind: contract test of batch rejection by the shared verifier.
    [Fact]
    public void ACapturedDiagnosticThatIsNotAnImagePublishesNothing()
    {
        // Arrange
        using var fixture = new PublishFixture();
        AtomicRunRecordPublisher publisher = fixture.Publisher();

        // Act
        var failure = Record.Exception(
            () => publisher.Publish(fixture.Record(new VmCapturedFile("after-panel.png", "log"u8.ToArray()))));

        // Assert
        Assert.Equal("vm_receipt_content", Code(failure));
        Assert.Empty(fixture.RunEntries());
    }

    // Test kind: contract test of the publisher's binding check by the shared verifier.
    [Fact]
    public void AMalformedBindingPublishesNothing()
    {
        // Arrange
        using var fixture = new PublishFixture();
        AtomicRunRecordPublisher publisher = fixture.Publisher();

        // Act
        var failure = Record.Exception(() => publisher.Publish(fixture.Record() with { HeadSha = "HEAD" }));

        // Assert
        Assert.Equal("vm_receipt_binding", Code(failure));
        Assert.Empty(fixture.RunEntries());
    }

    // Test kind: contract test of key content checks.
    [Theory]
    [InlineData("garbage")]
    [InlineData("-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----\n")]
    [InlineData("")]
    public void AnUnusableKeyFileIsRefused(string content)
    {
        // Arrange
        using var fixture = new PublishFixture();
        var path = fixture.WriteKey("bad.pem", content);

        // Act
        var failure = Record.Exception(() => ReceiptSigner.Load(path, []));

        // Assert
        Assert.Equal("vm_receipt_key", Code(failure));
    }

    // Test kind: contract test of key type checks.
    [Fact]
    public void APublicKeyIsNotASigningKey()
    {
        // Arrange
        using var fixture = new PublishFixture();
        var path = fixture.WriteKey("public.pem", fixture.PublicPem);

        // Act
        var failure = Record.Exception(() => ReceiptSigner.Load(path, []));

        // Assert
        Assert.Equal("vm_receipt_key", Code(failure));
    }

    // Test kind: contract test of key type checks.
    [Fact]
    public void AKeyOnAnotherCurveIsRefused()
    {
        // Arrange
        using var fixture = new PublishFixture();
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var path = fixture.WriteKey("p384.pem", other.ExportECPrivateKeyPem());

        // Act
        var failure = Record.Exception(() => ReceiptSigner.Load(path, []));

        // Assert
        Assert.Equal("vm_receipt_key", Code(failure));
    }

    // Test kind: true external-boundary integration test (filesystem permissions).
    [Fact]
    public void AKeyReadableByOthersIsRefused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new PublishFixture();
        File.SetUnixFileMode(fixture.KeyPath, UnixFileMode.UserRead | UnixFileMode.GroupRead);

        // Act
        var failure = Record.Exception(() => ReceiptSigner.Load(fixture.KeyPath, []));

        // Assert
        Assert.Equal("vm_receipt_key", Code(failure));
    }

    // Test kind: state-based unit test of the Windows seam, which has no Unix modes to check.
    [Fact]
    public void TheModeCheckIsSkippedOnWindows()
    {
        // Arrange
        using var fixture = new PublishFixture();

        // Act
        var signer = ReceiptSigner.Load(fixture.KeyPath, [], isWindows: true);

        // Assert
        Assert.Equal(fixture.PublicPem, signer.PublicPem);
    }

    // Test kind: true external-boundary integration test (links and containment).
    [Theory]
    [InlineData("relative")]
    [InlineData("inside")]
    [InlineData("link")]
    [InlineData("through-linked-directory")]
    [InlineData("missing")]
    [InlineData("the-directory-itself")]
    public void AKeyThatIsNotPrivatelyLocatedIsRefused(string placement)
    {
        // Arrange
        using var fixture = new PublishFixture();
        var inside = Path.Combine(fixture.RunDirectory, "key.pem");
        File.Copy(fixture.KeyPath, inside);
        var link = fixture.Keys.PathFor("link.pem");
        File.CreateSymbolicLink(link, fixture.KeyPath);
        Directory.CreateSymbolicLink(fixture.Keys.PathFor("alias"), fixture.RunDirectory);
        var path = placement switch
        {
            "relative" => "key.pem",
            "inside" => inside,
            "link" => link,
            "the-directory-itself" => fixture.Workspace.Root,
            "through-linked-directory" => fixture.Keys.PathFor("alias/key.pem"),
            _ => fixture.Keys.PathFor("absent.pem"),
        };

        // Act
        var failure = Record.Exception(() => ReceiptSigner.Load(path, [fixture.Workspace.Root]));

        // Assert
        Assert.Equal("vm_receipt_key", Code(failure));
    }

    // Test kind: true external-boundary integration test (links).
    [Theory]
    [InlineData("files/after-panel.png")]
    [InlineData("files")]
    [InlineData("receipt.json")]
    [InlineData("")]
    public void ALinkedReceiptEntryIsRefused(string entry)
    {
        // Arrange
        using var fixture = new PublishFixture();
        fixture.Publisher().Publish(fixture.Record());
        var path = entry.Length == 0 ? fixture.ReceiptDirectory : Path.Combine(fixture.ReceiptDirectory, entry);
        var moved = fixture.Workspace.PathFor("moved");
        Directory.Move(path, moved);
        _ = Directory.Exists(moved)
            ? Directory.CreateSymbolicLink(path, moved)
            : File.CreateSymbolicLink(path, moved);

        // Act
        var failure = Record.Exception(() => VmReceiptContract.Verify(
            new DirectoryReceiptFiles(fixture.ReceiptDirectory), fixture.PublicPem));

        // Assert
        Assert.Equal("vm_receipt_unsafe_entry", Code(failure));
    }

    // Test kind: contract test of the reader adapter.
    [Fact]
    public void AnOvercrowdedReceiptDirectoryIsRefused()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        foreach (var index in Enumerable.Range(0, VmReceiptContract.MaxFiles + 9))
        {
            File.WriteAllText(workspace.PathFor($"extra-{index}"), "x");
        }

        // Act
        var failure = Record.Exception(() => new DirectoryReceiptFiles(workspace.Root).List());

        // Assert
        Assert.Equal("vm_receipt_unexpected", Code(failure));
    }

    // Test kind: true external-boundary integration test (filesystem errors).
    [Fact]
    public void AnUnreadableReceiptFileIsReportedAsUnavailable()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var path = workspace.PathFor("receipt.json");
        File.WriteAllText(path, "x");
        File.SetUnixFileMode(path, UnixFileMode.None);

        // Act
        var failure = Record.Exception(() => new DirectoryReceiptFiles(workspace.Root).Read("receipt.json", 8));

        // Assert
        Assert.Equal("vm_receipt_io", Code(failure));
    }

    // Test kind: contract test of the reader adapter.
    [Theory]
    [InlineData("absent.json", "vm_receipt_missing")]
    [InlineData("long.json", "vm_receipt_size")]
    public void AnAbsentOrOverlongFileIsRefused(string name, string expected)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        File.WriteAllText(workspace.PathFor("long.json"), "123456789");

        // Act
        var failure = Record.Exception(() => new DirectoryReceiptFiles(workspace.Root).Read(name, 8));

        // Assert
        Assert.Equal(expected, Code(failure));
    }
}
