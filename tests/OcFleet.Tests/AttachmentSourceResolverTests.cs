using OcFleet.Core;

#pragma warning disable CA1707 // Test names use underscores as readable separators

namespace OcFleet.Tests;

/// <summary>
/// True filesystem-boundary tests: symlink and path-escape handling can only be
/// observed against a real directory tree, so each test builds a private one.
/// </summary>
public sealed class AttachmentSourceResolverTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "oc-fleet-src-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly string _outside;
    private readonly AttachmentSourceResolver _resolver = new(HostAttachmentFileSystem.CreateDefault());

    public AttachmentSourceResolverTests()
    {
        _root = Path.Combine(_base, "worktree");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose() => Directory.Delete(_base, recursive: true);

    [Fact]
    public void Read_RelativePathInsideRoot_ReturnsNameAndBytes()
    {
        // Arrange
        Directory.CreateDirectory(Path.Combine(_root, "shots"));
        File.WriteAllBytes(Path.Combine(_root, "shots", "a.png"), [1, 2, 3]);

        // Act
        var source = _resolver.Read(_root, "shots/a.png");

        // Assert
        Assert.Equal("a.png", source.FileName);
        Assert.Equal(new byte[] { 1, 2, 3 }, source.Content);
    }

    [Fact]
    public void Read_AbsolutePathInsideRoot_ReturnsBytes()
    {
        // Arrange
        var file = Path.Combine(_root, "b.png");
        File.WriteAllBytes(file, [9]);

        // Act
        var source = _resolver.Read(_root, file);

        // Assert
        Assert.Equal(new byte[] { 9 }, source.Content);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Read_BlankPath_IsRejected(string path)
    {
        // Act
        var exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, path));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
    }

    [Fact]
    public void Read_MissingFile_ReportsMissing()
    {
        // Act
        var exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, "nope.png"));

        // Assert
        Assert.Equal("attachment_source_missing", exception.Code);
    }

    [Fact]
    public void Read_Directory_IsRejected()
    {
        // Arrange
        Directory.CreateDirectory(Path.Combine(_root, "dir"));

        // Act
        var exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, "dir"));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
    }

    [Fact]
    public void Read_ParentSegmentEscape_IsRejected()
    {
        // Arrange
        File.WriteAllBytes(Path.Combine(_outside, "secret.png"), [1]);

        // Act
        var exception = Assert.Throws<FleetException>(
            () => _resolver.Read(_root, "../outside/secret.png"));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
    }

    [Fact]
    public void Read_AbsolutePathOutsideRoot_IsRejected()
    {
        // Arrange
        var file = Path.Combine(_outside, "secret.png");
        File.WriteAllBytes(file, [1]);

        // Act
        var exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, file));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
    }

    [Fact]
    public void Read_SiblingDirectorySharingRootPrefix_IsRejected()
    {
        // Arrange
        var sibling = _root + "-evil";
        Directory.CreateDirectory(sibling);
        var file = Path.Combine(sibling, "x.png");
        File.WriteAllBytes(file, [1]);

        // Act
        var exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, file));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
    }

    [Fact]
    public void Read_FileSymlinkPointingOutside_IsRejected()
    {
        // Arrange
        var target = Path.Combine(_outside, "secret.png");
        File.WriteAllBytes(target, [1]);
        File.CreateSymbolicLink(Path.Combine(_root, "link.png"), target);

        // Act
        var exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, "link.png"));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
    }

    [Fact]
    public void Read_DirectorySymlinkPointingOutside_IsRejected()
    {
        // Arrange
        File.WriteAllBytes(Path.Combine(_outside, "secret.png"), [1]);
        Directory.CreateSymbolicLink(Path.Combine(_root, "linkdir"), _outside);

        // Act
        var exception = Assert.Throws<FleetException>(
            () => _resolver.Read(_root, "linkdir/secret.png"));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
    }

    [Fact]
    public void Read_SymlinkStayingInsideRoot_ReturnsTargetBytes()
    {
        // Arrange
        File.WriteAllBytes(Path.Combine(_root, "real.png"), [7]);
        File.CreateSymbolicLink(Path.Combine(_root, "alias.png"), Path.Combine(_root, "real.png"));

        // Act
        var source = _resolver.Read(_root, "alias.png");

        // Assert
        Assert.Equal("real.png", source.FileName);
        Assert.Equal(new byte[] { 7 }, source.Content);
    }

    [Fact]
    public void Read_RootReachedThroughSymlink_StillContainsItsFiles()
    {
        // Arrange
        File.WriteAllBytes(Path.Combine(_root, "c.png"), [5]);
        var alias = Path.Combine(_base, "root-alias");
        Directory.CreateSymbolicLink(alias, _root);

        // Act
        var source = _resolver.Read(alias, "c.png");

        // Assert
        Assert.Equal(new byte[] { 5 }, source.Content);
    }

    [Fact]
    public void Read_OversizeFile_IsRejectedByLength()
    {
        // Arrange
        var file = Path.Combine(_root, "big.bin");
        using (var stream = File.Create(file))
        {
            stream.SetLength(AttachmentRules.MaxByteSize + 1L);
        }

        // Act
        var exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, "big.bin"));

        // Assert
        Assert.Equal("attachment_too_large", exception.Code);
    }

    [Fact]
    public void Read_SymlinkLoop_IsReportedAsInvalidPath()
    {
        // Arrange
        File.CreateSymbolicLink(Path.Combine(_root, "a.png"), Path.Combine(_root, "b.png"));
        File.CreateSymbolicLink(Path.Combine(_root, "b.png"), Path.Combine(_root, "a.png"));

        // Act
        var exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, "a.png"));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
    }

    [Fact]
    public void RealPath_SelfReferencingSymlink_ReportsLinkLoop()
    {
        // Arrange
        var loop = Path.Combine(_root, "self.png");
        File.CreateSymbolicLink(loop, loop);
        var files = HostAttachmentFileSystem.CreateDefault();

        // Act
        var failure = Assert.Throws<AttachmentOpenException>(() => files.RealPath(loop));

        // Assert
        Assert.Equal(AttachmentOpenFailure.LinkLoop, failure.Failure);
    }

    [Fact]
    public void Open_SelfReferencingSymlink_ReportsLinkLoop()
    {
        // Arrange
        var loop = Path.Combine(_root, "self.png");
        File.CreateSymbolicLink(loop, loop);
        var files = HostAttachmentFileSystem.CreateDefault();

        // Act
        var failure = Assert.Throws<AttachmentOpenException>(() => files.Open(loop));

        // Assert
        Assert.Equal(AttachmentOpenFailure.LinkLoop, failure.Failure);
    }

    [Fact]
    public void Open_Directory_ReportsDirectory()
    {
        // Arrange
        var files = HostAttachmentFileSystem.CreateDefault();

        // Act
        var failure = Assert.Throws<AttachmentOpenException>(() => files.Open(_root));

        // Assert
        Assert.Equal(AttachmentOpenFailure.Directory, failure.Failure);
    }

    [Fact]
    public void Open_MissingFile_ReportsMissing()
    {
        // Arrange
        var files = HostAttachmentFileSystem.CreateDefault();

        // Act
        var failure = Assert.Throws<AttachmentOpenException>(() => files.Open(Path.Combine(_root, "none.png")));

        // Assert
        Assert.Equal(AttachmentOpenFailure.Missing, failure.Failure);
    }

    [Fact]
    public void Open_File_ReportsTheHandleLocation()
    {
        // Arrange
        var file = Path.Combine(_root, "h.png");
        File.WriteAllBytes(file, [1, 2]);
        var files = HostAttachmentFileSystem.CreateDefault();
        var expected = files.RealPath(file);

        // Act
        using var opened = files.Open(file);

        // Assert
        Assert.Equal(expected, opened.Location);
    }

    [Fact]
    public void Open_FileReadInChunks_ReturnsEveryByteThenEndOfFile()
    {
        // Arrange
        var file = Path.Combine(_root, "chunks.bin");
        File.WriteAllBytes(file, [1, 2, 3]);
        using var opened = HostAttachmentFileSystem.CreateDefault().Open(file);
        var first = new byte[2];
        var second = new byte[2];
        var third = new byte[2];

        // Act
        var counts = new[] { opened.Read(first), opened.Read(second), opened.Read(third) };

        // Assert
        Assert.Equal([2, 1, 0], counts);
        Assert.Equal(new byte[] { 3 }, second[..1]);
    }

    [Theory]
    [InlineData(40, true)]
    [InlineData(62, true)]
    [InlineData(unchecked((int)0x80070781), true)]
    [InlineData(2, false)]
    public void IsLinkLoop_ClassifiesOnlyLinkLoopCodes(int hresult, bool expected)
    {
        // Act
        var actual = HostAttachmentFileSystem.IsLinkLoop(hresult);

        // Assert
        Assert.Equal(expected, actual);
    }
}

