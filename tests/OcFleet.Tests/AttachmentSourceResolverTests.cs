using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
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
    private readonly IAttachmentSourceFileSystem _files = HostAttachmentFileSystem.CreateDefault();
    private readonly AttachmentSourceResolver _resolver;

    public AttachmentSourceResolverTests()
    {
        _resolver = new AttachmentSourceResolver(_files);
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
        AttachmentSource source = _resolver.Read(_root, "shots/a.png");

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
        AttachmentSource source = _resolver.Read(_root, file);

        // Assert
        Assert.Equal(new byte[] { 9 }, source.Content);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Read_BlankPath_IsRejected(string path)
    {
        // Act
        FleetException exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, path));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
    }

    [Fact]
    public void Read_MissingFile_ReportsMissing()
    {
        // Act
        FleetException exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, "nope.png"));

        // Assert
        Assert.Equal("attachment_source_missing", exception.Code);
    }

    [Fact]
    public void Read_Directory_IsRejected()
    {
        // Arrange
        Directory.CreateDirectory(Path.Combine(_root, "dir"));

        // Act
        FleetException exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, "dir"));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
    }

    [Fact]
    public void Read_ParentSegmentEscape_IsRejected()
    {
        // Arrange
        File.WriteAllBytes(Path.Combine(_outside, "secret.png"), [1]);

        // Act
        FleetException exception = Assert.Throws<FleetException>(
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
        FleetException exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, file));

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
        FleetException exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, file));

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
        FleetException exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, "link.png"));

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
        FleetException exception = Assert.Throws<FleetException>(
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
        AttachmentSource source = _resolver.Read(_root, "alias.png");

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
        AttachmentSource source = _resolver.Read(alias, "c.png");

        // Assert
        Assert.Equal(new byte[] { 5 }, source.Content);
    }

    [Fact]
    public void Read_FileOverTheCap_IsRejectedAfterBoundedRead()
    {
        // Arrange
        var file = Path.Combine(_root, "big.bin");
        using (FileStream stream = File.Create(file))
        {
            stream.SetLength(AttachmentRules.MaxByteSize + 1L);
        }

        // Act
        FleetException exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, "big.bin"));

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
        FleetException exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, "a.png"));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
        Assert.Contains("too many", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_SelfReferencingSymlink_IsReportedAsInvalidPath()
    {
        // Arrange
        var loop = Path.Combine(_root, "self.png");
        File.CreateSymbolicLink(loop, loop);

        // Act
        FleetException exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, "self.png"));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
    }

    [Fact]
    public void Read_FileInsideSubdirectoryViaDotDot_ReturnsBytes()
    {
        // Arrange
        Directory.CreateDirectory(Path.Combine(_root, "a"));
        Directory.CreateDirectory(Path.Combine(_root, "b"));
        File.WriteAllBytes(Path.Combine(_root, "b", "x.bin"), [4]);

        // Act
        AttachmentSource source = _resolver.Read(_root, "a/../b/./x.bin");

        // Assert
        Assert.Equal(new byte[] { 4 }, source.Content);
    }

    [Fact]
    public void Acquire_RootReplacedAfterwards_StillReadsTheOriginalDirectory()
    {
        // Arrange
        File.WriteAllBytes(Path.Combine(_root, "a.png"), [1]);
        using IAttachmentRootAnchor anchor = _files.Acquire(_root);
        var moved = _root + "-moved";
        Directory.Move(_root, moved);
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Path.Combine(_root, "a.png"), [2]);

        // Act
        using IAttachmentSourceFile file = anchor.OpenFile("a.png");
        var buffer = new byte[4];
        var count = file.Read(buffer);

        // Assert
        Assert.Equal(new byte[] { 1 }, buffer[..count]);
    }

    [Fact]
    public void Acquire_RootReplacedAfterwards_DoesNotSeeFilesOnlyInTheReplacement()
    {
        // Arrange
        using IAttachmentRootAnchor anchor = _files.Acquire(_root);
        Directory.Move(_root, _root + "-moved");
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Path.Combine(_root, "only-new.png"), [2]);

        // Act
        AttachmentOpenException failure = Assert.Throws<AttachmentOpenException>(() => anchor.OpenFile("only-new.png"));

        // Assert
        Assert.Equal(AttachmentOpenFailure.Missing, failure.Failure);
    }

    [Fact]
    public void OpenFile_DirectorySwappedForEscapingLinkBeforeOpen_ReturnsNoReplacementBytes()
    {
        // Arrange
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllBytes(Path.Combine(_root, "sub", "x.png"), [1]);
        File.WriteAllBytes(Path.Combine(_outside, "x.png"), [9]);
        var swap = new SwappingOps(
            HostAttachmentFileSystem.CreateOps(),
            "sub",
            () =>
            {
                Directory.Move(Path.Combine(_root, "sub"), Path.Combine(_root, "sub-old"));
                Directory.CreateSymbolicLink(Path.Combine(_root, "sub"), _outside);
            });
        using IAttachmentRootAnchor anchor = new AnchoredAttachmentFileSystem(swap).Acquire(_root);

        // Act
        AttachmentOpenException failure = Assert.Throws<AttachmentOpenException>(() => anchor.OpenFile("sub/x.png"));

        // Assert
        Assert.Equal(AttachmentOpenFailure.Escapes, failure.Failure);
    }

    [Fact]
    public void OpenFile_FileSwappedForEscapingLinkBeforeOpen_IsRejected()
    {
        // Arrange
        File.WriteAllBytes(Path.Combine(_root, "x.png"), [1]);
        File.WriteAllBytes(Path.Combine(_outside, "x.png"), [9]);
        var swap = new SwappingOps(
            HostAttachmentFileSystem.CreateOps(),
            "x.png",
            () =>
            {
                File.Delete(Path.Combine(_root, "x.png"));
                File.CreateSymbolicLink(Path.Combine(_root, "x.png"), Path.Combine(_outside, "x.png"));
            });
        using IAttachmentRootAnchor anchor = new AnchoredAttachmentFileSystem(swap).Acquire(_root);

        // Act
        AttachmentOpenException failure = Assert.Throws<AttachmentOpenException>(() => anchor.OpenFile("x.png"));

        // Assert
        Assert.Equal(AttachmentOpenFailure.Escapes, failure.Failure);
    }

    [Fact]
    public void Acquire_MissingRoot_ReportsMissing()
    {
        // Act
        AttachmentOpenException failure = Assert.Throws<AttachmentOpenException>(() => _files.Acquire(Path.Combine(_base, "nope")));

        // Assert
        Assert.Equal(AttachmentOpenFailure.Missing, failure.Failure);
    }

    [Fact]
    public void Acquire_RootThatIsAFile_ReportsMissing()
    {
        // Arrange
        var file = Path.Combine(_base, "file.txt");
        File.WriteAllBytes(file, [1]);

        // Act
        AttachmentOpenException failure = Assert.Throws<AttachmentOpenException>(() => _files.Acquire(file));

        // Assert
        Assert.Equal(AttachmentOpenFailure.Missing, failure.Failure);
    }

    [Fact]
    public void OpenFile_RootItself_ReportsDirectory()
    {
        // Arrange
        using IAttachmentRootAnchor anchor = _files.Acquire(_root);

        // Act
        AttachmentOpenException failure = Assert.Throws<AttachmentOpenException>(() => anchor.OpenFile(_root));

        // Assert
        Assert.Equal(AttachmentOpenFailure.Directory, failure.Failure);
    }

    [Fact]
    public void Read_FileUnderAFileComponent_ReportsMissing()
    {
        // Arrange
        File.WriteAllBytes(Path.Combine(_root, "plain"), [1]);

        // Act
        FleetException exception = Assert.Throws<FleetException>(() => _resolver.Read(_root, "plain/inner"));

        // Assert
        Assert.Equal("attachment_source_missing", exception.Code);
    }

    private sealed class SwappingOps(IAnchorOps inner, string swappedName, Action swap) : IAnchorOps
    {
        public StringComparison PathComparison => inner.PathComparison;

        public IAnchorNode OpenRoot(string path) => inner.OpenRoot(path);

        public ChildOpen OpenChild(IAnchorNode directory, string name, bool wantDirectory)
        {
            if (name == swappedName)
            {
                swap();
            }

            return inner.OpenChild(directory, name, wantDirectory);
        }

        public string? ReadLink(IAnchorNode directory, string name) => inner.ReadLink(directory, name);
    }
}

