using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace OcFleet.VmRunner.Tests;

public sealed class ArchiveTests
{
    // Test kind: state-based unit test.
    [Fact]
    public void SafeArchivePathAcceptsNestedRelativeNames()
    {
        // Arrange
        // Act
        var normalized = SafeArchivePath.Validate("dir/file.txt/");

        // Assert
        Assert.Equal("dir/file.txt", normalized);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("./file", "file")]
    [InlineData("./dir/file/", "dir/file")]
    [InlineData(".", "")]
    [InlineData("./", "")]
    [InlineData("././nested/file.txt", "nested/file.txt")]
    public void SafeArchivePathNormalizesTarRelativeNames(string name, string expected)
    {
        // Arrange
        // Act
        var normalized = SafeArchivePath.Validate(name);

        // Assert
        Assert.Equal(expected, normalized);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/absolute")]
    [InlineData("back\\slash")]
    [InlineData("dir//file")]
    [InlineData("./dir/./file")]
    [InlineData("./../file")]
    [InlineData("dir/../file")]
    public void SafeArchivePathRejectsUnsafeNames(string name)
    {
        // Arrange
        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() => SafeArchivePath.Validate(name));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SafeArchivePathResolvesInsideDestination()
    {
        // Arrange
        using var workspace = new TestWorkspace();

        // Act
        var inside = SafeArchivePath.Resolve(workspace.Root, "a/b.txt");

        // Assert
        Assert.Equal(workspace.PathFor("a/b.txt"), inside);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SafeArchivePathResolvesRootedDestination()
    {
        // Arrange
        // Act
        var rooted = SafeArchivePath.Resolve(Path.DirectorySeparatorChar.ToString(), "rooted.txt");

        // Assert
        Assert.Equal(Path.Combine(Path.DirectorySeparatorChar.ToString(), "rooted.txt"), rooted);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SafeArchivePathRejectsEscapingDestination()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        const string escaped = "nested/../../outside.txt";

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() => SafeArchivePath.Resolve(workspace.Root, escaped));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void WorkspaceTarCreatesSortedArchiveWithExcludesPrefixAndModes()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var source = workspace.PathFor("source");
        Directory.CreateDirectory(Path.Combine(source, "skip"));
        Directory.CreateDirectory(Path.Combine(source, "nested"));
        File.WriteAllText(Path.Combine(source, "skip", "a.txt"), "skip");
        File.WriteAllText(Path.Combine(source, "nested", "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(source, "nested", "drop.txt"), "drop");
        File.WriteAllText(Path.Combine(source, "other"), "other");
        File.SetUnixFileMode(
            Path.Combine(source, "nested", "keep.txt"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var tar = new WorkspaceTar(["skip", "other"]);

        // Act
        var bytes = tar.Create(source, "nested/drop.txt");

        // Assert
        Dictionary<string, (byte[] Data, UnixFileMode Mode)> entries = ReadEntries(bytes);
        Assert.Equal(["nested/keep.txt"], entries.Keys);
        Assert.Equal("keep", Encoding.UTF8.GetString(entries["nested/keep.txt"].Data));
        Assert.NotEqual(0, (int)(entries["nested/keep.txt"].Mode & UnixFileMode.UserExecute));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void WorkspaceTarRejectsMissingSourceDirectory()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tar = new WorkspaceTar([]);

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() => tar.Create(workspace.PathFor("missing")));

        // Assert
        Assert.Equal("archive_missing", error.Code);
    }

    // Test kind: contract test at the archive extraction boundary.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void WorkspaceTarExtractsFilesAndDirectoriesWithModes()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tar = BuildTar(
            new UstarTarEntry(TarEntryType.Directory, "dir/"),
            new UstarTarEntry(TarEntryType.RegularFile, "dir/file.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("payload")),
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            });
        var destination = workspace.PathFor("dest");

        // Act
        WorkspaceTar.Extract(tar, workspace.Root, destination, skipModes: false);

        // Assert
        Assert.Equal("payload", File.ReadAllText(Path.Combine(destination, "dir", "file.txt")));
        Assert.NotEqual(0, (int)(File.GetUnixFileMode(Path.Combine(destination, "dir", "file.txt")) & UnixFileMode.UserExecute));
    }

    // Test kind: contract test at the archive extraction boundary.
    [Fact]
    public void WorkspaceTarExtractCanSkipModesAndNullData()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tar = BuildTar(
            new UstarTarEntry(TarEntryType.RegularFile, "empty.txt")
            {
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            });
        var destination = workspace.PathFor("dest");

        // Act
        WorkspaceTar.Extract(tar, workspace.Root, destination, skipModes: true);

        // Assert
        Assert.True(File.Exists(Path.Combine(destination, "empty.txt")));
        Assert.Equal(0, new FileInfo(Path.Combine(destination, "empty.txt")).Length);
    }

    // Test kind: contract test at the archive extraction boundary for real binary tar input.
    [Fact]
    public void WorkspaceTarRoundTripsBinaryTarWithDotSlashEntries()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var binary = new byte[] { 0x00, 0xff, 0x01, 0xfe, 0x7f, 0x80, 0x41 };
        var tar = BuildTar(
            new UstarTarEntry(TarEntryType.Directory, "./"),
            new UstarTarEntry(TarEntryType.Directory, "./nested/"),
            new UstarTarEntry(TarEntryType.RegularFile, "./nested/binary.bin")
            {
                DataStream = new MemoryStream(binary),
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
        var destination = workspace.PathFor("dest");

        // Act
        WorkspaceTar.Extract(tar, workspace.Root, destination, skipModes: true);

        // Assert
        Assert.Contains("./nested/binary.bin", ReadEntries(tar).Keys);
        Assert.Equal(binary, File.ReadAllBytes(Path.Combine(destination, "nested", "binary.bin")));
    }

    // Test kind: contract test at the archive extraction boundary.
    [Fact]
    public void WorkspaceTarRejectsNonDirectoryArchiveRoot()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tar = BuildTar(new UstarTarEntry(TarEntryType.RegularFile, ".")
        {
            DataStream = new MemoryStream([1]),
        });

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() =>
            WorkspaceTar.Extract(tar, workspace.Root, workspace.PathFor("dest"), skipModes: true));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
    }