/// <summary>
/// State-based and collaboration tests for the resolver against an owned fake
/// file system port: no real file system is touched.
/// </summary>
public sealed class AttachmentSourceResolverPortTests
{
    private const string Root = "/wt";

    [Fact]
    public void Read_FileOfExactlyTheCap_IsReturnedInFull()
    {
        // Arrange
        var fake = new FakeAttachmentFiles("/wt/a.bin", AttachmentRules.MaxByteSize, chunk: 4_000_000);

        // Act
        var source = new AttachmentSourceResolver(fake).Read(Root, "a.bin");

        // Assert
        Assert.Equal(AttachmentRules.MaxByteSize, source.Content.Length);
    }

    [Fact]
    public void Read_FileOneByteOverTheCap_IsRejected()
    {
        // Arrange
        var fake = new FakeAttachmentFiles("/wt/a.bin", AttachmentRules.MaxByteSize + 1L, chunk: 4_000_000);

        // Act
        var exception = Assert.Throws<FleetException>(() => new AttachmentSourceResolver(fake).Read(Root, "a.bin"));

        // Assert
        Assert.Equal("attachment_too_large", exception.Code);
    }

    [Fact]
    public void Read_FileGrowingWithoutEnd_StopsAfterCapPlusOneBytes()
    {
        // Arrange
        var fake = new FakeAttachmentFiles("/wt/a.bin", long.MaxValue, chunk: 7_000);

        // Act
        var exception = Assert.Throws<FleetException>(() => new AttachmentSourceResolver(fake).Read(Root, "a.bin"));

        // Assert
        Assert.Equal("attachment_too_large", exception.Code);
        Assert.Equal(AttachmentRules.MaxByteSize + 1L, fake.BytesServed);
    }

