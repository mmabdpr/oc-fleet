using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using OcFleet.Core;

namespace OcFleet.VmRunner.Tests;

public sealed class BoardAppBundleTests
{
    private const string ExplicitHash = "FEDAA4C5F83BD9F7E57F80BF638F5FC74ECDAF2F";
    private const string ExplicitIdentity = "Apple Development: Developer (TEAM123456)";
    private const string DefaultSecurityOutput =
        "  1) " + ExplicitHash + " \"" + ExplicitIdentity + "\"\n";

    private static readonly string DefaultCertificatePem = CreateCertificatePem("TEAM123456");

    private static readonly string CertificatePemWithoutTeam = CreateCertificatePem(string.Empty);

    private static readonly byte[] ValidIcon =
    [
        (byte)'i', (byte)'c', (byte)'n', (byte)'s',
        0, 0, 0, 16,
        (byte)'i', (byte)'c', (byte)'1', (byte)'2',
        0, 0, 0, 8,
    ];

    private sealed class FakeBoardProbe : IBoardProbe
    {
        public bool Result { get; set; } = true;

        public List<string> Calls { get; } = [];

        public bool HasBoard(string root)
        {
            Calls.Add(root);
            return Result;
        }
    }

    private sealed class TestBoardInstallFileSystem : IBoardInstallFileSystem
    {
        private readonly SystemBoardInstallFileSystem _inner;

        public TestBoardInstallFileSystem(string? lockRoot = null, BoardInstallRename? rename = null)
        {
            _inner = new SystemBoardInstallFileSystem(null, rename, lockRoot);
        }

        public Func<string, string, bool>? MoveExclusive { get; set; }

        public Func<string, string>? CanonicalizeOverride { get; set; }

        public Func<string, string>? IdentityOverride { get; set; }

        public Func<string, IDisposable>? AcquireLockOverride { get; set; }

        public Func<string, string>? PathIdentityOverride { get; set; }

        public Action<string>? OnCreatePrivateDirectory { get; set; }

        public Action<string>? BeforeCreatePrivateDirectory { get; set; }

        public Action<string>? OnCreateDirectory { get; set; }

        public Action<string>? AfterCreateDirectory { get; set; }

        public Action<string>? OnDeleteDirectory { get; set; }

        public Action<string, string, Action<string, byte[], uint>>? ReadImportFilesOverride { get; set; }

        public bool FileExists(string path) => _inner.FileExists(path);

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public bool IsSymbolicLink(string path) => _inner.IsSymbolicLink(path);

        public string Canonicalize(string path) =>
            CanonicalizeOverride is null ? _inner.Canonicalize(path) : CanonicalizeOverride(path);

        public void CreateDirectory(string path)
        {
            OnCreateDirectory?.Invoke(path);
            _inner.CreateDirectory(path);
        }

        public string CreateDirectory(string path, string expectedParentIdentity)
        {
            OnCreateDirectory?.Invoke(path);
            var identity = _inner.CreateDirectory(path, expectedParentIdentity);
            AfterCreateDirectory?.Invoke(path);
            return identity;
        }

        public void CreatePrivateDirectory(string path)
        {
            BeforeCreatePrivateDirectory?.Invoke(path);
            _inner.CreatePrivateDirectory(path);
            OnCreatePrivateDirectory?.Invoke(path);
        }

        public string CreatePrivateDirectory(string path, string expectedParentIdentity)
        {
            BeforeCreatePrivateDirectory?.Invoke(path);
            var identity = _inner.CreatePrivateDirectory(path, expectedParentIdentity);
            OnCreatePrivateDirectory?.Invoke(path);
            return identity;
        }

        public void DeleteDirectory(string path)
        {
            OnDeleteDirectory?.Invoke(path);
            _inner.DeleteDirectory(path);
        }

        public void DeleteDirectory(string path, string expectedIdentity)
        {
            OnDeleteDirectory?.Invoke(path);
            _inner.DeleteDirectory(path, expectedIdentity);
        }

        public void DeleteDirectory(
            string parentPath,
            string expectedParentIdentity,
            string name,
            string expectedIdentity)
        {
            OnDeleteDirectory?.Invoke(Path.Combine(parentPath, name));
            _inner.DeleteDirectory(parentPath, expectedParentIdentity, name, expectedIdentity);
        }

        public void DeleteEmptyDirectory(
            string parentPath,
            string expectedParentIdentity,
            string name,
            string expectedIdentity)
        {
            OnDeleteDirectory?.Invoke(Path.Combine(parentPath, name));
            _inner.DeleteEmptyDirectory(parentPath, expectedParentIdentity, name, expectedIdentity);
        }

        public string ReadAllText(string path) => _inner.ReadAllText(path);

        public string ReadTextFileInSubdirectory(
            string directoryPath,
            string expectedDirectoryIdentity,
            string subdirectoryName,
            string fileName) =>
            _inner.ReadTextFileInSubdirectory(
                directoryPath,
                expectedDirectoryIdentity,
                subdirectoryName,
                fileName);

        public void ReadImportFiles(
            string directoryPath,
            string expectedDirectoryIdentity,
            Action<string, byte[], uint> onFile)
        {
            if (ReadImportFilesOverride is not null)
            {
                ReadImportFilesOverride(directoryPath, expectedDirectoryIdentity, onFile);
                return;
            }

            _inner.ReadImportFiles(directoryPath, expectedDirectoryIdentity, onFile);
        }

        public void WriteAllText(string path, string contents) => _inner.WriteAllText(path, contents);

        public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(path);

        public void WriteAllBytes(string path, byte[] contents) => _inner.WriteAllBytes(path, contents);

        public void WriteFileInDirectory(
            string directoryPath,
            string expectedDirectoryIdentity,
            string fileName,
            byte[] contents,
            uint mode) =>
            _inner.WriteFileInDirectory(directoryPath, expectedDirectoryIdentity, fileName, contents, mode);

        public uint GetFileMode(string path) => _inner.GetFileMode(path);

        public IReadOnlyList<string> EnumerateFiles(string directory) => _inner.EnumerateFiles(directory);

        public string ComputeFileHash(string path) => _inner.ComputeFileHash(path);

        public string GetDirectoryIdentity(string path) =>
            IdentityOverride is null ? _inner.GetDirectoryIdentity(path) : IdentityOverride(path);

        public string GetPathIdentity(string path) =>
            PathIdentityOverride is null ? _inner.GetPathIdentity(path) : PathIdentityOverride(path);

        public bool TryMoveDirectoryExclusive(string source, string destination) =>
            MoveExclusive is null
                ? _inner.TryMoveDirectoryExclusive(source, destination)
                : MoveExclusive(source, destination);

        public bool TryMoveDirectoryExclusive(
            string source,
            string destination,
            string expectedSourceIdentity) =>
            MoveExclusive is null
                ? _inner.TryMoveDirectoryExclusive(source, destination, expectedSourceIdentity)
                : MoveExclusive(source, destination);

        public bool TryMoveDirectoryExclusive(
            string sourceParentPath,
            string expectedSourceParentIdentity,
            string sourceName,
            string expectedSourceIdentity,
            string destinationParentPath,
            string expectedDestinationParentIdentity,
            string destinationName)
        {
            var source = Path.Combine(sourceParentPath, sourceName);
            var destination = Path.Combine(destinationParentPath, destinationName);
            return MoveExclusive is null
                ? _inner.TryMoveDirectoryExclusive(
                    sourceParentPath,
                    expectedSourceParentIdentity,
                    sourceName,
                    expectedSourceIdentity,
                    destinationParentPath,
                    expectedDestinationParentIdentity,
                    destinationName)
                : MoveExclusive(source, destination);
        }

        public IDisposable AcquireLock(string canonicalDestination)
        {
            if (AcquireLockOverride is not null)
            {
                return AcquireLockOverride(canonicalDestination);
            }

            return _inner.AcquireLock(canonicalDestination);
        }
    }

    private sealed class AppFixture : IDisposable
    {
        public const string FullGitHash = "0123456789abcdef0123456789abcdef01234567";

        public TestWorkspace Workspace { get; } = new();
        public FakeProcessPort Process { get; } = new();
        public FakeBoardProbe Probe { get; } = new();
        public TestBoardInstallFileSystem Files { get; }
        public StringWriter Output { get; } = new();
        public string BoardRoot { get; }
        public string SecurityOutput { get; set; } = DefaultSecurityOutput;
        public string CertificatePem { get; set; } = DefaultCertificatePem;
        public int SecurityExitCode { get; set; }
        public string GitHash { get; set; } = FullGitHash;
        public string Authority { get; set; } = "Authority=Apple Development: Developer (TEAM123456)";
        public string TeamLine { get; set; } = "TeamIdentifier=TEAM123456";
        public bool IncludeTeamLine { get; set; } = true;
        public bool DetailsInStdErr { get; set; } = true;
        public bool CodesignInspectFails { get; set; }
        public string? CodesignVerifyFailurePath { get; set; }
        public string? StagingAuthority { get; set; }
        public string? StagingTeam { get; set; }
        public bool CreateExecutable { get; set; } = true;
        public bool CreateNestedFiles { get; set; } = true;
        public Action<string, string>? AfterDitto { get; set; }
        public Action<string>? AfterPublish { get; set; }
        public Func<ProcessRequest, ProcessResult?>? OverrideRun { get; set; }

        public AppFixture(string? lockRoot = null, BoardInstallRename? rename = null)
        {
            Files = new TestBoardInstallFileSystem(lockRoot ?? Workspace.PathFor("locks"), rename);
            BoardRoot = Workspace.PathFor("board-root");
            Directory.CreateDirectory(BoardRoot);
            Directory.CreateDirectory(Workspace.PathFor("plugin"));
            File.WriteAllText(Workspace.PathFor("plugin/package.json"), "{\"version\":\"1.2.3\"}");
            WriteIcon(ValidIcon);
            Process.RunHandler = HandleRun;
        }

        public string IconPath => Workspace.PathFor("apps/board-prototype/BoardPrototype.Avalonia/macos/AppIcon.icns");

        public string BuiltBundlePath
        {
            get
            {
                var prefix = $"built {BoardAppBundle.AppBundleName} at ";
                var line = Output.ToString()
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .LastOrDefault(item => item.StartsWith(prefix, StringComparison.Ordinal));
                if (line is null)
                {
                    throw new InvalidOperationException("the build did not report a bundle path");
                }

                return line[prefix.Length..];
            }
        }

        public BoardAppOptions Options(
            string? root = null,
            string? identity = ExplicitIdentity,
            bool install = false,
            string? installDirectory = null) =>
            new(root ?? BoardRoot, identity, install, installDirectory);

        public BoardAppBundle Build(
            bool isMacOs = true,
            string? hostRid = "osx-arm64",
            string? defaultInstallDirectory = null) =>
            new(
                Workspace.Root,
                new BoardCommandRunner(Process),
                Output,
                isMacOs,
                Probe,
                Files,
                hostRid,
                defaultInstallDirectory ?? BoardAppBundle.DefaultInstallDirectory);

        public int Run(
            BoardAppOptions options,
            bool isMacOs = true,
            string? hostRid = "osx-arm64",
            string? defaultInstallDirectory = null) =>
            Build(isMacOs, hostRid, defaultInstallDirectory).Run(options);

        public void WriteIcon(byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(IconPath)!);
            File.WriteAllBytes(IconPath, bytes);
        }

        public void DeleteIcon() => File.Delete(IconPath);

        public void WritePluginJson(string json)
        {
            File.WriteAllText(Workspace.PathFor("plugin/package.json"), json);
        }

        public void DeletePluginJson() => File.Delete(Workspace.PathFor("plugin/package.json"));

        public static string WriteOwnedExistingBundle(string installDirectory)
        {
            var target = Path.Combine(installDirectory, BoardAppBundle.AppBundleName);
            Directory.CreateDirectory(Path.Combine(target, "Contents"));
            File.WriteAllText(
                Path.Combine(target, "Contents", "Info.plist"),
                BoardAppBundle.CreateInfoPlist(new BoardAppVersion("1.0.0", "1.0.0+abc1234")));
            File.WriteAllText(Path.Combine(target, "old-marker.txt"), "old");
            return target;
        }

        public static string WriteForeignExistingBundle(string installDirectory, string plist)
        {
            var target = Path.Combine(installDirectory, BoardAppBundle.AppBundleName);
            Directory.CreateDirectory(Path.Combine(target, "Contents"));
            File.WriteAllText(Path.Combine(target, "Contents", "Info.plist"), plist);
            File.WriteAllText(Path.Combine(target, "old-marker.txt"), "old");
            return target;
        }

        public void Dispose() => Workspace.Dispose();

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                var target = Path.Combine(destination, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
        }

        private ProcessResult HandleRun(ProcessRequest request)
        {
            if (OverrideRun?.Invoke(request) is { } overridden)
            {
                return overridden;
            }

            return request.FileName switch
            {
                "git" when IsCommand(request.Arguments, "rev-parse") => HandleGit(request.Arguments),
                "dotnet" when IsCommand(request.Arguments, "publish") => HandlePublish(request.Arguments),
                "security" when IsCommand(request.Arguments, "find-identity") => HandleSecurity(),
                "security" when IsCommand(request.Arguments, "find-certificate") => HandleCertificate(),
                "codesign" when request.Arguments.Count > 0 => HandleCodesign(request.Arguments),
                "ditto" when request.Arguments.Count == 2 => HandleDitto(request.Arguments),
                _ => Ok(),
            };
        }

        private ProcessResult HandleGit(IReadOnlyList<string> arguments)
        {
            var trimmed = GitHash.Trim();
            var hash = arguments.Contains("--short", StringComparer.Ordinal) && trimmed.Length >= 7
                ? trimmed[..7]
                : GitHash;
            return new(0, Encoding.UTF8.GetBytes(hash + "\n"), []);
        }

        private ProcessResult HandleSecurity() =>
            new(
                SecurityExitCode,
                Encoding.UTF8.GetBytes(SecurityOutput),
                Encoding.UTF8.GetBytes(SecurityExitCode == 0 ? string.Empty : "keychain locked"));

        private ProcessResult HandleCertificate()
        {
            var contents = CertificatePem.Contains("SHA-1 hash:", StringComparison.Ordinal)
                ? CertificatePem
                : "SHA-1 hash: " + ExplicitHash + "\n" + CertificatePem;
            return new(0, Encoding.UTF8.GetBytes(contents), []);
        }

        private ProcessResult HandleDitto(IReadOnlyList<string> args)
        {
            CopyDirectory(args[0], args[1]);
            AfterDitto?.Invoke(args[0], args[1]);
            return Ok();
        }

        private ProcessResult HandlePublish(IReadOnlyList<string> args)
        {
            var outputIndex = IndexOf(args, "-o");
            var destination = args[outputIndex + 1];
            Directory.CreateDirectory(destination);
            if (CreateExecutable)
            {
                var host = Path.Combine(destination, "BoardPrototype");
                File.WriteAllText(host, "exe");
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(host, (UnixFileMode)0x1ED);
                }
            }

            if (CreateNestedFiles)
            {
                File.WriteAllText(Path.Combine(destination, "createdump"), "dump");
                File.WriteAllText(Path.Combine(destination, "libz.dylib"), "dylib");
                File.WriteAllText(Path.Combine(destination, "libfoo.so"), "so");
                File.WriteAllText(Path.Combine(destination, "libbar.so.1"), "so1");
                File.WriteAllText(Path.Combine(destination, "readme.txt"), "readme");
                var nested = Path.Combine(destination, "nested");
                Directory.CreateDirectory(nested);
                File.WriteAllText(Path.Combine(nested, "liba.dylib"), "nested");
            }