    // Test kind: contract test at the zip extraction boundary for dot-prefixed names.
    [Fact]
    public void WorkspaceTarExtractZipSkipsRootDirectoryAndNormalizesDotPrefix()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var zip = BuildZip(("./", null), ("./nested/file.txt", "zip-content"));
        var destination = workspace.PathFor("zip-root");

        // Act
        WorkspaceTar.ExtractZip(zip, workspace.Root, destination, skipModes: true);

        // Assert
        Assert.Equal("zip-content", File.ReadAllText(Path.Combine(destination, "nested", "file.txt")));
    }

    // Test kind: contract test at the zip extraction boundary for a root file member.
    [Fact]
    public void WorkspaceTarExtractZipRejectsNonDirectoryArchiveRoot()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var zip = BuildZip((".", "bad"));

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() =>
            WorkspaceTar.ExtractZip(zip, workspace.Root, workspace.PathFor("zip-bad"), skipModes: true));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
    }

    // Test kind: contract test at the archive extraction boundary.
    [Fact]
    public void WorkspaceTarRejectsNonRegularArchiveEntry()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tar = BuildTar(new UstarTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "target" });

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() => WorkspaceTar.Extract(tar, workspace.Root, workspace.PathFor("dest"), skipModes: true));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
    }

    // Test kind: contract test at the archive extraction boundary for obsolete v7 entries.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkspaceTarExtractRejectsV7ArchiveBeforeCreatingDestination(bool directory)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var destination = workspace.PathFor("v7");
        TarEntry entry = directory
            ? new V7TarEntry(TarEntryType.Directory, "old-dir/")
            : new V7TarEntry(TarEntryType.V7RegularFile, "old-file.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("old")),
            };
        var tar = BuildTar(entry);

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() =>
            WorkspaceTar.Extract(tar, workspace.Root, destination, skipModes: true));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
        Assert.False(Directory.Exists(destination));
    }

    // Test kind: contract test at the archive extraction boundary for current tar formats.
    [Theory]
    [InlineData("ustar")]
    [InlineData("pax")]
    [InlineData("gnu")]
    public void WorkspaceTarExtractAcceptsCurrentTarFormats(string format)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var destination = workspace.PathFor("current-" + format);
        TarEntry entry = format switch
        {
            "ustar" => new UstarTarEntry(TarEntryType.RegularFile, "file.txt"),
            "pax" => new PaxTarEntry(TarEntryType.RegularFile, "file.txt"),
            _ => new GnuTarEntry(TarEntryType.RegularFile, "file.txt"),
        };
        entry.DataStream = new MemoryStream(Encoding.UTF8.GetBytes(format));
        var tar = BuildTar(entry);

        // Act
        WorkspaceTar.Extract(tar, workspace.Root, destination, skipModes: true);

        // Assert
        Assert.Equal(format, File.ReadAllText(Path.Combine(destination, "file.txt")));
    }

    // Test kind: contract test at the archive extraction boundary for malformed tar bytes.
    [Theory]
    [InlineData("short")]
    [InlineData("corrupt")]
    public void WorkspaceTarExtractRejectsMalformedTarBeforeCreatingDestination(string mode)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var destination = workspace.PathFor("invalid");
        var payload = mode == "short"
            ? Encoding.UTF8.GetBytes("not a tar archive")
            : Enumerable.Repeat((byte)'x', 1024).ToArray();

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() =>
            WorkspaceTar.Extract(payload, workspace.Root, destination, skipModes: true));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
        Assert.Contains("not a valid tar", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(destination));
    }

    // Test kind: contract test at the archive extraction boundary for staged publication.
    [Fact]
    public void WorkspaceTarExtractRejectsLaterInvalidMemberWithoutPartialPublication()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var destination = workspace.PathFor("baselines");
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "existing.png"), "original");
        var tar = BuildTar(
            new UstarTarEntry(TarEntryType.RegularFile, "existing.png")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("replacement")),
            },
            new UstarTarEntry(TarEntryType.SymbolicLink, "hostile") { LinkName = "/etc/passwd" });

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() => WorkspaceTar.Extract(tar, workspace.Root, destination, skipModes: true));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
        Assert.Equal("original", File.ReadAllText(Path.Combine(destination, "existing.png")));
        Assert.Equal(["existing.png"], Directory.GetFileSystemEntries(destination).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // Test kind: contract test at the archive extraction boundary for linked destinations.
    [Fact]
    public void WorkspaceTarExtractRejectsLinkedDestinationRoot()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var outside = workspace.PathFor("outside");
        Directory.CreateDirectory(outside);
        var destination = workspace.PathFor("dest");
        Directory.CreateSymbolicLink(destination, outside);
        var tar = BuildTar(
            new UstarTarEntry(TarEntryType.RegularFile, "file.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("bad")),
            });

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() => WorkspaceTar.Extract(tar, workspace.Root, destination, skipModes: true));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
        Assert.Contains("destination path is a link", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    // Test kind: contract test at the archive extraction boundary for linked destination ancestors.
    [Fact]
    public void WorkspaceTarExtractRejectsLinkedDestinationAncestorBeneathApprovedRoot()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var outside = workspace.PathFor("outside");
        Directory.CreateDirectory(outside);
        var redirect = workspace.PathFor("redirect");
        Directory.CreateSymbolicLink(redirect, outside);
        var destination = Path.Combine(redirect, "evidence");
        var tar = BuildTar(
            new UstarTarEntry(TarEntryType.RegularFile, "baseline.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("bad")),
            });

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() =>
            WorkspaceTar.Extract(tar, workspace.Root, destination, skipModes: true));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
        Assert.Contains("destination path is a link", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(destination));
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    // Test kind: contract test at the archive extraction boundary for destinations outside the approved root.
    [Fact]
    public void WorkspaceTarExtractRejectsDestinationOutsideApprovedRoot()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var approved = workspace.PathFor("approved");
        Directory.CreateDirectory(approved);
        var destination = workspace.PathFor("outside-destination");
        var tar = BuildTar(
            new UstarTarEntry(TarEntryType.RegularFile, "baseline.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("bad")),
            });

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() =>
            WorkspaceTar.Extract(tar, approved, destination, skipModes: true));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
        Assert.Contains("outside the approved root", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(destination));
    }

    // Test kind: contract test at the archive extraction boundary for the approved root itself.
    [Fact]
    public void WorkspaceTarExtractAllowsDestinationAtApprovedRoot()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tar = BuildTar(
            new UstarTarEntry(TarEntryType.RegularFile, "root-file.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("root")),
            });

        // Act
        WorkspaceTar.Extract(tar, workspace.Root, workspace.Root, skipModes: true);

        // Assert
        Assert.Equal("root", File.ReadAllText(workspace.PathFor("root-file.txt")));
    }

    // Test kind: contract test at the archive extraction boundary for an approved root with a trailing separator.
    [Fact]
    public void WorkspaceTarExtractAcceptsApprovedRootWithTrailingSeparator()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tar = BuildTar(
            new UstarTarEntry(TarEntryType.RegularFile, "nested.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("nested")),
            });

        // Act
        WorkspaceTar.Extract(
            tar,
            workspace.Root + Path.DirectorySeparatorChar,
            workspace.PathFor("trailing-destination"),
            skipModes: true);

        // Assert
        Assert.Equal("nested", File.ReadAllText(workspace.PathFor(Path.Combine("trailing-destination", "nested.txt"))));
    }

    // Test kind: contract test at the archive extraction boundary for linked nested directories.
    [Fact]
    public void WorkspaceTarExtractRejectsLinkedDestinationDirectoryWithinRoot()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var outside = workspace.PathFor("outside");
        Directory.CreateDirectory(outside);
        var destination = workspace.PathFor("dest");
        Directory.CreateDirectory(destination);
        Directory.CreateSymbolicLink(Path.Combine(destination, "nested"), outside);
        var tar = BuildTar(
            new UstarTarEntry(TarEntryType.RegularFile, "nested/evil.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("evil")),
            });

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() => WorkspaceTar.Extract(tar, workspace.Root, destination, skipModes: true));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
        Assert.Contains("destination path is a link", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(outside, "evil.txt")));
    }

    // Test kind: contract test at the archive extraction boundary for linked existing files.
    [Fact]
    public void WorkspaceTarExtractRejectsLinkedExistingFileTarget()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var outside = workspace.PathFor("outside.txt");
        File.WriteAllText(outside, "host-original");
        var destination = workspace.PathFor("dest");
        Directory.CreateDirectory(destination);
        File.CreateSymbolicLink(Path.Combine(destination, "baseline.txt"), outside);
        var tar = BuildTar(
            new UstarTarEntry(TarEntryType.RegularFile, "baseline.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("replacement")),
            });

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() => WorkspaceTar.Extract(tar, workspace.Root, destination, skipModes: true));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
        Assert.Contains("destination path is a link", error.Message, StringComparison.Ordinal);
        Assert.Equal("host-original", File.ReadAllText(outside));
        Assert.Equal(["baseline.txt"], Directory.GetFileSystemEntries(destination).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // Test kind: contract test for replacing an existing regular file safely.
    [Fact]
    public void WorkspaceTarExtractReplacesExistingRegularFile()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var destination = workspace.PathFor("dest");
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "baseline.txt"), "old");
        var tar = BuildTar(
            new UstarTarEntry(TarEntryType.RegularFile, "baseline.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("new")),
            });

        // Act
        WorkspaceTar.Extract(tar, workspace.Root, destination, skipModes: true);

        // Assert
        Assert.Equal("new", File.ReadAllText(Path.Combine(destination, "baseline.txt")));
    }

    // Test kind: contract test at the zip extraction boundary for malformed archives.
    [Fact]
    public void WorkspaceTarExtractZipRejectsMalformedArchiveBeforeCreatingDestination()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var destination = workspace.PathFor("bad-zip");

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() => WorkspaceTar.ExtractZip(Encoding.UTF8.GetBytes("not a zip"), workspace.Root, destination, skipModes: true));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
        Assert.Contains("not a valid zip", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(destination));
    }

    // Test kind: contract test at the archive extraction boundary.
    [Fact]
    public void WorkspaceTarRejectsTraversalArchiveEntry()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "../escape.txt")
            {
                DataStream = new MemoryStream([1]),
            });
        }

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() =>
            WorkspaceTar.Extract(output.ToArray(), workspace.Root, workspace.PathFor("dest"), skipModes: true));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
    }

    // Test kind: contract test at the zip extraction boundary.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void WorkspaceTarExtractsZipDirectoriesFilesAndModes()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var destination = workspace.PathFor("zip-dest");
        var zip = BuildZip(("dir/", null), ("dir/executable", "content"));
        using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Update))
        {
            archive.Entries[1].ExternalAttributes = WorkspaceTar.ToExternalAttributes(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var updated = zip;
        using var check = new ZipArchive(new MemoryStream(updated), ZipArchiveMode.Read);
        updated = WriteZip(check);

        // Act
        WorkspaceTar.ExtractZip(updated, workspace.Root, destination, skipModes: false);

        // Assert
        Assert.True(Directory.Exists(Path.Combine(destination, "dir")));
        Assert.Equal("content", File.ReadAllText(Path.Combine(destination, "dir", "executable")));
        Assert.NotEqual(0, (int)(File.GetUnixFileMode(Path.Combine(destination, "dir", "executable")) & UnixFileMode.UserExecute));
    }

    // Test kind: contract test at the zip extraction boundary.
    [Fact]
    public void WorkspaceTarExtractZipCanSkipModes()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var zip = BuildZip(("file.txt", "content"));

        // Act
        WorkspaceTar.ExtractZip(zip, workspace.Root, workspace.PathFor("one"), skipModes: true);

        // Assert
        Assert.Equal("content", File.ReadAllText(workspace.PathFor("one/file.txt")));
    }

    // Test kind: contract test at the zip extraction boundary.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void WorkspaceTarExtractZipUsesDefaultMode()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var zip = BuildZip(("file.txt", "content"));

        // Act
        WorkspaceTar.ExtractZip(zip, workspace.Root, workspace.PathFor("two"), skipModes: false);

        // Assert
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            File.GetUnixFileMode(workspace.PathFor("two/file.txt")));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void WorkspaceTarToUnixModeDefaultsToReadableFileMode()
    {
        // Arrange
        // Act
        UnixFileMode mode = WorkspaceTar.ToUnixMode(0);

        // Assert
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            mode);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void WorkspaceTarRejectsUnsafeZipMember()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var zip = BuildZip(("../escape.txt", "bad"));

        // Act
        ArchiveException error = Assert.Throws<ArchiveException>(() => WorkspaceTar.ExtractZip(zip, workspace.Root, workspace.PathFor("dest"), skipModes: true));

        // Assert
        Assert.Equal("unsafe_archive", error.Code);
    }

    // Test kind: contract test at the archive boundary; Windows mode reads fail per entry, not at archive open.
    [Fact]
    public void WorkspaceTarCreateReportsWindowsUnsupportedModeAtEntry()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var source = workspace.PathFor("win-source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "file.txt"), "content");
        var tar = new WorkspaceTar([]);

        // Act
        var error = Assert.Throws<PlatformNotSupportedException>(() => tar.Create(source, isWindows: true));

        // Assert
        Assert.Equal("Unix file modes are not supported on this platform.", error.Message);
    }

    // Test kind: contract test at the archive boundary; an empty source never reads a Unix mode.
    [Fact]
    public void WorkspaceTarCreateSkipsWindowsModeReadWhenThereAreNoFiles()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var source = workspace.PathFor("win-empty");
        Directory.CreateDirectory(source);
        var tar = new WorkspaceTar([]);

        // Act
        var bytes = tar.Create(source, isWindows: true);

        // Assert
        Assert.Empty(ReadEntries(bytes));
    }

    // Test kind: contract test at the archive boundary; directory validation precedes Windows mode reads.
    [Fact]
    public void WorkspaceTarCreateValidatesDirectoryBeforeWindowsModeRead()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tar = new WorkspaceTar([]);

        // Act
        var error = Assert.Throws<ArchiveException>(
            () => tar.Create(workspace.PathFor("win-missing"), isWindows: true));

        // Assert
        Assert.Equal("archive_missing", error.Code);
    }

    // Test kind: contract test at the archive extraction boundary; Windows mode application fails per entry and cleans staging.
    [Fact]
    public void WorkspaceTarExtractReportsWindowsUnsupportedModeAndCleansStaging()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tar = BuildTar(
            new UstarTarEntry(TarEntryType.RegularFile, "file.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("payload")),
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
        var destination = workspace.PathFor("win-tar-dest");

        // Act
        var error = Assert.Throws<PlatformNotSupportedException>(() =>
            WorkspaceTar.Extract(tar, workspace.Root, destination, skipModes: false, isWindows: true));

        // Assert
        Assert.Equal("Unix file modes are not supported on this platform.", error.Message);
        Assert.False(File.Exists(Path.Combine(destination, "file.txt")));
        Assert.Empty(Directory.EnumerateDirectories(destination, ".oc-fleet-staging-*"));
    }

    // Test kind: contract test at the archive extraction boundary; skipModes bypasses Windows mode application.
    [Fact]
    public void WorkspaceTarExtractSkipsWindowsModeApplicationWhenSkipModesIsTrue()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tar = BuildTar(
            new UstarTarEntry(TarEntryType.RegularFile, "file.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("payload")),
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
        var destination = workspace.PathFor("win-skip-dest");

        // Act
        WorkspaceTar.Extract(tar, workspace.Root, destination, skipModes: true, isWindows: true);

        // Assert
        Assert.Equal("payload", File.ReadAllText(Path.Combine(destination, "file.txt")));
    }

    // Test kind: contract test at the zip extraction boundary; Windows mode application fails per entry and cleans staging.
    [Fact]
    public void WorkspaceTarExtractZipReportsWindowsUnsupportedModeAndCleansStaging()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var zip = BuildZip(("file.txt", "content"));
        var destination = workspace.PathFor("win-zip-dest");

        // Act
        var error = Assert.Throws<PlatformNotSupportedException>(() =>
            WorkspaceTar.ExtractZip(zip, workspace.Root, destination, skipModes: false, isWindows: true));

        // Assert
        Assert.Equal("Unix file modes are not supported on this platform.", error.Message);
        Assert.False(File.Exists(Path.Combine(destination, "file.txt")));
        Assert.Empty(Directory.EnumerateDirectories(destination, ".oc-fleet-staging-*"));
    }

    private static Dictionary<string, (byte[] Data, UnixFileMode Mode)> ReadEntries(byte[] bytes)
    {
        var result = new Dictionary<string, (byte[], UnixFileMode)>(StringComparer.Ordinal);
        using var input = new MemoryStream(bytes);
        using var reader = new TarReader(input);
        while (reader.GetNextEntry() is { } entry)
        {
            using var data = new MemoryStream();
            entry.DataStream?.CopyTo(data);

            result[entry.Name] = (data.ToArray(), entry.Mode);
        }

        return result;
    }

    private static byte[] BuildTar(params TarEntry[] entries)
    {
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            foreach (TarEntry entry in entries)
            {
                writer.WriteEntry(entry);
            }
        }

        return output.ToArray();
    }

    private static byte[] BuildZip(params (string Name, string? Content)[] entries)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string Name, string? Content) item in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(item.Name);
                if (item.Content is not null)
                {
                    using Stream stream = entry.Open();
                    var bytes = Encoding.UTF8.GetBytes(item.Content);
                    stream.Write(bytes);
                }
            }
        }

        return output.ToArray();
    }

    private static byte[] WriteZip(ZipArchive archive)
    {
        using var output = new MemoryStream();
        using (var writer = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                ZipArchiveEntry copy = writer.CreateEntry(entry.FullName);
                copy.ExternalAttributes = entry.ExternalAttributes;
                using Stream source = entry.Open();
                using Stream target = copy.Open();
                source.CopyTo(target);
            }
        }

        return output.ToArray();
    }
}