/// <summary>State-based tests for the anchored walker against an in-memory tree: no real file system is touched.</summary>
public sealed class AnchoredWalkerTests
{
    private static readonly string Given = Path.Combine(Path.GetTempPath(), "given-wt");
    private static readonly string Live = Path.Combine(Path.GetTempPath(), "live-wt");
    private static readonly string Other = Path.Combine(Path.GetTempPath(), "other-wt");

    private readonly FakeTree _tree = new(Live);

    private static byte[] ReadAll(IAttachmentSourceFile file)
    {
        var buffer = new byte[16];
        var count = file.Read(buffer);
        return buffer[..count];
    }

    private IAttachmentSourceFile Open(string path, int maxHops = 3, int maxChanges = 2)
    {
        IAttachmentRootAnchor anchor = new AnchoredAttachmentFileSystem(_tree, maxHops, maxChanges).Acquire(Given);
        return anchor.OpenFile(path);
    }

    private AttachmentOpenFailure OpenFails(string path, int maxHops = 3, int maxChanges = 2)
    {
        IAttachmentRootAnchor anchor = new AnchoredAttachmentFileSystem(_tree, maxHops, maxChanges).Acquire(Given);
        return Assert.Throws<AttachmentOpenException>(() => anchor.OpenFile(path)).Failure;
    }

    [Fact]
    public void OpenFile_NestedRelativePath_ReturnsNameAndBytes()
    {
        // Arrange
        _tree.Dir("a");
        _tree.File("a/x.bin", [1, 2]);

        // Act
        using IAttachmentSourceFile file = Open("a/x.bin");

        // Assert
        Assert.Equal("x.bin", file.FileName);
        Assert.Equal(new byte[] { 1, 2 }, ReadAll(file));
    }

    [Theory]
    [InlineData("given")]
    [InlineData("live")]
    public void OpenFile_AbsolutePathUnderEitherRootName_IsRebased(string which)
    {
        // Arrange
        _tree.File("x.bin", [5]);
        var path = Path.Combine(which == "given" ? Given : Live, "x.bin");

        // Act
        using IAttachmentSourceFile file = Open(path);

        // Assert
        Assert.Equal(new byte[] { 5 }, ReadAll(file));
    }

    [Theory]
    [InlineData("other")]
    [InlineData("sibling")]
    public void OpenFile_AbsolutePathOutsideRoot_Escapes(string which)
    {
        // Arrange
        var path = which == "other" ? Path.Combine(Other, "x.bin") : Given + "-evil" + Path.DirectorySeparatorChar + "x.bin";

        // Act
        AttachmentOpenFailure failure = OpenFails(path);

        // Assert
        Assert.Equal(AttachmentOpenFailure.Escapes, failure);
    }

    [Fact]
    public void OpenFile_DotDotWithinTree_ReturnsTargetBytes()
    {
        // Arrange
        _tree.Dir("a");
        _tree.File("b.bin", [3]);

        // Act
        using IAttachmentSourceFile file = Open("a/../././b.bin");

        // Assert
        Assert.Equal(new byte[] { 3 }, ReadAll(file));
    }

    [Fact]
    public void OpenFile_DotDotAboveRoot_Escapes()
    {
        // Act
        AttachmentOpenFailure failure = OpenFails("../x.bin");

        // Assert
        Assert.Equal(AttachmentOpenFailure.Escapes, failure);
    }

    [Fact]
    public void OpenFile_RelativeLinkInsideTree_ReturnsTargetNameAndBytes()
    {
        // Arrange
        _tree.Dir("d");
        _tree.File("d/real.bin", [7]);
        _tree.Link("alias.bin", "d/real.bin");

        // Act
        using IAttachmentSourceFile file = Open("alias.bin");

        // Assert
        Assert.Equal("real.bin", file.FileName);
        Assert.Equal(new byte[] { 7 }, ReadAll(file));
    }

    [Fact]
    public void OpenFile_AbsoluteLinkIntoTree_IsRebasedToTheAnchor()
    {
        // Arrange
        _tree.Dir("d");
        _tree.File("d/real.bin", [8]);
        _tree.Dir("e");
        _tree.Link("e/alias.bin", Path.Combine(Given, "d", "real.bin"));

        // Act
        using IAttachmentSourceFile file = Open("e/alias.bin");

        // Assert
        Assert.Equal(new byte[] { 8 }, ReadAll(file));
    }

    [Fact]
    public void OpenFile_LinkToDirectoryThenFile_FollowsTheRestOfThePath()
    {
        // Arrange
        _tree.Dir("d");
        _tree.File("d/f.bin", [2]);
        _tree.Link("dl", "d");

        // Act
        using IAttachmentSourceFile file = Open("dl/f.bin");

        // Assert
        Assert.Equal(new byte[] { 2 }, ReadAll(file));
    }

    [Theory]
    [InlineData("/outside/x.bin")]
    [InlineData("../x.bin")]
    public void OpenFile_LinkLeavingTheTree_Escapes(string target)
    {
        // Arrange
        var link = Path.IsPathRooted(target) ? Path.Combine(Other, "x.bin") : target;
        _tree.Link("l", link);

        // Act
        AttachmentOpenFailure failure = OpenFails("l");

        // Assert
        Assert.Equal(AttachmentOpenFailure.Escapes, failure);
    }

    [Fact]
    public void OpenFile_LinkChainBeyondTheHopLimit_ReportsTooManyLinksNotALoop()
    {
        // Arrange
        _tree.Link("a", "b");
        _tree.Link("b", "a");

        // Act
        AttachmentOpenFailure failure = OpenFails("a");

        // Assert
        Assert.Equal(AttachmentOpenFailure.TooManyLinks, failure);
    }

    [Fact]
    public void OpenFile_LinkChangedToAFileOnce_RetriesUnderTheSameAnchor()
    {
        // Arrange
        _tree.File("x.bin", [6]);
        _tree.Phantom("x.bin", 1);

        // Act
        using IAttachmentSourceFile file = Open("x.bin");

        // Assert
        Assert.Equal(new byte[] { 6 }, ReadAll(file));
    }

    [Fact]
    public void OpenFile_LinkKeepsChanging_FailsClosed()
    {
        // Arrange
        _tree.File("x.bin", [6]);
        _tree.Phantom("x.bin", 100);

        // Act
        AttachmentOpenFailure failure = OpenFails("x.bin", maxHops: 50);

        // Assert
        Assert.Equal(AttachmentOpenFailure.Changed, failure);
    }

    [Fact]
    public void OpenFile_LinkVanishesBetweenOpenAndLookup_ReportsMissing()
    {
        // Arrange
        _tree.Link("l", "x");
        _tree.Vanishing("l");

        // Act
        AttachmentOpenFailure failure = OpenFails("l");

        // Assert
        Assert.Equal(AttachmentOpenFailure.Missing, failure);
    }