            AfterPublish?.Invoke(destination);
            return Ok();
        }

        private ProcessResult HandleCodesign(IReadOnlyList<string> args)
        {
            if (args[0] == "--verify")
            {
                return HandleVerify(args[^1]);
            }

            if (args[0] == "-d")
            {
                return HandleInspect(args[^1]);
            }

            return Ok();
        }

        private ProcessResult HandleVerify(string path)
        {
            if (CodesignVerifyFailurePath is not null
                && path.Contains(CodesignVerifyFailurePath, StringComparison.Ordinal))
            {
                return new ProcessResult(1, [], Encoding.UTF8.GetBytes("invalid signature"));
            }

            return Ok();
        }

        private ProcessResult HandleInspect(string path)
        {
            if (CodesignInspectFails)
            {
                return new ProcessResult(1, [], Encoding.UTF8.GetBytes("cannot inspect"));
            }

            var isStaging = path.Contains(".staging-", StringComparison.Ordinal);
            var authority = isStaging && StagingAuthority is not null ? StagingAuthority : Authority;
            var team = isStaging && StagingTeam is not null ? StagingTeam : TeamLine;
            var details = authority + "\n"
                + (IncludeTeamLine ? team + "\n" : string.Empty);
            return DetailsInStdErr
                ? new ProcessResult(0, [], Encoding.UTF8.GetBytes(details))
                : new ProcessResult(0, Encoding.UTF8.GetBytes(details), []);
        }

        private static bool IsCommand(IReadOnlyList<string> args, string command) =>
            args.Count > 0 && args[0] == command;

        private static int IndexOf(IReadOnlyList<string> args, string value)
        {
            for (var index = 0; index < args.Count; index++)
            {
                if (args[index] == value)
                {
                    return index;
                }
            }

            throw new InvalidOperationException($"missing argument {value}");
        }

        private static ProcessResult Ok() => new(0, [], []);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CreateInfoPlistContainsNumericStandardVersionsAndFullStamp()
    {
        // Act
        var plist = BoardAppBundle.CreateInfoPlist(new BoardAppVersion("2.5.0", "2.5.0+abc1234"));

        // Assert
        XDocument document = XDocument.Parse(plist);
        XElement dictionary = document.Root!.Element("dict")!;
        Assert.Equal("dev.ocfleet.board", PlistValue(dictionary, "CFBundleIdentifier"));
        Assert.Equal("BoardPrototype", PlistValue(dictionary, "CFBundleExecutable"));
        Assert.Equal("AppIcon", PlistValue(dictionary, "CFBundleIconFile"));
        Assert.Equal("Fleet Board", PlistValue(dictionary, "CFBundleDisplayName"));
        Assert.Equal("BoardPrototype", PlistValue(dictionary, "CFBundleName"));
        Assert.Equal("APPL", PlistValue(dictionary, "CFBundlePackageType"));
        Assert.Equal("2.5.0", PlistValue(dictionary, "CFBundleShortVersionString"));
        Assert.Equal("2.5.0", PlistValue(dictionary, "CFBundleVersion"));
        Assert.Equal("2.5.0+abc1234", PlistValue(dictionary, "board-version"));
        Assert.Equal("12.0", PlistValue(dictionary, "LSMinimumSystemVersion"));
        XElement highResolution = dictionary.Elements("key")
            .Single(element => element.Value == "NSHighResolutionCapable")
            .ElementsAfterSelf()
            .First();
        Assert.Equal("true", highResolution.Name.LocalName);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("1.2.3")]
    [InlineData("0.8.23")]
    [InlineData("10.20.30")]
    public void ValidateNumericVersionAcceptsThreePartNumericVersions(string version)
    {
        // Act
        var validated = BoardAppBundle.ValidateNumericVersion(version);

        // Assert
        Assert.Equal(version, validated);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("1.2")]
    [InlineData("v1.2.3")]
    [InlineData("1.2.3+abc1234")]
    [InlineData("1.2.3-beta.1")]
    [InlineData("1.2.3 ")]
    public void ValidateNumericVersionRejectsNonNumericOrUnstampedFormats(string version)
    {
        // Act
        var exception = Record.Exception(() => BoardAppBundle.ValidateNumericVersion(version));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("invalid board app version", board.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test for the committed app icon header.
    [Fact]
    public void CommittedAppIconHasAValidIcnsHeader()
    {
        // Arrange
        var iconPath = Path.Combine(
            RepositoryRoot(),
            "apps",
            "board-prototype",
            "BoardPrototype.Avalonia",
            "macos",
            "AppIcon.icns");

        // Act
        byte[] bytes = File.ReadAllBytes(iconPath);

        // Assert
        Assert.True(BoardAppBundle.IsValidIconHeader(bytes));
        Assert.Equal("icns", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal((uint)bytes.Length, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(4, 4)));
    }

    public static TheoryData<byte[]> InvalidIcons() =>
    [
        [],
        [(byte)'i', (byte)'c', (byte)'n'],
        [(byte)'i', (byte)'c', (byte)'m', (byte)'s', 0, 0, 0, 8],
        [(byte)'i', (byte)'c', (byte)'n', (byte)'s', 0, 0, 0, 9, 0, 0, 0, 0],
        [(byte)'i', (byte)'c', (byte)'n', (byte)'s', 0, 0, 0, 12, 0, 0, 0, 0],
        [(byte)'i', (byte)'c', (byte)'n', (byte)'s', 0, 0, 0, 16, (byte)'i', (byte)'c', (byte)'1', (byte)'2', 0, 0, 0, 4],
        [(byte)'i', (byte)'c', (byte)'n', (byte)'s', 0, 0, 0, 16, (byte)'i', (byte)'c', (byte)'1', (byte)'2', 0, 0, 0, 12],
    ];

    // Test kind: state-based unit test.
    [Theory]
    [MemberData(nameof(InvalidIcons))]
    public void IsValidIconHeaderRejectsMalformedData(byte[] icon)
    {
        // Act
        var valid = BoardAppBundle.IsValidIconHeader(icon);

        // Assert
        Assert.False(valid);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void IsValidIconHeaderAcceptsValidChunks()
    {
        // Act
        var valid = BoardAppBundle.IsValidIconHeader(ValidIcon);

        // Assert
        Assert.True(valid);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RunRejectsNullOptions()
    {
        // Arrange
        using var fixture = new AppFixture();

        // Act
        var exception = Record.Exception(() => fixture.Build().Run(null!));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
        Assert.Empty(fixture.Process.Requests);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(null, "board app --root must not be blank")]
    [InlineData("   ", "board app --root must not be blank")]
    [InlineData("relative-board", "board app --root must be an absolute path")]
    public void RunRejectsBlankOrRelativeRoot(string? root, string expectedMessage)
    {
        // Arrange
        using var fixture = new AppFixture();

        // Act
        var exception = Record.Exception(() => fixture.Run(new BoardAppOptions(root)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains(expectedMessage, board.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
        Assert.Empty(fixture.Probe.Calls);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RunRejectsMissingRootDirectory()
    {
        // Arrange
        using var fixture = new AppFixture();

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options(root: fixture.Workspace.PathFor("missing"))));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("--root directory does not exist", board.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
        Assert.Empty(fixture.Probe.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunRejectsRootDirectoryWithoutAnInitializedBoardBeforePublishingOrInstalling()
    {
        // Arrange
        using var fixture = new AppFixture();
        fixture.Probe.Result = false;
        var installDirectory = fixture.Workspace.PathFor("Applications");

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("not an initialized fleet board", board.Message, StringComparison.Ordinal);
        Assert.Equal([Path.GetFullPath(fixture.BoardRoot)], fixture.Probe.Calls);
        Assert.Empty(fixture.Process.Requests);
        Assert.False(Directory.Exists(installDirectory));
    }

    // Test kind: contract test with real SQLite board fixtures.
    [Fact]
    public void PreflightLeavesAnEmptyDirectoryEmptyAndRejectsIt()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort();
        var output = new StringWriter();
        var bundle = new BoardAppBundle(
            workspace.Root,
            new BoardCommandRunner(process),
            output,
            isMacOs: true,
            new SqliteBoardProbe(new SystemFleetFileSystem()),
            new SystemBoardInstallFileSystem());
        var root = workspace.PathFor("empty-root");
        Directory.CreateDirectory(root);
        string before = DirectorySnapshot(root);

        // Act
        var exception = Record.Exception(() => bundle.Run(new BoardAppOptions(root)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("not an initialized fleet board", board.Message, StringComparison.Ordinal);
        Assert.Equal(before, DirectorySnapshot(root));
        Assert.Empty(Directory.GetFileSystemEntries(root));
        Assert.Empty(process.Requests);
    }

    // Test kind: contract test with real SQLite board fixtures.
    [Fact]
    public void PreflightLeavesAnOlderSchemaBoardContentsSchemaAndDirectoryEntriesUnchanged()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort();
        var output = new StringWriter();
        var files = new SystemFleetFileSystem();
        var bundle = new BoardAppBundle(
            workspace.Root,
            new BoardCommandRunner(process),
            output,
            isMacOs: false,
            new SqliteBoardProbe(files),
            new SystemBoardInstallFileSystem());
        var root = workspace.PathFor("old-board");
        var fleet = Path.Combine(root, ".fleet");
        Directory.CreateDirectory(fleet);
        var boardPath = Path.Combine(fleet, "board.sqlite3");
        using (var connection = new SqliteConnection($"Data Source={boardPath};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE tasks (id TEXT PRIMARY KEY, title TEXT NOT NULL)";
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO tasks (id, title) VALUES ('legacy-task', 'Legacy task')";
            command.ExecuteNonQuery();
        }

        byte[] bytesBefore = files.ReadAllBytesShared(boardPath);
        string schemaBefore = ReadSchema(boardPath);
        string entriesBefore = DirectorySnapshot(root);

        // Act
        var exception = Record.Exception(() => bundle.Run(new BoardAppOptions(root)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("supported only on macOS", board.Message, StringComparison.Ordinal);
        Assert.Equal(bytesBefore, files.ReadAllBytesShared(boardPath));
        Assert.Equal(schemaBefore, ReadSchema(boardPath));
        Assert.Equal(entriesBefore, DirectorySnapshot(root));
        Assert.Empty(process.Requests);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunRejectsNonMacOsHostsBeforePublishing()
    {
        // Arrange
        using var fixture = new AppFixture();

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options(), isMacOs: false));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("supported only on macOS", board.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunBuildsACompleteSignedBundleWithSignedNestedFilesFirst()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();

        // Act
        var exitCode = fixture.Run(fixture.Options());

        // Assert
        Assert.Equal(0, exitCode);
        var bundle = fixture.BuiltBundlePath;
        var host = Path.Combine(bundle, "Contents", "MacOS", "BoardPrototype");
        Assert.True(File.Exists(host));
        Assert.Equal((UnixFileMode)0x1ED, File.GetUnixFileMode(host));
        Assert.Equal(
            UnixFileMode.None,
            File.GetUnixFileMode(Path.Combine(bundle, "Contents", "MacOS", "readme.txt"))
                & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute));
        XDocument plist = XDocument.Load(Path.Combine(bundle, "Contents", "Info.plist"));
        XElement dictionary = plist.Root!.Element("dict")!;
        Assert.Equal("dev.ocfleet.board", PlistValue(dictionary, "CFBundleIdentifier"));
        Assert.Equal("1.2.3", PlistValue(dictionary, "CFBundleShortVersionString"));
        Assert.Equal("1.2.3", PlistValue(dictionary, "CFBundleVersion"));
        var stamp = "1.2.3+" + AppFixture.FullGitHash;
        Assert.Equal(stamp, PlistValue(dictionary, "board-version"));
        Assert.Equal(ValidIcon, File.ReadAllBytes(Path.Combine(bundle, "Contents", "Resources", "AppIcon.icns")));
        byte[] rootBytes = File.ReadAllBytes(Path.Combine(bundle, "Contents", "Resources", "board-root"));
        Assert.Equal(Encoding.UTF8.GetBytes(fixture.BoardRoot + "\n"), rootBytes);
        Assert.False(rootBytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        byte[] versionBytes = File.ReadAllBytes(Path.Combine(bundle, "Contents", "Resources", "board-version"));
        Assert.Equal(Encoding.UTF8.GetBytes(stamp + "\n"), versionBytes);
        Assert.False(versionBytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Contains($"built {BoardAppBundle.AppBundleName} at {bundle}", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Equal([fixture.BoardRoot], fixture.Probe.Calls);

        var requests = fixture.Process.Requests;
        Assert.Equal("security", requests[0].FileName);
        Assert.Equal(["find-identity", "-v", "-p", "codesigning"], requests[0].Arguments);
        Assert.Equal("security", requests[1].FileName);
        Assert.Equal(["find-certificate", "-Z", "-a", "-c", ExplicitIdentity, "-p"], requests[1].Arguments);
        Assert.Equal("git", requests[2].FileName);
        Assert.Equal(["rev-parse", "HEAD"], requests[2].Arguments);
        Assert.Equal("dotnet", requests[3].FileName);
        Assert.Equal("restore", requests[3].Arguments[0]);
        Assert.Equal("dotnet", requests[4].FileName);
        Assert.Equal("publish", requests[4].Arguments[0]);
        Assert.Contains("osx-arm64", requests[4].Arguments);
        Assert.Contains("--self-contained", requests[4].Arguments);
        Assert.Contains("true", requests[4].Arguments);

        var signRequests = requests
            .Where(request => request.FileName == "codesign"
                && request.Arguments.Count > 0
                && request.Arguments[0] == "--force")
            .Select(request => request.Arguments.ToArray())
            .ToList();
        var macos = Path.Combine(bundle, "Contents", "MacOS");
        string[] expectedNested =
        [
            Path.Combine(macos, "createdump"),
            Path.Combine(macos, "libbar.so.1"),
            Path.Combine(macos, "libfoo.so"),
            Path.Combine(macos, "libz.dylib"),
            Path.Combine(macos, "nested", "liba.dylib"),
            Path.Combine(macos, "readme.txt"),
        ];
        Assert.Equal(expectedNested.Length + 1, signRequests.Count);
        for (var index = 0; index < expectedNested.Length; index++)
        {
            Assert.Equal(["--force", "--sign", ExplicitHash, expectedNested[index]], signRequests[index]);
            Assert.DoesNotContain("--deep", signRequests[index]);
            Assert.DoesNotContain("--options", signRequests[index]);
        }

        Assert.Equal(["--force", "--sign", ExplicitHash, bundle], signRequests[^1]);
        Assert.DoesNotContain("--deep", signRequests[^1]);
        Assert.DoesNotContain("--options", signRequests[^1]);
        Assert.DoesNotContain(
            signRequests
                .Where(request => request[^1] != bundle)
                .Select(request => request[^1]),
            path => path == Path.Combine(macos, "BoardPrototype"));

        var verify = requests.Single(request => request.FileName == "codesign" && request.Arguments[0] == "--verify");
        Assert.Equal(["--verify", "--deep", "--strict", bundle], verify.Arguments);
        var inspect = requests.Single(request => request.FileName == "codesign" && request.Arguments[0] == "-d");
        Assert.Equal(["-d", "--verbose=4", bundle], inspect.Arguments);
        Assert.DoesNotContain("xcodebuild", requests.Select(request => request.FileName));
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunRefusesASymbolicLinkFileInThePublishScratch()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var existing = AppFixture.WriteOwnedExistingBundle(installDirectory);
        var outside = fixture.Workspace.PathFor("outside.txt");
        File.WriteAllText(outside, "outside");
        fixture.AfterPublish = scratch =>
            File.CreateSymbolicLink(Path.Combine(scratch, "linked.txt"), outside);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read published files", board.Message, StringComparison.Ordinal);
        Assert.Contains("symbolic link", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "codesign");
        Assert.DoesNotContain("installed ", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Equal("old", File.ReadAllText(Path.Combine(existing, "old-marker.txt")));
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunRefusesASymbolicLinkDirectoryInThePublishScratch()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var outside = fixture.Workspace.PathFor("outside-dir");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "linked.txt"), "outside");
        fixture.AfterPublish = scratch =>
            Directory.CreateSymbolicLink(Path.Combine(scratch, "linked-dir"), outside);

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read published files", board.Message, StringComparison.Ordinal);
        Assert.Contains("symbolic link", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "codesign");
        Assert.DoesNotContain("built ", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem special entries.
    [Fact]
    public void RunRefusesANonRegularEntryInThePublishScratch()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.AfterPublish = scratch =>
        {
            var fifo = Path.Combine(scratch, "pipe");
            var start = new ProcessStartInfo("/usr/bin/mkfifo")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            start.ArgumentList.Add(fifo);
            using var process = Process.Start(start)!;
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"mkfifo failed: {process.StandardError.ReadToEnd()}");
            }
        };

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read published files", board.Message, StringComparison.Ordinal);
        Assert.Contains("not a regular file", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "codesign");
    }

    // Test kind: contract test with real filesystem.
    [Fact]
    public void RunPreservesNestedPublishedFileBytesAndExecutableMode()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        byte[] nestedBytes = [0, 1, 2, 255, 10];
        fixture.AfterPublish = scratch =>
        {
            var nested = Path.Combine(scratch, "nested");
            Directory.CreateDirectory(nested);
            var tool = Path.Combine(nested, "tool.sh");
            File.WriteAllBytes(tool, nestedBytes);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(tool, (UnixFileMode)0x1ED);
            }
        };

        // Act
        var exitCode = fixture.Run(fixture.Options());

        // Assert
        Assert.Equal(0, exitCode);
        var bundle = fixture.BuiltBundlePath;
        var imported = Path.Combine(bundle, "Contents", "MacOS", "nested", "tool.sh");
        Assert.Equal(nestedBytes, File.ReadAllBytes(imported));
        Assert.Equal((UnixFileMode)0x1ED, File.GetUnixFileMode(imported));
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunUsesTheDefaultHostRidWhenNotSpecified()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();

        // Act
        var exitCode = fixture.Run(fixture.Options(), hostRid: null);

        // Assert
        Assert.Equal(0, exitCode);
        ProcessRequest publish = fixture.Process.Requests.Single(request =>
            request.FileName == "dotnet" && request.Arguments[0] == "publish");
        var ridIndex = publish.Arguments.ToList().IndexOf("-r");
        Assert.Equal(BoardMeasure.HostRid(), publish.Arguments[ridIndex + 1]);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunBuildsIntoAPrivatePerInvocationDirectoryWithoutTouchingAStaleFixedPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var stale = Path.Combine(fixture.Workspace.PathFor("artifacts/board-app/BoardPrototype.app"), "stale.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.WriteAllText(stale, "old");

        // Act
        var exitCode = fixture.Run(fixture.Options());

        // Assert
        Assert.Equal(0, exitCode);
        var bundle = fixture.BuiltBundlePath;
        Assert.NotEqual(
            Path.GetFullPath(fixture.Workspace.PathFor("artifacts/board-app/BoardPrototype.app")),
            Path.GetFullPath(bundle));
        Assert.StartsWith(
            Path.GetFullPath(fixture.Workspace.PathFor("artifacts/board-app")) + Path.DirectorySeparatorChar,
            Path.GetFullPath(bundle),
            StringComparison.Ordinal);
        Assert.StartsWith("build-", Path.GetFileName(Path.GetDirectoryName(bundle)!), StringComparison.Ordinal);
        Assert.True(File.Exists(stale));
        Assert.True(File.Exists(Path.Combine(bundle, "Contents", "MacOS", "BoardPrototype")));
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunFailsWhenPublishDoesNotProduceTheExecutable()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.CreateExecutable = false;

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("did not produce Contents/MacOS/BoardPrototype", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "codesign");
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RunReportsAMissingPluginPackageFile()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.DeletePluginJson();

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read", board.Message, StringComparison.Ordinal);
        Assert.Contains("package.json", board.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RunReportsMalformedPluginPackageJson()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.WritePluginJson("not json");

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read", board.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RunReportsUnreadablePluginPackageFile()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.DeletePluginJson();
        Directory.CreateDirectory(fixture.Workspace.PathFor("plugin/package.json"));

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read", board.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"version\":5}")]
    public void RunRequiresAStringPluginVersion(string json)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.WritePluginJson(json);

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("must declare a string version", board.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RunRejectsANonNumericPluginVersion()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.WritePluginJson("{\"version\":\"1.2.3-beta\"}");

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("invalid board app version", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunReportsAFailedCommitHashLookup()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.OverrideRun = request => request.FileName == "git"
            ? new ProcessResult(1, [], Encoding.UTF8.GetBytes("not a git repository"))
            : null;

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("read git commit hash failed: not a git repository", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "dotnet");
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunReportsAnEmptyCommitHash()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.GitHash = "   ";

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("empty commit hash", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "dotnet");
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RunRejectsBlankExplicitIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options(identity: "   ")));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("--identity must not be blank", board.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunRejectsAdHocIdentityBeforePublishing()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options(identity: "-")));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("ad-hoc", board.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunUsesTheSoleAppleDevelopmentIdentityFromSecurity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.SecurityOutput =
            "  1) 8C8FE57C59624A6AB4BB437B45B47D981A295939 \"Local Self-Signed\"\n"
            + "  2) FEDAA4C5F83BD9F7E57F80BF638F5FC74ECDAF2F \"Apple Development: Developer (TEAM123456)\"\n"
            + "     2 valid identities found\n";

        // Act
        var exitCode = fixture.Run(fixture.Options(identity: null));

        // Assert
        Assert.Equal(0, exitCode);
        ProcessRequest security = fixture.Process.Requests.Single(request =>
            request.FileName == "security" && request.Arguments[0] == "find-identity");
        Assert.Equal(["find-identity", "-v", "-p", "codesigning"], security.Arguments);
        var signs = fixture.Process.Requests
            .Where(request => request.FileName == "codesign" && request.Arguments[0] == "--force")
            .Select(request => request.Arguments.ToArray())
            .ToList();
        Assert.All(signs, args => Assert.Equal(ExplicitHash, args[2]));
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunFailsWhenNoAppleDevelopmentIdentityIsInstalled()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.SecurityOutput =
            "  1) 8C8FE57C59624A6AB4BB437B45B47D981A295939 \"Local Self-Signed\"\n";

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options(identity: null)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("no Apple Development signing identity", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "dotnet");
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunFailsWhenMultipleAppleDevelopmentIdentitiesAreInstalled()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.SecurityOutput =
            "  1) AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA \"Apple Development: One (TEAM123456)\"\n"
            + "  2) BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB \"Apple Development: Two (TEAM123456)\"\n";

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options(identity: null)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("multiple Apple Development signing identities", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "dotnet");
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunReportsAFailedSecurityLookup()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.SecurityExitCode = 1;

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options(identity: null)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("find signing identity failed: keychain locked", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "dotnet");
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunSelectsAnExplicitIdentityByHash()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.SecurityOutput =
            "  1) " + ExplicitHash.ToLowerInvariant() + " \"" + ExplicitIdentity + "\"\n";

        // Act
        var exitCode = fixture.Run(fixture.Options(identity: ExplicitHash.ToLowerInvariant()));

        // Assert
        Assert.Equal(0, exitCode);
        ProcessRequest sign = fixture.Process.Requests.First(request =>
            request.FileName == "codesign" && request.Arguments[0] == "--force");
        Assert.Equal(ExplicitHash.ToLowerInvariant(), sign.Arguments[2]);
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunSelectsAnExplicitIdentityByName()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.SecurityOutput =
            "  1) AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA \"Apple Development: Other (OTHER12345)\"\n"
            + "  2) " + ExplicitHash + " \"" + ExplicitIdentity + "\"\n";

        // Act
        var exitCode = fixture.Run(fixture.Options(identity: "  " + ExplicitIdentity + "  "));

        // Assert
        Assert.Equal(0, exitCode);
        var signs = fixture.Process.Requests
            .Where(request => request.FileName == "codesign" && request.Arguments[0] == "--force")
            .Select(request => request.Arguments.ToArray())
            .ToList();
        Assert.All(signs, args => Assert.Equal(ExplicitHash, args[2]));
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunRejectsAnExplicitIdentityThatIsNotInstalled()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(identity: "Apple Development: Missing (TEAM999999)")));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("is not installed", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "dotnet");
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunRejectsAnAmbiguousExplicitIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.SecurityOutput =
            "  1) AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA \"" + ExplicitIdentity + "\"\n"
            + "  2) BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB \"" + ExplicitIdentity + "\"\n";

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options(identity: ExplicitIdentity)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("is ambiguous", board.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RunRejectsAnIdentityWhoseCertificateHasNoTeam()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.CertificatePem = CertificatePemWithoutTeam;

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options(identity: null)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("does not report a team identifier", board.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RunReportsAMalformedSigningCertificate()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.CertificatePem =
            "-----BEGIN CERTIFICATE-----\nnot-base64\n-----END CERTIFICATE-----\n";

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot parse signing certificate", board.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RunReportsASigningCertificateThatDoesNotMatchTheResolvedHash()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.CertificatePem =
            "SHA-1 hash: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\n"
            + CreateCertificatePem("TEAM123456");

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("was not found", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunReportsAFailedSigningCertificateLookup()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.OverrideRun = request => request.FileName == "security"
            && request.Arguments.Count > 0
            && request.Arguments[0] == "find-certificate"
                ? new ProcessResult(1, [], Encoding.UTF8.GetBytes("certificate denied"))
                : null;

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("read signing certificate failed: certificate denied", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "dotnet");
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunReadsSignatureDetailsFromStandardOutputToo()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.DetailsInStdErr = false;

        // Act
        var exitCode = fixture.Run(fixture.Options());

        // Assert
        Assert.Equal(0, exitCode);
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunStopsWhenCodesignVerificationFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.CodesignVerifyFailurePath = BoardAppBundle.AppBundleName;

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("verify board app signature failed: invalid signature", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunReportsAFailedSignatureInspectionCommand()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.CodesignInspectFails = true;

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("inspect board app signature failed", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunRejectsAnAuthorityThatDoesNotMatchTheSelectedIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.Authority = "Authority=Apple Development: Other (TEAM123456)";

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("does not match selected identity", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunRejectsAMissingAuthorityLine()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.Authority = "Signature=abc";

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("<missing>", board.Message, StringComparison.Ordinal);
        Assert.Contains("does not match selected identity", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunRejectsATeamThatDoesNotMatchTheSelectedIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.TeamLine = "TeamIdentifier=OTHER12345";

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("does not match selected identity team", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunRejectsAMissingTeamLine()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.IncludeTeamLine = false;

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("board app signature team '<missing>'", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunReportsAMissingAppIcon()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.DeleteIcon();

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read app icon", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "codesign");
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunReportsAnUnreadableAppIcon()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.DeleteIcon();
        Directory.CreateDirectory(fixture.IconPath);

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read app icon", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunRejectsAnInvalidAppIcon()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.WriteIcon([1, 2, 3, 4]);

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("not a valid .icns file", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "codesign");
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunWithoutInstallDoesNotCopyIntoTheInstallDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");

        // Act
        var exitCode = fixture.Run(fixture.Options(install: false, installDirectory: installDirectory));

        // Assert
        Assert.Equal(0, exitCode);
        Assert.False(Directory.Exists(installDirectory));
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunInstallsFreshBundleThroughPrivateStagingVerifyExactCopyAndSwap()
    {
        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var canonicalInstallDirectory = new SystemBoardInstallFileSystem().Canonicalize(installDirectory);
        string? staging = null;
        UnixFileMode? stagingMode = null;
        fixture.Files.OnCreatePrivateDirectory = path =>
        {
            if (!Path.GetFileName(path).Contains(".staging-", StringComparison.Ordinal))
            {
                return;
            }

            staging = path;
            if (!OperatingSystem.IsWindows())
            {
                stagingMode = File.GetUnixFileMode(path);
            }
        };

        // Act
        var exitCode = fixture.Run(fixture.Options(install: true, installDirectory: installDirectory));

        // Assert
        Assert.Equal(0, exitCode);
        var target = Path.Combine(installDirectory, BoardAppBundle.AppBundleName);
        Assert.True(File.Exists(Path.Combine(target, "Contents", "MacOS", "BoardPrototype")));
        Assert.Equal(
            fixture.BoardRoot + "\n",
            File.ReadAllText(Path.Combine(target, "Contents", "Resources", "board-root")));
        Assert.Equal(
            [BoardAppBundle.AppBundleName],
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!).ToArray());
        Assert.Contains(
            $"installed {BoardAppBundle.AppBundleName} at {Path.Combine(canonicalInstallDirectory, BoardAppBundle.AppBundleName)}",
            fixture.Output.ToString(),
            StringComparison.Ordinal);
        Assert.NotNull(staging);
        Assert.StartsWith(".BoardPrototype.app.staging-", Path.GetFileName(staging!), StringComparison.Ordinal);
        Assert.Equal(canonicalInstallDirectory, Path.GetDirectoryName(staging!));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                stagingMode);
        }

        var requests = fixture.Process.Requests;
        var dittoIndex = requests.FindIndex(request => request.FileName == "ditto");
        Assert.True(dittoIndex >= 0);
        Assert.Equal(staging, requests[dittoIndex].Arguments[1]);
        var stagingVerifyIndex = requests.FindIndex(request =>
            request.FileName == "codesign"
            && request.Arguments[0] == "--verify"
            && request.Arguments[^1] == staging);
        Assert.True(stagingVerifyIndex > dittoIndex);
        Assert.False(Directory.Exists(staging));
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunInstallsIntoTheDefaultInstallDirectoryWhenOmitted()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var defaultDirectory = fixture.Workspace.PathFor("DefaultApplications");

        // Act
        var exitCode = fixture.Run(
            fixture.Options(install: true, installDirectory: null),
            defaultInstallDirectory: defaultDirectory);

        // Assert
        Assert.Equal(0, exitCode);
        var target = Path.Combine(defaultDirectory, BoardAppBundle.AppBundleName);
        Assert.True(File.Exists(Path.Combine(target, "Contents", "MacOS", "BoardPrototype")));
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunReplacesAnOwnedExistingBundleAndRemovesTheBackup()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);

        // Act
        var exitCode = fixture.Run(fixture.Options(install: true, installDirectory: installDirectory));

        // Assert
        Assert.Equal(0, exitCode);
        Assert.False(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.True(File.Exists(Path.Combine(target, "Contents", "MacOS", "BoardPrototype")));
        Assert.Equal(
            [BoardAppBundle.AppBundleName],
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunRefusesToReplaceAForeignBundle()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteForeignExistingBundle(
            installDirectory,
            "<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>com.example.other</string></dict></plist>");

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("refusing to replace existing bundle", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunRefusesToReplaceAFileAtTheInstallTarget()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        Directory.CreateDirectory(installDirectory);
        var target = Path.Combine(installDirectory, BoardAppBundle.AppBundleName);
        File.WriteAllText(target, "not a bundle");

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("refusing to replace non-bundle path", board.Message, StringComparison.Ordinal);
        Assert.Equal("not a bundle", File.ReadAllText(target));
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("<plist version=\"1.0\"/>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleName</key><string>Other</string></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key></dict></plist>")]
    public void RunRefusesExistingBundleWithAnIncompleteInfoPlist(string plist)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        AppFixture.WriteForeignExistingBundle(installDirectory, plist);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("malformed", board.Message, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunReportsExistingBundleWithMalformedInfoPlist()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        AppFixture.WriteForeignExistingBundle(installDirectory, "not xml");

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read existing bundle Info.plist", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunReportsExistingBundleWithoutAnInfoPlist()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = Path.Combine(installDirectory, BoardAppBundle.AppBundleName);
        Directory.CreateDirectory(Path.Combine(target, "Contents"));

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read existing bundle Info.plist", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunReportsExistingBundleWithAnUnreadableInfoPlistPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = Path.Combine(installDirectory, BoardAppBundle.AppBundleName);
        Directory.CreateDirectory(Path.Combine(target, "Contents", "Info.plist"));

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read existing bundle Info.plist", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunRefusesASymbolicLinkAtTheInstallTarget()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var outside = fixture.Workspace.PathFor("outside");
        AppFixture.WriteOwnedExistingBundle(outside);
        Directory.CreateDirectory(installDirectory);
        var target = Path.Combine(installDirectory, BoardAppBundle.AppBundleName);
        Directory.CreateSymbolicLink(target, Path.Combine(outside, BoardAppBundle.AppBundleName));

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("refusing to replace symbolic link", board.Message, StringComparison.Ordinal);
        Assert.True(new DirectoryInfo(target).LinkTarget is not null);
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunRefusesASymbolicLinkInfoPlistInsideAnExistingBundle()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        var plist = Path.Combine(target, "Contents", "Info.plist");
        var outsidePlist = fixture.Workspace.PathFor("outside.plist");
        File.Move(plist, outsidePlist);
        File.CreateSymbolicLink(plist, outsidePlist);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read existing bundle Info.plist", board.Message, StringComparison.Ordinal);
        Assert.Contains("symbolic link", board.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RunRejectsABlankInstallDirectoryWhenInstalling()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: "   ")));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("--install-dir must not be blank", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunReportsAnUncreatableInstallDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var blocked = fixture.Workspace.PathFor("blocked-install");
        File.WriteAllText(blocked, "file");

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: blocked)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot create install directory", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsAnUnresolvableInstallDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        fixture.Files.CanonicalizeOverride = _ => throw new IOException("realpath failed");

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot resolve install directory", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsAnInstallLockFailureBeforeStaging()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        fixture.Files.AcquireLockOverride = _ => throw new IOException("lock denied");

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot lock install destination", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsAStagingCreationFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        fixture.Files.OnCreatePrivateDirectory = path =>
        {
            if (Path.GetFileName(path).Contains(".staging-", StringComparison.Ordinal))
            {
                throw new IOException("staging denied");
            }
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot create install staging", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunRetainsAnUnownedStagingDirectoryWhenPrivateCreationCollides()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        string? staging = null;
        fixture.Files.BeforeCreatePrivateDirectory = path =>
        {
            if (!Path.GetFileName(path).Contains(".staging-", StringComparison.Ordinal))
            {
                return;
            }

            staging = path;
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "preexisting.txt"), "preexisting");
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot create install staging", board.Message, StringComparison.Ordinal);
        Assert.Contains("was not created by this install and was retained", board.Message, StringComparison.Ordinal);
        Assert.NotNull(staging);
        Assert.True(File.Exists(Path.Combine(staging!, "preexisting.txt")));
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunLeavesTheExistingBundleUntouchedWhenDittoFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.OverrideRun = request => request.FileName == "ditto"
            ? new ProcessResult(1, [], Encoding.UTF8.GetBytes("ditto failed"))
            : null;

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("copy board app to install staging failed: ditto failed", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.Equal(
            [BoardAppBundle.AppBundleName],
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunLeavesTheExistingBundleUntouchedWhenStagingSignatureFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.CodesignVerifyFailurePath = ".staging-";

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("verify board app signature failed", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.Equal(
            [BoardAppBundle.AppBundleName],
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunNeverPromotesAStagingCopyWhoseAuthorityDoesNotMatchTheSelectedIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.StagingAuthority = "Authority=Apple Development: Other (TEAM123456)";

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("does not match selected identity", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.Equal(
            [BoardAppBundle.AppBundleName],
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunNeverPromotesAStagingCopyWhoseTeamDoesNotMatchTheSelectedIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.StagingTeam = "TeamIdentifier=OTHER12345";

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("does not match selected identity team", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunReportsAStagedCopyWithADifferentFileList()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.AfterDitto = (_, staging) => File.WriteAllText(Path.Combine(staging, "extra.txt"), "extra");

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("file list differs", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
    }

    // Test kind: collaboration test with recording process port.
    [Fact]
    public void RunReportsAStagedCopyWithDifferentContent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.AfterDitto = (_, staging) =>
            File.WriteAllText(Path.Combine(staging, "Contents", "Resources", "board-root"), "/tampered\n");

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("board-root differs", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunRestoresTheOldBundleWhenPromotionFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.Files.MoveExclusive = (source, destination) =>
            Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal)
                ? throw new IOException("disk full")
                : MoveReal(source, destination);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot replace", board.Message, StringComparison.Ordinal);
        Assert.Contains("disk full", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.Equal(
            [BoardAppBundle.AppBundleName],
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunRestoresTheOldBundleWhenPromotionThrowsAnUnexpectedFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.Files.MoveExclusive = (source, destination) =>
            Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal)
                ? throw new InvalidOperationException("unexpected swap failure")
                : MoveReal(source, destination);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("unexpected swap failure", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.Equal(
            [BoardAppBundle.AppBundleName],
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunNeverDeletesARacingOccupantAndReportsTheRetainedBackup()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        string? backup = null;
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                backup = destination;
                return MoveReal(source, destination);
            }

            if (Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(destination);
                File.WriteAllText(Path.Combine(destination, "occupant.txt"), "racing");
                throw new IOException("disk full");
            }

            return MoveReal(source, destination);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.True(File.Exists(Path.Combine(target, "occupant.txt")));
        Assert.NotNull(backup);
        Assert.True(Directory.Exists(backup));
        Assert.Contains(backup!, board.Message, StringComparison.Ordinal);
        Assert.Contains("failed to restore the previous bundle: destination is occupied", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunNeverDeletesARacingOccupantWhenExclusivePromotionReportsCollision()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        string? backup = null;
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                backup = destination;
                return MoveReal(source, destination);
            }

            if (Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(destination);
                File.WriteAllText(Path.Combine(destination, "occupant.txt"), "racing");
                return false;
            }

            return MoveReal(source, destination);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.True(File.Exists(Path.Combine(target, "occupant.txt")));
        Assert.NotNull(backup);
        Assert.Contains("destination is occupied by another item", board.Message, StringComparison.Ordinal);
        Assert.Contains("failed to restore the previous bundle: destination is occupied", board.Message, StringComparison.Ordinal);
        Assert.Contains(backup!, board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunNeverDeletesARacingOccupantDuringAFreshInstall()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        Directory.CreateDirectory(installDirectory);
        var target = Path.Combine(installDirectory, BoardAppBundle.AppBundleName);
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(destination);
                File.WriteAllText(Path.Combine(destination, "occupant.txt"), "racing");
                return false;
            }

            return MoveReal(source, destination);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("destination is occupied by another item", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "occupant.txt")));
        Assert.Equal(
            [BoardAppBundle.AppBundleName],
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsBothPromotionAndRestoreFailuresWithTheRetainedBackup()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        string? backup = null;
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                backup = destination;
                return MoveReal(source, destination);
            }

            if (Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal))
            {
                throw new IOException("disk full");
            }

            throw new IOException("restore denied");
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot replace", board.Message, StringComparison.Ordinal);
        Assert.Contains("failed to restore the previous bundle: restore denied", board.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(target));
        Assert.NotNull(backup);
        Assert.Contains(backup!, board.Message, StringComparison.Ordinal);
        Assert.Single(
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!).ToArray(),
            entry => entry.Contains(".transaction-", StringComparison.Ordinal));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsAPromotionFailureDuringAFreshInstall()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        fixture.Files.MoveExclusive = (source, destination) =>
            Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal)
                ? throw new IOException("cross-device move")
                : MoveReal(source, destination);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot replace", board.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(installDirectory));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsABackupMoveFailureWithoutTouchingTheExistingBundle()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.Files.MoveExclusive = (source, destination) =>
            IsTransactionBackupDestination(destination)
                ? throw new IOException("backup denied")
                : MoveReal(source, destination);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot move existing bundle to backup: backup denied", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.Equal(
            [BoardAppBundle.AppBundleName],
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsABackupDestinationCollisionWithoutTouchingTheExistingBundle()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        string? occupantDirectory = null;
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                occupantDirectory = destination;
                Directory.CreateDirectory(destination);
                File.WriteAllText(Path.Combine(destination, "occupant.txt"), "racing");
                return false;
            }

            return MoveReal(source, destination);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("backup destination", board.Message, StringComparison.Ordinal);
        Assert.Contains("is occupied", board.Message, StringComparison.Ordinal);
        Assert.Contains("failed to remove transaction directory", board.Message, StringComparison.Ordinal);
        Assert.NotNull(occupantDirectory);
        Assert.True(File.Exists(Path.Combine(occupantDirectory!, "occupant.txt")));
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.Contains(
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!),
            entry => entry.Contains(".transaction-", StringComparison.Ordinal));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsABackupCleanupFailureAfterInstalling()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        string? backup = null;
        fixture.Files.OnDeleteDirectory = path =>
        {
            if (IsTransactionBackupDestination(path))
            {
                backup = path;
                throw new IOException("backup locked");
            }
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot remove backup", board.Message, StringComparison.Ordinal);
        Assert.Contains("backup locked", board.Message, StringComparison.Ordinal);
        Assert.NotNull(backup);
        Assert.Contains(backup!, board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "Contents", "MacOS", "BoardPrototype")));
        Assert.True(Directory.Exists(backup));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsAStagingCleanupFailureAlongsideTheOriginalFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.Files.MoveExclusive = (source, destination) =>
            Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal)
                ? throw new IOException("disk full")
                : MoveReal(source, destination);
        fixture.Files.OnDeleteDirectory = path =>
        {
            if (Path.GetFileName(path).Contains(".staging-", StringComparison.Ordinal))
            {
                throw new IOException("staging locked");
            }
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot replace", board.Message, StringComparison.Ordinal);
        Assert.Contains("failed to remove staging", board.Message, StringComparison.Ordinal);
        Assert.Contains("staging locked", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
    }

    // Test kind: true external-boundary integration helper.
    [Fact]
    public void CrossProcessLockHelper()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var mode = Environment.GetEnvironmentVariable("OC_FLEET_BOARD_LOCK_HELPER_MODE");
        if (mode is null)
        {
            // Arrange
            using var workspace = new TestWorkspace();
            var target = workspace.PathFor("target");
            Directory.CreateDirectory(target);
            var helperFiles = new SystemBoardInstallFileSystem(null, null, workspace.PathFor("locks"));

            // Act
            using IDisposable lease = helperFiles.AcquireLock(target);

            // Assert
            Assert.NotNull(lease);
            return;
        }

        var coordination = Environment.GetEnvironmentVariable("OC_FLEET_BOARD_LOCK_HELPER_DIR")
            ?? throw new InvalidOperationException("missing helper coordination directory");
        var targetPath = Environment.GetEnvironmentVariable("OC_FLEET_BOARD_LOCK_TARGET")
            ?? throw new InvalidOperationException("missing helper target path");
        var files = new SystemBoardInstallFileSystem();
        if (mode == "holder")
        {
            using (files.AcquireLock(targetPath))
            {
                File.WriteAllText(Path.Combine(coordination, "holder-ready"), "ready");
                WaitForMarker(Path.Combine(coordination, "release-holder"));
            }

            File.WriteAllText(Path.Combine(coordination, "holder-released"), "released");
            return;
        }

        if (mode == "contender")
        {
            // Act
            IDisposable? lease = files.TryAcquireLock(targetPath);

            // Assert
            var outcome = lease is null ? "contended" : "acquired";
            lease?.Dispose();
            File.WriteAllText(Path.Combine(coordination, "contender-result"), outcome);
            return;
        }

        throw new InvalidOperationException($"unknown helper mode {mode}");
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task CrossProcessInstallLockContendsAcrossAliasesAndDistinctTempDirectories()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var realDirectory = workspace.PathFor("Applications");
        Directory.CreateDirectory(realDirectory);
        var files = new SystemBoardInstallFileSystem(null, null, workspace.PathFor("locks"));
        var caseAlias = workspace.PathFor("APPLICATIONS");
        string aliasDirectory;
        if (Directory.Exists(caseAlias)
            && string.Equals(
                files.GetDirectoryIdentity(realDirectory),
                files.GetDirectoryIdentity(caseAlias),
                StringComparison.Ordinal))
        {
            aliasDirectory = caseAlias;
        }
        else
        {
            aliasDirectory = workspace.PathFor("ApplicationsAlias");
            Directory.CreateSymbolicLink(aliasDirectory, realDirectory);
        }

        var sharedHome = workspace.PathFor("home");
        Directory.CreateDirectory(sharedHome);
        var firstTemp = workspace.PathFor("tmp-one");
        var secondTemp = workspace.PathFor("tmp-two");
        Directory.CreateDirectory(firstTemp);
        Directory.CreateDirectory(secondTemp);
        var coordination = workspace.PathFor("coordination");
        Directory.CreateDirectory(coordination);
        var project = VmRunnerTestProjectPath();
        var configuration = CurrentTestConfiguration();
        using Process holder = StartLockHelper(
            project,
            configuration,
            "holder",
            realDirectory,
            coordination,
            sharedHome,
            firstTemp);
        try
        {
            await WaitForMarkerAsync(Path.Combine(coordination, "holder-ready"), holder);

            // Act
            using Process contender = StartLockHelper(
                project,
                configuration,
                "contender",
                aliasDirectory,
                coordination,
                sharedHome,
                secondTemp);
            await WaitForMarkerAsync(Path.Combine(coordination, "contender-result"), contender);
            _ = await WaitForExitAsync(contender);

            // Assert
            var outcome = await File.ReadAllTextAsync(Path.Combine(coordination, "contender-result"));
            Assert.Equal("contended", outcome);
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(coordination, "release-holder"), "release");
            _ = await WaitForExitAsync(holder);
        }
    }

    private static string CurrentTestConfiguration()
    {
        var baseDirectory = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var configuration = baseDirectory.Parent?.Name;
        return string.IsNullOrEmpty(configuration) ? "Release" : configuration;
    }

    private static string VmRunnerTestProjectPath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
            {
                return Path.Combine(
                    directory.FullName,
                    "tests",
                    "OcFleet.VmRunner.Tests",
                    "OcFleet.VmRunner.Tests.csproj");
            }
        }

        throw new InvalidOperationException($"Could not find the repository root above {AppContext.BaseDirectory}.");
    }

    private static Process StartLockHelper(
        string project,
        string configuration,
        string mode,
        string target,
        string coordination,
        string home,
        string tempDirectory)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(project)))!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
                 {
                     "test",
                     project,
                     "-c",
                     configuration,
                     "--no-build",
                     "--nologo",
                     "--filter",
                     "FullyQualifiedName=OcFleet.VmRunner.Tests.BoardAppBundleTests.CrossProcessLockHelper",
                 })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["OC_FLEET_BOARD_LOCK_HELPER_MODE"] = mode;
        start.Environment["OC_FLEET_BOARD_LOCK_HELPER_DIR"] = coordination;
        start.Environment["OC_FLEET_BOARD_LOCK_TARGET"] = target;
        start.Environment["HOME"] = home;
        start.Environment["TMPDIR"] = tempDirectory;
        Process? process = Process.Start(start);
        if (process is null)
        {
            throw new InvalidOperationException("failed to start the lock helper process");
        }

        process.StandardInput.Close();
        return process;
    }

    private static async Task WaitForMarkerAsync(string path, Process process)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!File.Exists(path))
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"helper process exited before marker {path}: {await process.StandardError.ReadToEndAsync()}");
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"timed out waiting for marker {path}");
            }

            await Task.Delay(25);
        }
    }

    private static void WaitForMarker(string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(path))
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"timed out waiting for marker {path}");
            }

            Thread.Sleep(10);
        }
    }

    private static async Task<int> WaitForExitAsync(Process process)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("timed out waiting for helper process exit");
        }

        return process.ExitCode;
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ParseDevelopmentIdentitiesSkipsNonIdentityAndNonAppleDevelopmentLines()
    {
        // Arrange
        var output =
            "     2 valid identities found\n"
            + "  1) 8C8FE57C59624A6AB4BB437B45B47D981A295939 \"Local Self-Signed\"\n"
            + "  2) " + ExplicitHash + " \"" + ExplicitIdentity + "\"\n"
            + "  3) " + ExplicitHash + " \"Apple Development: No Team\"\n"
            + "  4) not an identity line\n";

        // Act
        IReadOnlyList<SigningIdentity> identities = BoardAppBundle.ParseDevelopmentIdentities(output);

        // Assert
        Assert.Equal(
            [
                new SigningIdentity(ExplicitHash, ExplicitIdentity, string.Empty),
                new SigningIdentity(ExplicitHash, "Apple Development: No Team", string.Empty),
            ],
            identities);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadHeaderValueReturnsNullWhenNoLineMatches()
    {
        // Act
        var value = BoardAppBundle.ReadHeaderValue("Signature=abc\nTeamIdentifier=TEAM", "Authority");

        // Assert
        Assert.Null(value);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadHeaderValueReturnsTheFirstMatchingValue()
    {
        // Act
        var value = BoardAppBundle.ReadHeaderValue(
            "Authority=Apple Development: First (TEAM123456)\nAuthority=Apple Development: Second (TEAM123456)\n",
            "Authority");

        // Assert
        Assert.Equal("Apple Development: First (TEAM123456)", value);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(true, false, "Windows")]
    [InlineData(true, true, "Windows")]
    [InlineData(false, true, "MacOs")]
    [InlineData(false, false, "Linux")]
    public void DetectPlatformChoosesTheHostPlatform(bool windows, bool macOs, string expected)
    {
        // Act
        BoardInstallPlatform platform = SystemBoardInstallFileSystem.DetectPlatform(windows, macOs);

        // Assert
        Assert.Equal(Enum.Parse<BoardInstallPlatform>(expected), platform);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(11, true)]
    [InlineData(35, true)]
    [InlineData(unchecked((int)0x80070020), true)]
    [InlineData(unchecked((int)0x80070021), true)]
    [InlineData(13, false)]
    public void IsLockContentionRecognizesPlatformContentionErrors(int hresult, bool expected)
    {
        // Arrange
        var error = new IOException("lock", hresult);

        // Act
        var contention = SystemBoardInstallFileSystem.IsLockContention(error);

        // Assert
        Assert.Equal(expected, contention);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("Windows")]
    [InlineData("MacOs")]
    [InlineData("Linux")]
    public void ExclusiveRenameReturnsTrueOnSuccess(string platformName)
    {
        // Arrange
        BoardInstallPlatform platform = Enum.Parse<BoardInstallPlatform>(platformName);
        var rename = new BoardInstallRename(
            platform,
            (_, _, _) => 0,
            (_, _, _, _, _) => 0,
            (_, _, _) => 1);

        // Act
        var moved = rename.TryRename("/source", "/destination");

        // Assert
        Assert.True(moved);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("Windows", 80)]
    [InlineData("Windows", 183)]
    [InlineData("MacOs", 17)]
    [InlineData("Linux", 17)]
    public void ExclusiveRenameReturnsFalseWhenTheDestinationOccupantExists(
        string platformName,
        int nativeError)
    {
        // Arrange
        BoardInstallPlatform platform = Enum.Parse<BoardInstallPlatform>(platformName);
        var rename = new BoardInstallRename(
            platform,
            (_, _, _) => SetError(nativeError, -1),
            (_, _, _, _, _) => SetError(nativeError, -1),
            (_, _, _) => SetError(nativeError, 0));

        // Act
        var moved = rename.TryRename("/source", "/destination");

        // Assert
        Assert.False(moved);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("Windows")]
    [InlineData("MacOs")]
    [InlineData("Linux")]
    public void ExclusiveRenameThrowsForOtherNativeErrors(string platformName)
    {
        // Arrange
        BoardInstallPlatform platform = Enum.Parse<BoardInstallPlatform>(platformName);
        var rename = new BoardInstallRename(
            platform,
            (_, _, _) => SetError(13, -1),
            (_, _, _, _, _) => SetError(13, -1),
            (_, _, _) => SetError(13, 0));

        // Act
        var exception = Record.Exception(() => rename.TryRename("/source", "/destination"));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("exclusive directory rename failed with error 13", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("entry")]
    [InlineData("dll")]
    public void ExclusiveRenameFailsClosedWhenTheNativePrimitiveIsUnavailable(string failure)
    {
        // Arrange
        var rename = new BoardInstallRename(
            BoardInstallPlatform.Linux,
            (_, _, _) => throw new EntryPointNotFoundException(failure),
            (_, _, _, _, _) => failure == "dll"
                ? throw new DllNotFoundException(failure)
                : throw new EntryPointNotFoundException(failure),
            (_, _, _) => 0);

        // Act
        var exception = Record.Exception(() => rename.TryRename("/source", "/destination"));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("exclusive directory rename is not supported", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("MacOs", "-3|a|-4|b|4")]
    [InlineData("Linux", "-3|a|-4|b|1")]
    [InlineData("Windows", "/source|/destination|0")]
    public void ExclusiveRenameAtPassesPlatformSpecificFlagsAndArguments(string platformName, string expected)
    {
        // Arrange
        BoardInstallPlatform platform = Enum.Parse<BoardInstallPlatform>(platformName);
        string? call = null;
        var rename = new BoardInstallRename(
            platform,
            (_, _, _) => 0,
            (oldDirectory, source, newDirectory, destination, flags) =>
            {
                call = $"{oldDirectory}|{source}|{newDirectory}|{destination}|{flags}";
                return 0;
            },
            (source, destination, flags) =>
            {
                call = $"{source}|{destination}|{flags}";
                return 1;
            },
            (oldDirectory, source, newDirectory, destination, flags) =>
            {
                call = $"{oldDirectory}|{source}|{newDirectory}|{destination}|{flags}";
                return 0;
            });

        // Act
        var moved = rename.TryRenameAt(-3, "a", -4, "b", "/source", "/destination");

        // Assert
        Assert.True(moved);
        Assert.Equal(expected, call);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("Windows", 80)]
    [InlineData("Windows", 183)]
    [InlineData("MacOs", 17)]
    [InlineData("Linux", 17)]
    public void ExclusiveRenameAtReturnsFalseWhenTheDestinationOccupantExists(
        string platformName,
        int nativeError)
    {
        // Arrange
        BoardInstallPlatform platform = Enum.Parse<BoardInstallPlatform>(platformName);
        var rename = new BoardInstallRename(
            platform,
            (_, _, _) => 0,
            (_, _, _, _, _) => SetError(nativeError, -1),
            (_, _, _) => SetError(nativeError, 0),
            (_, _, _, _, _) => SetError(nativeError, -1));

        // Act
        var moved = rename.TryRenameAt(-3, "a", -4, "b", "/source", "/destination");

        // Assert
        Assert.False(moved);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("Windows")]
    [InlineData("MacOs")]
    [InlineData("Linux")]
    public void ExclusiveRenameAtThrowsForOtherNativeErrors(string platformName)
    {
        // Arrange
        BoardInstallPlatform platform = Enum.Parse<BoardInstallPlatform>(platformName);
        var rename = new BoardInstallRename(
            platform,
            (_, _, _) => 0,
            (_, _, _, _, _) => SetError(13, -1),
            (_, _, _) => SetError(13, 0),
            (_, _, _, _, _) => SetError(13, -1));

        // Act
        var exception = Record.Exception(
            () => rename.TryRenameAt(-3, "a", -4, "b", "/source", "/destination"));

        // Assert
        Assert.Contains("exclusive directory rename failed with error 13", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("MacOs", "/a|/b|4")]
    [InlineData("Linux", "-2|/a|-2|/b|1")]
    [InlineData("Windows", "/a|/b|0")]
    public void ExclusiveRenamePassesPlatformSpecificFlagsAndArguments(string platformName, string expected)
    {
        // Arrange
        BoardInstallPlatform platform = Enum.Parse<BoardInstallPlatform>(platformName);
        string? call = null;
        var rename = new BoardInstallRename(
            platform,
            (source, destination, flags) =>
            {
                call = $"{source}|{destination}|{flags}";
                return 0;
            },
            (oldDirectory, source, newDirectory, destination, flags) =>
            {
                call = $"{oldDirectory}|{source}|{newDirectory}|{destination}|{flags}";
                return 0;
            },
            (source, destination, flags) =>
            {
                call = $"{source}|{destination}|{flags}";
                return 1;
            });

        // Act
        _ = rename.TryRename("/a", "/b");

        // Assert
        Assert.Equal(expected, call);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SystemFileSystemCreatesDirectories()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.Linux, null);
        var root = workspace.PathFor("root");

        // Act
        files.CreateDirectory(root);

        // Assert
        Assert.True(Directory.Exists(root));
        Assert.True(files.DirectoryExists(root));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SystemFileSystemDeletesDirectories()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.Linux, null);
        var root = workspace.PathFor("root");
        Directory.CreateDirectory(root);

        // Act
        files.DeleteDirectory(root);

        // Assert
        Assert.False(Directory.Exists(root));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SystemFileSystemWritesAndReadsText()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.Linux, null);
        var root = workspace.PathFor("root");
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "file.txt");

        // Act
        files.WriteAllText(file, "hello");

        // Assert
        Assert.Equal("hello", files.ReadAllText(file));
        Assert.True(files.FileExists(file));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SystemFileSystemWritesAndReadsBytes()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.Linux, null);
        var root = workspace.PathFor("root");
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "bytes.bin");

        // Act
        files.WriteAllBytes(file, [1, 2, 3]);

        // Assert
        Assert.Equal([1, 2, 3], files.ReadAllBytes(file));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SystemFileSystemEnumeratesFilesRecursively()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.Linux, null);
        var root = workspace.PathFor("root");
        var nested = Path.Combine(root, "nested");
        Directory.CreateDirectory(nested);
        var first = Path.Combine(root, "file.txt");
        var second = Path.Combine(nested, "bytes.bin");
        File.WriteAllText(first, "hello");
        File.WriteAllBytes(second, [1, 2, 3]);

        // Act
        string[] found = files.EnumerateFiles(root).OrderBy(path => path, StringComparer.Ordinal).ToArray();

        // Assert
        Assert.Equal([first, second], found);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SystemFileSystemComputesTheFileSha256()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.Linux, null);
        var file = workspace.PathFor("file.txt");
        File.WriteAllText(file, "hello");

        // Act
        var hash = files.ComputeFileHash(file);

        // Assert
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))),
            hash);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SystemFileSystemDetectsSymbolicLinks()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.MacOs, null);
        var real = workspace.PathFor("real");
        Directory.CreateDirectory(real);
        var link = workspace.PathFor("link");
        Directory.CreateSymbolicLink(link, real);

        // Act
        var isLink = files.IsSymbolicLink(link);

        // Assert
        Assert.True(isLink);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SystemFileSystemReportsARegularFileAsNotSymbolicLink()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.MacOs, null);
        var file = workspace.PathFor("file.txt");
        File.WriteAllText(file, "hello");

        // Act
        var isLink = files.IsSymbolicLink(file);

        // Assert
        Assert.False(isLink);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SystemFileSystemReportsAMissingPathAsNotSymbolicLink()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.MacOs, null);

        // Act
        var isLink = files.IsSymbolicLink(workspace.PathFor("missing"));

        // Assert
        Assert.False(isLink);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SystemFileSystemCanonicalizesSymbolicLinks()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.MacOs, null);
        var real = workspace.PathFor("real");
        Directory.CreateDirectory(real);
        var link = workspace.PathFor("link");
        Directory.CreateSymbolicLink(link, real);
        var expected = CanonicalPath.Resolve(real);

        // Act
        var canonical = files.Canonicalize(link);

        // Assert
        Assert.Equal(expected, canonical);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("Linux")]
    [InlineData("Windows")]
    public void SystemFileSystemCreatesPrivateDirectoriesOnDestinationVolume(string platformName)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        BoardInstallPlatform platform = Enum.Parse<BoardInstallPlatform>(platformName);
        var files = new SystemBoardInstallFileSystem(platform, null);
        var directory = workspace.PathFor("private");

        // Act
        files.CreatePrivateDirectory(directory);

        // Assert
        Assert.True(Directory.Exists(directory));
        if (platform == BoardInstallPlatform.Windows)
        {
            return;
        }

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(directory));
    }

    // Test kind: contract test against the real filesystem exclusive rename primitive.
    [Fact]
    public void ExclusiveRenameNeverReplacesAnOccupant()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem();
        var source = workspace.PathFor("source");
        var occupant = workspace.PathFor("occupant");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "source.txt"), "source");
        Directory.CreateDirectory(occupant);
        File.WriteAllText(Path.Combine(occupant, "occupant.txt"), "occupant");

        // Act
        var replaced = files.TryMoveDirectoryExclusive(source, occupant);

        // Assert
        Assert.False(replaced);
        Assert.True(File.Exists(Path.Combine(occupant, "occupant.txt")));
        Assert.True(File.Exists(Path.Combine(source, "source.txt")));
    }

    // Test kind: contract test against the real filesystem exclusive rename primitive.
    [Fact]
    public void ExclusiveRenameMovesIntoVacancy()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem();
        var source = workspace.PathFor("source");
        var moved = workspace.PathFor("moved");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "source.txt"), "source");

        // Act
        var result = files.TryMoveDirectoryExclusive(source, moved);

        // Assert
        Assert.True(result);
        Assert.True(File.Exists(Path.Combine(moved, "source.txt")));
        Assert.False(Directory.Exists(source));
    }

    // Test kind: contract test against the real interprocess lock adapter.
    [Fact]
    public void AcquireLockSerializesOnTheSameDirectoryIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(null, null, workspace.PathFor("locks"));
        var target = workspace.PathFor("destination");
        Directory.CreateDirectory(target);

        // Act
        IDisposable? second;
        using (IDisposable first = files.AcquireLock(target))
        {
            second = files.TryAcquireLock(target);
        }

        // Assert
        Assert.Null(second);
    }

    // Test kind: contract test against the real interprocess lock adapter.
    [Fact]
    public void AcquireLockWaitsUntilTheCurrentHolderReleases()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(null, null, workspace.PathFor("locks"));
        var target = workspace.PathFor("destination");
        Directory.CreateDirectory(target);
        IDisposable first = files.AcquireLock(target);
        IDisposable? second = null;
        var waiter = new Thread(() => second = files.AcquireLock(target));
        waiter.Start();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((waiter.ThreadState & System.Threading.ThreadState.WaitSleepJoin) == 0)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("the contender did not enter the lock retry wait");
            }

            Thread.Yield();
        }

        // Act
        first.Dispose();
        waiter.Join(TimeSpan.FromSeconds(10));

        // Assert
        Assert.NotNull(second);
        second!.Dispose();
    }

    // Test kind: contract test against the real interprocess lock adapter.
    [Fact]
    public void AcquireLockContendsAcrossASymlinkAlias()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(null, null, workspace.PathFor("locks"));
        var target = workspace.PathFor("destination");
        Directory.CreateDirectory(target);
        var alias = workspace.PathFor("destination-alias");
        Directory.CreateSymbolicLink(alias, target);

        // Act
        IDisposable? second;
        using (IDisposable first = files.AcquireLock(target))
        {
            second = files.TryAcquireLock(alias);
        }

        // Assert
        Assert.Null(second);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void DefaultLockRootUsesThePerUserHomeDirectory()
    {
        // Arrange
        using var workspace = new TestWorkspace();

        // Act
        var root = SystemBoardInstallFileSystem.DefaultLockRoot(workspace.Root);

        // Assert
        Assert.Equal(
            Path.Combine(Path.GetFullPath(workspace.Root), ".oc-fleet-board-app-locks"),
            root);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void DefaultLockRootRejectsABlankHomeDirectory()
    {
        // Act
        var exception = Record.Exception(() => SystemBoardInstallFileSystem.DefaultLockRoot("  "));

        // Assert
        Assert.IsType<IOException>(exception);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("MacOs", "1234:abcdef")]
    [InlineData("Linux", "12345678:abcdef")]
    public void ParseUnixIdentityReadsThePlatformStatLayout(string platformName, string expected)
    {
        // Arrange
        BoardInstallPlatform platform = Enum.Parse<BoardInstallPlatform>(platformName);
        byte[] buffer = new byte[512];
        if (platform == BoardInstallPlatform.MacOs)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), 0x1234);
        }
        else
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(0, 8), 0x12345678);
        }

        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(8, 8), 0xabcdef);

        // Act
        var identity = SystemBoardInstallFileSystem.ParseUnixIdentity(buffer, platform);

        // Assert
        Assert.Equal(expected, identity);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadDirectoryIdentityReturnsTheSameIdentityForTheSameDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var directory = workspace.PathFor("target");
        Directory.CreateDirectory(directory);

        // Act
        var first = SystemBoardInstallFileSystem.ReadDirectoryIdentity(directory, BoardInstallPlatform.Linux);
        var second = SystemBoardInstallFileSystem.ReadDirectoryIdentity(directory, BoardInstallPlatform.Linux);

        // Assert
        Assert.Equal(first, second);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadDirectoryIdentityRejectsAMissingDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.ReadDirectoryIdentity(
                workspace.PathFor("missing"),
                BoardInstallPlatform.Linux));

        // Assert
        Assert.Contains("cannot identify directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadDirectoryIdentityRejectsWindows()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var directory = workspace.PathFor("target");
        Directory.CreateDirectory(directory);

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.ReadDirectoryIdentity(directory, BoardInstallPlatform.Windows));

        // Assert
        Assert.Contains("not supported on Windows", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test with real filesystem symlinks.
    [Fact]
    public void ReadDirectoryIdentityDoesNotFollowSymbolicLinks()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var target = workspace.PathFor("target");
        Directory.CreateDirectory(target);
        var link = workspace.PathFor("link");
        Directory.CreateSymbolicLink(link, target);

        // Act
        var linkIdentity = SystemBoardInstallFileSystem.ReadDirectoryIdentity(link, BoardInstallPlatform.MacOs);
        var targetIdentity = SystemBoardInstallFileSystem.ReadDirectoryIdentity(target, BoardInstallPlatform.MacOs);

        // Assert
        Assert.NotEqual(targetIdentity, linkIdentity);
    }

    // Test kind: collaboration test with real filesystem permissions.
    [Fact]
    public void AcquireLockRejectsAGroupOrWorldWritableLockRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var target = workspace.PathFor("target");
        Directory.CreateDirectory(target);
        var lockRoot = workspace.PathFor("locks");
        Directory.CreateDirectory(lockRoot);
        File.SetUnixFileMode(
            lockRoot,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
        var files = new SystemBoardInstallFileSystem(null, null, lockRoot);

        // Act
        var exception = Record.Exception(() => files.AcquireLock(target));

        // Assert
        Assert.Contains("not a safe directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void AcquireLockRejectsASymbolicLinkLockFile()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var target = workspace.PathFor("target");
        Directory.CreateDirectory(target);
        var lockRoot = workspace.PathFor("locks");
        Directory.CreateDirectory(lockRoot);
        File.SetUnixFileMode(
            lockRoot,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var files = new SystemBoardInstallFileSystem(null, null, lockRoot);
        var key = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(files.GetDirectoryIdentity(target))));
        var lockPath = Path.Combine(lockRoot, key + ".lock");
        var outside = workspace.PathFor("outside.lock");
        File.WriteAllText(outside, "outside");
        File.CreateSymbolicLink(lockPath, outside);

        // Act
        var exception = Record.Exception(() => files.AcquireLock(target));

        // Assert
        Assert.Contains("lock file", Assert.IsType<IOException>(exception).Message, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: collaboration test with real filesystem permissions.
    [Fact]
    public void AcquireLockRejectsAWorldWritableLockFile()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var target = workspace.PathFor("target");
        Directory.CreateDirectory(target);
        var lockRoot = workspace.PathFor("locks");
        Directory.CreateDirectory(lockRoot);
        File.SetUnixFileMode(
            lockRoot,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var files = new SystemBoardInstallFileSystem(null, null, lockRoot);
        var key = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(files.GetDirectoryIdentity(target))));
        var lockPath = Path.Combine(lockRoot, key + ".lock");
        File.WriteAllText(lockPath, "lock");
        File.SetUnixFileMode(
            lockPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);

        // Act
        var exception = Record.Exception(() => files.AcquireLock(target));

        // Assert
        Assert.Contains("lock file", Assert.IsType<IOException>(exception).Message, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: collaboration test with real filesystem directories.
    [Fact]
    public void AcquireLockRejectsADirectoryAtTheLockFilePath()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var target = workspace.PathFor("target");
        Directory.CreateDirectory(target);
        var lockRoot = workspace.PathFor("locks");
        Directory.CreateDirectory(lockRoot);
        File.SetUnixFileMode(
            lockRoot,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var files = new SystemBoardInstallFileSystem(null, null, lockRoot);
        var key = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(files.GetDirectoryIdentity(target))));
        Directory.CreateDirectory(Path.Combine(lockRoot, key + ".lock"));

        // Act
        var exception = Record.Exception(() => files.AcquireLock(target));

        // Assert
        Assert.Contains("lock file", Assert.IsType<IOException>(exception).Message, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: collaboration test.
    [Fact]
    public void AcquireLockRejectsAnUnsafeLockRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var target = workspace.PathFor("target");
        Directory.CreateDirectory(target);
        var lockFile = workspace.PathFor("locks-file");
        File.WriteAllText(lockFile, "not a directory");
        var files = new SystemBoardInstallFileSystem(null, null, lockFile);

        // Act
        var exception = Record.Exception(() => files.AcquireLock(target));

        // Assert
        Assert.Contains("not a safe directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void AcquireLockRejectsASymbolicLinkLockRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var target = workspace.PathFor("target");
        var realLocks = workspace.PathFor("real-locks");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(realLocks);
        var lockLink = workspace.PathFor("locks-link");
        Directory.CreateSymbolicLink(lockLink, realLocks);
        var files = new SystemBoardInstallFileSystem(null, null, lockLink);

        // Act
        var exception = Record.Exception(() => files.AcquireLock(target));

        // Assert
        Assert.Contains("not a safe directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SystemFileSystemDelegatesExclusiveRenameToTheOwnedRenameAdapter()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var rename = new BoardInstallRename(
            BoardInstallPlatform.Linux,
            (_, _, _) => 0,
            (_, _, _, _, _) => 0,
            (_, _, _) => 1);
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.Linux, rename);
        var source = workspace.PathFor("source");
        Directory.CreateDirectory(source);

        // Act
        var moved = files.TryMoveDirectoryExclusive(source, workspace.PathFor("moved"));

        // Assert
        Assert.True(moved);
    }

    // Test kind: contract test against the real security and codesign boundaries.
    [Fact]
    public void RealSecurityFindIdentityOutputMatchesTheDevelopmentIdentityParser()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        // Arrange
        var port = new SystemProcessPort();
        var request = new ProcessRequest(
            "security",
            ["find-identity", "-v", "-p", "codesigning"],
            Path.GetTempPath());

        // Act
        ProcessResult result = port.Run(request);

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("valid identities found", result.StdOut, StringComparison.Ordinal);
        Assert.Equal(
            ExpectedDevelopmentIdentities(result.StdOut),
            BoardAppBundle.ParseDevelopmentIdentities(result.StdOut).Select(identity => identity.Name).ToArray());
    }

    // Test kind: contract test against the real codesign boundary.
    [Fact]
    public void RealVerificationRejectsAnUnsignedBundleShape()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var commands = new BoardCommandRunner(new SystemProcessPort());
        var bundle = new BoardAppBundle(
            workspace.Root,
            commands,
            new StringWriter(),
            isMacOs: true,
            new SqliteBoardProbe(new SystemFleetFileSystem()),
            new SystemBoardInstallFileSystem());
        SigningIdentity identity = new(
            ExplicitHash,
            "Apple Development: Developer (TEAM123456)",
            "TEAM123456");
        var unsigned = CreateTemporaryApp(workspace, "Unsigned.app");

        // Act
        var failure = Record.Exception(() => bundle.VerifySignature(unsigned, identity));

        // Assert
        var board = Assert.IsType<BoardException>(failure);
        Assert.Contains("verify board app signature failed", board.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test against the real codesign boundary.
    [Fact]
    public void RealCodesignInspectReportsDetailsOnStandardError()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        // Arrange
        var port = new SystemProcessPort();
        var request = new ProcessRequest(
            "codesign",
            ["-d", "--verbose=4", "/usr/bin/true"],
            Path.GetTempPath());

        // Act
        ProcessResult result = port.Run(request);

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StdOut);
        Assert.Contains("Executable=/usr/bin/true", result.StdErr, StringComparison.Ordinal);
        var details = $"{result.StdOut}\n{result.StdErr}";
        Assert.NotEqual(
            "Apple Development",
            BoardAppBundle.ReadHeaderValue(details, "Authority"));
        Assert.Equal("not set", BoardAppBundle.ReadHeaderValue(details, "TeamIdentifier"));
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunRejectsOverlapBetweenBuildOutputAndInstallDirectoryBeforeTouchingEitherTree()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("artifacts/board-app");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        var marker = Path.Combine(target, "old-marker.txt");

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("overlap", board.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(marker));
        Assert.DoesNotContain(
            fixture.Process.Requests,
            request => request.FileName is "dotnet" or "ditto");
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunRejectsOverlapWhenTheInstallDirectoryContainsAnExistingBuildAncestor()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("artifacts");
        var existingBuildAncestor = Path.Combine(installDirectory, "board-app");
        Directory.CreateDirectory(existingBuildAncestor);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("overlap", board.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(existingBuildAncestor));
        Assert.DoesNotContain(
            fixture.Process.Requests,
            request => request.FileName is "dotnet" or "ditto");
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunRejectsOverlapThroughAnAliasedInstallDirectoryBeforeTouchingEitherTree()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var realArtifacts = fixture.Workspace.PathFor("artifacts");
        var installDirectory = fixture.Workspace.PathFor("artifacts/board-app");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        var marker = Path.Combine(target, "old-marker.txt");
        var alias = fixture.Workspace.PathFor("artifacts-alias");
        Directory.CreateSymbolicLink(alias, realArtifacts);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(
                fixture.Options(
                    install: true,
                    installDirectory: Path.Combine(alias, "board-app"))));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("overlap", board.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(marker));
        Assert.DoesNotContain(
            fixture.Process.Requests,
            request => request.FileName is "dotnet" or "ditto");
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunFailsClosedWhenTheExistingBundleIsReplacedDuringStaging()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        var aside = fixture.Workspace.PathFor("target-aside");
        fixture.AfterDitto = (_, _) =>
        {
            Directory.Move(target, aside);
            AppFixture.WriteOwnedExistingBundle(installDirectory);
            File.WriteAllText(Path.Combine(target, "replacement.txt"), "replacement");
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("changed", board.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(target, "replacement.txt")));
        Assert.DoesNotContain(
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!),
            entry => entry.Contains(".transaction-", StringComparison.Ordinal));
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunRestoresTheOldBundleWhenTheStagingDirectoryChangesAfterTheBackupMove()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        var aside = fixture.Workspace.PathFor("staging-aside");
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                var moved = MoveReal(source, destination);
                if (moved)
                {
                    var staging = Directory.GetDirectories(installDirectory, ".*.staging-*").Single();
                    Directory.Move(staging, aside);
                    Directory.CreateDirectory(staging);
                    File.WriteAllText(Path.Combine(staging, "replacement.txt"), "replacement");
                }

                return moved;
            }

            return MoveReal(source, destination);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("install staging", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.DoesNotContain(
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!),
            entry => entry.Contains(".transaction-", StringComparison.Ordinal));
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunFailsClosedWhenTheBackupIsReplacedAfterTheBackupMove()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        var aside = fixture.Workspace.PathFor("backup-aside");
        string? backup = null;
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                backup = destination;
                var moved = MoveReal(source, destination);
                if (moved)
                {
                    Directory.Move(destination, aside);
                    Directory.CreateDirectory(destination);
                    File.WriteAllText(Path.Combine(destination, "replacement.txt"), "replacement");
                }

                return moved;
            }

            return MoveReal(source, destination);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("backup", board.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("changed", board.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(backup);
        Assert.Contains($"backup retained at {backup}", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(backup!, "replacement.txt")));
        Assert.False(Directory.Exists(target));
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunRestoresThePreviousBundleWhenABackupCheckFailsOnceAfterTheBackupMove()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        var backupChecks = 0;
        fixture.Files.IdentityOverride = path =>
        {
            if (string.Equals(Path.GetFileName(path), BoardAppBundle.AppBundleName, StringComparison.Ordinal)
                && Path.GetFileName(Path.GetDirectoryName(path) ?? string.Empty)
                    .StartsWith($".{BoardAppBundle.AppBundleName}.transaction-", StringComparison.Ordinal)
                && ++backupChecks == 1)
            {
                return "wrong-backup-identity";
            }

            return new SystemBoardInstallFileSystem().GetDirectoryIdentity(path);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot verify backup after move", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("backup retained at", board.Message, StringComparison.Ordinal);
        Assert.True(backupChecks >= 2);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.DoesNotContain(
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!),
            entry => entry.Contains(".transaction-", StringComparison.Ordinal));
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("not xml")]
    [InlineData("<root><dict><key>CFBundleIdentifier</key><string>dev.ocfleet.board</string></dict></root>")]
    [InlineData("<plist version=\"1.0\"/>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><integer>1</integer></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>   </string></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>dev.ocfleet.board</string><key>CFBundleIdentifier</key><string>com.example.other</string></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleName</key><string>Other</string></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><string>not-key</string><string>value</string></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>Other</key><bogus>value</bogus></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><x:string xmlns:x=\"urn:x\">dev.ocfleet.board</x:string></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier<em/></key><string>dev.ocfleet.board</string></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>dev.ocfleet.board<em/></string></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict>junk<key>CFBundleIdentifier</key><string>dev.ocfleet.board</string></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>dev.ocfleet.board</string><key>Nested</key><dict><key>OnlyKey</key></dict></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>dev.ocfleet.board</string><key>List</key><array><bogus/></array></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>dev.ocfleet.board</string><key>Flag</key><true>junk</true></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>dev.ocfleet.board</string><key>Name</key><string>one</string><key>Name</key><string>two</string></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>dev.ocfleet.board</string><key>Count</key><integer>not-a-number</integer></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>dev.ocfleet.board</string><key>Ratio</key><real>abc</real></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>dev.ocfleet.board</string><key>When</key><date>not-a-date</date></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>dev.ocfleet.board</string><key>When</key><date>2026-13-45T25:61:61Z</date></dict></plist>")]
    [InlineData("<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>dev.ocfleet.board</string><key>Blob</key><data>***</data></dict></plist>")]
    public void RunReportsMalformedExistingInfoPlistWithoutReplacingIt(string plist)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteForeignExistingBundle(installDirectory, plist);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("malformed", board.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("<integer>9223372036854775808</integer>")]
    [InlineData("<integer>-9223372036854775809</integer>")]
    [InlineData("<integer>0x8000000000000000</integer>")]
    [InlineData("<integer>0x10000000000000000</integer>")]
    [InlineData("<integer>-0x8000000000000001</integer>")]
    public void RunLeavesDestinationUntouchedForOutOfRangePlistIntegers(string integerElement)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var plist =
            $"<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>dev.ocfleet.board</string><key>Count</key>{integerElement}</dict></plist>";
        var target = AppFixture.WriteForeignExistingBundle(installDirectory, plist);
        var before = DirectorySnapshot(installDirectory);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("malformed", board.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, DirectorySnapshot(installDirectory));
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunRefusesAnExistingBundleWhoseIdentifierHasSurroundingWhitespace()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        const string plist =
            "<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string> dev.ocfleet.board </string></dict></plist>";
        var target = AppFixture.WriteForeignExistingBundle(installDirectory, plist);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("bundle identifier is not", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunRefusesASymbolicLinkInstallDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var realDirectory = fixture.Workspace.PathFor("Applications");
        Directory.CreateDirectory(realDirectory);
        var link = fixture.Workspace.PathFor("ApplicationsLink");
        Directory.CreateSymbolicLink(link, realDirectory);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: link)));

        // Assert
        Assert.Contains("symbolic link", Assert.IsType<BoardException>(exception).Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName is "dotnet" or "ditto");
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunRefusesACanonicalInstallPathThatIsASymbolicLink()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = fixture.Workspace.PathFor("canonical-target");
        Directory.CreateDirectory(target);
        var link = fixture.Workspace.PathFor("canonical-link");
        Directory.CreateSymbolicLink(link, target);
        fixture.Files.CanonicalizeOverride = path =>
            Path.GetFullPath(path) == Path.GetFullPath(installDirectory)
                ? link
                : new SystemBoardInstallFileSystem().Canonicalize(path);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        Assert.Contains("refusing to use symbolic link install directory", Assert.IsType<BoardException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsAnUnresolvableBuildDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        fixture.Files.CanonicalizeOverride = path =>
            Path.GetFileName(path).StartsWith("build-", StringComparison.Ordinal)
                ? throw new IOException("build path denied")
                : new SystemBoardInstallFileSystem().Canonicalize(path);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        Assert.Contains("cannot resolve build directory", Assert.IsType<BoardException>(exception).Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName is "dotnet" or "ditto");
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("1:2|", "1:2|", true)]
    [InlineData("1:2|artifacts/board-app/build-x", "1:2|artifacts/board-app", true)]
    [InlineData("1:2|artifacts/board-app", "1:2|artifacts/board-app/build-x", true)]
    [InlineData("1:2|artifacts", "1:2|applications", false)]
    [InlineData("1:2|", "3:4|", false)]
    [InlineData("1:2|board", "1:2|board-app", false)]
    [InlineData("1:2|Board", "1:2|board/child", true)]
    [InlineData("r/a/board-app|build-x", "r/a|board-app", true)]
    [InlineData("r/a|", "r/a/b|c", true)]
    [InlineData("r/a|b", "r/a/b|c", true)]
    [InlineData("r/a|b", "r/c|b", false)]
    public void PathIdentitiesOverlapComparesAncestorIdentityAndMissingTail(
        string first,
        string second,
        bool expected)
    {
        // Arrange
        var left = first;
        var right = second;

        // Act
        var overlap = BoardAppBundle.PathIdentitiesOverlap(left, right);

        // Assert
        Assert.Equal(expected, overlap);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SelectCertificatePemRejectsDuplicateBlocksForTheSameHash()
    {
        // Arrange
        var block = "SHA-1 hash: " + ExplicitHash + "\n" + CreateCertificatePem("TEAM123456");

        // Act
        var exception = Record.Exception(
            () => BoardAppBundle.SelectCertificatePem(block + "\n" + block, ExplicitHash, ExplicitIdentity));

        // Assert
        Assert.Contains("ambiguous", Assert.IsType<BoardException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunFailsClosedWhenTheExistingBundleIdentityChangesDuringValidation()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var canonicalInstallDirectory = new SystemBoardInstallFileSystem().Canonicalize(installDirectory);
        AppFixture.WriteOwnedExistingBundle(installDirectory);
        var calls = 0;
        fixture.Files.IdentityOverride = path =>
        {
            if (!path.StartsWith(canonicalInstallDirectory, StringComparison.Ordinal)
                || !string.Equals(Path.GetFileName(path), BoardAppBundle.AppBundleName, StringComparison.Ordinal))
            {
                return new SystemBoardInstallFileSystem().GetDirectoryIdentity(path);
            }

            calls++;
            return calls == 1 ? "identity-one" : "identity-two";
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        Assert.Contains(
            "changed while validating",
            Assert.IsType<BoardException>(exception).Message,
            StringComparison.Ordinal);
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunFailsClosedWhenTheExistingBundleIdentityChangesAfterReadingOwnership()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var canonicalInstallDirectory = new SystemBoardInstallFileSystem().Canonicalize(installDirectory);
        AppFixture.WriteOwnedExistingBundle(installDirectory);
        var real = new SystemBoardInstallFileSystem();
        var calls = 0;
        fixture.Files.IdentityOverride = path =>
        {
            if (!path.StartsWith(canonicalInstallDirectory, StringComparison.Ordinal)
                || !string.Equals(Path.GetFileName(path), BoardAppBundle.AppBundleName, StringComparison.Ordinal))
            {
                return real.GetDirectoryIdentity(path);
            }

            calls++;
            return calls == 1 ? real.GetDirectoryIdentity(path) : "changed-identity";
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        Assert.Contains(
            "changed while validating",
            Assert.IsType<BoardException>(exception).Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsAnExistingBundleIdentityLookupFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var canonicalInstallDirectory = new SystemBoardInstallFileSystem().Canonicalize(installDirectory);
        AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.Files.IdentityOverride = path =>
            path.StartsWith(canonicalInstallDirectory, StringComparison.Ordinal)
            && string.Equals(Path.GetFileName(path), BoardAppBundle.AppBundleName, StringComparison.Ordinal)
                ? throw new IOException("identity denied")
                : new SystemBoardInstallFileSystem().GetDirectoryIdentity(path);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        Assert.Contains("cannot identify existing bundle", Assert.IsType<BoardException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunFailsClosedWhenTheBackupIsReplacedBeforeCleanup()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        AppFixture.WriteOwnedExistingBundle(installDirectory);
        var aside = fixture.Workspace.PathFor("backup-aside");
        string? backup = null;
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                backup = destination;
                return MoveReal(source, destination);
            }

            var moved = MoveReal(source, destination);
            if (moved && Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal) && backup is not null)
            {
                Directory.Move(backup, aside);
                Directory.CreateDirectory(backup);
                File.WriteAllText(Path.Combine(backup, "replacement.txt"), "replacement");
            }

            return moved;
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var message = Assert.IsType<BoardException>(exception).Message;
        Assert.Contains("installed", message, StringComparison.Ordinal);
        Assert.Contains("changed", message, StringComparison.Ordinal);
        Assert.Contains("backup retained", message, StringComparison.Ordinal);
        Assert.NotNull(backup);
        Assert.True(File.Exists(Path.Combine(backup!, "replacement.txt")));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunFailsClosedWhenTheBackupIsReplacedBeforeRestore()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        AppFixture.WriteOwnedExistingBundle(installDirectory);
        var aside = fixture.Workspace.PathFor("backup-aside");
        string? backup = null;
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                backup = destination;
                return MoveReal(source, destination);
            }

            if (Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal))
            {
                if (backup is not null)
                {
                    Directory.Move(backup, aside);
                    Directory.CreateDirectory(backup);
                    File.WriteAllText(Path.Combine(backup, "replacement.txt"), "replacement");
                }

                throw new IOException("disk full");
            }

            return MoveReal(source, destination);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var message = Assert.IsType<BoardException>(exception).Message;
        Assert.Contains("disk full", message, StringComparison.Ordinal);
        Assert.Contains("backup", message, StringComparison.Ordinal);
        Assert.Contains("changed", message, StringComparison.Ordinal);
        Assert.Contains("backup retained", message, StringComparison.Ordinal);
        Assert.NotNull(backup);
        Assert.True(File.Exists(Path.Combine(backup!, "replacement.txt")));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsAFailedRestoreWhenExclusiveMoveReportsCollision()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                return MoveReal(source, destination);
            }

            if (Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal))
            {
                throw new IOException("disk full");
            }

            if (IsTransactionBackupSource(source))
            {
                return false;
            }

            return MoveReal(source, destination);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var message = Assert.IsType<BoardException>(exception).Message;
        Assert.Contains("disk full", message, StringComparison.Ordinal);
        Assert.Contains("destination is occupied", message, StringComparison.Ordinal);
        Assert.Contains("backup retained", message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunSignsWithTheResolvedIdentityHashAndLooksUpTheCertificateByHash()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();

        // Act
        var exitCode = fixture.Run(fixture.Options());

        // Assert
        Assert.Equal(0, exitCode);
        var signs = fixture.Process.Requests
            .Where(request => request.FileName == "codesign" && request.Arguments[0] == "--force")
            .Select(request => request.Arguments.ToArray())
            .ToList();
        Assert.NotEmpty(signs);
        Assert.All(signs, args => Assert.Equal(ExplicitHash, args[2]));
        ProcessRequest certificate = fixture.Process.Requests.Single(request =>
            request.FileName == "security" && request.Arguments[0] == "find-certificate");
        Assert.Equal(
            ["find-certificate", "-Z", "-a", "-c", ExplicitIdentity, "-p"],
            certificate.Arguments);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunSelectsTheCertificateMatchingTheResolvedHashWhenNamesCollide()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        const string otherHash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        fixture.SecurityOutput =
            "  1) " + otherHash + " \"" + ExplicitIdentity + "\"\n"
            + "  2) " + ExplicitHash + " \"" + ExplicitIdentity + "\"\n";
        fixture.CertificatePem =
            "SHA-1 hash: " + otherHash + "\n"
            + CreateCertificatePem("OTHER12345") + "\n"
            + "SHA-1 hash: " + ExplicitHash + "\n"
            + CreateCertificatePem("TEAM123456") + "\n";
        fixture.Authority = "Authority=" + ExplicitIdentity;
        fixture.TeamLine = "TeamIdentifier=TEAM123456";

        // Act
        var exitCode = fixture.Run(fixture.Options(identity: ExplicitHash));

        // Assert
        Assert.Equal(0, exitCode);
    }

    // Test kind: contract test with real SQLite board fixtures.
    [Fact]
    public void PreflightRejectsACorruptBoardFileWithoutCreatingOrChangingSidecars()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort();
        var bundle = new BoardAppBundle(
            workspace.Root,
            new BoardCommandRunner(process),
            new StringWriter(),
            isMacOs: false,
            new SqliteBoardProbe(new SystemFleetFileSystem()),
            new SystemBoardInstallFileSystem());
        var root = workspace.PathFor("corrupt-board");
        var fleet = Path.Combine(root, ".fleet");
        Directory.CreateDirectory(fleet);
        var boardPath = Path.Combine(fleet, "board.sqlite3");
        byte[] corrupt = Encoding.UTF8.GetBytes("this is not a sqlite database");
        File.WriteAllBytes(boardPath, corrupt);
        string before = DirectorySnapshot(root);

        // Act
        var exception = Record.Exception(() => bundle.Run(new BoardAppOptions(root)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("not an initialized fleet board", board.Message, StringComparison.Ordinal);
        Assert.Equal(before, DirectorySnapshot(root));
        Assert.Equal(corrupt, File.ReadAllBytes(boardPath));
        Assert.False(File.Exists(boardPath + "-wal"));
        Assert.False(File.Exists(boardPath + "-shm"));
        Assert.False(File.Exists(boardPath + "-journal"));
        Assert.Empty(process.Requests);
    }

    // Test kind: contract test with real SQLite board fixtures.
    [Fact]
    public void PreflightRejectsAValidSqliteDatabaseWithoutTheTasksTable()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort();
        var bundle = new BoardAppBundle(
            workspace.Root,
            new BoardCommandRunner(process),
            new StringWriter(),
            isMacOs: false,
            new SqliteBoardProbe(new SystemFleetFileSystem()),
            new SystemBoardInstallFileSystem());
        var root = workspace.PathFor("non-board");
        var fleet = Path.Combine(root, ".fleet");
        Directory.CreateDirectory(fleet);
        var boardPath = Path.Combine(fleet, "board.sqlite3");
        using (var connection = new SqliteConnection($"Data Source={boardPath};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE unrelated (id TEXT PRIMARY KEY)";
            command.ExecuteNonQuery();
        }

        byte[] bytesBefore = File.ReadAllBytes(boardPath);
        string before = DirectorySnapshot(root);

        // Act
        var exception = Record.Exception(() => bundle.Run(new BoardAppOptions(root)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("not an initialized fleet board", board.Message, StringComparison.Ordinal);
        Assert.Equal(before, DirectorySnapshot(root));
        Assert.Equal(bytesBefore, File.ReadAllBytes(boardPath));
        Assert.Empty(process.Requests);
    }

    // Test kind: contract test with real SQLite board fixtures.
    [Fact]
    public void PreflightLeavesAnOlderWalBackedBoardSchemaDatabaseAndSidecarsUnchanged()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort();
        var files = new SystemFleetFileSystem();
        var bundle = new BoardAppBundle(
            workspace.Root,
            new BoardCommandRunner(process),
            new StringWriter(),
            isMacOs: false,
            new SqliteBoardProbe(files),
            new SystemBoardInstallFileSystem());
        var root = workspace.PathFor("wal-board");
        var fleet = Path.Combine(root, ".fleet");
        Directory.CreateDirectory(fleet);
        var boardPath = Path.Combine(fleet, "board.sqlite3");
        var walPath = boardPath + "-wal";
        var shmPath = boardPath + "-shm";
        using var writer = new SqliteConnection($"Data Source={boardPath};Pooling=False");
        writer.Open();
        using (SqliteCommand pragma = writer.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;";
            pragma.ExecuteNonQuery();
        }

        using (SqliteCommand command = writer.CreateCommand())
        {
            command.CommandText = "CREATE TABLE tasks (id TEXT PRIMARY KEY, title TEXT NOT NULL)";
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO tasks (id, title) VALUES ('legacy-task', 'Legacy task')";
            command.ExecuteNonQuery();
        }

        string schemaBefore = ReadSchema(writer);
        bool walPresentBefore = File.Exists(walPath);
        long walLengthBefore = walPresentBefore ? new FileInfo(walPath).Length : 0;
        byte[] databaseBefore = files.ReadAllBytesShared(boardPath);
        byte[] walBefore = files.ReadAllBytesShared(walPath);
        byte[]? shmBefore = File.Exists(shmPath) ? files.ReadAllBytesShared(shmPath) : null;
        string entriesBefore = DirectorySnapshot(root);

        // Act
        var exception = Record.Exception(() => bundle.Run(new BoardAppOptions(root)));

        // Assert
        Assert.True(walPresentBefore);
        Assert.True(walLengthBefore > 0);
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("supported only on macOS", board.Message, StringComparison.Ordinal);
        Assert.Equal(databaseBefore, files.ReadAllBytesShared(boardPath));
        Assert.Equal(walBefore, files.ReadAllBytesShared(walPath));
        if (shmBefore is not null)
        {
            Assert.Equal(shmBefore, files.ReadAllBytesShared(shmPath));
        }

        Assert.Equal(entriesBefore, DirectorySnapshot(root));
        Assert.Equal(schemaBefore, ReadSchema(writer));
        Assert.Empty(process.Requests);
    }

    // Test kind: contract test with real SQLite board fixtures.
    [Fact]
    public void PreflightLeavesAClosedWalBackedBoardWithoutSidecarsUnchanged()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort();
        var bundle = new BoardAppBundle(
            workspace.Root,
            new BoardCommandRunner(process),
            new StringWriter(),
            isMacOs: false,
            new SqliteBoardProbe(new SystemFleetFileSystem()),
            new SystemBoardInstallFileSystem());
        var root = workspace.PathFor("closed-wal-board");
        var fleet = Path.Combine(root, ".fleet");
        Directory.CreateDirectory(fleet);
        var boardPath = Path.Combine(fleet, "board.sqlite3");
        var walPath = boardPath + "-wal";
        var shmPath = boardPath + "-shm";
        string schemaBefore;
        using (var connection = new SqliteConnection($"Data Source={boardPath};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE tasks (id TEXT PRIMARY KEY, title TEXT NOT NULL); INSERT INTO tasks (id, title) VALUES ('legacy-task', 'Legacy task');";
            command.ExecuteNonQuery();
            schemaBefore = ReadSchema(connection);
        }

        byte[] databaseBefore = File.ReadAllBytes(boardPath);
        string entriesBefore = DirectorySnapshot(root);
        bool walPresentBefore = File.Exists(walPath);
        bool shmPresentBefore = File.Exists(shmPath);

        // Act
        var exception = Record.Exception(() => bundle.Run(new BoardAppOptions(root)));

        // Assert
        Assert.False(walPresentBefore);
        Assert.False(shmPresentBefore);
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("supported only on macOS", board.Message, StringComparison.Ordinal);
        Assert.NotEmpty(schemaBefore);
        Assert.Equal(databaseBefore, File.ReadAllBytes(boardPath));
        Assert.False(File.Exists(walPath));
        Assert.False(File.Exists(shmPath));
        Assert.False(File.Exists(boardPath + "-journal"));
        Assert.Equal(entriesBefore, DirectorySnapshot(root));
        Assert.Empty(process.Requests);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunRejectsOverlapThroughAnUnresolvedFilesystemAliasBeforeTouchingEitherTree()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var realArtifacts = fixture.Workspace.PathFor("artifacts");
        var installDirectory = Path.Combine(realArtifacts, "board-app");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        var marker = Path.Combine(target, "old-marker.txt");
        var alias = fixture.Workspace.PathFor("artifacts-alias");
        Directory.CreateSymbolicLink(alias, realArtifacts);
        fixture.Files.CanonicalizeOverride = Path.GetFullPath;

        // Act
        var exception = Record.Exception(
            () => fixture.Run(
                fixture.Options(
                    install: true,
                    installDirectory: Path.Combine(alias, "board-app"))));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("overlap", board.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(marker));
        Assert.DoesNotContain(
            fixture.Process.Requests,
            request => request.FileName is "dotnet" or "ditto");
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunFailsClosedWhenTheInstallDirectoryIsReplacedAfterValidationBeforeMutation()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        AppFixture.WriteOwnedExistingBundle(installDirectory);
        var decoy = fixture.Workspace.PathFor("decoy-applications");
        Directory.CreateDirectory(decoy);
        fixture.Files.AcquireLockOverride = _ =>
        {
            Directory.Move(installDirectory, fixture.Workspace.PathFor("displaced-applications"));
            Directory.CreateSymbolicLink(installDirectory, decoy);
            return new MemoryStream();
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("install directory", board.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(
            board.Message.Contains("changed", StringComparison.OrdinalIgnoreCase)
            || board.Message.Contains("symbolic link", StringComparison.OrdinalIgnoreCase),
            board.Message);
        Assert.Empty(Directory.GetFileSystemEntries(decoy));
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunFailsClosedWhenTheBuildParentIsReplacedAfterValidationBeforeWriting()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var decoy = fixture.Workspace.PathFor("decoy-artifacts");
        Directory.CreateDirectory(decoy);
        string? buildPath = null;
        fixture.Files.OnCreatePrivateDirectory = path =>
        {
            if (!Path.GetFileName(path).StartsWith("build-", StringComparison.Ordinal))
            {
                return;
            }

            buildPath = path;
            var parent = Path.GetDirectoryName(path)!;
            var movedBuild = Path.GetFileName(path);
            Directory.CreateDirectory(Path.Combine(decoy, movedBuild));
            Directory.Delete(parent, recursive: true);
            Directory.CreateSymbolicLink(parent, decoy);
        };

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("build", board.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("changed", board.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(buildPath);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(decoy, Path.GetFileName(buildPath!))));
        Assert.DoesNotContain(
            fixture.Process.Requests,
            request => request.FileName == "dotnet" && request.Arguments.Contains("publish"));
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunLeavesDestinationUntouchedForNestedMarkupInfoPlist()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        const string plist =
            "<plist version=\"1.0\"><dict><key>CFBundleIdentifier<em/></key><string>dev.ocfleet.board</string></dict></plist>";
        var target = AppFixture.WriteForeignExistingBundle(installDirectory, plist);
        string before = DirectorySnapshot(installDirectory);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("malformed", board.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.Equal(before, DirectorySnapshot(installDirectory));
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunFailsClosedWhenTheTransactionDirectoryIsReplacedBeforeCleanup()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        var aside = fixture.Workspace.PathFor("transaction-aside");
        string? transaction = null;
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                transaction = Path.GetDirectoryName(destination);
                return MoveReal(source, destination);
            }

            var moved = MoveReal(source, destination);
            if (moved
                && Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal)
                && transaction is not null)
            {
                Directory.Move(transaction, aside);
                Directory.CreateDirectory(transaction);
                File.WriteAllText(Path.Combine(transaction, "replacement.txt"), "replacement");
            }

            return moved;
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var message = Assert.IsType<BoardException>(exception).Message;
        Assert.Contains("installed", message, StringComparison.Ordinal);
        Assert.Contains("changed", message, StringComparison.Ordinal);
        Assert.Contains("backup retained", message, StringComparison.Ordinal);
        Assert.NotNull(transaction);
        Assert.True(File.Exists(Path.Combine(transaction!, "replacement.txt")));
        Assert.True(File.Exists(Path.Combine(target, "Contents", "MacOS", "BoardPrototype")));
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunFailsClosedWhenTheBackupInsideTransactionIsReplacedWithASymbolicLinkBeforeCleanup()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        string? backup = null;
        string? outside = null;
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                backup = destination;
                return MoveReal(source, destination);
            }

            var moved = MoveReal(source, destination);
            if (moved
                && Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal)
                && backup is not null)
            {
                Directory.Delete(backup, recursive: true);
                outside = fixture.Workspace.PathFor("outside-backup");
                Directory.CreateDirectory(outside);
                File.WriteAllText(Path.Combine(outside, "outside-marker.txt"), "outside");
                Directory.CreateSymbolicLink(backup, outside);
            }

            return moved;
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var message = Assert.IsType<BoardException>(exception).Message;
        Assert.Contains("installed", message, StringComparison.Ordinal);
        Assert.Contains("changed", message, StringComparison.Ordinal);
        Assert.Contains("backup retained", message, StringComparison.Ordinal);
        Assert.NotNull(backup);
        Assert.NotNull(outside);
        Assert.True(File.Exists(Path.Combine(outside!, "outside-marker.txt")));
        Assert.True(new DirectoryInfo(backup!).LinkTarget is not null);
        Assert.True(File.Exists(Path.Combine(target, "Contents", "MacOS", "BoardPrototype")));
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunFailsClosedWhenTheTransactionDirectoryIsReplacedBeforeRestore()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        string? transaction = null;
        string? outside = null;
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                transaction = Path.GetDirectoryName(destination);
                return MoveReal(source, destination);
            }

            if (Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal))
            {
                if (transaction is not null)
                {
                    Directory.Delete(transaction, recursive: true);
                    outside = fixture.Workspace.PathFor("outside-transaction");
                    Directory.CreateDirectory(outside);
                    File.WriteAllText(Path.Combine(outside, "outside-marker.txt"), "outside");
                    Directory.CreateSymbolicLink(transaction, outside);
                }

                throw new IOException("disk full");
            }

            return MoveReal(source, destination);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var message = Assert.IsType<BoardException>(exception).Message;
        Assert.Contains("disk full", message, StringComparison.Ordinal);
        Assert.Contains("transaction", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("changed", message, StringComparison.Ordinal);
        Assert.Contains("backup retained", message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(target));
        Assert.NotNull(outside);
        Assert.True(File.Exists(Path.Combine(outside!, "outside-marker.txt")));
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunFailsClosedWhenTheBackupInsideTransactionIsReplacedWithASymbolicLinkBeforeRestore()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        string? backup = null;
        string? outside = null;
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                backup = destination;
                return MoveReal(source, destination);
            }

            if (Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal))
            {
                if (backup is not null)
                {
                    Directory.Delete(backup, recursive: true);
                    outside = fixture.Workspace.PathFor("outside-restore-backup");
                    Directory.CreateDirectory(outside);
                    File.WriteAllText(Path.Combine(outside, "outside-marker.txt"), "outside");
                    Directory.CreateSymbolicLink(backup, outside);
                }

                throw new IOException("disk full");
            }

            return MoveReal(source, destination);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var message = Assert.IsType<BoardException>(exception).Message;
        Assert.Contains("disk full", message, StringComparison.Ordinal);
        Assert.Contains("backup", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("changed", message, StringComparison.Ordinal);
        Assert.Contains("backup retained", message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(target));
        Assert.NotNull(outside);
        Assert.True(File.Exists(Path.Combine(outside!, "outside-marker.txt")));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsTransactionCleanupFailureAfterInstalling()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.Files.OnDeleteDirectory = path =>
        {
            if (Path.GetFileName(path).Contains(".transaction-", StringComparison.Ordinal))
            {
                throw new IOException("transaction locked");
            }
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var message = Assert.IsType<BoardException>(exception).Message;
        Assert.Contains("installed", message, StringComparison.Ordinal);
        Assert.Contains("cannot remove transaction directory", message, StringComparison.Ordinal);
        Assert.Contains("transaction locked", message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "Contents", "MacOS", "BoardPrototype")));
    }

    // Test kind: contract test with real macOS filesystem metadata.
    [Fact]
    public void MacOsHostDirectoryMetadataUsesTheNativeInodeLayout()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        Directory.CreateDirectory(parent);
        var child = Path.Combine(parent, "child");
        var files = new SystemBoardInstallFileSystem();
        var parentIdentity = files.GetDirectoryIdentity(parent);

        // Act
        var created = files.CreateDirectory(child, parentIdentity);

        // Assert
        Assert.True(Directory.Exists(child));
        Assert.Equal(files.GetDirectoryIdentity(child), created);
    }

    // Test kind: contract test with real macOS filesystem directory entries.
    [Fact]
    public void MacOsHostRecursiveCleanupUsesTheNativeDirectoryEntries()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var victim = workspace.PathFor("victim");
        var nested = Path.Combine(victim, "Contents", "MacOS");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "BoardPrototype"), "payload");
        var files = new SystemBoardInstallFileSystem();
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        files.DeleteDirectory(victim, victimIdentity);

        // Assert
        Assert.False(Directory.Exists(victim));
        Assert.Empty(Directory.GetFileSystemEntries(workspace.Root));
    }

    // Test kind: contract test with real macOS filesystem directory entries.
    [Fact]
    public void MacOsHostDescriptorCleanupReadsTheNativeDirectoryEntries()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var victim = workspace.PathFor("victim");
        var nested = Path.Combine(victim, "Contents", "MacOS");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "BoardPrototype"), "payload");
        var files = new SystemBoardInstallFileSystem();
        LockOpenFlags flags = SystemBoardInstallFileSystem.GetLockOpenFlags(BoardInstallPlatform.MacOs);
        int descriptor = BoardInstallNativeCalls.Open(
            victim,
            flags.Directory | flags.NoFollow | flags.CloseOnExec,
            0);
        if (descriptor < 0)
        {
            throw new IOException("fixture failed to open the victim directory");
        }

        // Act
        files.DeleteDirectoryDescriptor(descriptor, victim, flags);

        // Assert
        Assert.Empty(Directory.GetFileSystemEntries(victim));
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(true, Architecture.X64, true)]
    [InlineData(true, Architecture.Arm64, false)]
    [InlineData(false, Architecture.X64, false)]
    [InlineData(false, Architecture.Arm64, false)]
    public void UnixNativeCallsSelectInode64EntryPointsOnlyForIntelMacOs(
        bool isMacOs,
        Architecture architecture,
        bool expected)
    {
        // Act
        BoardInstallUnixNative calls = BoardInstallUnixNative.For(isMacOs, architecture);

        // Assert
        Assert.Equal(expected, calls.UsesInode64);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ParseUnixMetadataReadsMacOsDirectoryLayout()
    {
        // Arrange
        byte[] buffer = MetadataBuffer(
            BoardInstallPlatform.MacOs,
            Architecture.Arm64,
            device: 0x0d,
            inode: 0x1f,
            mode: 0x41ED,
            owner: 501);

        // Act
        UnixFileMetadata metadata = SystemBoardInstallFileSystem.ParseUnixMetadata(
            buffer,
            BoardInstallPlatform.MacOs,
            Architecture.Arm64);

        // Assert
        Assert.Equal("d:1f", metadata.Identity);
        Assert.Equal(0x41EDu, metadata.Mode);
        Assert.Equal(501u, metadata.Owner);
        Assert.True(metadata.IsDirectory);
        Assert.False(metadata.IsRegularFile);
        Assert.False(metadata.IsSymbolicLink);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ParseUnixMetadataReadsLinuxArm64RegularLayout()
    {
        // Arrange
        byte[] buffer = MetadataBuffer(
            BoardInstallPlatform.Linux,
            Architecture.Arm64,
            device: 0x0a,
            inode: 0x1f,
            mode: 0x81A4,
            owner: 1000);

        // Act
        UnixFileMetadata metadata = SystemBoardInstallFileSystem.ParseUnixMetadata(
            buffer,
            BoardInstallPlatform.Linux,
            Architecture.Arm64);

        // Assert
        Assert.Equal("a:1f", metadata.Identity);
        Assert.Equal(1000u, metadata.Owner);
        Assert.True(metadata.IsRegularFile);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ParseUnixMetadataReadsLinuxX64SymbolicLinkLayout()
    {
        // Arrange
        byte[] buffer = MetadataBuffer(
            BoardInstallPlatform.Linux,
            Architecture.X64,
            device: 0x0b,
            inode: 0x20,
            mode: 0xA1FF,
            owner: 1001);

        // Act
        UnixFileMetadata metadata = SystemBoardInstallFileSystem.ParseUnixMetadata(
            buffer,
            BoardInstallPlatform.Linux,
            Architecture.X64);

        // Assert
        Assert.Equal("b:20", metadata.Identity);
        Assert.Equal(1001u, metadata.Owner);
        Assert.True(metadata.IsSymbolicLink);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ParseUnixMetadataRejectsWindows()
    {
        // Arrange
        byte[] buffer = new byte[144];

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.ParseUnixMetadata(
                buffer,
                BoardInstallPlatform.Windows,
                Architecture.X64));

        // Assert
        Assert.Contains("not supported on Windows", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadDescriptorMetadataRejectsWindows()
    {
        // Arrange
        const int descriptor = -1;

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.ReadDescriptorMetadata(
                descriptor,
                BoardInstallPlatform.Windows,
                Architecture.X64));

        // Assert
        Assert.Contains("not supported on Windows", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadDescriptorMetadataRejectsAnInvalidDescriptor()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        const int descriptor = -1;

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.ReadDescriptorMetadata(
                descriptor,
                BoardInstallPlatform.MacOs,
                Architecture.Arm64));

        // Assert
        Assert.Contains("cannot identify file descriptor", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: true filesystem-boundary integration test.
    [Fact]
    public void OpenLockDirectoryDescriptorRejectsANonDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var file = workspace.PathFor("file");
        File.WriteAllText(file, "content");
        LockOpenFlags flags = SystemBoardInstallFileSystem.GetLockOpenFlags(
            SystemBoardInstallFileSystem.DetectPlatform(
                OperatingSystem.IsWindows(),
                OperatingSystem.IsMacOS()));

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.OpenLockDirectoryDescriptor(file, flags));

        // Assert
        Assert.Contains("not a safe directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void FlockSucceededReturnsTrueForAnAcquiredLock()
    {
        // Arrange
        LockOpenFlags flags = SystemBoardInstallFileSystem.GetLockOpenFlags(BoardInstallPlatform.MacOs);

        // Act
        var acquired = SystemBoardInstallFileSystem.FlockSucceeded(0, 0, flags, "lock");

        // Assert
        Assert.True(acquired);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void FlockSucceededReturnsFalseForContention()
    {
        // Arrange
        LockOpenFlags flags = SystemBoardInstallFileSystem.GetLockOpenFlags(BoardInstallPlatform.MacOs);

        // Act
        var acquired = SystemBoardInstallFileSystem.FlockSucceeded(-1, flags.WouldBlock, flags, "lock");

        // Assert
        Assert.False(acquired);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void FlockSucceededThrowsForAnUnexpectedError()
    {
        // Arrange
        LockOpenFlags flags = SystemBoardInstallFileSystem.GetLockOpenFlags(BoardInstallPlatform.MacOs);

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.FlockSucceeded(-1, 13, flags, "lock"));

        // Assert
        Assert.Contains("cannot lock", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void TryLockDescriptorRejectsAnInvalidDescriptor()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        LockOpenFlags flags = SystemBoardInstallFileSystem.GetLockOpenFlags(BoardInstallPlatform.MacOs);

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.TryLockDescriptor(-1, flags, "lock"));

        // Assert
        Assert.Contains("cannot lock", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadDescriptorTextRejectsAnInvalidDescriptor()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.ReadDescriptorText(-1));

        // Assert
        Assert.Contains("cannot read file descriptor", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void WriteDescriptorRejectsAnInvalidDescriptor()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.WriteDescriptor(-1, [1, 2]));

        // Assert
        Assert.Contains("cannot write file descriptor", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SetFileModeRejectsAnInvalidDescriptor()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        const int descriptor = -1;

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.SetFileMode(descriptor, 420, "file"));

        // Assert
        Assert.Contains("cannot set file mode", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SetLockFileModeRejectsAnInvalidDescriptor()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        const int descriptor = -1;

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.SetLockFileMode(descriptor, "lock"));

        // Assert
        Assert.Contains("cannot set lock file permissions", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void AcquireLockRejectsWindowsPlatform()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var target = workspace.PathFor("target");
        Directory.CreateDirectory(target);
        var files = new SystemBoardInstallFileSystem(
            BoardInstallPlatform.Windows,
            null,
            workspace.PathFor("locks"));

        // Act
        var exception = Record.Exception(() => files.AcquireLock(target));

        // Assert
        Assert.Contains("not supported on Windows", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void AcquireLockRejectsANonDirectoryTarget()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var target = workspace.PathFor("target-file");
        File.WriteAllText(target, "content");
        var files = new SystemBoardInstallFileSystem(null, null, workspace.PathFor("locks"));

        // Act
        var exception = Record.Exception(() => files.AcquireLock(target));

        // Assert
        Assert.Contains("not a safe directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem permissions.
    [Fact]
    public void AcquireLockReportsACreateFailureInAReadOnlyLockRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var target = workspace.PathFor("target");
        Directory.CreateDirectory(target);
        var lockRoot = workspace.PathFor("locks");
        Directory.CreateDirectory(lockRoot);
        File.SetUnixFileMode(lockRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var files = new SystemBoardInstallFileSystem(null, null, lockRoot);

        // Act
        Exception? exception;
        try
        {
            exception = Record.Exception(() => files.AcquireLock(target));
        }
        finally
        {
            File.SetUnixFileMode(
                lockRoot,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Assert
        Assert.Contains("cannot open lock file", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RequireSafeLockRootRejectsMismatchedOpenedRoot()
    {
        // Arrange
        var opened = new UnixFileMetadata("b:2", 0x41C0, 501, true, false, false);
        var expected = new UnixFileMetadata("a:1", 0x41C0, 501, true, false, false);

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.RequireSafeLockRoot(opened, expected, "/tmp/locks"));

        // Assert
        Assert.Contains("not a safe directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(true, 100u, 0x1C0u, true)]
    [InlineData(false, 100u, 0x1C0u, false)]
    [InlineData(true, 101u, 0x1C0u, false)]
    [InlineData(true, 100u, 0x1D0u, false)]
    public void IsSafeLockRootMetadataValidatesDirectoryOwnerAndMode(
        bool isDirectory,
        uint owner,
        uint mode,
        bool expected)
    {
        // Arrange
        var metadata = new UnixFileMetadata("a:1", mode, owner, isDirectory, false, false);

        // Act
        var safe = SystemBoardInstallFileSystem.IsSafeLockRootMetadata(metadata, 100);

        // Assert
        Assert.Equal(expected, safe);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("a:1", true, 100u, 0x1C0u, true)]
    [InlineData("b:2", true, 100u, 0x1C0u, false)]
    [InlineData("a:1", false, 100u, 0x1C0u, false)]
    [InlineData("a:1", true, 101u, 0x1C0u, false)]
    [InlineData("a:1", true, 100u, 0x1D0u, false)]
    public void IsSafeLockRootValidatesOpenedDirectoryMetadata(
        string openedIdentity,
        bool openedDirectory,
        uint openedOwner,
        uint openedMode,
        bool expected)
    {
        // Arrange
        var opened = new UnixFileMetadata(openedIdentity, openedMode, openedOwner, openedDirectory, false, false);
        var expectedMetadata = new UnixFileMetadata("a:1", 0x1C0, 100, true, false, false);

        // Act
        var safe = SystemBoardInstallFileSystem.IsSafeLockRoot(opened, expectedMetadata);

        // Assert
        Assert.Equal(expected, safe);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(true, 100u, 0x180u, true)]
    [InlineData(false, 100u, 0x180u, false)]
    [InlineData(true, 101u, 0x180u, false)]
    [InlineData(true, 100u, 0x1B6u, false)]
    public void IsSafeLockFileValidatesRegularFileOwnerAndMode(
        bool isRegularFile,
        uint owner,
        uint mode,
        bool expected)
    {
        // Arrange
        var metadata = new UnixFileMetadata("a:1", mode, owner, false, isRegularFile, false);

        // Act
        var safe = SystemBoardInstallFileSystem.IsSafeLockFile(metadata, 100);

        // Assert
        Assert.Equal(expected, safe);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void CreateBoundDirectoryRejectsAMismatchedParentIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        Directory.CreateDirectory(parent);
        var child = Path.Combine(parent, "child");
        var files = new SystemBoardInstallFileSystem();

        // Act
        var exception = Record.Exception(() => files.CreateDirectory(child, "wrong"));

        // Assert
        Assert.Contains("changed", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(child));
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void CreateBoundDirectoryRejectsAMissingParent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var child = workspace.PathFor("missing/child");
        var files = new SystemBoardInstallFileSystem();

        // Act
        var exception = Record.Exception(() => files.CreateDirectory(child, "a:1"));

        // Assert
        Assert.Contains("not a safe directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem permissions.
    [Fact]
    public void CreateBoundDirectoryReportsAMkdirFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("read-only-parent");
        Directory.CreateDirectory(parent);
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(parent);
        File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var child = Path.Combine(parent, "child");

        // Act
        Exception? exception;
        try
        {
            exception = Record.Exception(() => files.CreateDirectory(child, identity));
        }
        finally
        {
            File.SetUnixFileMode(
                parent,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Assert
        Assert.Contains("cannot create directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void CreateBoundDirectoryTreatsAnExistingChildAsCreated()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var child = Path.Combine(parent, "child");
        Directory.CreateDirectory(child);
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(parent);

        // Act
        files.CreateDirectory(child, identity);

        // Assert
        Assert.True(Directory.Exists(child));
    }

    // Test kind: contract test with real filesystem.
    [Fact]
    public void CreateBoundDirectoryReturnsTheCreatedChildIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var child = Path.Combine(parent, "child");
        Directory.CreateDirectory(parent);
        var files = new SystemBoardInstallFileSystem();
        var parentIdentity = files.GetDirectoryIdentity(parent);

        // Act
        var createdIdentity = files.CreateDirectory(child, parentIdentity);

        // Assert
        Assert.Equal(files.GetDirectoryIdentity(child), createdIdentity);
    }

    // Test kind: contract test with real filesystem.
    [Fact]
    public void CreateBoundDirectoryReturnsTheExistingChildIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var child = Path.Combine(parent, "child");
        Directory.CreateDirectory(child);
        var files = new SystemBoardInstallFileSystem();
        var parentIdentity = files.GetDirectoryIdentity(parent);

        // Act
        var createdIdentity = files.CreateDirectory(child, parentIdentity);

        // Assert
        Assert.Equal(files.GetDirectoryIdentity(child), createdIdentity);
    }

    // Test kind: contract test with real filesystem.
    [Fact]
    public void CreatePrivateBoundDirectoryReturnsTheCreatedChildIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var child = Path.Combine(parent, "child");
        Directory.CreateDirectory(parent);
        var files = new SystemBoardInstallFileSystem();
        var parentIdentity = files.GetDirectoryIdentity(parent);

        // Act
        var createdIdentity = files.CreatePrivateDirectory(child, parentIdentity);

        // Assert
        Assert.Equal(files.GetDirectoryIdentity(child), createdIdentity);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void CreatePrivateBoundDirectoryRejectsAnExistingChild()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var child = Path.Combine(parent, "child");
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(child, "marker.txt"), "existing");
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(parent);

        // Act
        var exception = Record.Exception(() => files.CreatePrivateDirectory(child, identity));

        // Assert
        Assert.Contains("already exists", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(child, "marker.txt")));
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void CreatePrivateBoundDirectoryReportsAMkdirFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("read-only-parent");
        Directory.CreateDirectory(parent);
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(parent);
        File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var child = Path.Combine(parent, "child");

        // Act
        Exception? exception;
        try
        {
            exception = Record.Exception(() => files.CreatePrivateDirectory(child, identity));
        }
        finally
        {
            File.SetUnixFileMode(
                parent,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Assert
        Assert.Contains("cannot create directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void DeleteDirectoryWithExpectedIdentityRefusesASymbolicLinkParent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var realParent = workspace.PathFor("real-parent");
        var victim = Path.Combine(realParent, "victim");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "keep.txt"), "keep");
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(victim);
        var linkParent = workspace.PathFor("link-parent");
        Directory.CreateSymbolicLink(linkParent, realParent);

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(Path.Combine(linkParent, "victim"), identity));

        // Assert
        Assert.IsType<IOException>(exception);
        Assert.True(File.Exists(Path.Combine(victim, "keep.txt")));
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void TryMoveDirectoryExclusiveWithExpectedIdentityRefusesASymbolicLinkDestinationParent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var source = workspace.PathFor("source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "keep.txt"), "keep");
        var files = new SystemBoardInstallFileSystem();
        var sourceIdentity = files.GetDirectoryIdentity(source);
        var decoy = workspace.PathFor("decoy");
        Directory.CreateDirectory(decoy);
        var linkParent = workspace.PathFor("link-parent");
        Directory.CreateSymbolicLink(linkParent, decoy);
        var destination = Path.Combine(linkParent, "moved");

        // Act
        var exception = Record.Exception(
            () => files.TryMoveDirectoryExclusive(source, destination, sourceIdentity));

        // Assert
        Assert.IsType<IOException>(exception);
        Assert.True(File.Exists(Path.Combine(source, "keep.txt")));
        Assert.False(Directory.Exists(Path.Combine(decoy, "moved")));
    }

    // Test kind: collaboration test with owned platform double.
    [Fact]
    public void CreateBoundDirectoryCreatesOnWindowsFallback()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var child = workspace.PathFor("windows-parent/child");
        var files = new SystemBoardInstallFileSystem(
            BoardInstallPlatform.Windows,
            null,
            workspace.PathFor("locks"));

        // Act
        files.CreateDirectory(child, "ignored");

        // Assert
        Assert.True(Directory.Exists(child));
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void DeleteDirectoryWithExpectedIdentityRemovesARealDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var directory = workspace.PathFor("directory");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "file.txt"), "content");
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(directory);

        // Act
        files.DeleteDirectory(directory, identity);

        // Assert
        Assert.False(Directory.Exists(directory));
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void DeleteDirectoryWithExpectedIdentityRejectsANonDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var file = workspace.PathFor("file");
        File.WriteAllText(file, "content");
        var files = new SystemBoardInstallFileSystem();

        // Act
        var exception = Record.Exception(() => files.DeleteDirectory(file, "a:1"));

        // Assert
        Assert.Contains("expected a real directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
        Assert.True(File.Exists(file));
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void DeleteDirectoryWithExpectedIdentityRejectsAWrongIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var directory = workspace.PathFor("directory");
        Directory.CreateDirectory(directory);
        var files = new SystemBoardInstallFileSystem();

        // Act
        var exception = Record.Exception(() => files.DeleteDirectory(directory, "wrong"));

        // Assert
        Assert.Contains("changed", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(directory));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GetPathIdentityAppendsMissingTailComponents()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem();
        var missing = workspace.PathFor("missing/child");

        // Act
        var identity = files.GetPathIdentity(missing);

        // Assert
        Assert.Equal(files.GetPathIdentity(workspace.Root)[..^1] + "|missing/child", identity);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GetPathIdentityUsesAnExistingFileAsTheAncestor()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem();
        var file = workspace.PathFor("file");
        File.WriteAllText(file, "content");
        var fileIdentity = files.GetDirectoryIdentity(file);

        // Act
        var identity = files.GetPathIdentity(file);

        // Assert
        Assert.Equal(files.GetPathIdentity(workspace.Root)[..^1] + "/" + fileIdentity + "|", identity);
    }

    // Test kind: contract test with real filesystem.
    [Fact]
    public void SystemFileSystemWritesFilesInVerifiedDirectoriesWithRequestedMode()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var bundle = workspace.PathFor("bundle");
        var contents = Path.Combine(bundle, "Contents");
        Directory.CreateDirectory(contents);
        var plistPath = Path.Combine(contents, "Info.plist");
        var files = new SystemBoardInstallFileSystem();
        var contentsIdentity = files.GetDirectoryIdentity(contents);
        byte[] expected = Encoding.UTF8.GetBytes("short");
        const uint mode = SystemBoardInstallFileSystem.DefaultFileMode
            | SystemBoardInstallFileSystem.ExecutableBits;

        // Act
        files.WriteFileInDirectory(contents, contentsIdentity, "Info.plist", expected, mode);

        // Assert
        Assert.Equal(expected, File.ReadAllBytes(plistPath));
        Assert.Equal((UnixFileMode)0x1ED, File.GetUnixFileMode(plistPath));
    }

    // Test kind: contract test with real filesystem.
    [Fact]
    public void SystemFileSystemWriteFileInDirectoryRefusesAnOccupiedLeafWithoutChangingIt()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var directory = workspace.PathFor("directory");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "Info.plist");
        byte[] original = Encoding.UTF8.GetBytes("original contents");
        File.WriteAllBytes(path, original);
        File.SetUnixFileMode(path, (UnixFileMode)0x1E8);
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(directory);

        // Act
        var exception = Record.Exception(
            () => files.WriteFileInDirectory(
                directory,
                identity,
                "Info.plist",
                Encoding.UTF8.GetBytes("replacement"),
                SystemBoardInstallFileSystem.DefaultFileMode));

        // Assert
        Assert.Contains("already exists", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal((UnixFileMode)0x1E8, File.GetUnixFileMode(path));
    }

    // Test kind: contract test with real filesystem.
    [Fact]
    public void SystemFileSystemReadsFilesInVerifiedDirectories()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var bundle = workspace.PathFor("bundle");
        var contents = Path.Combine(bundle, "Contents");
        Directory.CreateDirectory(contents);
        File.WriteAllText(Path.Combine(contents, "Info.plist"), "short");
        var files = new SystemBoardInstallFileSystem();
        var bundleIdentity = files.GetDirectoryIdentity(bundle);

        // Act
        var text = files.ReadTextFileInSubdirectory(bundle, bundleIdentity, "Contents", "Info.plist");

        // Assert
        Assert.Equal("short", text);
    }

    // Test kind: contract test with real filesystem.
    [Fact]
    public void SystemFileSystemGetFileModeReturnsPermissionBits()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var path = workspace.PathFor("file");
        File.WriteAllText(path, "content");
        File.SetUnixFileMode(path, (UnixFileMode)0x1E8);
        var files = new SystemBoardInstallFileSystem();

        // Act
        var mode = files.GetFileMode(path);

        // Assert
        Assert.Equal(0x1E8u, mode);
    }

    // Test kind: collaboration test with owned platform double.
    [Fact]
    public void SystemFileSystemGetFileModeRejectsWindows()
    {
        // Arrange
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.Windows, null, null);

        // Act
        var exception = Record.Exception(() => files.GetFileMode("file"));

        // Assert
        Assert.Contains("not supported on Windows", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void SystemFileSystemWriteFileInDirectoryRejectsASymbolicLink()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var directory = workspace.PathFor("directory");
        Directory.CreateDirectory(directory);
        var outside = workspace.PathFor("outside");
        File.WriteAllText(outside, "outside");
        var link = Path.Combine(directory, "link");
        File.CreateSymbolicLink(link, outside);
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(directory);

        // Act
        var exception = Record.Exception(
            () => files.WriteFileInDirectory(
                directory,
                identity,
                "link",
                [1, 2],
                SystemBoardInstallFileSystem.DefaultFileMode));

        // Assert
        Assert.Contains("symbolic link", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
        Assert.Equal("outside", File.ReadAllText(outside));
    }

    // Test kind: collaboration test with real filesystem permissions.
    [Fact]
    public void SystemFileSystemWriteFileInDirectoryReportsAnOpenFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var directory = workspace.PathFor("read-only");
        Directory.CreateDirectory(directory);
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(directory);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        // Act
        Exception? exception;
        try
        {
            exception = Record.Exception(
                () => files.WriteFileInDirectory(
                    directory,
                    identity,
                    "file",
                    [1, 2],
                    SystemBoardInstallFileSystem.DefaultFileMode));
        }
        finally
        {
            File.SetUnixFileMode(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot write file", error.Message, StringComparison.Ordinal);
        Assert.Contains("error", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void SystemFileSystemWriteFileInDirectoryRejectsWindows()
    {
        // Arrange
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.Windows, null, null);

        // Act
        var exception = Record.Exception(
            () => files.WriteFileInDirectory(
                "directory",
                "identity",
                "file",
                [1],
                SystemBoardInstallFileSystem.DefaultFileMode));

        // Assert
        Assert.Contains("not supported on Windows", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void SystemFileSystemReadTextFileInSubdirectoryRejectsASymbolicLinkDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var bundle = workspace.PathFor("bundle");
        Directory.CreateDirectory(bundle);
        var outside = workspace.PathFor("outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "Info.plist"), "plist");
        Directory.CreateSymbolicLink(Path.Combine(bundle, "Contents"), outside);
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(bundle);

        // Act
        var exception = Record.Exception(
            () => files.ReadTextFileInSubdirectory(bundle, identity, "Contents", "Info.plist"));

        // Assert
        Assert.Contains("symbolic link", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void SystemFileSystemReadTextFileInSubdirectoryRejectsASymbolicLinkFile()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var bundle = workspace.PathFor("bundle");
        var contents = Path.Combine(bundle, "Contents");
        Directory.CreateDirectory(contents);
        var outside = workspace.PathFor("outside.plist");
        File.WriteAllText(outside, "plist");
        File.CreateSymbolicLink(Path.Combine(contents, "Info.plist"), outside);
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(bundle);

        // Act
        var exception = Record.Exception(
            () => files.ReadTextFileInSubdirectory(bundle, identity, "Contents", "Info.plist"));

        // Assert
        Assert.Contains("symbolic link", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: contract test with real filesystem.
    [Fact]
    public void SystemFileSystemReadTextFileInSubdirectoryRejectsANonRegularFile()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var bundle = workspace.PathFor("bundle");
        var contents = Path.Combine(bundle, "Contents");
        Directory.CreateDirectory(Path.Combine(contents, "Info.plist"));
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(bundle);

        // Act
        var exception = Record.Exception(
            () => files.ReadTextFileInSubdirectory(bundle, identity, "Contents", "Info.plist"));

        // Assert
        Assert.Contains("not a regular file", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void SystemFileSystemReadTextFileInSubdirectoryRejectsAFileReplacedByADirectoryBeforeOpen()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var bundle = workspace.PathFor("bundle");
        var contents = Path.Combine(bundle, "Contents");
        Directory.CreateDirectory(contents);
        var plist = Path.Combine(contents, "Info.plist");
        File.WriteAllText(plist, "plist");
        var aside = workspace.PathFor("Info.plist.aside");
        var replaced = false;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            null,
            null,
            null,
            path =>
            {
                if (!string.Equals(path, plist, StringComparison.Ordinal) || replaced)
                {
                    return;
                }

                File.Move(plist, aside);
                Directory.CreateDirectory(plist);
                replaced = true;
            });
        var identity = files.GetDirectoryIdentity(bundle);

        // Act
        var exception = Record.Exception(
            () => files.ReadTextFileInSubdirectory(bundle, identity, "Contents", "Info.plist"));

        // Assert
        Assert.True(replaced);
        Assert.Contains("not a regular file", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: contract test with real filesystem.
    [Fact]
    public void SystemFileSystemReadTextFileInSubdirectoryRejectsAFifoWithoutBlocking()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var bundle = workspace.PathFor("bundle");
        var contents = Path.Combine(bundle, "Contents");
        Directory.CreateDirectory(contents);
        var fifo = Path.Combine(contents, "Info.plist");
        var start = new ProcessStartInfo("/usr/bin/mkfifo")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(fifo);
        using (var process = Process.Start(start)!)
        {
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"mkfifo failed: {process.StandardError.ReadToEnd()}");
            }
        }

        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(bundle);

        // Act
        var exception = Record.Exception(
            () => files.ReadTextFileInSubdirectory(bundle, identity, "Contents", "Info.plist"));

        // Assert
        Assert.Contains("not a regular file", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void SystemFileSystemReadTextFileInSubdirectoryRejectsANonDirectorySubdirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var bundle = workspace.PathFor("bundle");
        Directory.CreateDirectory(bundle);
        File.WriteAllText(Path.Combine(bundle, "Contents"), "not a directory");
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(bundle);

        // Act
        var exception = Record.Exception(
            () => files.ReadTextFileInSubdirectory(bundle, identity, "Contents", "Info.plist"));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot read directory", error.Message, StringComparison.Ordinal);
        Assert.Contains("not a directory", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem permissions.
    [Fact]
    public void SystemFileSystemReadTextFileInSubdirectoryReportsAnUnreadableSubdirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var bundle = workspace.PathFor("bundle");
        var contents = Path.Combine(bundle, "Contents");
        Directory.CreateDirectory(contents);
        File.WriteAllText(Path.Combine(contents, "Info.plist"), "plist");
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(bundle);
        File.SetUnixFileMode(contents, UnixFileMode.None);

        // Act
        Exception? exception;
        try
        {
            exception = Record.Exception(
                () => files.ReadTextFileInSubdirectory(bundle, identity, "Contents", "Info.plist"));
        }
        finally
        {
            File.SetUnixFileMode(
                contents,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot read directory", error.Message, StringComparison.Ordinal);
        Assert.Contains("error", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem permissions.
    [Fact]
    public void SystemFileSystemReadTextFileInSubdirectoryReportsAnUnreadableFile()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var bundle = workspace.PathFor("bundle");
        var contents = Path.Combine(bundle, "Contents");
        Directory.CreateDirectory(contents);
        var plist = Path.Combine(contents, "Info.plist");
        File.WriteAllText(plist, "plist");
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(bundle);
        File.SetUnixFileMode(plist, UnixFileMode.None);

        // Act
        Exception? exception;
        try
        {
            exception = Record.Exception(
                () => files.ReadTextFileInSubdirectory(bundle, identity, "Contents", "Info.plist"));
        }
        finally
        {
            File.SetUnixFileMode(
                plist,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot read file", error.Message, StringComparison.Ordinal);
        Assert.Contains("error", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void SystemFileSystemReadTextFileInSubdirectoryReportsAMissingFile()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var bundle = workspace.PathFor("bundle");
        Directory.CreateDirectory(Path.Combine(bundle, "Contents"));
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(bundle);

        // Act
        var exception = Record.Exception(
            () => files.ReadTextFileInSubdirectory(bundle, identity, "Contents", "Info.plist"));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot identify", error.Message, StringComparison.Ordinal);
        Assert.Contains("error", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void SystemFileSystemReadTextFileInSubdirectoryRejectsWindows()
    {
        // Arrange
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.Windows, null, null);

        // Act
        var exception = Record.Exception(
            () => files.ReadTextFileInSubdirectory("bundle", "identity", "Contents", "Info.plist"));

        // Assert
        Assert.Contains("not supported on Windows", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: contract test with real filesystem.
    [Fact]
    public void SystemFileSystemReadImportFilesReadsNestedBytesAndModeFromDescriptor()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var scratch = workspace.PathFor("scratch");
        var nested = Path.Combine(scratch, "nested");
        Directory.CreateDirectory(nested);
        var top = Path.Combine(scratch, "top.txt");
        var tool = Path.Combine(nested, "tool.sh");
        var plain = Path.Combine(nested, "plain.txt");
        byte[] topBytes = [1, 2, 3];
        byte[] toolBytes = [0, 255, 10];
        byte[] plainBytes = [4, 5];
        File.WriteAllBytes(top, topBytes);
        File.WriteAllBytes(tool, toolBytes);
        File.WriteAllBytes(plain, plainBytes);
        File.SetUnixFileMode(top, (UnixFileMode)0x1A4);
        File.SetUnixFileMode(tool, (UnixFileMode)0x1ED);
        File.SetUnixFileMode(plain, (UnixFileMode)0x1A4);
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(scratch);
        var imported = new List<(string Relative, byte[] Contents, uint Mode)>();

        // Act
        files.ReadImportFiles(
            scratch,
            identity,
            (relative, contents, mode) => imported.Add((relative, contents, mode)));

        // Assert
        Assert.Equal(3, imported.Count);
        Assert.Equal("nested/plain.txt", imported[0].Relative);
        Assert.Equal(plainBytes, imported[0].Contents);
        Assert.Equal(0x1A4u, imported[0].Mode);
        Assert.Equal("nested/tool.sh", imported[1].Relative);
        Assert.Equal(toolBytes, imported[1].Contents);
        Assert.Equal(0x1EDu, imported[1].Mode);
        Assert.Equal("top.txt", imported[2].Relative);
        Assert.Equal(topBytes, imported[2].Contents);
        Assert.Equal(0x1A4u, imported[2].Mode);
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void SystemFileSystemReadImportFilesRejectsAFileReplacedByASymbolicLinkBeforeOpen()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var scratch = workspace.PathFor("scratch");
        Directory.CreateDirectory(scratch);
        var target = Path.Combine(scratch, "target.txt");
        File.WriteAllText(target, "inside");
        var outside = workspace.PathFor("outside.txt");
        File.WriteAllText(outside, "outside");
        var replaced = false;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            null,
            null,
            null,
            path =>
            {
                if (!string.Equals(path, target, StringComparison.Ordinal) || replaced)
                {
                    return;
                }

                File.Delete(target);
                File.CreateSymbolicLink(target, outside);
                replaced = true;
            });
        var identity = files.GetDirectoryIdentity(scratch);
        var imported = 0;

        // Act
        var exception = Record.Exception(
            () => files.ReadImportFiles(scratch, identity, (_, _, _) => imported++));

        // Assert
        Assert.True(replaced);
        Assert.Equal(0, imported);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot read published file", error.Message, StringComparison.Ordinal);
        Assert.Contains("error", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void SystemFileSystemReadImportFilesRejectsADirectoryReplacedByASymbolicLinkBeforeOpen()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var scratch = workspace.PathFor("scratch");
        var nested = Path.Combine(scratch, "nested");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "inside.txt"), "inside");
        var outside = workspace.PathFor("outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "inside.txt"), "outside");
        var replaced = false;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            null,
            null,
            null,
            path =>
            {
                if (!string.Equals(path, nested, StringComparison.Ordinal) || replaced)
                {
                    return;
                }

                Directory.Delete(nested, recursive: true);
                Directory.CreateSymbolicLink(nested, outside);
                replaced = true;
            });
        var identity = files.GetDirectoryIdentity(scratch);
        var imported = 0;

        // Act
        var exception = Record.Exception(
            () => files.ReadImportFiles(scratch, identity, (_, _, _) => imported++));

        // Assert
        Assert.True(replaced);
        Assert.Equal(0, imported);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot read directory", error.Message, StringComparison.Ordinal);
        Assert.Contains("error", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void SystemFileSystemReadImportFilesReadsDescriptorBytesAndModeAfterPathSwap()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var scratch = workspace.PathFor("scratch");
        Directory.CreateDirectory(scratch);
        var target = Path.Combine(scratch, "target.txt");
        byte[] original = [7, 8, 9];
        File.WriteAllBytes(target, original);
        File.SetUnixFileMode(target, (UnixFileMode)0x1ED);
        var aside = workspace.PathFor("target.aside");
        var outside = workspace.PathFor("outside.txt");
        File.WriteAllBytes(outside, [1, 1, 1]);
        var replaced = false;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            null,
            null,
            null,
            null,
            path =>
            {
                if (!string.Equals(path, target, StringComparison.Ordinal) || replaced)
                {
                    return;
                }

                File.Move(target, aside);
                File.CreateSymbolicLink(target, outside);
                replaced = true;
            });
        var identity = files.GetDirectoryIdentity(scratch);
        var imported = new List<(string Relative, byte[] Contents, uint Mode)>();

        // Act
        files.ReadImportFiles(
            scratch,
            identity,
            (relative, contents, mode) => imported.Add((relative, contents, mode)));

        // Assert
        Assert.True(replaced);
        var entry = Assert.Single(imported);
        Assert.Equal("target.txt", entry.Relative);
        Assert.Equal(original, entry.Contents);
        Assert.Equal(0x1EDu, entry.Mode);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void SystemFileSystemReadImportDirectoryDescriptorRejectsAnInvalidDescriptor()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var files = new SystemBoardInstallFileSystem();
        LockOpenFlags flags = SystemBoardInstallFileSystem.GetLockOpenFlags(BoardInstallPlatform.MacOs);

        // Act
        var exception = Record.Exception(
            () => files.ReadImportDirectoryDescriptor(-1, "/missing", flags, (_, _, _) => { }));

        // Assert
        Assert.Contains("cannot read directory /missing", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: contract test with real filesystem and owned directory enumeration seam.
    [Fact]
    public void SystemFileSystemReadImportFilesRejectsAnEnumerationErrorAfterSomeEntries()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var scratch = workspace.PathFor("scratch");
        Directory.CreateDirectory(scratch);
        File.WriteAllText(Path.Combine(scratch, "first.txt"), "first");
        File.WriteAllText(Path.Combine(scratch, "second.txt"), "second");
        BoardInstallPlatform platform = OperatingSystem.IsMacOS()
            ? BoardInstallPlatform.MacOs
            : BoardInstallPlatform.Linux;
        var returnedEntry = false;
        var failed = false;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            handle =>
            {
                if (returnedEntry)
                {
                    failed = true;
                    Marshal.SetLastPInvokeError(5);
                    return IntPtr.Zero;
                }

                IntPtr entry = BoardInstallUnixNative.Host.ReadDir(handle);
                if (entry != IntPtr.Zero)
                {
                    var recordLength = Marshal.ReadInt16(entry, 16);
                    var buffer = new byte[recordLength];
                    Marshal.Copy(entry, buffer, 0, recordLength);
                    if (SystemBoardInstallFileSystem.ParseDirentName(buffer, platform) is not "." and not "..")
                    {
                        returnedEntry = true;
                    }
                }

                return entry;
            });
        var identity = files.GetDirectoryIdentity(scratch);
        var imported = 0;

        // Act
        var exception = Record.Exception(
            () => files.ReadImportFiles(scratch, identity, (_, _, _) => imported++));

        // Assert
        Assert.True(failed);
        Assert.Equal(0, imported);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot read directory", error.Message, StringComparison.Ordinal);
        Assert.Contains("error 5", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with owned platform double.
    [Fact]
    public void SystemFileSystemReadImportFilesRejectsWindows()
    {
        // Arrange
        var files = new SystemBoardInstallFileSystem(BoardInstallPlatform.Windows, null, null);

        // Act
        var exception = Record.Exception(
            () => files.ReadImportFiles("bundle", "identity", (_, _, _) => { }));

        // Assert
        Assert.Contains("not supported on Windows", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("MacOs", 0x800)]
    [InlineData("Linux", 0x80)]
    public void GetExclusiveFlagMatchesThePlatform(string platformName, int expected)
    {
        // Arrange
        BoardInstallPlatform platform = Enum.Parse<BoardInstallPlatform>(platformName);

        // Act
        var flag = SystemBoardInstallFileSystem.GetExclusiveFlag(platform);

        // Assert
        Assert.Equal(expected, flag);
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsBuildDirectoryCreationFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.Files.OnCreatePrivateDirectory = path =>
        {
            if (Path.GetFileName(path).StartsWith("build-", StringComparison.Ordinal))
            {
                throw new IOException("build denied");
            }
        };

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot create build directory", board.Message, StringComparison.Ordinal);
        Assert.Contains("build denied", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "dotnet");
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunRefusesABuildDirectoryReplacedByASymbolicLink()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var decoy = fixture.Workspace.PathFor("decoy-build");
        Directory.CreateDirectory(decoy);
        fixture.Files.OnCreatePrivateDirectory = path =>
        {
            if (!Path.GetFileName(path).StartsWith("build-", StringComparison.Ordinal))
            {
                return;
            }

            Directory.Delete(path, recursive: true);
            Directory.CreateSymbolicLink(path, decoy);
        };

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("symbolic link build directory", board.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(decoy));
        Assert.DoesNotContain(
            fixture.Process.Requests,
            request => request.FileName == "dotnet" && request.Arguments.Contains("publish"));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsBuildParentIdentityLookupFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.Files.PathIdentityOverride = path =>
        {
            if (path.Contains("artifacts", StringComparison.Ordinal))
            {
                throw new IOException("identity denied");
            }

            return new SystemBoardInstallFileSystem().GetPathIdentity(path);
        };

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot identify build parent directory", board.Message, StringComparison.Ordinal);
        Assert.Contains("identity denied", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunFailsClosedWhenTheInstallParentIdentityChangesBeforeLock()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var baseDirectory = fixture.Workspace.PathFor("base");
        var installDirectory = Path.Combine(baseDirectory, "Applications");
        Directory.CreateDirectory(installDirectory);
        var aside = fixture.Workspace.PathFor("base-aside");
        fixture.Files.AcquireLockOverride = _ =>
        {
            Directory.Move(baseDirectory, aside);
            Directory.CreateDirectory(baseDirectory);
            return new MemoryStream();
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("install parent directory", board.Message, StringComparison.Ordinal);
        Assert.Contains("changed", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunFailsClosedWhenAnInstallAncestorIsReplacedAfterCreation()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var baseDirectory = fixture.Workspace.PathFor("base");
        Directory.CreateDirectory(baseDirectory);
        var installDirectory = Path.Combine(baseDirectory, "newparent", "Applications");
        var aside = fixture.Workspace.PathFor("base-aside");
        fixture.Files.AfterCreateDirectory = path =>
        {
            if (!string.Equals(
                    Path.GetFullPath(path),
                    Path.GetFullPath(installDirectory),
                    StringComparison.Ordinal))
            {
                return;
            }

            Directory.Move(baseDirectory, aside);
            Directory.CreateDirectory(installDirectory);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("install parent directory", board.Message, StringComparison.Ordinal);
        Assert.Contains("changed", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with owned filesystem double.
    [Theory]
    [InlineData("app")]
    [InlineData("contents")]
    [InlineData("macos")]
    [InlineData("resources")]
    public void RunFailsClosedWhenABuildChildIsReplacedAfterBoundCreation(string childName)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var expectedName = childName switch
        {
            "app" => BoardAppBundle.AppBundleName,
            "contents" => "Contents",
            "macos" => "MacOS",
            _ => "Resources",
        };
        string? replacementPath = null;
        var replaced = false;
        fixture.Files.AfterCreateDirectory = path =>
        {
            if (replaced || !string.Equals(Path.GetFileName(path), expectedName, StringComparison.Ordinal))
            {
                return;
            }

            replaced = true;
            replacementPath = path;
            Directory.Move(path, path + "-aside");
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "replacement.txt"), "replacement");
        };

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        Assert.True(replaced);
        Assert.NotNull(replacementPath);
        Assert.Equal(
            ["replacement.txt"],
            Directory.GetFileSystemEntries(replacementPath!).Select(path => Path.GetFileName(path)!).ToArray());
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("changed", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "codesign");
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunRefusesAnExistingBundleWithASymbolicLinkContentsDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        var contents = Path.Combine(target, "Contents");
        var outsideContents = fixture.Workspace.PathFor("outside-Contents");
        Directory.Move(contents, outsideContents);
        Directory.CreateSymbolicLink(contents, outsideContents);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read existing bundle Info.plist", board.Message, StringComparison.Ordinal);
        Assert.Contains("symbolic link", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
        Assert.True(File.Exists(Path.Combine(outsideContents, "Info.plist")));
        Assert.Equal(
            [BoardAppBundle.AppBundleName],
            Directory.GetFileSystemEntries(installDirectory).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsPublishScratchCreationFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.Files.OnCreatePrivateDirectory = path =>
        {
            if (Path.GetFileName(path).StartsWith(".publish-", StringComparison.Ordinal))
            {
                throw new IOException("scratch denied");
            }
        };

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot create publish scratch", board.Message, StringComparison.Ordinal);
        Assert.Contains("scratch denied", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(
            fixture.Process.Requests,
            request => request.FileName == "dotnet" && request.Arguments.Contains("publish"));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsPublishedFileReadFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.Files.ReadImportFilesOverride = (directory, identity, onFile) =>
        {
            if (directory.Contains(".publish-", StringComparison.Ordinal))
            {
                throw new IOException("read denied");
            }

            new SystemBoardInstallFileSystem().ReadImportFiles(directory, identity, onFile);
        };

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read published files", board.Message, StringComparison.Ordinal);
        Assert.Contains("read denied", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "codesign");
    }

    // Test kind: collaboration test with real filesystem and owned process port.
    [Fact]
    public void RunRejectsPublishedEnumerationFailureBeforeSigning()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        BoardInstallPlatform platform = OperatingSystem.IsMacOS()
            ? BoardInstallPlatform.MacOs
            : BoardInstallPlatform.Linux;
        fixture.Files.ReadImportFilesOverride = (directory, identity, onFile) =>
        {
            if (!directory.Contains(".publish-", StringComparison.Ordinal))
            {
                new SystemBoardInstallFileSystem().ReadImportFiles(directory, identity, onFile);
                return;
            }

            var returnedEntry = false;
            var files = new SystemBoardInstallFileSystem(
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                handle =>
                {
                    if (returnedEntry)
                    {
                        Marshal.SetLastPInvokeError(5);
                        return IntPtr.Zero;
                    }

                    IntPtr entry = BoardInstallUnixNative.Host.ReadDir(handle);
                    if (entry != IntPtr.Zero)
                    {
                        var recordLength = Marshal.ReadInt16(entry, 16);
                        var buffer = new byte[recordLength];
                        Marshal.Copy(entry, buffer, 0, recordLength);
                        if (SystemBoardInstallFileSystem.ParseDirentName(buffer, platform) is not "." and not "..")
                        {
                            returnedEntry = true;
                        }
                    }

                    return entry;
                });
            files.ReadImportFiles(directory, identity, onFile);
        };

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read published files", board.Message, StringComparison.Ordinal);
        Assert.Contains("cannot read directory", board.Message, StringComparison.Ordinal);
        Assert.Contains("error 5", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "codesign");
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsPublishedFilesReadUnauthorizedAccess()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.Files.ReadImportFilesOverride = (directory, identity, onFile) =>
        {
            if (directory.Contains(".publish-", StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException("read denied");
            }

            new SystemBoardInstallFileSystem().ReadImportFiles(directory, identity, onFile);
        };

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot read published files", board.Message, StringComparison.Ordinal);
        Assert.Contains("read denied", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "codesign");
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsPublishScratchRemovalFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        fixture.Files.OnDeleteDirectory = path =>
        {
            if (Path.GetFileName(path).StartsWith(".publish-", StringComparison.Ordinal))
            {
                throw new IOException("scratch locked");
            }
        };

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot remove publish scratch", board.Message, StringComparison.Ordinal);
        Assert.Contains("scratch locked", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "codesign");
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunFailsClosedWhenANewInstallDirectoryIsReplacedAfterBoundCreation()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var aside = fixture.Workspace.PathFor("Applications-aside");
        var replaced = false;
        string? replacementIdentity = null;
        fixture.Files.AfterCreateDirectory = path =>
        {
            if (replaced
                || !string.Equals(
                    Path.GetFullPath(path),
                    Path.GetFullPath(installDirectory),
                    StringComparison.Ordinal))
            {
                return;
            }

            replaced = true;
            Directory.Move(path, aside);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "replacement.txt"), "replacement");
            replacementIdentity = new SystemBoardInstallFileSystem().GetDirectoryIdentity(path);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        Assert.True(replaced);
        Assert.NotNull(replacementIdentity);
        Assert.Equal(replacementIdentity, new SystemBoardInstallFileSystem().GetDirectoryIdentity(installDirectory));
        Assert.True(File.Exists(Path.Combine(installDirectory, "replacement.txt")));
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("install directory", board.Message, StringComparison.Ordinal);
        Assert.Contains("changed", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunFailsClosedWhenTheStagingDirectoryIsReplacedAfterBoundCreation()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var replaced = false;
        string? staging = null;
        string? replacementIdentity = null;
        fixture.Files.OnCreatePrivateDirectory = path =>
        {
            if (replaced
                || !Path.GetFileName(path).Contains(".staging-", StringComparison.Ordinal))
            {
                return;
            }

            replaced = true;
            staging = path;
            Directory.Move(path, path + "-aside");
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "replacement.txt"), "replacement");
            replacementIdentity = new SystemBoardInstallFileSystem().GetDirectoryIdentity(path);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        Assert.True(replaced);
        Assert.NotNull(staging);
        Assert.NotNull(replacementIdentity);
        Assert.Equal(replacementIdentity, new SystemBoardInstallFileSystem().GetDirectoryIdentity(staging));
        Assert.True(File.Exists(Path.Combine(staging, "replacement.txt")));
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("install staging", board.Message, StringComparison.Ordinal);
        Assert.Contains("changed", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunFailsClosedWhenTheTransactionDirectoryIsReplacedAfterBoundCreation()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        var replaced = false;
        string? transaction = null;
        string? replacementIdentity = null;
        fixture.Files.OnCreatePrivateDirectory = path =>
        {
            if (replaced
                || !Path.GetFileName(path).Contains(".transaction-", StringComparison.Ordinal))
            {
                return;
            }

            replaced = true;
            transaction = path;
            Directory.Move(path, path + "-aside");
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "replacement.txt"), "replacement");
            replacementIdentity = new SystemBoardInstallFileSystem().GetDirectoryIdentity(path);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        Assert.True(replaced);
        Assert.NotNull(transaction);
        Assert.NotNull(replacementIdentity);
        Assert.Equal(replacementIdentity, new SystemBoardInstallFileSystem().GetDirectoryIdentity(transaction));
        Assert.True(File.Exists(Path.Combine(transaction, "replacement.txt")));
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("install transaction", board.Message, StringComparison.Ordinal);
        Assert.Contains("changed", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunFailsClosedWhenAnInstallAncestorIdentityChangesAfterTheLocationCheck()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var baseDirectory = fixture.Workspace.PathFor("base");
        Directory.CreateDirectory(baseDirectory);
        var installDirectory = Path.Combine(baseDirectory, "newparent", "Applications");
        fixture.Files.IdentityOverride = path =>
            string.Equals(Path.GetFullPath(path), Path.GetFullPath(baseDirectory), StringComparison.Ordinal)
                ? "wrong-ancestor-identity"
                : new SystemBoardInstallFileSystem().GetDirectoryIdentity(path);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("install directory", board.Message, StringComparison.Ordinal);
        Assert.Contains("changed", board.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(baseDirectory));
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunLeavesAReplacementInstallTreeUntouchedWhenAnInstallAncestorIsReplacedDuringBuild()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var baseDirectory = fixture.Workspace.PathFor("base");
        Directory.CreateDirectory(baseDirectory);
        var installDirectory = Path.Combine(baseDirectory, "newparent", "Applications");
        var aside = fixture.Workspace.PathFor("base-aside");
        var replaced = false;
        fixture.OverrideRun = request =>
        {
            if (!replaced
                && request.FileName == "codesign"
                && request.Arguments.Count > 0
                && request.Arguments[0] == "--verify")
            {
                replaced = true;
                Directory.Move(baseDirectory, aside);
                Directory.CreateDirectory(baseDirectory);
            }

            return null;
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        Assert.True(replaced);
        Assert.Empty(Directory.GetFileSystemEntries(baseDirectory));
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("install directory", board.Message, StringComparison.Ordinal);
        Assert.Contains("changed", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunFailsClosedWhenAnInstallParentComponentBecomesASymbolicLink()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var baseDirectory = fixture.Workspace.PathFor("base");
        Directory.CreateDirectory(baseDirectory);
        var installDirectory = Path.Combine(baseDirectory, "newparent", "Applications");
        var decoy = fixture.Workspace.PathFor("decoy-parent");
        Directory.CreateDirectory(decoy);
        fixture.Files.OnCreateDirectory = path =>
        {
            if (string.Equals(Path.GetFileName(path), "newparent", StringComparison.Ordinal))
            {
                Directory.CreateSymbolicLink(path, decoy);
            }
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("symbolic link", board.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(decoy));
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunReportsStagingDirectoryReplacedByASymbolicLink()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var decoy = fixture.Workspace.PathFor("decoy-staging");
        Directory.CreateDirectory(decoy);
        fixture.Files.OnCreatePrivateDirectory = path =>
        {
            if (!Path.GetFileName(path).Contains(".staging-", StringComparison.Ordinal))
            {
                return;
            }

            Directory.Delete(path, recursive: true);
            Directory.CreateSymbolicLink(path, decoy);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("symbolic link install staging", board.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(decoy));
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsTransactionDirectoryCreationFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.Files.OnCreatePrivateDirectory = path =>
        {
            if (Path.GetFileName(path).Contains(".transaction-", StringComparison.Ordinal))
            {
                throw new IOException("transaction denied");
            }
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot create install transaction", board.Message, StringComparison.Ordinal);
        Assert.Contains("transaction denied", board.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunRefusesATransactionDirectoryReplacedByASymbolicLink()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        var decoy = fixture.Workspace.PathFor("decoy-transaction");
        Directory.CreateDirectory(decoy);
        fixture.Files.OnCreatePrivateDirectory = path =>
        {
            if (!Path.GetFileName(path).Contains(".transaction-", StringComparison.Ordinal))
            {
                return;
            }

            Directory.Delete(path, recursive: true);
            Directory.CreateSymbolicLink(path, decoy);
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("symbolic link install transaction", board.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(decoy));
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsTransactionCleanupFailureWhenBackupMoveFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                throw new IOException("backup denied");
            }

            return MoveReal(source, destination);
        };
        fixture.Files.OnDeleteDirectory = path =>
        {
            if (Path.GetFileName(path).Contains(".transaction-", StringComparison.Ordinal))
            {
                throw new IOException("transaction locked");
            }
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var message = Assert.IsType<BoardException>(exception).Message;
        Assert.Contains("failed to remove transaction directory", message, StringComparison.Ordinal);
        Assert.Contains("transaction locked", message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunReportsTransactionCleanupFailureAfterRestore()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        var target = AppFixture.WriteOwnedExistingBundle(installDirectory);
        fixture.Files.MoveExclusive = (source, destination) =>
        {
            if (IsTransactionBackupDestination(destination))
            {
                return MoveReal(source, destination);
            }

            if (Path.GetFileName(source).Contains(".staging-", StringComparison.Ordinal))
            {
                throw new IOException("disk full");
            }

            return MoveReal(source, destination);
        };
        fixture.Files.OnDeleteDirectory = path =>
        {
            if (Path.GetFileName(path).Contains(".transaction-", StringComparison.Ordinal))
            {
                throw new IOException("transaction locked");
            }
        };

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var message = Assert.IsType<BoardException>(exception).Message;
        Assert.Contains("disk full", message, StringComparison.Ordinal);
        Assert.Contains("restored the previous bundle", message, StringComparison.Ordinal);
        Assert.Contains("failed to remove transaction directory", message, StringComparison.Ordinal);
        Assert.Contains("transaction locked", message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(target, "old-marker.txt")));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunAcceptsAValidOwnedBundleWithNestedPlistCollections()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        const string plist =
            "<plist version=\"1.0\"><dict>"
            + "<key>CFBundleIdentifier</key><string>dev.ocfleet.board</string>"
            + "<key>Nested</key><dict><key>Name</key><string>ok</string><key>Count</key><integer>42</integer><key>Hex</key><integer>0x1F</integer><key>Max</key><integer>9223372036854775807</integer><key>Min</key><integer>-9223372036854775808</integer><key>HexMax</key><integer>0x7FFFFFFFFFFFFFFF</integer><key>HexMin</key><integer>-0x8000000000000000</integer><key>Ratio</key><real>1.5e3</real><key>When</key><date>2026-01-01T00:00:00Z</date><key>Blob</key><data>SGVsbG8=\n</data><key>Flag</key><false/></dict>"
            + "<key>List</key><array><string>x</string><true/><integer>-7</integer><integer>+12</integer></array>"
            + "</dict></plist>";
        var target = AppFixture.WriteForeignExistingBundle(installDirectory, plist);

        // Act
        var exitCode = fixture.Run(fixture.Options(install: true, installDirectory: installDirectory));

        // Assert
        Assert.Equal(0, exitCode);
        Assert.False(File.Exists(Path.Combine(target, "old-marker.txt")));
        Assert.True(File.Exists(Path.Combine(target, "Contents", "MacOS", "BoardPrototype")));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GetLockOpenFlagsReturnsLinuxFlags()
    {
        // Arrange
        const BoardInstallPlatform platform = BoardInstallPlatform.Linux;

        // Act
        LockOpenFlags flags = SystemBoardInstallFileSystem.GetLockOpenFlags(platform);

        // Assert
        Assert.Equal(0x40, flags.Create);
        Assert.Equal(11, flags.WouldBlock);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ParentPathOrSelfReturnsTheRootForARootPath()
    {
        // Arrange
        var root = Path.GetPathRoot(Path.GetTempPath())!;

        // Act
        var result = BoardAppBundle.ParentPathOrSelf(root);

        // Assert
        Assert.Equal(root, result);
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void RunFailsClosedWhenAnInstallAncestorIdentityDoesNotMatchTheLocationToken()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        fixture.Files.PathIdentityOverride = path =>
            string.Equals(
                Path.GetFullPath(path),
                Path.GetFullPath(installDirectory),
                StringComparison.Ordinal)
                ? "fake|Applications"
                : new SystemBoardInstallFileSystem().GetPathIdentity(path);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("install directory", board.Message, StringComparison.Ordinal);
        Assert.Contains("changed", board.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void RunFailsClosedWhenTheInstallDirectoryBecomesASymbolicLinkBeforeVerification()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var installDirectory = fixture.Workspace.PathFor("Applications");
        AppFixture.WriteOwnedExistingBundle(installDirectory);
        var canonicalInstallDirectory = new SystemBoardInstallFileSystem().Canonicalize(installDirectory);
        var decoy = fixture.Workspace.PathFor("decoy-install");
        Directory.CreateDirectory(decoy);
        var replaced = false;
        fixture.OverrideRun = request =>
        {
            if (!replaced
                && request.FileName == "security"
                && request.Arguments.Count > 0
                && request.Arguments[0] == "find-identity")
            {
                replaced = true;
                Directory.Delete(installDirectory, recursive: true);
                Directory.CreateSymbolicLink(installDirectory, decoy);
            }

            return null;
        };
        fixture.Files.PathIdentityOverride = path =>
            string.Equals(Path.GetFullPath(path), Path.GetFullPath(installDirectory), StringComparison.Ordinal)
            || string.Equals(Path.GetFullPath(path), Path.GetFullPath(canonicalInstallDirectory), StringComparison.Ordinal)
                ? new SystemBoardInstallFileSystem().GetDirectoryIdentity(path) + "|"
                : new SystemBoardInstallFileSystem().GetPathIdentity(path);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("symbolic link install directory", board.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(decoy));
        Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("MacOs", 0x80)]
    [InlineData("Linux", 0x200)]
    public void GetRemoveDirectoryFlagMatchesThePlatform(string platformName, int expected)
    {
        // Arrange
        BoardInstallPlatform platform = Enum.Parse<BoardInstallPlatform>(platformName);

        // Act
        var flag = SystemBoardInstallFileSystem.GetRemoveDirectoryFlag(platform);

        // Assert
        Assert.Equal(expected, flag);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("MacOs", 0x20)]
    [InlineData("Linux", 0x100)]
    public void GetNoFollowFlagMatchesThePlatform(string platformName, int expected)
    {
        // Arrange
        BoardInstallPlatform platform = Enum.Parse<BoardInstallPlatform>(platformName);

        // Act
        var flag = SystemBoardInstallFileSystem.GetNoFollowFlag(platform);

        // Assert
        Assert.Equal(expected, flag);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("MacOs", 21)]
    [InlineData("Linux", 19)]
    public void ParseDirentNameReadsThePlatformNameOffset(string platformName, int offset)
    {
        // Arrange
        BoardInstallPlatform platform = Enum.Parse<BoardInstallPlatform>(platformName);
        var entry = new byte[offset + 4];
        entry[offset] = (byte)'a';
        entry[offset + 1] = (byte)'b';
        entry[offset + 2] = (byte)'c';
        entry[offset + 3] = 0;

        // Act
        var name = SystemBoardInstallFileSystem.ParseDirentName(entry, platform);

        // Assert
        Assert.Equal("abc", name);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ParseDirentNameRejectsAShortRecord()
    {
        // Arrange
        var entry = new byte[19];

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.ParseDirentName(entry, BoardInstallPlatform.MacOs));

        // Assert
        Assert.Contains("malformed directory entry", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ParseDirentNameRejectsAnUnterminatedName()
    {
        // Arrange
        var entry = new byte[32];
        Array.Fill(entry, (byte)1, 21, entry.Length - 21);

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.ParseDirentName(entry, BoardInstallPlatform.MacOs));

        // Assert
        Assert.Contains("malformed directory entry", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReadChildMetadataRejectsAnInvalidDescriptor()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Act
        var exception = Record.Exception(
            () => SystemBoardInstallFileSystem.ReadChildMetadata(
                -1,
                "child",
                "/child",
                0x20,
                BoardInstallPlatform.MacOs));

        // Assert
        Assert.Contains("cannot identify /child", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void DeleteDirectoryDescriptorRejectsAnInvalidDescriptor()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem();
        LockOpenFlags flags = SystemBoardInstallFileSystem.GetLockOpenFlags(BoardInstallPlatform.MacOs);

        // Act
        var exception = Record.Exception(() => files.DeleteDirectoryDescriptor(-1, "/missing", flags));

        // Assert
        Assert.Contains("cannot read directory /missing", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void DeleteEntryRejectsAnInvalidParentDescriptor()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem();
        LockOpenFlags flags = SystemBoardInstallFileSystem.GetLockOpenFlags(BoardInstallPlatform.MacOs);

        // Act
        var exception = Record.Exception(() => files.DeleteEntry(-1, "child", "/child", flags));

        // Assert
        Assert.Contains("cannot open directory entry /child", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void DeleteEmptyDirectoryRemovesAnEmptyDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var child = Path.Combine(parent, "child");
        Directory.CreateDirectory(child);
        var files = new SystemBoardInstallFileSystem();
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var childIdentity = files.GetDirectoryIdentity(child);

        // Act
        files.DeleteEmptyDirectory(parent, parentIdentity, "child", childIdentity);

        // Assert
        Assert.False(Directory.Exists(child));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteEmptyDirectoryReportsAQuarantineCollisionWithoutRemovingTheDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var child = Path.Combine(parent, "child");
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(child, "marker.txt"), "occupied");
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (oldName == "child" && newName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
            {
                Marshal.SetLastPInvokeError(17);
                return -1;
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var childIdentity = files.GetDirectoryIdentity(child);

        // Act
        var exception = Record.Exception(
            () => files.DeleteEmptyDirectory(parent, parentIdentity, "child", childIdentity));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot remove empty directory", error.Message, StringComparison.Ordinal);
        Assert.Contains("quarantine destination", error.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(child, "marker.txt")));
        Assert.Empty(Directory.GetDirectories(parent, ".oc-fleet-delete-*"));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteEmptyDirectoryReportsWhenRestoringTheQuarantineEntryFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var child = Path.Combine(parent, "child");
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(child, "marker.txt"), "occupied");
        var restoreAttempted = false;
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (oldName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal) && newName == "child")
            {
                restoreAttempted = true;
                Marshal.SetLastPInvokeError(5);
                return -1;
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var childIdentity = files.GetDirectoryIdentity(child);

        // Act
        var exception = Record.Exception(
            () => files.DeleteEmptyDirectory(parent, parentIdentity, "child", childIdentity));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.True(restoreAttempted);
        Assert.Contains("cannot remove empty directory", error.Message, StringComparison.Ordinal);
        Assert.Contains("failed to restore", error.Message, StringComparison.Ordinal);
        Assert.Contains("error 5", error.Message, StringComparison.Ordinal);
        Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
        var quarantine = Assert.Single(Directory.GetDirectories(parent, ".oc-fleet-delete-*"));
        var retained = Assert.Single(Directory.GetDirectories(quarantine));
        Assert.True(File.Exists(Path.Combine(retained, "marker.txt")));
        Assert.False(Directory.Exists(child));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteEmptyDirectoryRetainsTheQuarantineEntryWhenTheOriginalPathIsOccupiedDuringRestore()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var child = Path.Combine(parent, "child");
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(child, "marker.txt"), "occupied");
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (oldName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal) && newName == "child")
            {
                Directory.CreateDirectory(child);
                File.WriteAllText(Path.Combine(child, "occupant.txt"), "occupant");
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var childIdentity = files.GetDirectoryIdentity(child);

        // Act
        var exception = Record.Exception(
            () => files.DeleteEmptyDirectory(parent, parentIdentity, "child", childIdentity));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot remove empty directory", error.Message, StringComparison.Ordinal);
        Assert.Contains("failed to restore", error.Message, StringComparison.Ordinal);
        Assert.Contains("destination is occupied", error.Message, StringComparison.Ordinal);
        Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(child, "occupant.txt")));
        var quarantine = Assert.Single(Directory.GetDirectories(parent, ".oc-fleet-delete-*"));
        var retained = Assert.Single(Directory.GetDirectories(quarantine));
        Assert.True(File.Exists(Path.Combine(retained, "marker.txt")));
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void DeleteEmptyDirectoryReportsANonEmptyDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var child = Path.Combine(parent, "child");
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(child, "marker.txt"), "occupied");
        var files = new SystemBoardInstallFileSystem();
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var childIdentity = files.GetDirectoryIdentity(child);

        // Act
        var exception = Record.Exception(
            () => files.DeleteEmptyDirectory(parent, parentIdentity, "child", childIdentity));

        // Assert
        Assert.Contains("cannot remove empty directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(child, "marker.txt")));
    }

    // Test kind: collaboration test with owned platform double.
    [Fact]
    public void DeleteEmptyDirectoryRejectsWindows()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(
            BoardInstallPlatform.Windows,
            null,
            workspace.PathFor("locks"));

        // Act
        var exception = Record.Exception(
            () => files.DeleteEmptyDirectory(workspace.Root, "parent", "child", "entry"));

        // Assert
        Assert.Contains("not supported on Windows", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with owned platform double.
    [Fact]
    public void DeleteDirectoryRejectsWindows()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(
            BoardInstallPlatform.Windows,
            null,
            workspace.PathFor("locks"));

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(workspace.Root, "parent", "child", "entry"));

        // Assert
        Assert.Contains("not supported on Windows", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with owned platform double.
    [Fact]
    public void TryMoveDirectoryExclusiveRejectsWindows()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem(
            BoardInstallPlatform.Windows,
            null,
            workspace.PathFor("locks"));

        // Act
        var exception = Record.Exception(
            () => files.TryMoveDirectoryExclusive(
                workspace.Root,
                "source-parent",
                "source",
                "source-entry",
                workspace.Root,
                "destination-parent",
                "destination"));

        // Assert
        Assert.Contains("not supported on Windows", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void TryMoveDirectoryExclusiveReportsAMissingSourceEntry()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var sourceParent = workspace.PathFor("source-parent");
        var destinationParent = workspace.PathFor("destination-parent");
        Directory.CreateDirectory(sourceParent);
        Directory.CreateDirectory(destinationParent);
        var files = new SystemBoardInstallFileSystem();

        // Act
        var exception = Record.Exception(
            () => files.TryMoveDirectoryExclusive(
                sourceParent,
                files.GetDirectoryIdentity(sourceParent),
                "missing",
                "entry",
                destinationParent,
                files.GetDirectoryIdentity(destinationParent),
                "destination"));

        // Assert
        Assert.Contains("cannot identify", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void TryMoveDirectoryExclusiveRejectsANonDirectorySourceEntry()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var sourceParent = workspace.PathFor("source-parent");
        var destinationParent = workspace.PathFor("destination-parent");
        Directory.CreateDirectory(sourceParent);
        Directory.CreateDirectory(destinationParent);
        File.WriteAllText(Path.Combine(sourceParent, "source"), "file");
        var files = new SystemBoardInstallFileSystem();

        // Act
        var exception = Record.Exception(
            () => files.TryMoveDirectoryExclusive(
                sourceParent,
                files.GetDirectoryIdentity(sourceParent),
                "source",
                "entry",
                destinationParent,
                files.GetDirectoryIdentity(destinationParent),
                "destination"));

        // Assert
        Assert.Contains("expected a real directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void TryMoveDirectoryExclusiveRejectsAMismatchedSourceIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var sourceParent = workspace.PathFor("source-parent");
        var destinationParent = workspace.PathFor("destination-parent");
        Directory.CreateDirectory(Path.Combine(sourceParent, "source"));
        Directory.CreateDirectory(destinationParent);
        var files = new SystemBoardInstallFileSystem();

        // Act
        var exception = Record.Exception(
            () => files.TryMoveDirectoryExclusive(
                sourceParent,
                files.GetDirectoryIdentity(sourceParent),
                "source",
                "wrong",
                destinationParent,
                files.GetDirectoryIdentity(destinationParent),
                "destination"));

        // Assert
        Assert.Contains("expected identity wrong", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void TryMoveDirectoryExclusiveReportsADestinationOccupant()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var sourceParent = workspace.PathFor("source-parent");
        var destinationParent = workspace.PathFor("destination-parent");
        var source = Path.Combine(sourceParent, "source");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(Path.Combine(destinationParent, "destination"));
        var files = new SystemBoardInstallFileSystem();

        // Act
        var moved = files.TryMoveDirectoryExclusive(
            sourceParent,
            files.GetDirectoryIdentity(sourceParent),
            "source",
            files.GetDirectoryIdentity(source),
            destinationParent,
            files.GetDirectoryIdentity(destinationParent),
            "destination");

        // Assert
        Assert.False(moved);
        Assert.True(Directory.Exists(source));
        Assert.True(Directory.Exists(Path.Combine(destinationParent, "destination")));
    }

    // Test kind: collaboration test with real filesystem.
    [Fact]
    public void DeleteDirectoryWithExpectedIdentityReportsAMissingChild()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var files = new SystemBoardInstallFileSystem();

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(workspace.PathFor("missing"), "entry"));

        // Assert
        Assert.Contains("cannot delete", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem symlinks.
    [Fact]
    public void DeleteDirectoryWithExpectedIdentityRejectsASymbolicLinkChild()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var target = workspace.PathFor("target");
        Directory.CreateDirectory(target);
        var link = workspace.PathFor("link");
        Directory.CreateSymbolicLink(link, target);
        var files = new SystemBoardInstallFileSystem();

        // Act
        var exception = Record.Exception(() => files.DeleteDirectory(link, "entry"));

        // Assert
        Assert.Contains("expected a real directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
        Assert.True(new DirectoryInfo(link).LinkTarget is not null);
    }

    // Test kind: collaboration test with real filesystem permissions.
    [Fact]
    public void DeleteDirectoryReportsAFileRemovalFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var victim = workspace.PathFor("victim");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "file.txt"), "content");
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(victim);
        File.SetUnixFileMode(victim, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        // Act
        Exception? exception;
        try
        {
            exception = Record.Exception(() => files.DeleteDirectory(victim, identity));
        }
        finally
        {
            File.SetUnixFileMode(
                victim,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Assert
        Assert.Contains("cannot remove file", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem permissions.
    [Fact]
    public void DeleteDirectoryReportsANestedDirectoryRemovalFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var victim = workspace.PathFor("victim");
        Directory.CreateDirectory(Path.Combine(victim, "nested"));
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(victim);
        File.SetUnixFileMode(victim, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        // Act
        Exception? exception;
        try
        {
            exception = Record.Exception(() => files.DeleteDirectory(victim, identity));
        }
        finally
        {
            File.SetUnixFileMode(
                victim,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Assert
        Assert.Contains("cannot remove directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem permissions.
    [Fact]
    public void DeleteDirectoryReportsAnOuterRemovalFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("read-only-parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        var files = new SystemBoardInstallFileSystem();
        var identity = files.GetDirectoryIdentity(victim);
        File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        // Act
        Exception? exception;
        try
        {
            exception = Record.Exception(() => files.DeleteDirectory(victim, identity));
        }
        finally
        {
            File.SetUnixFileMode(
                parent,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Assert
        Assert.Contains("cannot remove directory", Assert.IsType<IOException>(exception).Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(victim));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void TryMoveDirectoryExclusiveRejectsAndRestoresASourceEntryReplacedAtTheOperationBoundary()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var sourceParent = workspace.PathFor("source-parent");
        var destinationParent = workspace.PathFor("destination-parent");
        var source = Path.Combine(sourceParent, "source");
        var destination = Path.Combine(destinationParent, "destination");
        var aside = Path.Combine(sourceParent, "aside");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "original.txt"), "original");
        Directory.CreateDirectory(destinationParent);
        var replaced = false;
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (!replaced && oldName == "source" && newName == "destination")
            {
                replaced = true;
                Directory.Move(source, aside);
                Directory.CreateDirectory(source);
                File.WriteAllText(Path.Combine(source, "replacement.txt"), "replacement");
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var sourceParentIdentity = files.GetDirectoryIdentity(sourceParent);
        var destinationParentIdentity = files.GetDirectoryIdentity(destinationParent);
        var sourceIdentity = files.GetDirectoryIdentity(source);

        // Act
        var exception = Record.Exception(
            () => files.TryMoveDirectoryExclusive(
                sourceParent,
                sourceParentIdentity,
                "source",
                sourceIdentity,
                destinationParent,
                destinationParentIdentity,
                "destination"));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("changed", error.Message, StringComparison.Ordinal);
        Assert.True(replaced);
        Assert.True(File.Exists(Path.Combine(source, "replacement.txt")));
        Assert.False(Directory.Exists(destination));
        Assert.True(File.Exists(Path.Combine(aside, "original.txt")));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void TryMoveDirectoryExclusiveRetainsAReplacementWhenRestoreDestinationIsOccupied()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var sourceParent = workspace.PathFor("source-parent");
        var destinationParent = workspace.PathFor("destination-parent");
        var source = Path.Combine(sourceParent, "source");
        var destination = Path.Combine(destinationParent, "destination");
        var aside = Path.Combine(sourceParent, "aside");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "original.txt"), "original");
        Directory.CreateDirectory(destinationParent);
        var replaced = false;
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (!replaced && oldName == "source" && newName == "destination")
            {
                replaced = true;
                Directory.Move(source, aside);
                Directory.CreateDirectory(source);
                File.WriteAllText(Path.Combine(source, "replacement.txt"), "replacement");
            }
            else if (replaced && oldName == "destination" && newName == "source")
            {
                Directory.CreateDirectory(source);
                File.WriteAllText(Path.Combine(source, "occupant.txt"), "occupant");
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var sourceParentIdentity = files.GetDirectoryIdentity(sourceParent);
        var destinationParentIdentity = files.GetDirectoryIdentity(destinationParent);
        var sourceIdentity = files.GetDirectoryIdentity(source);

        // Act
        var exception = Record.Exception(
            () => files.TryMoveDirectoryExclusive(
                sourceParent,
                sourceParentIdentity,
                "source",
                sourceIdentity,
                destinationParent,
                destinationParentIdentity,
                "destination"));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("failed to restore", error.Message, StringComparison.Ordinal);
        Assert.Contains("occupied", error.Message, StringComparison.Ordinal);
        Assert.Contains(destination, error.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(source, "occupant.txt")));
        Assert.True(File.Exists(Path.Combine(destination, "replacement.txt")));
        Assert.True(File.Exists(Path.Combine(aside, "original.txt")));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void TryMoveDirectoryExclusiveReportsWhenRestoringAReplacedSourceEntryFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var sourceParent = workspace.PathFor("source-parent");
        var destinationParent = workspace.PathFor("destination-parent");
        var source = Path.Combine(sourceParent, "source");
        var destination = Path.Combine(destinationParent, "destination");
        var aside = Path.Combine(sourceParent, "aside");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "original.txt"), "original");
        Directory.CreateDirectory(destinationParent);
        var replaced = false;
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (!replaced && oldName == "source" && newName == "destination")
            {
                replaced = true;
                Directory.Move(source, aside);
                Directory.CreateDirectory(source);
                File.WriteAllText(Path.Combine(source, "replacement.txt"), "replacement");
                return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
            }

            if (replaced && oldName == "destination" && newName == "source")
            {
                return SetError(5, -1);
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var sourceParentIdentity = files.GetDirectoryIdentity(sourceParent);
        var destinationParentIdentity = files.GetDirectoryIdentity(destinationParent);
        var sourceIdentity = files.GetDirectoryIdentity(source);

        // Act
        var exception = Record.Exception(
            () => files.TryMoveDirectoryExclusive(
                sourceParent,
                sourceParentIdentity,
                "source",
                sourceIdentity,
                destinationParent,
                destinationParentIdentity,
                "destination"));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("failed to restore", error.Message, StringComparison.Ordinal);
        Assert.Contains("error 5", error.Message, StringComparison.Ordinal);
        Assert.Contains(destination, error.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(destination, "replacement.txt")));
        Assert.False(Directory.Exists(source));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void TryMoveDirectoryExclusiveRejectsAndRestoresAFileReplacedAtTheOperationBoundary()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var sourceParent = workspace.PathFor("source-parent");
        var destinationParent = workspace.PathFor("destination-parent");
        var source = Path.Combine(sourceParent, "source");
        var destination = Path.Combine(destinationParent, "destination");
        var aside = Path.Combine(sourceParent, "aside");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "original.txt"), "original");
        Directory.CreateDirectory(destinationParent);
        var replaced = false;
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (!replaced && oldName == "source" && newName == "destination")
            {
                replaced = true;
                Directory.Move(source, aside);
                File.WriteAllText(source, "replacement file");
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var sourceParentIdentity = files.GetDirectoryIdentity(sourceParent);
        var destinationParentIdentity = files.GetDirectoryIdentity(destinationParent);
        var sourceIdentity = files.GetDirectoryIdentity(source);

        // Act
        var exception = Record.Exception(
            () => files.TryMoveDirectoryExclusive(
                sourceParent,
                sourceParentIdentity,
                "source",
                sourceIdentity,
                destinationParent,
                destinationParentIdentity,
                "destination"));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("expected a real directory", error.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(source));
        Assert.False(Directory.Exists(destination));
        Assert.True(File.Exists(Path.Combine(aside, "original.txt")));
    }

    // Test kind: collaboration test with real filesystem and owned unlink hook.
    [Fact]
    public void DeleteDirectoryLeavesAReplacementCreatedAtTheUnlinkBoundaryUntouched()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        var aside = Path.Combine(parent, "aside");
        Directory.CreateDirectory(victim);
        var removeFlag = SystemBoardInstallFileSystem.GetRemoveDirectoryFlag(HostBoardInstallPlatform());
        var replaced = false;
        string? replacementIdentity = null;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            workspace.PathFor("locks"),
            null,
            (directory, name, flags) =>
            {
                if (!replaced && flags == removeFlag)
                {
                    replaced = true;
                    if (Directory.Exists(victim))
                    {
                        Directory.Move(victim, aside);
                    }

                    Directory.CreateDirectory(victim);
                    replacementIdentity = new SystemBoardInstallFileSystem().GetDirectoryIdentity(victim);
                }

                return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
            });
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var identity = files.GetDirectoryIdentity(victim);

        // Act
        files.DeleteDirectory(parent, parentIdentity, "victim", identity);

        // Assert
        Assert.True(replaced);
        Assert.True(Directory.Exists(victim));
        Assert.NotNull(replacementIdentity);
        Assert.Equal(replacementIdentity, new SystemBoardInstallFileSystem().GetDirectoryIdentity(victim));
        Assert.False(Directory.Exists(aside));
    }

    // Test kind: collaboration test with real filesystem and owned unlink hook.
    [Fact]
    public void DeleteEmptyDirectoryLeavesAReplacementCreatedAtTheUnlinkBoundaryUntouched()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        var aside = Path.Combine(parent, "aside");
        Directory.CreateDirectory(victim);
        var removeFlag = SystemBoardInstallFileSystem.GetRemoveDirectoryFlag(HostBoardInstallPlatform());
        var replaced = false;
        string? replacementIdentity = null;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            workspace.PathFor("locks"),
            null,
            (directory, name, flags) =>
            {
                if (!replaced && flags == removeFlag)
                {
                    replaced = true;
                    if (Directory.Exists(victim))
                    {
                        Directory.Move(victim, aside);
                    }

                    Directory.CreateDirectory(victim);
                    replacementIdentity = new SystemBoardInstallFileSystem().GetDirectoryIdentity(victim);
                }

                return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
            });
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var identity = files.GetDirectoryIdentity(victim);

        // Act
        files.DeleteEmptyDirectory(parent, parentIdentity, "victim", identity);

        // Assert
        Assert.True(replaced);
        Assert.True(Directory.Exists(victim));
        Assert.NotNull(replacementIdentity);
        Assert.Equal(replacementIdentity, new SystemBoardInstallFileSystem().GetDirectoryIdentity(victim));
        Assert.False(Directory.Exists(aside));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void BoardProbeFailsClosedWithoutRetryingAFailedSnapshotRead()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var root = workspace.PathFor("root");
        var fleet = Path.Combine(root, ".fleet");
        Directory.CreateDirectory(fleet);
        var boardPath = Path.Combine(fleet, "board.sqlite3");
        using (var connection = new SqliteConnection($"Data Source={boardPath};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE tasks (id TEXT PRIMARY KEY)";
            command.ExecuteNonQuery();
        }

        var files = new CleanupFailingFileSystem { FailNextRead = true, FailCleanup = false };
        var probe = new SqliteBoardProbe(files);

        try
        {
            // Act
            var hasBoard = probe.HasBoard(root);

            // Assert
            Assert.False(hasBoard);
            Assert.Equal(1, files.ReadAttempts);
        }
        finally
        {
            if (files.TemporaryPath is not null && Directory.Exists(files.TemporaryPath))
            {
                Directory.Delete(files.TemporaryPath, recursive: true);
            }
        }
    }

    private sealed class CleanupFailingFileSystem : IFleetFileSystem
    {
        private readonly SystemFleetFileSystem _inner = new();

        public string? TemporaryPath { get; private set; }

        public bool FailNextRead { get; set; }

        public bool FailAllReads { get; set; }

        public bool HideWalExistence { get; set; }

        public bool FailWalRead { get; set; }

        public bool FailNextWalRead { get; set; }

        public int? FailureHResult { get; set; }

        public bool DeleteWalOnFailure { get; set; }

        public bool FailCleanup { get; set; } = true;

        public bool FailCreatePrivateDirectory { get; set; }

        public int ReadAttempts { get; private set; }

        public int CleanupAttempts { get; private set; }

        public bool FileExists(string path) =>
            !(HideWalExistence && path.EndsWith("-wal", StringComparison.Ordinal))
            && _inner.FileExists(path);

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public string ReadAllText(string path) => _inner.ReadAllText(path);

        public string ReadAllText(string path, Encoding encoding) => _inner.ReadAllText(path, encoding);

        public long GetFileLength(string path) => _inner.GetFileLength(path);

        public void WriteAllText(string path, string contents) => _inner.WriteAllText(path, contents);

        public void WriteAllText(string path, string contents, Encoding encoding) =>
            _inner.WriteAllText(path, contents, encoding);

        public void AppendAllText(string path, string contents, Encoding encoding) =>
            _inner.AppendAllText(path, contents, encoding);

        public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(path);

        public byte[] ReadAllBytesShared(string path)
        {
            ReadAttempts++;
            if (FailAllReads)
            {
                throw CreateReadFailure("snapshot read failed");
            }

            if (FailWalRead && path.EndsWith("-wal", StringComparison.Ordinal))
            {
                throw CreateReadFailure("wal read failed");
            }

            if (FailNextWalRead && path.EndsWith("-wal", StringComparison.Ordinal))
            {
                FailNextWalRead = false;
                var failure = CreateReadFailure("wal read failed");
                if (DeleteWalOnFailure && File.Exists(path))
                {
                    File.Delete(path);
                }

                throw failure;
            }

            if (FailNextRead)
            {
                FailNextRead = false;
                throw CreateReadFailure("file is in use");
            }

            return _inner.ReadAllBytesShared(path);
        }

        private IOException CreateReadFailure(string message) =>
            FailureHResult is { } hresult
                ? new IOException(message, hresult)
                : new IOException(message);

        public void WriteAllBytes(string path, byte[] content) => _inner.WriteAllBytes(path, content);

        public void Move(string source, string destination) => _inner.Move(source, destination);

        public void MoveWithoutOverwrite(string source, string destination) =>
            _inner.MoveWithoutOverwrite(source, destination);

        public void MoveDirectory(string source, string destination) => _inner.MoveDirectory(source, destination);

        public void DeleteFile(string path) => _inner.DeleteFile(path);

        public void DeleteDirectory(string path, bool recursive)
        {
            CleanupAttempts++;
            if (FailCleanup)
            {
                throw new IOException("cleanup denied");
            }

            _inner.DeleteDirectory(path, recursive);
        }

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public string NewTemporaryPath(string prefix, string extension)
        {
            TemporaryPath = _inner.NewTemporaryPath(prefix, extension);
            return TemporaryPath;
        }

        public IReadOnlyList<string> GetFileSystemEntries(string path) => _inner.GetFileSystemEntries(path);

        public void CreatePrivateDirectory(string path)
        {
            if (FailCreatePrivateDirectory)
            {
                throw new IOException("private directory denied");
            }

            _inner.CreatePrivateDirectory(path);
        }

        public Stream OpenExclusive(string path) => _inner.OpenExclusive(path);

        public int ProcessId => _inner.ProcessId;

        public string NewLine => _inner.NewLine;

        public string HomeDirectory => _inner.HomeDirectory;
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void BoardProbeReturnsFalseWhenTemporaryCleanupFails()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var root = workspace.PathFor("root");
        var fleet = Path.Combine(root, ".fleet");
        Directory.CreateDirectory(fleet);
        var boardPath = Path.Combine(fleet, "board.sqlite3");
        using (var connection = new SqliteConnection($"Data Source={boardPath};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE tasks (id TEXT PRIMARY KEY)";
            command.ExecuteNonQuery();
        }

        var files = new CleanupFailingFileSystem();
        var probe = new SqliteBoardProbe(files);

        try
        {
            // Act
            var hasBoard = probe.HasBoard(root);

            // Assert
            Assert.False(hasBoard);
        }
        finally
        {
            if (files.TemporaryPath is not null)
            {
                Directory.Delete(files.TemporaryPath, recursive: true);
            }
        }
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void BoardProbeReturnsFalseWithoutMaskingAFailedSnapshotReadWhenCleanupAlsoFails()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var root = CreateProbeBoard(workspace);
        var files = new CleanupFailingFileSystem { FailAllReads = true, FailCleanup = true };
        var probe = new SqliteBoardProbe(files);

        try
        {
            // Act
            var hasBoard = probe.HasBoard(root);

            // Assert
            Assert.False(hasBoard);
            Assert.Equal(1, files.CleanupAttempts);
        }
        finally
        {
            if (files.TemporaryPath is not null && Directory.Exists(files.TemporaryPath))
            {
                Directory.Delete(files.TemporaryPath, recursive: true);
            }
        }
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void BoardProbeFailsClosedWhenTheWalCannotBeReadEvenIfItsExistenceProbeHidesIt()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var root = CreateProbeBoard(workspace);
        File.WriteAllBytes(Path.Combine(root, ".fleet", "board.sqlite3-wal"), []);
        var files = new CleanupFailingFileSystem
        {
            HideWalExistence = true,
            FailWalRead = true,
            FailCleanup = false,
        };
        var probe = new SqliteBoardProbe(files);

        try
        {
            // Act
            var hasBoard = probe.HasBoard(root);

            // Assert
            Assert.False(hasBoard);
        }
        finally
        {
            if (files.TemporaryPath is not null && Directory.Exists(files.TemporaryPath))
            {
                Directory.Delete(files.TemporaryPath, recursive: true);
            }
        }
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void BoardProbeRetriesATransientSnapshotReadContentionWithoutClearingPools()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var root = CreateProbeBoard(workspace);
        var files = new CleanupFailingFileSystem
        {
            FailNextRead = true,
            FailureHResult = 35,
            FailCleanup = false,
        };
        var probe = new SqliteBoardProbe(files);

        try
        {
            // Act
            var hasBoard = probe.HasBoard(root);

            // Assert
            Assert.True(hasBoard);
            Assert.Equal(3, files.ReadAttempts);
        }
        finally
        {
            if (files.TemporaryPath is not null && Directory.Exists(files.TemporaryPath))
            {
                Directory.Delete(files.TemporaryPath, recursive: true);
            }
        }
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void BoardProbeFailsClosedWhenTransientSnapshotReadContentionPersists()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var root = CreateProbeBoard(workspace);
        var files = new CleanupFailingFileSystem
        {
            FailAllReads = true,
            FailureHResult = 35,
            FailCleanup = false,
        };
        var probe = new SqliteBoardProbe(files);

        try
        {
            // Act
            var hasBoard = probe.HasBoard(root);

            // Assert
            Assert.False(hasBoard);
            Assert.Equal(2, files.ReadAttempts);
        }
        finally
        {
            if (files.TemporaryPath is not null && Directory.Exists(files.TemporaryPath))
            {
                Directory.Delete(files.TemporaryPath, recursive: true);
            }
        }
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void BoardProbeRetriesATransientWalReadContention()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var root = CreateProbeBoard(workspace);
        File.WriteAllBytes(Path.Combine(root, ".fleet", "board.sqlite3-wal"), []);
        var files = new CleanupFailingFileSystem
        {
            FailNextWalRead = true,
            FailureHResult = 35,
            FailCleanup = false,
        };
        var probe = new SqliteBoardProbe(files);

        try
        {
            // Act
            var hasBoard = probe.HasBoard(root);

            // Assert
            Assert.True(hasBoard);
            Assert.Equal(3, files.ReadAttempts);
        }
        finally
        {
            if (files.TemporaryPath is not null && Directory.Exists(files.TemporaryPath))
            {
                Directory.Delete(files.TemporaryPath, recursive: true);
            }
        }
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void BoardProbeFailsClosedWhenATransientWalReadFailureBecomesMissing()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var root = CreateProbeBoard(workspace);
        File.WriteAllBytes(Path.Combine(root, ".fleet", "board.sqlite3-wal"), []);
        var files = new CleanupFailingFileSystem
        {
            FailNextWalRead = true,
            FailureHResult = 35,
            DeleteWalOnFailure = true,
            FailCleanup = false,
        };
        var probe = new SqliteBoardProbe(files);

        try
        {
            // Act
            var hasBoard = probe.HasBoard(root);

            // Assert
            Assert.False(hasBoard);
            Assert.Equal(3, files.ReadAttempts);
        }
        finally
        {
            if (files.TemporaryPath is not null && Directory.Exists(files.TemporaryPath))
            {
                Directory.Delete(files.TemporaryPath, recursive: true);
            }
        }
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void BoardProbeDoesNotCleanUpATemporaryDirectoryItDidNotCreate()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var root = CreateProbeBoard(workspace);
        var files = new CleanupFailingFileSystem
        {
            FailCreatePrivateDirectory = true,
            FailCleanup = true,
        };
        var probe = new SqliteBoardProbe(files);

        // Act
        var hasBoard = probe.HasBoard(root);

        // Assert
        Assert.False(hasBoard);
        Assert.Equal(0, files.CleanupAttempts);
    }

    // Test kind: collaboration test with real filesystem and owned identity hooks.
    [Fact]
    public void RunRejectsAReplacedBuildAncestorBeforeCreatingDirectoriesInTheReplacementTree()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var fixture = new AppFixture();
        var artifacts = fixture.Workspace.PathFor("artifacts");
        var aside = fixture.Workspace.PathFor("artifacts-aside");
        Directory.CreateDirectory(artifacts);
        var real = new SystemBoardInstallFileSystem();
        var replaced = false;
        var identityReads = 0;
        void ReplaceAncestor()
        {
            if (replaced)
            {
                return;
            }

            replaced = true;
            Directory.Move(artifacts, aside);
            Directory.CreateDirectory(artifacts);
        }

        fixture.Files.IdentityOverride = path =>
        {
            if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(artifacts), StringComparison.Ordinal)
                && ++identityReads == 2)
            {
                ReplaceAncestor();
            }

            return real.GetDirectoryIdentity(path);
        };
        fixture.Files.OnCreateDirectory = path =>
        {
            if (string.Equals(Path.GetFileName(path), "board-app", StringComparison.Ordinal))
            {
                ReplaceAncestor();
            }
        };

        // Act
        var exception = Record.Exception(() => fixture.Run(fixture.Options()));

        // Assert
        Assert.True(replaced);
        Assert.Empty(Directory.GetFileSystemEntries(artifacts));
        Assert.True(Directory.Exists(aside));
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("build directory", board.Message, StringComparison.Ordinal);
        Assert.Contains("changed", board.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem and owned native operation hooks.
    [Fact]
    public void DeleteDirectoryLeavesANestedReplacementCreatedAtTheOperationBoundaryUntouched()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        var nested = Path.Combine(victim, "nested");
        var nestedAside = Path.Combine(victim, "nested-aside");
        Directory.CreateDirectory(nested);
        var state = new NestedReplacementState();
        BoardInstallRename rename = CreateHostHookedRename(state.OnRename);
        var files = new SystemBoardInstallFileSystem(
            null,
            rename,
            workspace.PathFor("locks"),
            null,
            state.OnUnlink);
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.True(state.Replaced);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("changed", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(nested));
        Assert.True(Directory.Exists(nestedAside));
    }

    // Test kind: collaboration test with real filesystem and owned native unlink hook.
    [Fact]
    public void DeleteEntryLeavesANestedDirectoryReplacementAtTheParentQuarantineNameCreatedAtTheUnlinkBoundaryUntouched()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var nested = Path.Combine(parent, "nested");
        Directory.CreateDirectory(nested);
        var removeFlag = SystemBoardInstallFileSystem.GetRemoveDirectoryFlag(HostBoardInstallPlatform());
        var substituted = false;
        string? replacementPath = null;
        string? replacementIdentity = null;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            workspace.PathFor("locks"),
            null,
            (directory, name, flags) =>
            {
                if (!substituted
                    && flags == removeFlag
                    && name.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
                {
                    substituted = true;
                    replacementPath = Path.Combine(parent, name);
                    if (Directory.Exists(replacementPath))
                    {
                        Directory.Move(replacementPath, Path.Combine(parent, "aside"));
                    }

                    Directory.CreateDirectory(replacementPath);
                    replacementIdentity = new SystemBoardInstallFileSystem().GetDirectoryIdentity(replacementPath);
                }

                return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
            });
        LockOpenFlags openFlags = SystemBoardInstallFileSystem.GetLockOpenFlags(HostBoardInstallPlatform());
        int parentDescriptor = BoardInstallNativeCalls.Open(
            parent,
            openFlags.Directory | openFlags.NoFollow | openFlags.CloseOnExec,
            0);
        // Act
        try
        {
            files.DeleteEntry(parentDescriptor, "nested", nested, openFlags);
        }
        finally
        {
            _ = BoardInstallNativeCalls.Close(parentDescriptor);
        }

        // Assert
        Assert.True(substituted);
        Assert.NotNull(replacementPath);
        Assert.NotNull(replacementIdentity);
        Assert.True(Directory.Exists(replacementPath));
        Assert.Equal(
            replacementIdentity,
            new SystemBoardInstallFileSystem().GetDirectoryIdentity(replacementPath));
        Assert.False(Directory.Exists(Path.Combine(parent, "aside")));
    }

    // Test kind: collaboration test with real filesystem and owned native unlink hook.
    [Fact]
    public void DeleteEntryLeavesAFileReplacementAtTheParentQuarantineNameCreatedAtTheUnlinkBoundaryUntouched()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        Directory.CreateDirectory(parent);
        var file = Path.Combine(parent, "file.txt");
        File.WriteAllText(file, "original");
        var substituted = false;
        string? replacementPath = null;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            workspace.PathFor("locks"),
            null,
            (directory, name, flags) =>
            {
                if (!substituted
                    && flags == 0
                    && name.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
                {
                    substituted = true;
                    replacementPath = Path.Combine(parent, name);
                    if (File.Exists(replacementPath))
                    {
                        File.Move(replacementPath, Path.Combine(parent, "aside"));
                    }

                    File.WriteAllText(replacementPath, "replacement");
                }

                return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
            });
        LockOpenFlags openFlags = SystemBoardInstallFileSystem.GetLockOpenFlags(HostBoardInstallPlatform());
        int parentDescriptor = BoardInstallNativeCalls.Open(
            parent,
            openFlags.Directory | openFlags.NoFollow | openFlags.CloseOnExec,
            0);
        // Act
        try
        {
            files.DeleteEntry(parentDescriptor, "file.txt", file, openFlags);
        }
        finally
        {
            _ = BoardInstallNativeCalls.Close(parentDescriptor);
        }

        // Assert
        Assert.True(substituted);
        Assert.NotNull(replacementPath);
        Assert.True(File.Exists(replacementPath));
        Assert.Equal("replacement", File.ReadAllText(replacementPath));
        Assert.False(File.Exists(Path.Combine(parent, "aside")));
    }

    // Test kind: collaboration test with real filesystem and owned native unlink hook.
    [Fact]
    public void DeleteDirectoryLeavesAReplacementAtTheParentQuarantineNameCreatedAtTheUnlinkBoundaryUntouched()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        var removeFlag = SystemBoardInstallFileSystem.GetRemoveDirectoryFlag(HostBoardInstallPlatform());
        var substituted = false;
        string? replacementPath = null;
        string? replacementIdentity = null;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            workspace.PathFor("locks"),
            null,
            (directory, name, flags) =>
            {
                if (!substituted
                    && flags == removeFlag
                    && name.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
                {
                    substituted = true;
                    replacementPath = Path.Combine(parent, name);
                    if (Directory.Exists(replacementPath))
                    {
                        Directory.Move(replacementPath, Path.Combine(parent, "aside"));
                    }

                    Directory.CreateDirectory(replacementPath);
                    replacementIdentity = new SystemBoardInstallFileSystem().GetDirectoryIdentity(replacementPath);
                }

                return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
            });
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        files.DeleteDirectory(parent, parentIdentity, "victim", victimIdentity);

        // Assert
        Assert.True(substituted);
        Assert.NotNull(replacementPath);
        Assert.NotNull(replacementIdentity);
        Assert.True(Directory.Exists(replacementPath));
        Assert.Equal(
            replacementIdentity,
            new SystemBoardInstallFileSystem().GetDirectoryIdentity(replacementPath));
        Assert.False(Directory.Exists(Path.Combine(parent, "aside")));
    }

    // Test kind: collaboration test with real filesystem and owned native unlink hook.
    [Fact]
    public void DeleteEmptyDirectoryLeavesAReplacementAtTheParentQuarantineNameCreatedAtTheUnlinkBoundaryUntouched()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        var removeFlag = SystemBoardInstallFileSystem.GetRemoveDirectoryFlag(HostBoardInstallPlatform());
        var substituted = false;
        string? replacementPath = null;
        string? replacementIdentity = null;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            workspace.PathFor("locks"),
            null,
            (directory, name, flags) =>
            {
                if (!substituted
                    && flags == removeFlag
                    && name.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
                {
                    substituted = true;
                    replacementPath = Path.Combine(parent, name);
                    if (Directory.Exists(replacementPath))
                    {
                        Directory.Move(replacementPath, Path.Combine(parent, "aside"));
                    }

                    Directory.CreateDirectory(replacementPath);
                    replacementIdentity = new SystemBoardInstallFileSystem().GetDirectoryIdentity(replacementPath);
                }

                return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
            });
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        files.DeleteEmptyDirectory(parent, parentIdentity, "victim", victimIdentity);

        // Assert
        Assert.True(substituted);
        Assert.NotNull(replacementPath);
        Assert.NotNull(replacementIdentity);
        Assert.True(Directory.Exists(replacementPath));
        Assert.Equal(
            replacementIdentity,
            new SystemBoardInstallFileSystem().GetDirectoryIdentity(replacementPath));
        Assert.False(Directory.Exists(Path.Combine(parent, "aside")));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteDirectoryRestoresTheQuarantineEntryWhenMovingIntoTheNamespaceCollides()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
            oldDirectory != newDirectory
            && oldName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal)
                ? SetError(17, -1)
                : RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags));
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("quarantine namespace destination", error.Message, StringComparison.Ordinal);
        Assert.Contains("occupied", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(victim));
        Assert.Empty(Directory.GetDirectories(parent, ".oc-fleet-delete-*"));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteEmptyDirectoryRestoresTheQuarantineEntryWhenMovingIntoTheNamespaceCollides()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
            oldDirectory != newDirectory
            && oldName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal)
                ? SetError(17, -1)
                : RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags));
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteEmptyDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("quarantine namespace destination", error.Message, StringComparison.Ordinal);
        Assert.Contains("occupied", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(victim));
        Assert.Empty(Directory.GetDirectories(parent, ".oc-fleet-delete-*"));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteEntryRestoresANestedQuarantineWhenMovingIntoTheNamespaceCollides()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var nested = Path.Combine(parent, "nested");
        Directory.CreateDirectory(nested);
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
            oldDirectory != newDirectory
            && oldName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal)
                ? SetError(17, -1)
                : RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags));
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        LockOpenFlags openFlags = SystemBoardInstallFileSystem.GetLockOpenFlags(HostBoardInstallPlatform());
        int parentDescriptor = BoardInstallNativeCalls.Open(
            parent,
            openFlags.Directory | openFlags.NoFollow | openFlags.CloseOnExec,
            0);
        // Act
        try
        {
            var exception = Record.Exception(
                () => files.DeleteEntry(parentDescriptor, "nested", nested, openFlags));
            var error = Assert.IsType<IOException>(exception);
            Assert.Contains("quarantine namespace destination", error.Message, StringComparison.Ordinal);
            Assert.Contains("occupied", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            _ = BoardInstallNativeCalls.Close(parentDescriptor);
        }

        // Assert
        Assert.True(Directory.Exists(nested));
        Assert.Empty(Directory.GetDirectories(parent, ".oc-fleet-delete-*"));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteEntryRetainsAFileQuarantineWhenMovingIntoTheNamespaceCollides()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        Directory.CreateDirectory(parent);
        var file = Path.Combine(parent, "file.txt");
        File.WriteAllText(file, "content");
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
            oldDirectory != newDirectory
            && oldName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal)
                ? SetError(17, -1)
                : RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags));
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        LockOpenFlags openFlags = SystemBoardInstallFileSystem.GetLockOpenFlags(HostBoardInstallPlatform());
        int parentDescriptor = BoardInstallNativeCalls.Open(
            parent,
            openFlags.Directory | openFlags.NoFollow | openFlags.CloseOnExec,
            0);
        // Act
        try
        {
            var exception = Record.Exception(
                () => files.DeleteEntry(parentDescriptor, "file.txt", file, openFlags));
            var error = Assert.IsType<IOException>(exception);
            Assert.Contains("quarantine namespace destination", error.Message, StringComparison.Ordinal);
            Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            _ = BoardInstallNativeCalls.Close(parentDescriptor);
        }

        // Assert
        Assert.Single(Directory.GetFiles(parent, ".oc-fleet-delete-*"));
        Assert.Empty(Directory.GetDirectories(parent, ".oc-fleet-delete-*"));
        Assert.False(File.Exists(file));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteEmptyDirectoryReportsQuarantineNamespaceCreationFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            var result = RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
            if (result == 0
                && string.Equals(oldName, "victim", StringComparison.Ordinal)
                && newName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal)
                && BoardInstallNativeCalls.Fchmod(oldDirectory, 0x140) != 0)
            {
                throw new IOException("fixture parent chmod failed");
            }

            return result;
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        Exception? exception;
        try
        {
            exception = Record.Exception(
                () => files.DeleteEmptyDirectory(parent, parentIdentity, "victim", victimIdentity));
        }
        finally
        {
            File.SetUnixFileMode(
                parent,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot create quarantine namespace", error.Message, StringComparison.Ordinal);
        Assert.Contains("failed to restore", error.Message, StringComparison.Ordinal);
        Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem and owned platform hook.
    [Fact]
    public void DeleteEmptyDirectoryReportsAnUnsafeQuarantineNamespace()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            workspace.PathFor("locks"),
            () => BoardInstallNativeCalls.GetEuid() + 1);
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteEmptyDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("quarantine namespace", error.Message, StringComparison.Ordinal);
        Assert.Contains("not a safe directory", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(victim));
        var leftover = Assert.Single(Directory.GetDirectories(parent, ".oc-fleet-delete-*"));
        Assert.Contains($"quarantine namespace left at {leftover}", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteEmptyDirectoryRestoresTheQuarantineEntryWhenMovingIntoTheNamespaceFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
            oldDirectory != newDirectory
            && oldName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal)
                ? SetError(5, -1)
                : RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags));
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteEmptyDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("exclusive directory rename failed with error 5", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(victim));
        Assert.Empty(Directory.GetDirectories(parent, ".oc-fleet-delete-*"));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteEntryRetainsTheQuarantineNamespaceWhenMovedEntryVerificationFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var nested = Path.Combine(parent, "nested");
        Directory.CreateDirectory(nested);
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (oldDirectory == newDirectory
                || !oldName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
            {
                return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
            }

            var result = RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
            if (result == 0
                && RenameHostAt(newDirectory, newName, newDirectory, "moved-away", 0) != 0)
            {
                throw new IOException("fixture moved-entry tamper failed");
            }

            return result;
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        LockOpenFlags openFlags = SystemBoardInstallFileSystem.GetLockOpenFlags(HostBoardInstallPlatform());
        int parentDescriptor = BoardInstallNativeCalls.Open(
            parent,
            openFlags.Directory | openFlags.NoFollow | openFlags.CloseOnExec,
            0);
        // Act
        try
        {
            var exception = Record.Exception(
                () => files.DeleteEntry(parentDescriptor, "nested", nested, openFlags));
            var error = Assert.IsType<IOException>(exception);
            Assert.Contains("cannot verify moved entry", error.Message, StringComparison.Ordinal);
            Assert.Contains("failed to restore", error.Message, StringComparison.Ordinal);
            Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            _ = BoardInstallNativeCalls.Close(parentDescriptor);
        }

        // Assert
        var quarantine = Assert.Single(Directory.GetDirectories(parent, ".oc-fleet-delete-*"));
        Assert.True(Directory.Exists(Path.Combine(quarantine, "moved-away")));
        Assert.False(Directory.Exists(nested));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteEntryReportsWhenTheMovedEntryIdentityChangesInsideTheNamespace()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var nested = Path.Combine(parent, "nested");
        Directory.CreateDirectory(nested);
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (oldDirectory == newDirectory
                || !oldName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
            {
                return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
            }

            var result = RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
            if (result == 0
                && (RenameHostAt(newDirectory, newName, newDirectory, "original-aside", 0) != 0
                    || BoardInstallNativeCalls.MkdirAt(newDirectory, newName, 0x1C0) != 0))
            {
                throw new IOException("fixture moved-entry replacement failed");
            }

            return result;
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        LockOpenFlags openFlags = SystemBoardInstallFileSystem.GetLockOpenFlags(HostBoardInstallPlatform());
        int parentDescriptor = BoardInstallNativeCalls.Open(
            parent,
            openFlags.Directory | openFlags.NoFollow | openFlags.CloseOnExec,
            0);
        // Act
        try
        {
            var exception = Record.Exception(
                () => files.DeleteEntry(parentDescriptor, "nested", nested, openFlags));
            var error = Assert.IsType<IOException>(exception);
            Assert.Contains("changed", error.Message, StringComparison.Ordinal);
            Assert.Contains("failed to restore", error.Message, StringComparison.Ordinal);
            Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            _ = BoardInstallNativeCalls.Close(parentDescriptor);
        }

        // Assert
        var quarantine = Assert.Single(Directory.GetDirectories(parent, ".oc-fleet-delete-*"));
        Assert.True(Directory.Exists(Path.Combine(quarantine, "original-aside")));
        Assert.Single(Directory.GetDirectories(quarantine, ".oc-fleet-delete-*"));
        Assert.False(Directory.Exists(nested));
    }

    // Test kind: collaboration test with real filesystem and owned native unlink hook.
    [Fact]
    public void DeleteEmptyDirectoryReportsWhenTheQuarantineNamespaceIsReplacedBeforeRemoval()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        var removeFlag = SystemBoardInstallFileSystem.GetRemoveDirectoryFlag(HostBoardInstallPlatform());
        var replaced = false;
        string? replacementPath = null;
        string? replacementIdentity = null;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            workspace.PathFor("locks"),
            null,
            (directory, name, flags) =>
            {
                var result = BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
                if (!replaced
                    && result == 0
                    && flags == removeFlag
                    && name.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
                {
                    replaced = true;
                    string[] namespaces = Directory.GetDirectories(parent, ".oc-fleet-delete-*");
                    if (namespaces.Length != 1)
                    {
                        throw new IOException("fixture expected one quarantine namespace");
                    }

                    replacementPath = namespaces[0];
                    Directory.Move(replacementPath, Path.Combine(parent, "aside"));
                    Directory.CreateDirectory(replacementPath);
                    replacementIdentity = new SystemBoardInstallFileSystem().GetDirectoryIdentity(replacementPath);
                }

                return result;
            });
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteEmptyDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.True(replaced);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("quarantine namespace", error.Message, StringComparison.Ordinal);
        Assert.Contains("changed", error.Message, StringComparison.Ordinal);
        Assert.NotNull(replacementPath);
        Assert.NotNull(replacementIdentity);
        Assert.Equal(
            replacementIdentity,
            new SystemBoardInstallFileSystem().GetDirectoryIdentity(replacementPath));
        Assert.True(Directory.Exists(Path.Combine(parent, "aside")));
    }

    // Test kind: collaboration test with real filesystem and owned native unlink hook.
    [Fact]
    public void DeleteEmptyDirectoryReportsWhenRemovingTheQuarantineNamespaceFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        var removeFlag = SystemBoardInstallFileSystem.GetRemoveDirectoryFlag(HostBoardInstallPlatform());
        var unlinkCalls = 0;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            workspace.PathFor("locks"),
            null,
            (directory, name, flags) =>
            {
                if (flags == removeFlag && name.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
                {
                    unlinkCalls++;
                    if (unlinkCalls == 2)
                    {
                        return SetError(13, -1);
                    }
                }

                return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
            });
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteEmptyDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.Equal(2, unlinkCalls);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot remove quarantine namespace", error.Message, StringComparison.Ordinal);
        Assert.Contains("error 13", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real filesystem and owned native operation hooks.
    [Fact]
    public void DeleteEmptyDirectoryReportsNamespaceCleanupFailureAfterMoveCollision()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        var removeFlag = SystemBoardInstallFileSystem.GetRemoveDirectoryFlag(HostBoardInstallPlatform());
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
            oldDirectory != newDirectory
            && oldName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal)
                ? SetError(17, -1)
                : RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags));
        var files = new SystemBoardInstallFileSystem(
            null,
            rename,
            workspace.PathFor("locks"),
            null,
            (directory, name, flags) =>
                flags == removeFlag && name.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal)
                    ? SetError(13, -1)
                    : BoardInstallNativeCalls.UnlinkAt(directory, name, flags));
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteEmptyDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("quarantine namespace destination", error.Message, StringComparison.Ordinal);
        Assert.Contains("cannot remove quarantine namespace", error.Message, StringComparison.Ordinal);
        Assert.Contains("error 13", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(victim));
    }

    // Test kind: collaboration test with real filesystem and owned native operation hooks.
    [Fact]
    public void DeleteDirectoryRestoresANestedQuarantineWhenTheOriginalNameIsOccupiedBeforeNamespaceCreation()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        var nested = Path.Combine(victim, "nested");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "file.txt"), "content");
        var unlinkFailed = false;
        var restoreAttempted = false;
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (oldName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal)
                && string.Equals(newName, "nested", StringComparison.Ordinal))
            {
                restoreAttempted = true;
                if (BoardInstallNativeCalls.MkdirAt(newDirectory, "nested", 0x1C0) != 0)
                {
                    throw new IOException("fixture occupant creation failed");
                }
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        });
        var files = new SystemBoardInstallFileSystem(
            null,
            rename,
            workspace.PathFor("locks"),
            null,
            (directory, name, flags) =>
            {
                if (!unlinkFailed
                    && flags == 0
                    && name.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
                {
                    unlinkFailed = true;
                    return SetError(13, -1);
                }

                return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
            });
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.True(unlinkFailed);
        Assert.True(restoreAttempted);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("destination is occupied", error.Message, StringComparison.Ordinal);
        Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(nested));
        Assert.Single(Directory.GetDirectories(victim, ".oc-fleet-delete-*"));
    }

    // Test kind: collaboration test with real filesystem and owned native unlink hook.
    [Fact]
    public void DeleteDirectoryRestoresTheQuarantineEntryWhenFinalUnlinkFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        var removeFlag = SystemBoardInstallFileSystem.GetRemoveDirectoryFlag(HostBoardInstallPlatform());
        var unlinkFailed = false;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            workspace.PathFor("locks"),
            null,
            (directory, name, flags) =>
            {
                if (!unlinkFailed
                    && flags == removeFlag
                    && name.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
                {
                    unlinkFailed = true;
                    return SetError(13, -1);
                }

                return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
            });
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.True(unlinkFailed);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot remove directory", error.Message, StringComparison.Ordinal);
        Assert.Contains("error 13", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(victim));
        Assert.Empty(Directory.GetDirectories(parent, ".oc-fleet-delete-*"));
    }

    // Test kind: collaboration test with real filesystem and owned native unlink hook.
    [Fact]
    public void DeleteEmptyDirectoryRestoresTheQuarantineEntryWhenFinalUnlinkFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        var removeFlag = SystemBoardInstallFileSystem.GetRemoveDirectoryFlag(HostBoardInstallPlatform());
        var unlinkFailed = false;
        var files = new SystemBoardInstallFileSystem(
            null,
            null,
            workspace.PathFor("locks"),
            null,
            (directory, name, flags) =>
            {
                if (!unlinkFailed
                    && flags == removeFlag
                    && name.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
                {
                    unlinkFailed = true;
                    return SetError(13, -1);
                }

                return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
            });
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteEmptyDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.True(unlinkFailed);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot remove empty directory", error.Message, StringComparison.Ordinal);
        Assert.Contains("error 13", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(victim));
        Assert.Empty(Directory.GetDirectories(parent, ".oc-fleet-delete-*"));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteEntryRetainsAFileQuarantineWhenNamespaceCreationFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        Directory.CreateDirectory(parent);
        var file = Path.Combine(parent, "file.txt");
        File.WriteAllText(file, "content");
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            var result = RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
            if (result == 0
                && string.Equals(oldName, "file.txt", StringComparison.Ordinal)
                && newName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal)
                && BoardInstallNativeCalls.Fchmod(oldDirectory, 0x140) != 0)
            {
                throw new IOException("fixture parent chmod failed");
            }

            return result;
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        LockOpenFlags openFlags = SystemBoardInstallFileSystem.GetLockOpenFlags(HostBoardInstallPlatform());
        int parentDescriptor = BoardInstallNativeCalls.Open(
            parent,
            openFlags.Directory | openFlags.NoFollow | openFlags.CloseOnExec,
            0);
        // Act
        Exception? exception;
        try
        {
            exception = Record.Exception(
                () => files.DeleteEntry(parentDescriptor, "file.txt", file, openFlags));
        }
        finally
        {
            _ = BoardInstallNativeCalls.Close(parentDescriptor);
            File.SetUnixFileMode(
                parent,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Assert
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot create quarantine namespace", error.Message, StringComparison.Ordinal);
        Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(parent, ".oc-fleet-delete-*"));
        Assert.False(File.Exists(file));
    }

    // Test kind: collaboration test with real filesystem and owned native operation hooks.
    [Fact]
    public void DeleteDirectoryReportsWhenRestoringANestedQuarantineEntryFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(Path.Combine(victim, "nested"));
        var restoreAttempted = false;
        var unlinkFailed = false;
        var removeFlag = SystemBoardInstallFileSystem.GetRemoveDirectoryFlag(HostBoardInstallPlatform());
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (oldName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal)
                && string.Equals(newName, "nested", StringComparison.Ordinal))
            {
                restoreAttempted = true;
                return SetError(5, -1);
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        });
        UnlinkAtCall unlinkAt = (directory, name, flags) =>
        {
            if (!unlinkFailed
                && flags == removeFlag
                && name.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
            {
                unlinkFailed = true;
                return SetError(13, -1);
            }

            return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
        };
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"), null, unlinkAt);
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.True(unlinkFailed);
        Assert.True(restoreAttempted);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("failed to restore", error.Message, StringComparison.Ordinal);
        Assert.Contains("error 5", error.Message, StringComparison.Ordinal);
        Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
        var retained = Directory.GetDirectories(victim, ".oc-fleet-delete-*");
        Assert.Single(retained);
        Assert.False(Directory.Exists(Path.Combine(victim, "nested")));
    }

    // Test kind: collaboration test with real filesystem and owned native operation hooks.
    [Fact]
    public void DeleteDirectoryRetainsANestedQuarantineEntryWhenTheOriginalNameIsOccupiedDuringRestore()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(Path.Combine(victim, "nested"));
        var restoreAttempted = false;
        var unlinkFailed = false;
        var removeFlag = SystemBoardInstallFileSystem.GetRemoveDirectoryFlag(HostBoardInstallPlatform());
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (oldName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal)
                && string.Equals(newName, "nested", StringComparison.Ordinal))
            {
                restoreAttempted = true;
                if (BoardInstallNativeCalls.MkdirAt(newDirectory, "nested", 0x1C0) != 0)
                {
                    throw new IOException("fixture occupant creation failed");
                }
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        });
        UnlinkAtCall unlinkAt = (directory, name, flags) =>
        {
            if (!unlinkFailed
                && flags == removeFlag
                && name.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
            {
                unlinkFailed = true;
                return SetError(13, -1);
            }

            return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
        };
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"), null, unlinkAt);
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.True(unlinkFailed);
        Assert.True(restoreAttempted);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("destination is occupied", error.Message, StringComparison.Ordinal);
        Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Path.Combine(victim, "nested")));
        Assert.Single(Directory.GetDirectories(victim, ".oc-fleet-delete-*"));
    }

    // Test kind: collaboration test with real filesystem and owned native operation hooks.
    [Fact]
    public void DeleteDirectoryReportsANestedQuarantineCollisionWithoutRemovingTheNestedEntry()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        var nested = Path.Combine(victim, "nested");
        Directory.CreateDirectory(nested);
        var collision = false;
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (string.Equals(oldName, "nested", StringComparison.Ordinal)
                && newName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
            {
                collision = true;
                return SetError(17, -1);
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.True(collision);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("quarantine destination", error.Message, StringComparison.Ordinal);
        Assert.Contains("occupied", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(nested));
        Assert.Empty(Directory.GetDirectories(victim, ".oc-fleet-delete-*"));
    }

    // Test kind: collaboration test with real filesystem and owned native operation hooks.
    [Fact]
    public void DeleteDirectoryReportsANestedFileUnlinkFailureAfterQuarantine()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "file.txt"), "content");
        var unlinkFailed = false;
        UnlinkAtCall unlinkAt = (directory, name, flags) =>
        {
            if (!unlinkFailed
                && flags == 0
                && name.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
            {
                unlinkFailed = true;
                return SetError(13, -1);
            }

            return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
        };
        var files = new SystemBoardInstallFileSystem(null, null, workspace.PathFor("locks"), null, unlinkAt);
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.True(unlinkFailed);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot remove file", error.Message, StringComparison.Ordinal);
        Assert.Contains("error 13", error.Message, StringComparison.Ordinal);
        Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
        var quarantine = Assert.Single(Directory.GetDirectories(victim, ".oc-fleet-delete-*"));
        Assert.Single(Directory.GetFiles(quarantine, ".oc-fleet-delete-*"));
        Assert.False(File.Exists(Path.Combine(victim, "file.txt")));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void RunRoutesAFailedBackupMoveVerificationThroughRollbackReporting()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var tampered = false;
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            var result = RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
            if (!tampered
                && result == 0
                && string.Equals(oldName, BoardAppBundle.AppBundleName, StringComparison.Ordinal)
                && string.Equals(newName, BoardAppBundle.AppBundleName, StringComparison.Ordinal))
            {
                tampered = true;
                if (RenameHostAt(newDirectory, newName, newDirectory, "moved-backup", 0) != 0)
                {
                    throw new IOException("fixture backup verification tamper failed");
                }
            }

            return result;
        });
        using var fixture = new AppFixture(rename: rename);
        var installDirectory = fixture.Workspace.PathFor("Applications");
        Directory.CreateDirectory(installDirectory);
        AppFixture.WriteOwnedExistingBundle(installDirectory);

        // Act
        var exception = Record.Exception(
            () => fixture.Run(fixture.Options(install: true, installDirectory: installDirectory)));

        // Assert
        Assert.True(tampered);
        var board = Assert.IsType<BoardException>(exception);
        Assert.Contains("cannot verify backup after move", board.Message, StringComparison.Ordinal);
        Assert.Contains("backup retained at", board.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(installDirectory, BoardAppBundle.AppBundleName)));
        var transaction = Assert.Single(
            Directory.GetDirectories(installDirectory, ".BoardPrototype.app.transaction-*"));
        Assert.True(Directory.Exists(Path.Combine(transaction, "moved-backup", "Contents")));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void TryMoveDirectoryExclusiveReportsAnUnverifiedMoveWhenMovedEntryMetadataCannotBeRead()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var sourceParent = workspace.PathFor("source-parent");
        var destinationParent = workspace.PathFor("destination-parent");
        var source = Path.Combine(sourceParent, "source");
        var destination = Path.Combine(destinationParent, "destination");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destinationParent);
        var tampered = false;
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            var result = RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
            if (!tampered
                && result == 0
                && string.Equals(oldName, "source", StringComparison.Ordinal)
                && string.Equals(newName, "destination", StringComparison.Ordinal))
            {
                tampered = true;
                if (RenameHostAt(newDirectory, newName, newDirectory, "moved-away", 0) != 0)
                {
                    throw new IOException("fixture moved entry tamper failed");
                }
            }

            return result;
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var sourceParentIdentity = files.GetDirectoryIdentity(sourceParent);
        var destinationParentIdentity = files.GetDirectoryIdentity(destinationParent);
        var sourceIdentity = files.GetDirectoryIdentity(source);

        // Act
        var exception = Record.Exception(
            () => files.TryMoveDirectoryExclusive(
                sourceParent,
                sourceParentIdentity,
                "source",
                sourceIdentity,
                destinationParent,
                destinationParentIdentity,
                "destination"));

        // Assert
        Assert.True(tampered);
        var error = Assert.IsType<BoardMoveVerificationException>(exception);
        Assert.Contains("cannot verify moved entry", error.Message, StringComparison.Ordinal);
        Assert.Contains(destination, error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Path.Combine(destinationParent, "moved-away")));
        Assert.False(Directory.Exists(destination));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteDirectoryReportsAFileQuarantineCollisionWithoutRemovingTheFile()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "file.txt"), "content");
        var collision = false;
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (string.Equals(oldName, "file.txt", StringComparison.Ordinal)
                && newName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
            {
                collision = true;
                return SetError(17, -1);
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.True(collision);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot remove file", error.Message, StringComparison.Ordinal);
        Assert.Contains("quarantine destination", error.Message, StringComparison.Ordinal);
        Assert.Contains("occupied", error.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(victim, "file.txt")));
        Assert.Empty(Directory.GetFiles(victim, ".oc-fleet-delete-*"));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteDirectoryReportsWhenNestedQuarantineVerificationFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(Path.Combine(victim, "nested"));
        var tampered = false;
        BoardInstallRename rename = CreateHostHookedRename((oldDirectory, oldName, newDirectory, newName, flags) =>
        {
            if (!tampered
                && string.Equals(oldName, "nested", StringComparison.Ordinal)
                && newName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
            {
                tampered = true;
                var result = RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
                if (result == 0
                    && RenameHostAt(newDirectory, newName, newDirectory, "moved-quarantine", 0) != 0)
                {
                    throw new IOException("fixture nested verification tamper failed");
                }

                return result;
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        });
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.True(tampered);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot verify moved entry", error.Message, StringComparison.Ordinal);
        Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Path.Combine(victim, "moved-quarantine")));
        Assert.Empty(Directory.GetDirectories(victim, ".oc-fleet-delete-*"));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteDirectoryReportsWhenRestoringAReplacedNestedEntryFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        var nestedAside = Path.Combine(victim, "nested-aside");
        Directory.CreateDirectory(Path.Combine(victim, "nested"));
        var state = new NestedReplacementRestoreState(occupyOriginalName: false);
        BoardInstallRename rename = CreateHostHookedRename(state.OnRename);
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.True(state.Replaced);
        Assert.True(state.RestoreAttempted);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("changed", error.Message, StringComparison.Ordinal);
        Assert.Contains("failed to restore", error.Message, StringComparison.Ordinal);
        Assert.Contains("error 5", error.Message, StringComparison.Ordinal);
        Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(nestedAside));
        Assert.Single(Directory.GetDirectories(victim, ".oc-fleet-delete-*"));
        Assert.False(Directory.Exists(Path.Combine(victim, "nested")));
    }

    // Test kind: collaboration test with real filesystem and owned native rename hook.
    [Fact]
    public void DeleteDirectoryRetainsAReplacedNestedEntryWhenOriginalNameIsOccupiedDuringRestore()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        var nestedAside = Path.Combine(victim, "nested-aside");
        Directory.CreateDirectory(Path.Combine(victim, "nested"));
        var state = new NestedReplacementRestoreState(occupyOriginalName: true);
        BoardInstallRename rename = CreateHostHookedRename(state.OnRename);
        var files = new SystemBoardInstallFileSystem(null, rename, workspace.PathFor("locks"));
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.True(state.Replaced);
        Assert.True(state.RestoreAttempted);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("destination is occupied", error.Message, StringComparison.Ordinal);
        Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Path.Combine(victim, "nested")));
        Assert.True(Directory.Exists(nestedAside));
        Assert.Single(Directory.GetDirectories(victim, ".oc-fleet-delete-*"));
    }

    // Test kind: collaboration test with real filesystem and owned native unlink hook.
    [Fact]
    public void DeleteDirectoryRestoresANestedQuarantineAfterAChildRemovalFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var parent = workspace.PathFor("parent");
        var victim = Path.Combine(parent, "victim");
        var nested = Path.Combine(victim, "nested");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "file.txt"), "content");
        var unlinkFailed = false;
        UnlinkAtCall unlinkAt = (directory, name, flags) =>
        {
            if (!unlinkFailed
                && flags == 0
                && name.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
            {
                unlinkFailed = true;
                return SetError(13, -1);
            }

            return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
        };
        var files = new SystemBoardInstallFileSystem(null, null, workspace.PathFor("locks"), null, unlinkAt);
        var parentIdentity = files.GetDirectoryIdentity(parent);
        var victimIdentity = files.GetDirectoryIdentity(victim);

        // Act
        var exception = Record.Exception(
            () => files.DeleteDirectory(parent, parentIdentity, "victim", victimIdentity));

        // Assert
        Assert.True(unlinkFailed);
        var error = Assert.IsType<IOException>(exception);
        Assert.Contains("cannot remove file", error.Message, StringComparison.Ordinal);
        Assert.Contains("error 13", error.Message, StringComparison.Ordinal);
        Assert.Contains("entry retained at", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("failed to restore", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(nested));
        var quarantine = Assert.Single(Directory.GetDirectories(nested, ".oc-fleet-delete-*"));
        Assert.Single(Directory.GetFiles(quarantine, ".oc-fleet-delete-*"));
    }

    private sealed class NestedReplacementState
    {
        public bool Replaced { get; private set; }

        public int OnRename(
            int oldDirectory,
            string oldName,
            int newDirectory,
            string newName,
            uint flags)
        {
            if (!Replaced
                && string.Equals(oldName, "nested", StringComparison.Ordinal)
                && newName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal))
            {
                Replace(oldDirectory);
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        }

        public int OnUnlink(int directory, string name, int flags)
        {
            if (!Replaced
                && flags == SystemBoardInstallFileSystem.GetRemoveDirectoryFlag(HostBoardInstallPlatform())
                && string.Equals(name, "nested", StringComparison.Ordinal))
            {
                Replace(directory);
            }

            return BoardInstallNativeCalls.UnlinkAt(directory, name, flags);
        }

        private void Replace(int directory)
        {
            Replaced = true;
            if (RenameHostAt(directory, "nested", directory, "nested-aside", 0) != 0
                || BoardInstallNativeCalls.MkdirAt(directory, "nested", 0x1C0) != 0)
            {
                throw new IOException("fixture nested replacement failed");
            }
        }
    }

    private sealed class NestedReplacementRestoreState(bool occupyOriginalName)
    {
        public bool Replaced { get; private set; }

        public bool RestoreAttempted { get; private set; }

        public int OnRename(
            int oldDirectory,
            string oldName,
            int newDirectory,
            string newName,
            uint flags)
        {
            if (ShouldReplace(oldName, newName))
            {
                Replace(oldDirectory);
            }
            else if (ShouldRestore(oldName, newName))
            {
                return Restore(oldDirectory, oldName, newDirectory, newName, flags);
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        }

        private bool ShouldReplace(string oldName, string newName) =>
            !Replaced
            && string.Equals(oldName, "nested", StringComparison.Ordinal)
            && newName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal);

        private bool ShouldRestore(string oldName, string newName) =>
            !RestoreAttempted
            && oldName.StartsWith(".oc-fleet-delete-", StringComparison.Ordinal)
            && string.Equals(newName, "nested", StringComparison.Ordinal);

        private void Replace(int directory)
        {
            Replaced = true;
            if (RenameHostAt(directory, "nested", directory, "nested-aside", 0) != 0
                || BoardInstallNativeCalls.MkdirAt(directory, "nested", 0x1C0) != 0)
            {
                throw new IOException("fixture nested replacement failed");
            }
        }

        private int Restore(
            int oldDirectory,
            string oldName,
            int newDirectory,
            string newName,
            uint flags)
        {
            RestoreAttempted = true;
            if (!occupyOriginalName)
            {
                return SetError(5, -1);
            }

            if (BoardInstallNativeCalls.MkdirAt(newDirectory, "nested", 0x1C0) != 0)
            {
                throw new IOException("fixture occupant creation failed");
            }

            return RenameHostAt(oldDirectory, oldName, newDirectory, newName, flags);
        }
    }

    private static string CreateProbeBoard(TestWorkspace workspace)
    {
        var root = workspace.PathFor("root");
        var fleet = Path.Combine(root, ".fleet");
        Directory.CreateDirectory(fleet);
        var boardPath = Path.Combine(fleet, "board.sqlite3");
        using var connection = new SqliteConnection($"Data Source={boardPath};Pooling=False");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE tasks (id TEXT PRIMARY KEY)";
        command.ExecuteNonQuery();
        return root;
    }

    private static BoardInstallPlatform HostBoardInstallPlatform() =>
        OperatingSystem.IsMacOS() ? BoardInstallPlatform.MacOs : BoardInstallPlatform.Linux;

    private static BoardInstallRename CreateHostHookedRename(
        Func<int, string, int, string, uint, int> hook)
    {
        var platform = HostBoardInstallPlatform();
        RenameExclusiveCall unusedRename = (_, _, _) => throw new PlatformNotSupportedException();
        RenameAtExclusiveCall unusedAt = (_, _, _, _, _) => throw new PlatformNotSupportedException();
        MoveFileExCall unusedMove = (_, _, _) => throw new PlatformNotSupportedException();
        return platform == BoardInstallPlatform.MacOs
            ? new BoardInstallRename(
                platform,
                unusedRename,
                unusedAt,
                unusedMove,
                (oldDirectory, oldName, newDirectory, newName, flags) =>
                    hook(oldDirectory, oldName, newDirectory, newName, flags))
            : new BoardInstallRename(
                platform,
                unusedRename,
                (oldDirectory, oldName, newDirectory, newName, flags) =>
                    hook(oldDirectory, oldName, newDirectory, newName, flags),
                unusedMove);
    }

    private static int RenameHostAt(
        int oldDirectory,
        string oldName,
        int newDirectory,
        string newName,
        uint flags) =>
        OperatingSystem.IsMacOS()
            ? BoardInstallNativeCalls.RenameAtExclusiveMacOs(
                oldDirectory,
                oldName,
                newDirectory,
                newName,
                flags)
            : BoardInstallNativeCalls.RenameNoReplaceLinux(
                oldDirectory,
                oldName,
                newDirectory,
                newName,
                flags);

    private static byte[] MetadataBuffer(
        BoardInstallPlatform platform,
        Architecture architecture,
        ulong device,
        ulong inode,
        uint mode,
        uint owner)
    {
        var buffer = new byte[144];
        if (platform == BoardInstallPlatform.MacOs)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0), (uint)device);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), (ushort)mode);
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(8), inode);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16), owner);
            return buffer;
        }

        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(0), device);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(8), inode);
        if (architecture == Architecture.X64)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(24), mode);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(28), owner);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16), mode);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(24), owner);
        }

        return buffer;
    }

    private static bool IsTransactionBackupDestination(string destination) =>
        string.Equals(Path.GetFileName(destination), BoardAppBundle.AppBundleName, StringComparison.Ordinal)
        && Path.GetFileName(Path.GetDirectoryName(destination)!)
            .Contains(".transaction-", StringComparison.Ordinal);

    private static bool IsTransactionBackupSource(string source) =>
        IsTransactionBackupDestination(source);

    internal static string CreateTemporaryApp(TestWorkspace workspace, string name)
    {
        var app = workspace.PathFor(name);
        var macos = Path.Combine(app, "Contents", "MacOS");
        Directory.CreateDirectory(macos);
        File.Copy("/usr/bin/true", Path.Combine(macos, "BoardPrototype"));
        File.Copy("/usr/bin/true", Path.Combine(macos, "nested.dylib"));
        File.WriteAllText(
            Path.Combine(app, "Contents", "Info.plist"),
            BoardAppBundle.CreateInfoPlist(new BoardAppVersion("1.0.0", "1.0.0+abc1234")));
        return app;
    }

    internal static string CreateCertificatePem(string team)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var subject = team.Length == 0
            ? "CN=Apple Development: Developer"
            : $"CN=Apple Development: Developer, OU={team}";
        var request = new CertificateRequest(
            subject,
            key,
            HashAlgorithmName.SHA256);
        using X509Certificate2 certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        return certificate.ExportCertificatePem();
    }

    private static string[] ExpectedDevelopmentIdentities(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Contains(" \"Apple Development", StringComparison.Ordinal)
                && line.EndsWith('"'))
            .Select(line => line[(line.IndexOf('"') + 1)..^1])
            .ToArray();

    private static int SetError(int error, int result)
    {
        Marshal.SetLastPInvokeError(error);
        return result;
    }

    private static bool MoveReal(string source, string destination) =>
        new SystemBoardInstallFileSystem().TryMoveDirectoryExclusive(source, destination);

    private static string ReadSchema(string boardPath)
    {
        using var connection = new SqliteConnection($"Data Source={boardPath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        return ReadSchema(connection);
    }

    private static string ReadSchema(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT type || ':' || name || ':' || COALESCE(sql, '') FROM sqlite_master ORDER BY type, name";
        var builder = new StringBuilder();
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            builder.Append(reader.GetString(0)).Append('\n');
        }

        return builder.ToString();
    }

    private static string DirectorySnapshot(string root)
    {
        var builder = new StringBuilder();
        foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            var entry = Directory.Exists(path) ? "dir" : "file";
            builder.Append(relative).Append(':').Append(entry).Append('\n');
        }

        return builder.ToString();
    }

    private static string? PlistValue(XElement dictionary, string key)
    {
        XElement? keyElement = dictionary.Elements("key")
            .FirstOrDefault(element => element.Value == key);
        return keyElement?.ElementsAfterSelf().FirstOrDefault()?.Value;
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"Could not find OcFleet.slnx above {AppContext.BaseDirectory}.");
    }
}

