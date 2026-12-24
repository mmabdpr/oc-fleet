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
        var source = AttachmentSourceResolver.Read(_root, "shots/a.png");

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
        var source = AttachmentSourceResolver.Read(_root, file);

        // Assert
        Assert.Equal(new byte[] { 9 }, source.Content);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Read_BlankPath_IsRejected(string path)
    {
        // Act
        var exception = Assert.Throws<FleetException>(() => AttachmentSourceResolver.Read(_root, path));

        // Assert
        Assert.Equal("invalid_attachment_path", exception.Code);
    }

    [Fact]
    public void Read_MissingFile_ReportsMissing()
    {
        // Act
        var exception = Assert.Throws<FleetException>(() => AttachmentSourceResolver.Read(_root, "nope.png"));

        // Assert
        Assert.Equal("attachment_source_missing", exception.Code);
    }

    [Fact]
    public void Read_Directory_IsRejected()
    {
        // Arrange
        Directory.CreateDirectory(Path.Combine(_root, "dir"));

        // Act
        var exception = Assert.Throws<FleetException>(() => AttachmentSourceResolver.Read(_root, "dir"));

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
            () => AttachmentSourceResolver.Read(_root, "../outside/secret.png"));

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
        var exception = Assert.Throws<FleetException>(() => AttachmentSourceResolver.Read(_root, file));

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
        var exception = Assert.Throws<FleetException>(() => AttachmentSourceResolver.Read(_root, file));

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
        var exception = Assert.Throws<FleetException>(() => AttachmentSourceResolver.Read(_root, "link.png"));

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
            () => AttachmentSourceResolver.Read(_root, "linkdir/secret.png"));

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
        var source = AttachmentSourceResolver.Read(_root, "alias.png");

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
        var source = AttachmentSourceResolver.Read(alias, "c.png");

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
        var exception = Assert.Throws<FleetException>(() => AttachmentSourceResolver.Read(_root, "big.bin"));

        // Assert
        Assert.Equal("attachment_too_large", exception.Code);
    }
}