    [Fact]
    public void Read_ShortReads_AreAccumulatedUntilEndOfFile()
    {
        // Arrange
        var fake = new FakeAttachmentFiles("/wt/a.bin", 10, chunk: 3);

        // Act
        var source = new AttachmentSourceResolver(fake).Read(Root, "a.bin");

        // Assert
        Assert.Equal(10, source.Content.Length);
    }

    [Fact]
    public void Read_EmptyFile_ReturnsNoBytes()
    {
        // Arrange
        var fake = new FakeAttachmentFiles("/wt/a.bin", 0, chunk: 3);

        // Act
        var source = new AttachmentSourceResolver(fake).Read(Root, "a.bin");

        // Assert
        Assert.Empty(source.Content);
    }

    [Theory]
    [InlineData(AttachmentOpenFailure.Missing, "attachment_source_missing")]
    [InlineData(AttachmentOpenFailure.Directory, "invalid_attachment_path")]
    [InlineData(AttachmentOpenFailure.LinkLoop, "invalid_attachment_path")]
    public void Read_OpenFailure_MapsToStableCode(AttachmentOpenFailure failure, string code)
    {
        // Arrange
        var fake = new FakeAttachmentFiles("/wt/a.bin", 1, chunk: 1) { OpenFailure = failure };

        // Act
        var exception = Assert.Throws<FleetException>(() => new AttachmentSourceResolver(fake).Read(Root, "a.bin"));

        // Assert
        Assert.Equal(code, exception.Code);
    }