    [Fact]
    public void OpenFile_LinkLookupLoopError_PropagatesAsConfirmedLoop()
    {
        // Arrange
        _tree.Link("l", "x");
        _tree.LookupFails("l", AttachmentOpenFailure.LinkLoop);

        // Act
        AttachmentOpenFailure failure = OpenFails("l");

        // Assert
        Assert.Equal(AttachmentOpenFailure.LinkLoop, failure);
    }

    [Theory]
    [InlineData("nope", AttachmentOpenFailure.Missing)]
    [InlineData("f/inner", AttachmentOpenFailure.Missing)]
    [InlineData("d", AttachmentOpenFailure.Directory)]
    [InlineData("pipe", AttachmentOpenFailure.NotRegular)]
    public void OpenFile_UnusableEntry_ReportsWhy(string path, AttachmentOpenFailure expected)
    {
        // Arrange
        _tree.File("f", [1]);
        _tree.Dir("d");
        _tree.Pipe("pipe");

        // Act
        AttachmentOpenFailure failure = OpenFails(path);

        // Assert
        Assert.Equal(expected, failure);
    }

    [Fact]
    public void OpenFile_PathEndingWithoutAFile_ReportsDirectory()
    {
        // Arrange
        const string path = ".";

        // Act
        AttachmentOpenFailure failure = OpenFails(path);

        // Assert
        Assert.Equal(AttachmentOpenFailure.Directory, failure);
    }

    [Fact]
    public void OpenFile_LinkResolvingToTheRoot_ReportsDirectory()
    {
        // Arrange
        _tree.Link("up", ".");

        // Act
        AttachmentOpenFailure failure = OpenFails("up");

        // Assert
        Assert.Equal(AttachmentOpenFailure.Directory, failure);
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("empty")]
    [InlineData("parent")]
    public void OpenFile_HandleLocationNotProvablyInside_RejectsWithoutReadingAndDisposes(string lie)
    {
        // Arrange
        _tree.Dir("d");
        _tree.File("d/x.bin", [1]);
        var lieLocation = lie switch
        {
            "outside" => Path.Combine(Other, "x.bin"),
            "empty" => string.Empty,
            _ => Path.Combine(Live, "d-other", "x.bin"),
        };
        _tree.Lie(Path.Combine("d", "x.bin"), lieLocation);

        // Act
        AttachmentOpenFailure failure = OpenFails("d/x.bin");

        // Assert
        Assert.Equal(AttachmentOpenFailure.Escapes, failure);
        Assert.Equal(0, _tree.Reads);
        Assert.Equal(_tree.OpenedNodes - 1, _tree.DisposedNodes);
    }

    [Fact]
    public void OpenFile_ParentOutsideRoot_Escapes()
    {
        // Arrange
        _tree.Dir("d");
        _tree.File("d/x.bin", [1]);
        _tree.Lie("d", Path.Combine(Other, "d"));

        // Act
        AttachmentOpenFailure failure = OpenFails("d/x.bin");

        // Assert
        Assert.Equal(AttachmentOpenFailure.Escapes, failure);
    }

    [Fact]
    public void OpenFile_RootLocationUnknown_FailsClosed()
    {
        // Arrange
        _tree.File("x.bin", [1]);
        _tree.Lie(string.Empty, string.Empty);

        // Act
        AttachmentOpenFailure failure = OpenFails("x.bin");

        // Assert
        Assert.Equal(AttachmentOpenFailure.Escapes, failure);
    }

    [Fact]
    public void OpenFile_Success_DisposesDirectoriesButKeepsTheFileOpenUntilDisposed()
    {
        // Arrange
        _tree.Dir("a");
        _tree.File("a/x.bin", [1]);

        // Act
        IAttachmentSourceFile file = Open("a/x.bin");
        var disposedWhileOpen = _tree.DisposedNodes;
        file.Dispose();

        // Assert
        Assert.Equal(1, disposedWhileOpen);
        Assert.Equal(2, _tree.DisposedNodes);
    }

    [Fact]
    public void Anchor_Disposed_ReleasesTheRootHandle()
    {
        // Arrange
        IAttachmentRootAnchor anchor = new AnchoredAttachmentFileSystem(_tree).Acquire(Given);

        // Act
        anchor.Dispose();

        // Assert
        Assert.Equal(1, _tree.DisposedNodes);
    }

    private sealed class FakeTree(string live) : IAnchorOps
    {
        private readonly Dictionary<string, (char Kind, byte[] Bytes, string Target)> _entries = [];
        private readonly Dictionary<string, int> _phantoms = [];
        private readonly Dictionary<string, string> _lies = [];
        private readonly HashSet<string> _vanishing = [];
        private readonly Dictionary<string, AttachmentOpenFailure> _lookupFailures = [];
        private FakeNode? _opened;

        public StringComparison PathComparison => StringComparison.Ordinal;

        public int Reads { get; set; }

        public int OpenedNodes { get; private set; }

        public int DisposedNodes { get; set; }

        public void Dir(string path) => _entries[Full(path)] = ('d', [], string.Empty);

        public void File(string path, byte[] bytes) => _entries[Full(path)] = ('f', bytes, string.Empty);

        public void Link(string path, string target) => _entries[Full(path)] = ('l', [], target);

        public void Pipe(string path) => _entries[Full(path)] = ('p', [], string.Empty);

        public void Phantom(string path, int times) => _phantoms[Full(path)] = times;

        public void Vanishing(string path) => _vanishing.Add(Full(path));

        public void LookupFails(string path, AttachmentOpenFailure failure) => _lookupFailures[Full(path)] = failure;

        public void Lie(string path, string location) => _lies[Full(path)] = location;

        public IAnchorNode OpenRoot(string path) => Node(live, []);

        public ChildOpen OpenChild(IAnchorNode directory, string name, bool wantDirectory)
        {
            var path = Path.Combine(((FakeNode)directory).Path, name);
            if (!_entries.TryGetValue(path, out (char Kind, byte[] Bytes, string Target) entry))
            {
                return new ChildOpen(ChildOutcome.Missing, null);
            }

            if (entry.Kind == 'l' || (_phantoms.TryGetValue(path, out var left) && left-- > 0 && Store(path, left)))
            {
                return new ChildOpen(ChildOutcome.Link, null);
            }

            return (wantDirectory, entry.Kind) switch
            {
                (true, 'd') or (false, 'f') => Opened(path, entry.Bytes),
                (true, _) => new ChildOpen(ChildOutcome.NotDirectory, null),
                (false, 'd') => new ChildOpen(ChildOutcome.IsDirectory, null),
                _ => new ChildOpen(ChildOutcome.NotRegular, null),
            };
        }

        public string? ReadLink(IAnchorNode directory, string name)
        {
            var path = Path.Combine(((FakeNode)directory).Path, name);
            if (_lookupFailures.TryGetValue(path, out AttachmentOpenFailure failure))
            {
                throw new AttachmentOpenException(failure);
            }

            if (_vanishing.Contains(path))
            {
                throw new AttachmentOpenException(AttachmentOpenFailure.Missing);
            }

            return _entries[path].Kind == 'l' ? _entries[path].Target : null;
        }

        private bool Store(string path, int left)
        {
            _phantoms[path] = left;
            return true;
        }

        private string Full(string path) => path.Length == 0 ? live : Path.Combine(live, path.Replace('/', Path.DirectorySeparatorChar));

        private ChildOpen Opened(string path, byte[] bytes)
        {
            _opened = Node(path, bytes);
            return new ChildOpen(ChildOutcome.Opened, _opened);
        }