/// <summary>
/// Required macOS signing gate. The normal hosted suite does not require a
/// signing certificate; the documented filtered gate command sets
/// BOARD_APP_SIGNING_GATE=1 and BOARD_APP_SIGN_IDENTITY to an explicit Apple
/// Development identity hash or common name.
/// </summary>
public sealed class BoardAppSigningGateTests
{
    // Test kind: true external-boundary integration test (required macOS signing gate).
    [Fact]
    public void ExplicitSigningIdentitySignsAndStrictlyVerifiesATemporaryBundle()
    {
        // Arrange
        if (!string.Equals(
                Environment.GetEnvironmentVariable("BOARD_APP_SIGNING_GATE"),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        var selector = Environment.GetEnvironmentVariable("BOARD_APP_SIGN_IDENTITY");
        if (string.IsNullOrWhiteSpace(selector))
        {
            throw new InvalidOperationException(
                "BOARD_APP_SIGN_IDENTITY must name the Apple Development identity hash or common name");
        }

        if (!OperatingSystem.IsMacOS())
        {
            throw new InvalidOperationException(
                "the board app signing gate requires macOS with codesign and security");
        }

        using var workspace = new TestWorkspace();
        var commands = new BoardCommandRunner(new SystemProcessPort());
        var bundle = new BoardAppBundle(
            workspace.Root,
            commands,
            new StringWriter(),
            isMacOs: true,
            new SqliteBoardProbe(new SystemFleetFileSystem()),
            new SystemBoardInstallFileSystem());
        SigningIdentity identity = bundle.ResolveIdentity(selector);
        var app = BoardAppBundleTests.CreateTemporaryApp(workspace, "Signed.app");
        var macos = Path.Combine(app, "Contents", "MacOS");

        // Act
        bundle.SignBundle(app, macos, identity);

        // Assert
        ProcessResult verification = commands.Run(
            ["codesign", "--verify", "--deep", "--strict", app],
            workspace.Root,
            label: "verify signed temporary bundle");
        Assert.Equal(0, verification.ExitCode);
        ProcessResult details = commands.Run(
            ["codesign", "-d", "--verbose=4", app],
            workspace.Root,
            label: "inspect signed temporary bundle");
        var text = $"{details.StdOut}\n{details.StdErr}";
        var authority = BoardAppBundle.ReadHeaderValue(text, "Authority");
        var team = BoardAppBundle.ReadHeaderValue(text, "TeamIdentifier");
        Assert.Contains("Apple Development", authority, StringComparison.Ordinal);
        Assert.Equal(identity.Name, authority);
        Assert.False(string.IsNullOrWhiteSpace(team));
        Assert.Equal(identity.Team, team);
    }
}