    [Fact]
    public void Read_LinkLoopWhileCanonicalizing_IsInvalidPath()
    {
        // Arrange
        var fake = new FakeAttachmentFiles("/wt/a.bin", 1, chunk: 1) { RealPathFailure = AttachmentOpenFailure.LinkLoop };

        // Act
        var exception = Assert.Throws<FleetException>(() => new AttachmentSourceResolver(fake).Read(Root, "a.bin"));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
    }

    [Fact]
    public void Read_OtherIoFailure_PropagatesInsteadOfLookingMissing()
    {
        // Arrange
        var fake = new FakeAttachmentFiles("/wt/a.bin", 1, chunk: 1) { OtherFailure = new IOException("disk") };

        // Act
        var exception = Assert.Throws<IOException>(() => new AttachmentSourceResolver(fake).Read(Root, "a.bin"));

        // Assert
        Assert.Equal("disk", exception.Message);
    }

    [Theory]
    [InlineData("/outside/a.bin")]
    [InlineData("/wt")]
    [InlineData("")]
    public void Read_HandleOutsideRootDespiteAllowedPath_IsRejectedWithoutReadingAndDisposed(string location)
    {
        // Arrange
        var fake = new FakeAttachmentFiles("/wt/a.bin", 5, chunk: 5) { HandleLocation = location };

        // Act
        var exception = Assert.Throws<FleetException>(() => new AttachmentSourceResolver(fake).Read(Root, "a.bin"));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
        Assert.Equal(0, fake.ReadCalls);
        Assert.Equal(1, fake.Disposed);
    }

    [Fact]
    public void Read_PathOutsideRoot_NeverOpensTheFile()
    {
        // Arrange
        var fake = new FakeAttachmentFiles("/outside/a.bin", 5, chunk: 5);

        // Act
        var exception = Assert.Throws<FleetException>(() => new AttachmentSourceResolver(fake).Read(Root, "/outside/a.bin"));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
        Assert.Equal(0, fake.Opens);
    }

    [Fact]
    public void Read_Success_OpensOnceAndDisposesTheHandle()
    {
        // Arrange
        var fake = new FakeAttachmentFiles("/wt/a.bin", 5, chunk: 2);

        // Act
        var source = new AttachmentSourceResolver(fake).Read(Root, "a.bin");

        // Assert
        Assert.Equal("a.bin", source.FileName);
        Assert.Equal(1, fake.Opens);
        Assert.Equal(1, fake.Disposed);
    }

    [Fact]
    public void Read_BlankPath_IsRejectedBeforeAnyFileSystemAccess()
    {
        // Arrange
        var fake = new FakeAttachmentFiles("/wt/a.bin", 1, chunk: 1);

        // Act
        var exception = Assert.Throws<FleetException>(() => new AttachmentSourceResolver(fake).Read(Root, " "));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
        Assert.Equal(0, fake.Opens);
    }

    private sealed class FakeAttachmentFiles(string path, long length, int chunk) : IAttachmentSourceFileSystem
    {
        public AttachmentOpenFailure? OpenFailure { get; init; }

        public AttachmentOpenFailure? RealPathFailure { get; init; }

        public Exception? OtherFailure { get; init; }

        public string? HandleLocation { get; init; }

        public int Opens { get; private set; }

        public int Disposed { get; set; }

        public int ReadCalls { get; set; }

        public long BytesServed { get; set; }

        public long Remaining { get; set; } = length;

        public string RealPath(string value) => RealPathFailure is { } failure
            ? throw new AttachmentOpenException(failure)
            : Path.GetFullPath(value);

        public IAttachmentSourceFile Open(string value)
        {
            Opens++;
            if (OtherFailure is not null)
            {
                throw OtherFailure;
            }

            return OpenFailure is { } failure
                ? throw new AttachmentOpenException(failure)
                : new FakeFile(this, HandleLocation ?? path, chunk);
        }
    }

    private sealed class FakeFile(FakeAttachmentFiles owner, string location, int chunk) : IAttachmentSourceFile
    {
        public string Location { get; } = location;