        private FakeNode Node(string path, byte[] bytes)
        {
            OpenedNodes++;
            return new FakeNode(this, path, _lies.TryGetValue(path, out var lie) ? lie : path, bytes);
        }
    }

    private sealed class FakeNode(FakeTree tree, string path, string location, byte[] bytes) : IAnchorNode
    {
        public string Path { get; } = path;

        public string Location { get; } = location;

        public int Read(Span<byte> buffer)
        {
            tree.Reads++;
            bytes.CopyTo(buffer);
            return bytes.Length;
        }

        public void Dispose() => tree.DisposedNodes++;
    }
}

/// <summary>Collaboration tests: the resolver against a recording file system port.</summary>
public sealed class AttachmentSourceResolverPortTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "port-wt");

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(AttachmentRules.MaxByteSize)]
    public void Read_ContentUpToTheCap_IsReturnedInFull(int size)
    {
        // Arrange
        using var port = new RecordingPort(new byte[size]);

        // Act
        AttachmentSource source = new AttachmentSourceResolver(port).Read(Root, "a.bin");

        // Assert
        Assert.Equal(size, source.Content.Length);
        Assert.Equal("a.bin", source.FileName);
        Assert.Equal(1, port.Opens);
        Assert.Equal(2, port.Disposals);
    }

    [Fact]
    public void Read_ContentOnePastTheCap_IsRejected()
    {
        // Arrange
        using var port = new RecordingPort(new byte[AttachmentRules.MaxByteSize + 1]);

        // Act
        FleetException exception = Assert.Throws<FleetException>(() => new AttachmentSourceResolver(port).Read(Root, "a.bin"));

        // Assert
        Assert.Equal("attachment_too_large", exception.Code);
        Assert.Equal(2, port.Disposals);
    }

    [Fact]
    public void Read_FileThatKeepsGrowing_StopsAtOneByteOverTheCap()
    {
        // Arrange
        using var port = new RecordingPort(null);

        // Act
        FleetException exception = Assert.Throws<FleetException>(() => new AttachmentSourceResolver(port).Read(Root, "a.bin"));

        // Assert
        Assert.Equal("attachment_too_large", exception.Code);
        Assert.Equal(AttachmentRules.MaxByteSize + 1L, port.Served);
    }

    [Fact]
    public void Read_ShortReads_AreAssembledIntoTheFullContent()
    {
        // Arrange
        using var port = new RecordingPort([1, 2, 3, 4, 5]) { ChunkLimit = 2 };

        // Act
        AttachmentSource source = new AttachmentSourceResolver(port).Read(Root, "a.bin");

        // Assert
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, source.Content);
    }

    [Theory]
    [InlineData(AttachmentOpenFailure.Missing, "attachment_source_missing", "does not exist")]
    [InlineData(AttachmentOpenFailure.Directory, "invalid_attachment_path", "is a directory")]
    [InlineData(AttachmentOpenFailure.LinkLoop, "invalid_attachment_path", "symbolic link loop")]
    [InlineData(AttachmentOpenFailure.TooManyLinks, "invalid_attachment_path", "too many symbolic links")]
    [InlineData(AttachmentOpenFailure.NotRegular, "invalid_attachment_path", "not a regular file")]
    [InlineData(AttachmentOpenFailure.Changed, "invalid_attachment_path", "changed while")]
    [InlineData(AttachmentOpenFailure.Escapes, "invalid_attachment_path", "inside the task worktree")]
    public void Read_FailureFromThePort_MapsToItsStableCode(AttachmentOpenFailure failure, string code, string message)
    {
        // Arrange
        using var port = new RecordingPort([1]) { OpenFailure = new AttachmentOpenException(failure) };

        // Act
        FleetException exception = Assert.Throws<FleetException>(() => new AttachmentSourceResolver(port).Read(Root, "a.bin"));

        // Assert
        Assert.Equal(code, exception.Code);
        Assert.Contains(message, exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, port.Disposals);
    }

    [Fact]
    public void Read_FailureWhileAcquiringTheRoot_IsMapped()
    {
        // Arrange
        using var port = new RecordingPort([1]) { AcquireFailure = new AttachmentOpenException(AttachmentOpenFailure.Missing) };

        // Act
        FleetException exception = Assert.Throws<FleetException>(() => new AttachmentSourceResolver(port).Read(Root, "a.bin"));

        // Assert
        Assert.Equal("attachment_source_missing", exception.Code);
    }

    [Fact]
    public void Read_UnrelatedIoFailure_PropagatesUnchanged()
    {
        // Arrange
        var failure = new IOException("disk on fire");
        using var port = new RecordingPort([1]) { OpenFailure = failure };

        // Act
        IOException thrown = Assert.Throws<IOException>(() => new AttachmentSourceResolver(port).Read(Root, "a.bin"));

        // Assert
        Assert.Same(failure, thrown);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Read_BlankPath_IsRejectedBeforeTouchingTheFileSystem(string path)
    {
        // Arrange
        using var port = new RecordingPort([1]);

        // Act
        FleetException exception = Assert.Throws<FleetException>(() => new AttachmentSourceResolver(port).Read(Root, path));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
        Assert.Equal(0, port.Acquires);
    }

    private sealed class RecordingPort(byte[]? content) : IAttachmentSourceFileSystem, IAttachmentRootAnchor, IAttachmentSourceFile
    {
        private int _position;

        public int Acquires { get; private set; }

        public int Opens { get; private set; }

        public long Served { get; private set; }

        public int ChunkLimit { get; set; } = int.MaxValue;

        public int Disposals { get; private set; }

        public Exception? AcquireFailure { get; set; }

        public Exception? OpenFailure { get; set; }

        public string FileName => "a.bin";

        public IAttachmentRootAnchor Acquire(string worktreeRoot)
        {
            Acquires++;
            return AcquireFailure is null ? this : throw AcquireFailure;
        }

        public IAttachmentSourceFile OpenFile(string path)
        {
            Opens++;
            return OpenFailure is null ? this : throw OpenFailure;
        }

        public int Read(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, ChunkLimit);
            if (content is not null)
            {
                count = Math.Min(count, content.Length - _position);
                content.AsSpan(_position, count).CopyTo(buffer);
                _position += count;
            }

            Served += count;
            return count;
        }

        void IDisposable.Dispose() => Disposals++;
    }
}

/// <summary>State-based tests for the native handle locators and platform tables.</summary>
public sealed class HandleLocatorTests
{
    private const int PathOffset = 176;