        public int Read(Span<byte> buffer)
        {
            owner.ReadCalls++;
            var count = (int)Math.Min(Math.Min(buffer.Length, chunk), owner.Remaining);
            owner.Remaining -= count;
            owner.BytesServed += count;
            return count;
        }

        public void Dispose() => owner.Disposed++;
    }
}

/// <summary>Contract tests for the handle locators: what each reports and when it stays silent.</summary>
public sealed class HandleLocatorTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "oc-fleet-loc-" + Guid.NewGuid().ToString("N"));

    public HandleLocatorTests() => Directory.CreateDirectory(_base);

    public void Dispose() => Directory.Delete(_base, recursive: true);

    [Fact]
    public void ProcFd_DescriptorLinkPresent_ReturnsItsTarget()
    {
        // Arrange
        var file = Path.Combine(_base, "f.bin");
        File.WriteAllBytes(file, [1]);
        using var handle = File.OpenHandle(file);
        var directory = Path.Combine(_base, "fd");
        Directory.CreateDirectory(directory);
        File.CreateSymbolicLink(Path.Combine(directory, handle.DangerousGetHandle().ToString(System.Globalization.CultureInfo.InvariantCulture)), file);

        // Act
        var location = new ProcFdHandleLocator(directory).Locate(handle);

        // Assert
        Assert.Equal(file, location);
    }

    [Fact]
    public void ProcFd_NoDescriptorLink_ReturnsEmpty()
    {
        // Arrange
        var file = Path.Combine(_base, "f.bin");
        File.WriteAllBytes(file, [1]);
        using var handle = File.OpenHandle(file);

        // Act
        var location = new ProcFdHandleLocator(Path.Combine(_base, "absent")).Locate(handle);

        // Assert
        Assert.Equal(string.Empty, location);
    }

    [Fact]
    public void Vnode_QueryFillsThePath_ReturnsIt()
    {
        // Arrange
        var file = Path.Combine(_base, "f.bin");
        File.WriteAllBytes(file, [1]);
        using var handle = File.OpenHandle(file);
        var locator = new VnodePathHandleLocator((_, _, _, buffer, _) =>
        {
            System.Text.Encoding.UTF8.GetBytes("/some/where").CopyTo(buffer, 176);
            return buffer.Length;
        });

        // Act
        var location = locator.Locate(handle);

        // Assert
        Assert.Equal("/some/where", location);
    }

    [Theory]
    [InlineData(typeof(DllNotFoundException))]
    [InlineData(typeof(EntryPointNotFoundException))]
    public void Vnode_LibraryUnavailable_ReturnsEmpty(Type failure)
    {
        // Arrange
        var file = Path.Combine(_base, "f.bin");
        File.WriteAllBytes(file, [1]);
        using var handle = File.OpenHandle(file);
        var locator = new VnodePathHandleLocator((_, _, _, _, _) => throw (Exception)Activator.CreateInstance(failure)!);

        // Act
        var location = locator.Locate(handle);

        // Assert
        Assert.Equal(string.Empty, location);
    }

    [Fact]
    public void Host_FirstLocatorThatKnows_Wins()
    {
        // Arrange
        var file = Path.Combine(_base, "f.bin");
        File.WriteAllBytes(file, [1]);
        var files = new HostAttachmentFileSystem([new FixedLocator(string.Empty), new FixedLocator("/b"), new FixedLocator("/c")]);

        // Act
        using var opened = files.Open(file);

        // Assert
        Assert.Equal("/b", opened.Location);
    }

    [Fact]
    public void Host_NoLocatorKnows_LocationIsEmpty()
    {
        // Arrange
        var file = Path.Combine(_base, "f.bin");
        File.WriteAllBytes(file, [1]);
        var files = new HostAttachmentFileSystem([new FixedLocator(string.Empty)]);

        // Act
        using var opened = files.Open(file);

        // Assert
        Assert.Equal(string.Empty, opened.Location);
    }

    private sealed class FixedLocator(string location) : IHandleLocator
    {
        public string Locate(Microsoft.Win32.SafeHandles.SafeFileHandle handle) => location;
    }
}