    private static SafeFileHandle Handle() => new(new IntPtr(3), ownsHandle: false);

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(PathOffset)]
    public void Vnode_IncompleteNativeResult_ReturnsEmpty(int returned)
    {
        // Arrange
        var locator = new VnodePathHandleLocator((int _, int _, int _, byte[] buffer, int _) =>
        {
            Encoding.UTF8.GetBytes("/tmp/x").CopyTo(buffer, PathOffset);
            return returned;
        });

        // Act
        using SafeFileHandle handle = Handle();
        var location = locator.Locate(handle);

        // Assert
        Assert.Equal(string.Empty, location);
    }

    [Fact]
    public void Vnode_CompleteTerminatedResult_ReturnsThePath()
    {
        // Arrange
        var locator = new VnodePathHandleLocator((int _, int _, int _, byte[] buffer, int size) =>
        {
            Encoding.UTF8.GetBytes("/tmp/x").CopyTo(buffer, PathOffset);
            return size;
        });

        // Act
        using SafeFileHandle handle = Handle();
        var location = locator.Locate(handle);

        // Assert
        Assert.Equal("/tmp/x", location);
    }

    [Fact]
    public void Vnode_PathWithoutTerminatorInsideTheReportedBytes_ReturnsEmpty()
    {
        // Arrange
        var locator = new VnodePathHandleLocator((int _, int _, int _, byte[] buffer, int size) =>
        {
            Array.Fill(buffer, (byte)'a', PathOffset, buffer.Length - PathOffset);
            return size;
        });

        // Act
        using SafeFileHandle handle = Handle();
        var location = locator.Locate(handle);

        // Assert
        Assert.Equal(string.Empty, location);
    }

    [Theory]
    [InlineData(typeof(DllNotFoundException))]
    [InlineData(typeof(EntryPointNotFoundException))]
    public void Vnode_MissingNativeLibrary_ReturnsEmpty(Type failure)
    {
        // Arrange
        var locator = new VnodePathHandleLocator((int _, int _, int _, byte[] _, int _) =>
            throw (Exception)Activator.CreateInstance(failure)!);

        // Act
        using SafeFileHandle handle = Handle();
        var location = locator.Locate(handle);

        // Assert
        Assert.Equal(string.Empty, location);
    }

    [Fact]
    public void Vnode_ClosedHandle_ThrowsWithoutCallingNativeQuery()
    {
        // Arrange
        var handle = new SafeFileHandle(new IntPtr(3), ownsHandle: false);
        handle.Dispose();
        var calls = 0;
        var locator = new VnodePathHandleLocator((int pid, int fd, int flavor, byte[] buffer, int size) =>
        {
            calls++;
            return 0;
        });

        // Act
        var thrown = Record.Exception(() => locator.Locate(handle));

        // Assert
        Assert.IsType<ObjectDisposedException>(thrown);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Vnode_OpenHandle_PassesItsDescriptorToTheNativeQuery()
    {
        // Arrange
        using var handle = new SafeFileHandle(new IntPtr(3), ownsHandle: false);
        var observed = 0;
        var locator = new VnodePathHandleLocator((int pid, int fd, int flavor, byte[] buffer, int size) =>
        {
            observed = fd;
            return 0;
        });

        // Act
        _ = locator.Locate(handle);

        // Assert
        Assert.Equal(3, observed);
    }

    [Fact]
    public void ProcFd_DescriptorLink_ReturnsItsTarget()
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        DirectoryInfo directory = Directory.CreateTempSubdirectory("oc-fleet-fd-");
        try
        {
            File.CreateSymbolicLink(Path.Combine(directory.FullName, "3"), "/some/where");

            // Act
            using SafeFileHandle handle = Handle();
            var location = new ProcFdHandleLocator(directory.FullName).Locate(handle);

            // Assert
            Assert.Equal("/some/where", location);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ProcFd_NoDescriptorLink_ReturnsEmpty()
    {
        // Arrange
        DirectoryInfo directory = Directory.CreateTempSubdirectory("oc-fleet-fd-");
        try
        {
            // Act
            using SafeFileHandle handle = Handle();
            var location = new ProcFdHandleLocator(directory.FullName).Locate(handle);

            // Assert
            Assert.Equal(string.Empty, location);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(@"\\?\C:\work\a.txt", @"C:\work\a.txt")]
    [InlineData(@"\\?\UNC\server\share\a.txt", @"\\server\share\a.txt")]
    [InlineData(@"C:\plain\a.txt", @"C:\plain\a.txt")]
    public void FinalPath_StripsTheExtendedPrefix(string native, string expected)
    {
        // Arrange
        var locator = new FinalPathHandleLocator((SafeFileHandle _, char[] buffer, int _, int _) =>
        {
            native.CopyTo(0, buffer, 0, native.Length);
            return native.Length;
        });

        // Act
        using SafeFileHandle handle = Handle();
        var location = locator.Locate(handle);

        // Assert
        Assert.Equal(expected, location);
    }

    [Fact]
    public void FinalPath_ZeroLength_ReturnsEmpty()
    {
        // Arrange
        var locator = new FinalPathHandleLocator((SafeFileHandle _, char[] _, int _, int _) => 0);

        // Act
        using SafeFileHandle handle = Handle();
        var location = locator.Locate(handle);

        // Assert
        Assert.Equal(string.Empty, location);
    }

    [Fact]
    public void FinalPath_PathLongerThanTheFirstBuffer_IsRetriedWithTheNeededSize()
    {
        // Arrange
        var longPath = @"C:\" + new string('a', 2000);
        var locator = new FinalPathHandleLocator((SafeFileHandle _, char[] buffer, int size, int _) =>
        {
            if (size <= longPath.Length)
            {
                return longPath.Length + 1;
            }

            longPath.CopyTo(0, buffer, 0, longPath.Length);
            return longPath.Length;
        });

        // Act
        using SafeFileHandle handle = Handle();
        var location = locator.Locate(handle);

        // Assert
        Assert.Equal(longPath, location);
    }

    [Theory]
    [InlineData(AttachmentPlatform.Linux, 40, true)]
    [InlineData(AttachmentPlatform.Linux, 62, false)]
    [InlineData(AttachmentPlatform.MacOs, 62, true)]
    [InlineData(AttachmentPlatform.MacOs, 40, false)]
    [InlineData(AttachmentPlatform.Windows, 1921, true)]
    [InlineData(AttachmentPlatform.Windows, unchecked((int)0x80070781), true)]
    [InlineData(AttachmentPlatform.Windows, 40, false)]
    [InlineData(AttachmentPlatform.Windows, 62, false)]
    [InlineData(AttachmentPlatform.Linux, 1921, false)]
    public void IsLinkLoop_ClassifiesNativeCodesPerPlatform(AttachmentPlatform platform, int code, bool expected)
    {
        // Arrange
        // (inputs above)

        // Act
        var result = NativeErrors.IsLinkLoop(platform, code);

        // Assert
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(AttachmentPlatform.MacOs, Architecture.Arm64, 0x1100000, 0x1000104)]
    [InlineData(AttachmentPlatform.Linux, Architecture.Arm64, 0x84000, 0x88800)]
    [InlineData(AttachmentPlatform.Linux, Architecture.Arm, 0x84000, 0x88800)]
    [InlineData(AttachmentPlatform.Linux, Architecture.X64, 0x90000, 0xA0800)]
    public void OpenFlags_DifferByPlatformAndArchitecture(AttachmentPlatform platform, Architecture architecture, int root, int child)
    {
        // Arrange
        // (inputs above)

        // Act
        var flags = UnixOpenFlags.For(platform, architecture);

        // Assert
        Assert.Equal(root, flags.Root);
        Assert.Equal(child, flags.Child);
    }

    [Theory]
    [InlineData(true, false, AttachmentPlatform.Windows)]
    [InlineData(true, true, AttachmentPlatform.Windows)]
    [InlineData(false, true, AttachmentPlatform.MacOs)]
    [InlineData(false, false, AttachmentPlatform.Linux)]
    public void Detect_ChoosesThePlatform(bool windows, bool macOs, AttachmentPlatform expected)
    {
        // Arrange
        // (inputs above)

        // Act
        AttachmentPlatform platform = HostAttachmentFileSystem.Detect(windows, macOs);

        // Assert
        Assert.Equal(expected, platform);
    }

    [Theory]
    [InlineData(AttachmentPlatform.Windows, typeof(WindowsAnchorOps))]
    [InlineData(AttachmentPlatform.MacOs, typeof(UnixAnchorOps))]
    [InlineData(AttachmentPlatform.Linux, typeof(UnixAnchorOps))]
    public void CreateOps_WiresTheAdapterForThePlatform(AttachmentPlatform platform, Type adapter)
    {
        // Arrange
        // (inputs above)

        // Act
        IAnchorOps ops = HostAttachmentFileSystem.CreateOps(platform, Architecture.X64);

        // Assert
        Assert.IsType(adapter, ops);
    }

    [Fact]
    public void CreateOps_ForTheHost_ComparesPathsAsTheHostDoes()
    {
        // Arrange
        StringComparison expected = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        // Act
        IAnchorOps ops = HostAttachmentFileSystem.CreateOps();

        // Assert
        Assert.Equal(expected, ops.PathComparison);
    }
}

/// <summary>Shared fakes for the platform adapter tests: a locator with scripted answers and real handles on a scratch file.</summary>
internal sealed class ScratchHandles : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("oc-fleet-handles-");

    public ScratchHandles()
    {
        FilePath = Path.Combine(_directory.FullName, "file.bin");
        File.WriteAllBytes(FilePath, "abcdef"u8.ToArray());
    }

    public string FilePath { get; }

    public string DirectoryPath => _directory.FullName;

    public SafeFileHandle OpenFile() => File.OpenHandle(FilePath);

    /// <summary>A raw descriptor the adapter under test takes ownership of.</summary>
    public int DetachedDescriptor()
    {
        return NativeCalls.Open(FilePath, 0);
    }

    public void Dispose() => _directory.Delete(recursive: true);
}

internal sealed class FixedLocator(string location) : IHandleLocator
{
    public string Locate(SafeFileHandle handle) => location;
}

internal sealed class StubNode(string location) : IAnchorNode
{
    public string Location { get; } = location;

    public int Read(Span<byte> buffer) => 0;

    public void Dispose()
    {
    }
}

/// <summary>State-based tests for handle classification and sequential reads.</summary>
public sealed class HandleNodeTests : IDisposable
{
    private readonly ScratchHandles _scratch = new();

    public void Dispose() => _scratch.Dispose();

    [Fact]
    public void Read_ConsecutiveCalls_AdvanceThroughTheFile()
    {
        // Arrange
        using SafeFileHandle handle = _scratch.OpenFile();
        using var node = new HandleNode(handle, new FixedLocator(_scratch.FilePath));
        var first = new byte[2];
        var second = new byte[2];

        // Act
        var a = node.Read(first);
        var b = node.Read(second);

        // Assert
        Assert.Equal((2, 2), (a, b));
        Assert.Equal("ab"u8.ToArray(), first);
        Assert.Equal("cd"u8.ToArray(), second);
    }

    [Fact]
    public void Classify_UnseekableFile_IsNotRegularAndDisposed()
    {
        // Arrange
        using SafeFileHandle handle = _scratch.OpenFile();
        using var node = new HandleNode(handle, new FixedLocator(_scratch.FilePath));

        // Act
        ChildOpen result = node.Classify(wantDirectory: false, _ => throw new NotSupportedException());

        // Assert
        Assert.Equal(ChildOutcome.NotRegular, result.Outcome);
        Assert.True(handle.IsClosed);
    }

    [Theory]
    [InlineData(true, true, "Opened")]
    [InlineData(true, false, "NotDirectory")]
    [InlineData(false, true, "IsDirectory")]
    [InlineData(false, false, "Opened")]
    public void Classify_ByKind_ReportsTheOutcome(bool wantDirectory, bool isDirectory, string expected)
    {
        // Arrange
        var location = isDirectory ? _scratch.DirectoryPath : _scratch.FilePath;
        using SafeFileHandle handle = _scratch.OpenFile();
        using var node = new HandleNode(handle, new FixedLocator(location));

        // Act
        ChildOpen result = node.Classify(wantDirectory, RandomAccess.GetLength);

        // Assert
        Assert.Equal(expected, result.Outcome.ToString());
        Assert.Equal(expected == "Opened", result.Node is not null);
        result.Node?.Dispose();
    }
}

/// <summary>State-based tests for the shared link lookup.</summary>
public sealed class LinkLookupTests
{
    private static readonly string Dir = Path.Combine(Path.GetTempPath(), "lookup-dir");

    [Fact]
    public void Read_LinkEntry_ReturnsItsTargetFromTheHeldDirectoryLocation()
    {
        // Arrange
        string? asked = null;
        var lookup = new LinkLookup(AttachmentPlatform.Linux, entry => { asked = entry; return "t"; }, _ => true);
        using var node = new StubNode(Dir);

        // Act
        var target = lookup.Read(node, "l");

        // Assert
        Assert.Equal("t", target);
        Assert.Equal(Path.Combine(Dir, "l"), asked);
    }

    [Theory]
    [InlineData(true, null)]
    public void Read_ExistingNonLink_ReturnsNull(bool exists, string? expected)
    {
        // Arrange
        var lookup = new LinkLookup(AttachmentPlatform.Linux, _ => null, _ => exists);
        using var node = new StubNode(Dir);

        // Act
        var target = lookup.Read(node, "f");

        // Assert
        Assert.Equal(expected, target);
    }

    [Fact]
    public void Read_VanishedEntry_ReportsMissing()
    {
        // Arrange
        var lookup = new LinkLookup(AttachmentPlatform.Linux, _ => null, _ => false);

        // Act
        AttachmentOpenException failure = Assert.Throws<AttachmentOpenException>(() => lookup.Read(new StubNode(Dir), "f"));

        // Assert
        Assert.Equal(AttachmentOpenFailure.Missing, failure.Failure);
    }

    [Theory]
    [InlineData(AttachmentPlatform.Linux, 40, true)]
    [InlineData(AttachmentPlatform.MacOs, 62, true)]
    [InlineData(AttachmentPlatform.Linux, 62, false)]
    [InlineData(AttachmentPlatform.MacOs, 40, false)]
    public void Read_LoopCodeOfThePlatform_IsALoopAndOthersPropagate(AttachmentPlatform platform, int code, bool isLoop)
    {
        // Arrange
        var lookup = new LinkLookup(platform, _ => throw new IOException("native", code), _ => true);

        // Act
        IOException thrown = Assert.ThrowsAny<IOException>(() => lookup.Read(new StubNode(Dir), "l"));

        // Assert
        Assert.Equal(isLoop, thrown is AttachmentOpenException { Failure: AttachmentOpenFailure.LinkLoop });
    }

    [Fact]
    public void Read_DirectoryWithUnknownLocation_FailsClosed()
    {
        // Arrange
        var lookup = new LinkLookup(AttachmentPlatform.Linux, _ => "t", _ => true);

        // Act
        AttachmentOpenException failure = Assert.Throws<AttachmentOpenException>(() => lookup.Read(new StubNode(string.Empty), "l"));

        // Assert
        Assert.Equal(AttachmentOpenFailure.Escapes, failure.Failure);
    }

    [Fact]
    public void Host_ReadsTheRealFileSystem()
    {
        // Arrange
        using var scratch = new ScratchHandles();
        var lookup = LinkLookup.Host(AttachmentPlatform.Linux);
        using var directory = new StubNode(scratch.DirectoryPath);

        // Act
        var existing = lookup.Read(directory, "file.bin");
        AttachmentOpenException missing = Assert.Throws<AttachmentOpenException>(() => lookup.Read(new StubNode(scratch.DirectoryPath), "nope"));

        // Assert
        Assert.Null(existing);
        Assert.Equal(AttachmentOpenFailure.Missing, missing.Failure);
    }
}

/// <summary>Collaboration tests for the Unix adapter with scripted native calls; success against the real kernel is covered by the file system tests.</summary>
public sealed class UnixAnchorOpsTests : IDisposable
{
    private readonly ScratchHandles _scratch = new();
    private readonly UnixOpenFlags _flags = UnixOpenFlags.For(AttachmentPlatform.Linux, Architecture.X64);

    public void Dispose() => _scratch.Dispose();

    private static int Fail(int errno)
    {
        Marshal.SetLastPInvokeError(errno);
        return -1;
    }

    private UnixAnchorOps Ops(
        OpenCall? open = null,
        OpenAtCall? openAt = null,
        string location = "",
        AttachmentPlatform platform = AttachmentPlatform.Linux,
        Func<SafeFileHandle, long>? lengthOf = null) => new(
        platform,
        _flags,
        open ?? ((_, _) => _scratch.DetachedDescriptor()),
        openAt ?? ((_, _, _) => _scratch.DetachedDescriptor()),
        new FixedLocator(location),
        lengthOf ?? RandomAccess.GetLength,
        new LinkLookup(platform, _ => "target", _ => true));

    [Fact]
    public void PathComparison_IsOrdinal()
    {
        // Arrange
        UnixAnchorOps ops = Ops();

        // Act
        StringComparison comparison = ops.PathComparison;

        // Assert
        Assert.Equal(StringComparison.Ordinal, comparison);
    }

    [Fact]
    public void OpenRoot_Success_HoldsTheDescriptorWithItsLocation()
    {
        // Arrange
        UnixAnchorOps ops = Ops(location: "/live");

        // Act
        using IAnchorNode node = ops.OpenRoot("/given");

        // Assert
        Assert.Equal("/live", node.Location);
    }

    [Theory]
    [InlineData(AttachmentPlatform.Linux, 2, AttachmentOpenFailure.Missing)]
    [InlineData(AttachmentPlatform.Linux, 20, AttachmentOpenFailure.Missing)]
    [InlineData(AttachmentPlatform.Linux, 40, AttachmentOpenFailure.LinkLoop)]
    [InlineData(AttachmentPlatform.MacOs, 62, AttachmentOpenFailure.LinkLoop)]
    public void OpenRoot_KnownErrno_MapsToAFailure(AttachmentPlatform platform, int errno, AttachmentOpenFailure expected)
    {
        // Arrange
        UnixAnchorOps ops = Ops(open: (_, _) => Fail(errno), platform: platform);

        // Act
        AttachmentOpenException failure = Assert.Throws<AttachmentOpenException>(() => ops.OpenRoot("/given"));

        // Assert
        Assert.Equal(expected, failure.Failure);
    }

    [Theory]
    [InlineData(AttachmentPlatform.Linux, 62)]
    [InlineData(AttachmentPlatform.MacOs, 40)]
    [InlineData(AttachmentPlatform.Linux, 13)]
    public void OpenRoot_OtherErrno_PropagatesAsAnIoFailure(AttachmentPlatform platform, int errno)
    {
        // Arrange
        UnixAnchorOps ops = Ops(open: (_, _) => Fail(errno), platform: platform);

        // Act
        IOException thrown = Assert.Throws<IOException>(() => ops.OpenRoot("/given"));

        // Assert
        Assert.IsNotType<AttachmentOpenException>(thrown);
        Assert.Equal(errno, thrown.HResult);
    }

    [Fact]
    public void OpenChild_RegularFile_IsOpenedWithItsLocation()
    {
        // Arrange
        UnixAnchorOps ops = Ops(location: _scratch.FilePath);
        using IAnchorNode root = ops.OpenRoot("/given");

        // Act
        ChildOpen child = ops.OpenChild(root, "file.bin", wantDirectory: false);

        // Assert
        Assert.Equal(ChildOutcome.Opened, child.Outcome);
        Assert.Equal(_scratch.FilePath, child.Node!.Location);
        child.Node.Dispose();
    }

    [Fact]
    public void OpenChild_OpenAt_ReceivesTheHeldRootDescriptor()
    {
        // Arrange
        var rootDescriptor = _scratch.DetachedDescriptor();
        var observed = -1;
        var ops = Ops(
            open: (_, _) => rootDescriptor,
            openAt: (directory, _, _) =>
            {
                observed = directory;
                return _scratch.DetachedDescriptor();
            },
            location: _scratch.FilePath);
        using var root = ops.OpenRoot("/given");

        // Act
        var child = ops.OpenChild(root, "file.bin", wantDirectory: false);

        // Assert
        Assert.Equal(rootDescriptor, observed);
        Assert.Equal(ChildOutcome.Opened, child.Outcome);
        child.Node!.Dispose();
    }

    [Fact]
    public void OpenChild_FileWhereADirectoryIsWanted_IsNotADirectory()
    {
        // Arrange
        UnixAnchorOps ops = Ops(location: _scratch.FilePath);
        using IAnchorNode root = ops.OpenRoot("/given");

        // Act
        ChildOpen child = ops.OpenChild(root, "file.bin", wantDirectory: true);

        // Assert
        Assert.Equal(ChildOutcome.NotDirectory, child.Outcome);
    }

    [Theory]
    [InlineData(AttachmentPlatform.Linux, 2, "Missing")]
    [InlineData(AttachmentPlatform.Linux, 20, "Missing")]
    [InlineData(AttachmentPlatform.Linux, 40, "Link")]
    [InlineData(AttachmentPlatform.MacOs, 62, "Link")]
    public void OpenChild_KnownErrno_MapsToAnOutcome(AttachmentPlatform platform, int errno, string expected)
    {
        // Arrange
        UnixAnchorOps ops = Ops(openAt: (_, _, _) => Fail(errno), platform: platform);
        using IAnchorNode root = ops.OpenRoot("/given");

        // Act
        ChildOpen child = ops.OpenChild(root, "x", wantDirectory: false);

        // Assert
        Assert.Equal(expected, child.Outcome.ToString());
        Assert.Null(child.Node);
    }

    [Theory]
    [InlineData(AttachmentPlatform.Linux, 62)]
    [InlineData(AttachmentPlatform.MacOs, 40)]
    [InlineData(AttachmentPlatform.Linux, 13)]
    public void OpenChild_OtherErrno_PropagatesAsAnIoFailure(AttachmentPlatform platform, int errno)
    {
        // Arrange
        UnixAnchorOps ops = Ops(openAt: (_, _, _) => Fail(errno), platform: platform);
        using IAnchorNode root = ops.OpenRoot("/given");

        // Act
        IOException thrown = Assert.Throws<IOException>(() => ops.OpenChild(root, "x", wantDirectory: false));

        // Assert
        Assert.Equal(errno, thrown.HResult);
    }

    [Fact]
    public void ReadLink_UsesTheSharedLookupOnTheHeldDirectory()
    {
        // Arrange
        UnixAnchorOps ops = Ops(location: _scratch.DirectoryPath);
        using IAnchorNode root = ops.OpenRoot("/given");

        // Act
        var target = ops.ReadLink(root, "l");

        // Assert
        Assert.Equal("target", target);
    }
}

/// <summary>Collaboration tests for the Windows adapter with scripted native calls, runnable on any host.</summary>
public sealed class WindowsAnchorOpsTests : IDisposable
{
    private readonly ScratchHandles _scratch = new();
    private readonly StubNode _directory = new(Path.Combine(Path.GetTempPath(), "win-dir"));

    public void Dispose() => _scratch.Dispose();

    private WindowsAnchorOps Ops(
        string location = "",
        CreateFileCall? createFile = null,
        Func<string, FileAttributes>? attributesOf = null,
        Func<string, SafeFileHandle>? openRead = null) => new(
        createFile ?? ((_, _, _, _, _, _, _) => _scratch.OpenFile()),
        new FixedLocator(location),
        RandomAccess.GetLength,
        new LinkLookup(AttachmentPlatform.Windows, _ => "target", _ => true),
        attributesOf ?? (_ => FileAttributes.Normal),
        openRead ?? (_ => _scratch.OpenFile()));

    private static SafeFileHandle Invalid(int error)
    {
        Marshal.SetLastPInvokeError(error);
        return new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
    }

    [Fact]
    public void PathComparison_IgnoresCase()
    {
        // Arrange
        WindowsAnchorOps ops = Ops();

        // Act
        StringComparison comparison = ops.PathComparison;

        // Assert
        Assert.Equal(StringComparison.OrdinalIgnoreCase, comparison);
    }

    [Fact]
    public void OpenRoot_Directory_IsHeldWithItsLocation()
    {
        // Arrange
        WindowsAnchorOps ops = Ops(location: _scratch.DirectoryPath);

        // Act
        using IAnchorNode node = ops.OpenRoot("C:\\given");

        // Assert
        Assert.Equal(_scratch.DirectoryPath, node.Location);
    }

    [Fact]
    public void OpenRoot_HandleThatIsNotADirectory_IsMissingAndDisposed()
    {
        // Arrange
        using SafeFileHandle handle = _scratch.OpenFile();
        WindowsAnchorOps ops = Ops(location: _scratch.FilePath, createFile: (_, _, _, _, _, _, _) => handle);

        // Act
        AttachmentOpenException failure = Assert.Throws<AttachmentOpenException>(() => ops.OpenRoot("C:\\given"));

        // Assert
        Assert.Equal(AttachmentOpenFailure.Missing, failure.Failure);
        Assert.True(handle.IsClosed);
    }

    [Theory]
    [InlineData(2, AttachmentOpenFailure.Missing)]
    [InlineData(3, AttachmentOpenFailure.Missing)]
    [InlineData(1921, AttachmentOpenFailure.LinkLoop)]
    [InlineData(unchecked((int)0x80070781), AttachmentOpenFailure.LinkLoop)]
    public void OpenRoot_KnownCreateFileError_MapsToAFailure(int error, AttachmentOpenFailure expected)
    {
        // Arrange
        WindowsAnchorOps ops = Ops(createFile: (_, _, _, _, _, _, _) => Invalid(error));

        // Act
        AttachmentOpenException failure = Assert.Throws<AttachmentOpenException>(() => ops.OpenRoot("C:\\given"));

        // Assert
        Assert.Equal(expected, failure.Failure);
    }

    [Fact]
    public void OpenRoot_OtherCreateFileError_PropagatesAsAnIoFailure()
    {
        // Arrange
        WindowsAnchorOps ops = Ops(createFile: (_, _, _, _, _, _, _) => Invalid(5));

        // Act
        IOException thrown = Assert.Throws<IOException>(() => ops.OpenRoot("C:\\given"));

        // Assert
        Assert.IsNotType<AttachmentOpenException>(thrown);
        Assert.Equal(5, thrown.HResult);
    }

    [Theory]
    [InlineData(typeof(FileNotFoundException))]
    [InlineData(typeof(DirectoryNotFoundException))]
    public void OpenChild_EntryGone_IsMissing(Type failure)
    {
        // Arrange
        WindowsAnchorOps ops = Ops(attributesOf: _ => throw (Exception)Activator.CreateInstance(failure)!);

        // Act
        ChildOpen child = ops.OpenChild(_directory, "x", wantDirectory: false);

        // Assert
        Assert.Equal(ChildOutcome.Missing, child.Outcome);
    }

    [Theory]
    [InlineData(FileAttributes.ReparsePoint)]
    [InlineData(FileAttributes.ReparsePoint | FileAttributes.Directory)]
    public void OpenChild_ReparsePoint_IsALink(FileAttributes attributes)
    {
        // Arrange
        WindowsAnchorOps ops = Ops(attributesOf: _ => attributes);

        // Act
        ChildOpen child = ops.OpenChild(_directory, "x", wantDirectory: false);

        // Assert
        Assert.Equal(ChildOutcome.Link, child.Outcome);
    }

    [Theory]
    [InlineData(true, FileAttributes.Normal, "NotDirectory")]
    [InlineData(false, FileAttributes.Directory, "IsDirectory")]
    public void OpenChild_WrongKind_IsReported(bool wantDirectory, FileAttributes attributes, string expected)
    {
        // Arrange
        WindowsAnchorOps ops = Ops(attributesOf: _ => attributes);

        // Act
        ChildOpen child = ops.OpenChild(_directory, "x", wantDirectory);

        // Assert
        Assert.Equal(expected, child.Outcome.ToString());
        Assert.Null(child.Node);
    }

    [Fact]
    public void OpenChild_Directory_IsOpenedBeneathTheHeldLocation()
    {
        // Arrange
        string? opened = null;
        WindowsAnchorOps ops = Ops(
            location: _scratch.DirectoryPath,
            createFile: (path, _, _, _, _, _, _) => { opened = path; return _scratch.OpenFile(); },
            attributesOf: _ => FileAttributes.Directory);

        // Act
        ChildOpen child = ops.OpenChild(_directory, "sub", wantDirectory: true);

        // Assert
        Assert.Equal(ChildOutcome.Opened, child.Outcome);
        Assert.Equal(Path.Combine(_directory.Location, "sub"), opened);
        child.Node!.Dispose();
    }

    [Fact]
    public void OpenChild_RegularFile_IsOpenedForReading()
    {
        // Arrange
        WindowsAnchorOps ops = Ops(location: _scratch.FilePath);

        // Act
        ChildOpen child = ops.OpenChild(_directory, "x", wantDirectory: false);

        // Assert
        Assert.Equal(ChildOutcome.Opened, child.Outcome);
        child.Node!.Dispose();
    }

    [Theory]
    [InlineData(typeof(FileNotFoundException))]
    [InlineData(typeof(DirectoryNotFoundException))]
    public void OpenChild_FileGoneBeforeOpen_IsMissing(Type failure)
    {
        // Arrange
        WindowsAnchorOps ops = Ops(openRead: _ => throw (Exception)Activator.CreateInstance(failure)!);

        // Act
        ChildOpen child = ops.OpenChild(_directory, "x", wantDirectory: false);

        // Assert
        Assert.Equal(ChildOutcome.Missing, child.Outcome);
    }

    [Fact]
    public void OpenChild_NativeLoopWhileOpening_IsALoop()
    {
        // Arrange
        WindowsAnchorOps ops = Ops(openRead: _ => throw new IOException("loop", 1921));

        // Act
        AttachmentOpenException failure = Assert.Throws<AttachmentOpenException>(() => ops.OpenChild(_directory, "x", wantDirectory: false));

        // Assert
        Assert.Equal(AttachmentOpenFailure.LinkLoop, failure.Failure);
    }

    [Fact]
    public void OpenChild_UnrelatedIoFailureWhileOpening_Propagates()
    {
        // Arrange
        WindowsAnchorOps ops = Ops(openRead: _ => throw new IOException("denied", 5));

        // Act
        IOException thrown = Assert.Throws<IOException>(() => ops.OpenChild(_directory, "x", wantDirectory: false));

        // Assert
        Assert.IsNotType<AttachmentOpenException>(thrown);
    }

    [Fact]
    public void ReadLink_UsesTheSharedLookup()
    {
        // Arrange
        WindowsAnchorOps ops = Ops();

        // Act
        var target = ops.ReadLink(_directory, "l");

        // Assert
        Assert.Equal("target", target);
    }
}
