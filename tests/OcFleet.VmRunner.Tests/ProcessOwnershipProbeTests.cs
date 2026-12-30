using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using OcFleet.VmRunner.ReapProbe;
using ProbeProgram = OcFleet.VmRunner.ReapProbe.Program;

namespace OcFleet.VmRunner.Tests;

public sealed class ProcessOwnershipProbeTests
{
    private const string Marker = "OC_FLEET_UI_ISOLATION_RUN=run-a";
    private const string TempPath = "/tmp/oc-fleet-ui-tmp-run-a";
    private const string GuestPath = "/tmp/oc-fleet-ui/run-a";

    // Test kind: state-based unit test for exact, conflicting, duplicate, and absent markers.
    [Theory]
    [InlineData("FOO=bar\0OC_FLEET_UI_ISOLATION_RUN=run-a\0", "Own")]
    [InlineData("OC_FLEET_UI_ISOLATION_RUN=run-b\0", "Foreign")]
    [InlineData("OC_FLEET_UI_ISOLATION_RUN=run-a\0OC_FLEET_UI_ISOLATION_RUN=run-b\0", "Foreign")]
    [InlineData("OC_FLEET_UI_ISOLATION_RUN=run-a-suffix\0", "Foreign")]
    [InlineData("NOTE=OC_FLEET_UI_ISOLATION_RUN=run-a\0", "None")]
    [InlineData("FOO=bar\0", "None")]
    public void ClassifyEnvironmentUsesExactMarkerAndRejectsConflicts(string environment, string expected)
    {
        // Arrange
        Assert.True(ProcessOwnershipProbe.TrySplitNul(Encoding.UTF8.GetBytes(environment), out List<string> entries));

        // Act
        OwnershipState state = ProcessOwnershipProbe.ClassifyEnvironment(entries, Marker);

        // Assert
        Assert.Equal(expected, state.ToString());
    }

    // Test kind: state-based unit test for NUL-delimited metadata parsing.
    [Fact]
    public void TrySplitNulRejectsMissingTerminatorAndSkipsEmptyEntries()
    {
        // Act
        bool valid = ProcessOwnershipProbe.TrySplitNul(Encoding.UTF8.GetBytes("a\0\0bc\0"), out List<string> entries);
        bool invalid = ProcessOwnershipProbe.TrySplitNul(Encoding.UTF8.GetBytes("a\0bc"), out List<string> malformed);
        bool empty = ProcessOwnershipProbe.TrySplitNul([], out List<string> none);

        // Assert
        Assert.True(valid);
        Assert.Equal(["a", "bc"], entries);
        Assert.False(invalid);
        Assert.Empty(malformed);
        Assert.True(empty);
        Assert.Empty(none);
    }

    // Test kind: state-based unit test for metadata state propagation during classification.
    [Fact]
    public void ClassifyPropagatesGoneAndErrorMetadata()
    {
        // Arrange
        var metadata = new FakeMetadata();
        metadata.Environments[1] = ProcessMetadataRead.Gone();
        metadata.Environments[2] = ProcessMetadataRead.Error();
        metadata.Environments[3] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("unterminated"));
        metadata.Environments[4] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("FOO=bar\0"));
        metadata.Arguments[4] = ProcessMetadataRead.Gone();
        metadata.Environments[5] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("FOO=bar\0"));
        metadata.Arguments[5] = ProcessMetadataRead.Error();
        metadata.Environments[6] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("FOO=bar\0"));
        metadata.Arguments[6] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("unterminated"));
        var resolver = new FakePathResolver();

        // Act
        OwnershipState[] states =
        [
            ProcessOwnershipProbe.Classify(1, Marker, TempPath, GuestPath, metadata, resolver),
            ProcessOwnershipProbe.Classify(2, Marker, TempPath, GuestPath, metadata, resolver),
            ProcessOwnershipProbe.Classify(3, Marker, TempPath, GuestPath, metadata, resolver),
            ProcessOwnershipProbe.Classify(4, Marker, TempPath, GuestPath, metadata, resolver),
            ProcessOwnershipProbe.Classify(5, Marker, TempPath, GuestPath, metadata, resolver),
            ProcessOwnershipProbe.Classify(6, Marker, TempPath, GuestPath, metadata, resolver),
        ];

        // Assert
        Assert.Equal(
            [
                OwnershipState.Gone,
                OwnershipState.Error,
                OwnershipState.Error,
                OwnershipState.Gone,
                OwnershipState.Error,
                OwnershipState.Error,
            ],
            states);
        Assert.DoesNotContain(1, metadata.ArgumentReads);
    }

    // Test kind: state-based unit test for marker ownership short-circuit and argv path fallback.
    [Fact]
    public void ClassifyUsesMarkerAndArgvPathOwnership()
    {
        // Arrange
        var metadata = new FakeMetadata();
        metadata.Environments[10] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("OC_FLEET_UI_ISOLATION_RUN=run-a\0"));
        metadata.Environments[11] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("OC_FLEET_UI_ISOLATION_RUN=run-b\0"));
        metadata.Environments[12] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("FOO=bar\0"));
        metadata.Arguments[12] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes($"node\0{TempPath}/profile\0"));
        metadata.Environments[13] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("FOO=bar\0"));
        metadata.Arguments[13] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("node\0/tmp/other\0"));
        var resolver = new FakePathResolver();

        // Act
        OwnershipState[] states =
        [
            ProcessOwnershipProbe.Classify(10, Marker, TempPath, GuestPath, metadata, resolver),
            ProcessOwnershipProbe.Classify(11, Marker, TempPath, GuestPath, metadata, resolver),
            ProcessOwnershipProbe.Classify(12, Marker, TempPath, GuestPath, metadata, resolver),
            ProcessOwnershipProbe.Classify(13, Marker, TempPath, GuestPath, metadata, resolver),
        ];

        // Assert
        Assert.Equal([OwnershipState.Own, OwnershipState.Foreign, OwnershipState.Path, OwnershipState.None], states);
        Assert.DoesNotContain(10, metadata.ArgumentReads);
        Assert.DoesNotContain(11, metadata.ArgumentReads);
    }

    // Test kind: contract test for whole operands, validated options, delimiters, traversal, and aliases.
    [Theory]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a", true)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a/profile", true)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a/", true)]
    [InlineData("/tmp/oc-fleet-ui/run-a", true)]
    [InlineData("/tmp/oc-fleet-ui/run-a/repo", true)]
    [InlineData("--user-data-dir=/tmp/oc-fleet-ui-tmp-run-a/profile", true)]
    [InlineData("--user_data-dir2=/tmp/oc-fleet-ui/run-a", true)]
    [InlineData("/private/tmp/oc-fleet-ui/run-a/repo", true)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a backup", false)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a2", false)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a/../run-b/repo", false)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a/./repo", false)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a//repo", false)]
    [InlineData("relative/oc-fleet-ui-tmp-run-a", false)]
    [InlineData("note=/tmp/oc-fleet-ui-tmp-run-a", false)]
    [InlineData("note:/tmp/oc-fleet-ui-tmp-run-a", false)]
    [InlineData("--= /tmp/oc-fleet-ui-tmp-run-a", false)]
    [InlineData("--1=/tmp/oc-fleet-ui-tmp-run-a", true)]
    [InlineData("--a.b=/tmp/oc-fleet-ui-tmp-run-a", false)]
    [InlineData("--a b=/tmp/oc-fleet-ui-tmp-run-a", false)]
    [InlineData("--a=/tmp/oc-fleet-ui-tmp-run-a backup", false)]
    [InlineData("--a=/tmp/oc-fleet-ui-tmp-run-a/../run-b", false)]
    [InlineData("--a", false)]
    [InlineData("--=/tmp/oc-fleet-ui-tmp-run-a", false)]
    public void MatchesArgumentsEnforcesWholePathsAndValidatedOptions(string argument, bool expected)
    {
        // Arrange
        var resolver = new FakePathResolver();

        // Act
        bool matched = ProcessOwnershipProbe.MatchesArguments([argument], TempPath, GuestPath, resolver);

        // Assert
        Assert.Equal(expected, matched);
    }

    // Test kind: contract test for option parsing after the argument terminator and run path validation.
    [Fact]
    public void MatchesArgumentsStopsOptionParsingAfterDoubleDashAndValidatesPaths()
    {
        // Arrange
        var resolver = new FakePathResolver();

        // Act
        bool afterTerminator = ProcessOwnershipProbe.MatchesArguments(
            ["--", "--user-data-dir=/tmp/oc-fleet-ui-tmp-run-a"], TempPath, GuestPath, resolver);
        bool wholeOperandAfterTerminator = ProcessOwnershipProbe.MatchesArguments(
            ["--", "/tmp/oc-fleet-ui-tmp-run-a/repo"], TempPath, GuestPath, resolver);
        bool relativeRunPath = ProcessOwnershipProbe.MatchesArguments(
            ["/tmp/oc-fleet-ui-tmp-run-a"], "relative", GuestPath, resolver);
        bool onlyGuestMatches = ProcessOwnershipProbe.MatchesArguments(
            ["/tmp/oc-fleet-ui/run-a/repo"], "relative", GuestPath, resolver);
        bool noResolvedPaths = ProcessOwnershipProbe.MatchesArguments(
            ["/tmp/oc-fleet-ui-tmp-run-a"], "relative", "also-relative", resolver);

        // Assert
        Assert.False(afterTerminator);
        Assert.True(wholeOperandAfterTerminator);
        Assert.False(relativeRunPath);
        Assert.True(onlyGuestMatches);
        Assert.False(noResolvedPaths);
    }

    // Test kind: contract test for /private/tmp aliasing and path validation boundaries.
    [Fact]
    public void MatchesArgumentsPreservesPrivateTmpAliasingAndRejectsAmbiguousPaths()
    {
        // Arrange
        var resolver = new SystemPathResolver();

        // Act
        bool alias = ProcessOwnershipProbe.MatchesArguments(
            ["/private/tmp/oc-fleet-ui/run-a/repo"], "/private/tmp/oc-fleet-ui/run-a", "/tmp/other", resolver);
        bool exactAliasRoot = ProcessOwnershipProbe.MatchesArguments(
            ["/tmp/oc-fleet-ui"], "/private/tmp/oc-fleet-ui", "/tmp/other", resolver);
        bool control = ProcessOwnershipProbe.MatchesArguments(
            ["/tmp/oc-fleet-ui-tmp-run-a\n"], TempPath, GuestPath, resolver);
        bool root = ProcessOwnershipProbe.MatchesArguments(["/"], TempPath, GuestPath, resolver);
        bool doubledSlash = ProcessOwnershipProbe.MatchesArguments(
            ["//tmp/oc-fleet-ui-tmp-run-a"], TempPath, GuestPath, resolver);

        // Assert
        Assert.True(alias);
        Assert.True(exactAliasRoot);
        Assert.False(control);
        Assert.False(root);
        Assert.False(doubledSlash);
    }

    // Test kind: state-based unit test for absolute path validation.
    [Theory]
    [InlineData("", false)]
    [InlineData("relative", false)]
    [InlineData("/", false)]
    [InlineData("///", false)]
    [InlineData("/a/../b", false)]
    [InlineData("/a/./b", false)]
    [InlineData("/a//b", false)]
    [InlineData("/a\0b", false)]
    [InlineData("/a/b/", true)]
    [InlineData("/a/b", true)]
    public void TryValidateAbsolutePathAcceptsOnlyUnambiguousAbsolutePaths(string path, bool expected)
    {
        // Act
        bool valid = ProcessOwnershipProbe.TryValidateAbsolutePath(path, out _);

        // Assert
        Assert.Equal(expected, valid);
    }

    // Test kind: state-based unit test for the exact macOS temporary path alias.
    [Fact]
    public void MatchesArgumentsRecognizesExactPrivateTmpAlias()
    {
        // Arrange
        var resolver = new SystemPathResolver(_ => null);

        // Act
        bool matches = ProcessOwnershipProbe.MatchesArguments(["/private/tmp"], "/tmp", "/other", resolver);

        // Assert
        Assert.True(matches);
    }

    // Test kind: state-based unit test for denied path resolution.
    [Fact]
    public void MatchesArgumentsRejectsUnreadableCandidatePath()
    {
        // Arrange
        var resolver = new SystemPathResolver(path => path == "/tmp/run/unknown"
            ? throw new UnauthorizedAccessException()
            : null);

        // Act
        bool matches = ProcessOwnershipProbe.MatchesArguments(["/tmp/run/unknown"], "/tmp/run", "/other", resolver);

        // Assert
        Assert.False(matches);
    }

    // Test kind: contract test for option value extraction boundaries.
    [Fact]
    public void TryExtractOptionValueParsesOnlyValidLongOptions()
    {
        // Act
        bool valid = ProcessOwnershipProbe.TryExtractOptionValue("--user-data-dir=/tmp/x", out string value);
        bool tooShort = ProcessOwnershipProbe.TryExtractOptionValue("--=x", out _);
        bool invalidName = ProcessOwnershipProbe.TryExtractOptionValue("--bad.name=/tmp/x", out _);
        bool invalidFirst = ProcessOwnershipProbe.TryExtractOptionValue("---bad=/tmp/x", out _);
        bool noEquals = ProcessOwnershipProbe.TryExtractOptionValue("--user-data-dir", out _);
        bool notOption = ProcessOwnershipProbe.TryExtractOptionValue("note=/tmp/x", out _);

        // Assert
        Assert.True(valid);
        Assert.Equal("/tmp/x", value);
        Assert.False(tooShort);
        Assert.False(invalidName);
        Assert.False(invalidFirst);
        Assert.False(noEquals);
        Assert.False(notOption);
    }

    // Test kind: true external-boundary integration test for symlink escape rejection.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void MatchesArgumentsRejectsSymlinkEscapesOutsideTheRunDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var runA = workspace.PathFor("run-a");
        var runB = workspace.PathFor("run-b");
        var inside = Path.Combine(runA, "sub");
        Directory.CreateDirectory(inside);
        Directory.CreateDirectory(runB);
        Directory.CreateSymbolicLink(Path.Combine(runA, "escape"), runB);
        Directory.CreateSymbolicLink(Path.Combine(runA, "stay"), inside);
        var resolver = new SystemPathResolver();

        // Act
        bool escaped = ProcessOwnershipProbe.MatchesArguments(
            ["node", Path.Combine(runA, "escape", "repo")], runA, "/tmp/other", resolver);
        bool stayed = ProcessOwnershipProbe.MatchesArguments(
            ["node", Path.Combine(runA, "stay", "repo")], runA, "/tmp/other", resolver);

        // Assert
        Assert.False(escaped);
        Assert.True(stayed);
    }

    // Test kind: state-based unit test for the path resolver's existing, missing, and symlink behavior.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void SystemPathResolverResolvesSymlinksAndContinuesPastMissingSegments()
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
        var resolver = new SystemPathResolver();

        // Act
        string? resolvedLink = resolver.Resolve(link);
        string? missingChild = resolver.Resolve(Path.Combine(link, "missing", "child"));
        string? missingPath = resolver.Resolve(workspace.PathFor("absent"));

        // Assert
        Assert.Equal(resolver.Resolve(target), resolvedLink);
        Assert.Equal(resolver.Resolve(Path.Combine(target, "missing", "child")), missingChild);
        Assert.Equal(resolver.Resolve(workspace.PathFor("absent")), missingPath);
    }

    // Test kind: state-based unit test for resolver error and target handling.
    [Fact]
    public void SystemPathResolverHandlesMissingLinksAndPropagatesLookupFailures()
    {
        // Arrange
        var relativeTarget = new SystemPathResolver(path => path == "/tmp/link" ? "/tmp/target" : null);
        var notFound = new SystemPathResolver(_ => throw new FileNotFoundException("missing"));
        var directoryNotFound = new SystemPathResolver(_ => throw new DirectoryNotFoundException("missing"));
        var ioFailure = new SystemPathResolver(_ => throw new IOException("io"));
        var denied = new SystemPathResolver(_ => throw new UnauthorizedAccessException("denied"));
        var looped = new SystemPathResolver(_ => "/loop");

        // Act
        string? relative = relativeTarget.Resolve("/tmp/link");
        string? missing = notFound.Resolve("/tmp/link");
        string? missingDirectory = directoryNotFound.Resolve("/tmp/link");
        string? failed = ioFailure.Resolve("/tmp/link");
        string? unauthorized = denied.Resolve("/tmp/link");
        string? loop = looped.Resolve("/loop");

        // Assert
        Assert.Equal(Path.GetFullPath("/tmp/target"), relative);
        Assert.Equal("/tmp/link", missing);
        Assert.Equal("/tmp/link", missingDirectory);
        Assert.Null(failed);
        Assert.Null(unauthorized);
        Assert.Null(loop);
    }

    // Test kind: state-based unit test for probe line protocol and input validation.
    [Fact]
    public void RunWritesStatesForValidPidsAndRejectsInvalidInput()
    {
        // Arrange
        var metadata = new FakeMetadata();
        metadata.Environments[7] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("OC_FLEET_UI_ISOLATION_RUN=run-a\0"));
        metadata.Environments[8] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("FOO=bar\0"));
        metadata.Arguments[8] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("node\0/tmp/oc-fleet-ui-tmp-run-a\0"));
        using var output = new StringWriter();

        // Act
        int exit = ProcessOwnershipProbe.Run(
            new StringReader("\n 7 \n8\n"),
            output,
            Marker,
            TempPath,
            GuestPath,
            metadata,
            new FakePathResolver());

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal("7 own\n8 path\n", output.ToString());
    }

    // Test kind: state-based unit test for probe validation and failure exits.
    [Fact]
    public void RunReturnsFailureForInvalidConfigurationInputMetadataAndOutput()
    {
        // Arrange
        var metadata = new FakeMetadata();
        metadata.Environments[1] = ProcessMetadataRead.Error();
        metadata.Environments[2] = ProcessMetadataRead.Gone();
        using var output = new StringWriter();
        using var throwingOutput = new ThrowingWriter();
        using var empty = new StringWriter();

        // Act
        int missingMarker = ProcessOwnershipProbe.Run(new StringReader("1\n"), empty, null, TempPath, GuestPath, metadata);
        int emptyTemp = ProcessOwnershipProbe.Run(new StringReader("1\n"), empty, Marker, null, GuestPath, metadata);
        int emptyGuest = ProcessOwnershipProbe.Run(new StringReader("1\n"), empty, Marker, TempPath, null, metadata);
        int blankInput = ProcessOwnershipProbe.Run(new StringReader(" \n"), empty, Marker, TempPath, GuestPath, metadata);
        int invalidPid = ProcessOwnershipProbe.Run(new StringReader("abc\n"), empty, Marker, TempPath, GuestPath, metadata);
        int zeroPid = ProcessOwnershipProbe.Run(new StringReader("0\n"), empty, Marker, TempPath, GuestPath, metadata);
        int metadataError = ProcessOwnershipProbe.Run(new StringReader("1\n"), empty, Marker, TempPath, GuestPath, metadata);
        int metadataGone = ProcessOwnershipProbe.Run(new StringReader("2\n"), output, Marker, TempPath, GuestPath, metadata);
        int writerFailure = ProcessOwnershipProbe.Run(new StringReader("2\n"), throwingOutput, Marker, TempPath, GuestPath, metadata);

        // Assert
        Assert.Equal(2, missingMarker);
        Assert.Equal(2, emptyTemp);
        Assert.Equal(2, emptyGuest);
        Assert.Equal(0, blankInput);
        Assert.Equal(2, invalidPid);
        Assert.Equal(2, zeroPid);
        Assert.Equal(2, metadataError);
        Assert.Equal(0, metadataGone);
        Assert.Equal("2 gone\n", output.ToString());
        Assert.Equal(2, writerFailure);
    }

    // Test kind: state-based unit test for state names.
    [Fact]
    public void StateNameCoversEveryOwnershipState()
    {
        // Act
        string[] names =
        [
            ProcessOwnershipProbe.StateName(OwnershipState.Own),
            ProcessOwnershipProbe.StateName(OwnershipState.Path),
            ProcessOwnershipProbe.StateName(OwnershipState.Foreign),
            ProcessOwnershipProbe.StateName(OwnershipState.None),
            ProcessOwnershipProbe.StateName(OwnershipState.Gone),
            ProcessOwnershipProbe.StateName(OwnershipState.Error),
        ];

        // Assert
        Assert.Equal(["own", "path", "foreign", "none", "gone", "error"], names);
    }

    // Test kind: state-based unit test for Linux proc metadata adapter states.
    [Fact]
    public void LinuxProcMetadataReadsFilesAndDistinguishesGoneFromErrors()
    {
        // Arrange
        var fileSystem = new FakeProcFileSystem();
        var metadata = new LinuxProcMetadata("/proc", fileSystem);
        fileSystem.ExistingDirectories.Add("/proc/10");
        fileSystem.ExistingDirectories.Add("/proc/11");
        fileSystem.Files["/proc/10/environ"] = Encoding.UTF8.GetBytes("OC_FLEET_UI_ISOLATION_RUN=run-a\0");
        fileSystem.Files["/proc/10/cmdline"] = Encoding.UTF8.GetBytes("node\0");
        fileSystem.Files["/proc/11/environ"] = Encoding.UTF8.GetBytes("FOO=bar\0");
        fileSystem.FileErrors["/proc/11/cmdline"] = new UnauthorizedAccessException("denied");
        fileSystem.DirectoryErrors["/proc/12"] = new DirectoryNotFoundException("gone");
        fileSystem.DirectoryErrors["/proc/13"] = new IOException("io");
        fileSystem.DirectoryErrors["/proc/14"] = new UnauthorizedAccessException("denied");

        // Act
        ProcessMetadataRead environment = metadata.ReadEnvironment(10);
        ProcessMetadataRead arguments = metadata.ReadArguments(10);
        ProcessMetadataRead unreadable = metadata.ReadArguments(11);
        ProcessMetadataRead gone = metadata.ReadEnvironment(12);
        ProcessMetadataRead ioError = metadata.ReadEnvironment(13);
        ProcessMetadataRead denied = metadata.ReadEnvironment(14);

        // Assert
        Assert.Equal(ProcessMetadataState.Available, environment.State);
        Assert.Equal("OC_FLEET_UI_ISOLATION_RUN=run-a\0", Encoding.UTF8.GetString(environment.Data!));
        Assert.Equal("node\0", Encoding.UTF8.GetString(arguments.Data!));
        Assert.Equal(ProcessMetadataState.Error, unreadable.State);
        Assert.Equal(ProcessMetadataState.Gone, gone.State);
        Assert.Equal(ProcessMetadataState.Error, ioError.State);
        Assert.Equal(ProcessMetadataState.Error, denied.State);
    }

    // Test kind: contract test for Linux proc metadata after a racing process exit or directory loss.
    [Fact]
    public void LinuxProcMetadataRechecksDirectoryAfterReadFailure()
    {
        // Arrange
        var fileSystem = new FakeProcFileSystem();
        var metadata = new LinuxProcMetadata("/proc", fileSystem);
        fileSystem.ExistingDirectories.Add("/proc/20");
        fileSystem.FileErrors["/proc/20/environ"] = new IOException("gone");
        fileSystem.RemoveOnVerify.Add("/proc/20");
        fileSystem.ExistingDirectories.Add("/proc/21");
        fileSystem.FileErrors["/proc/21/environ"] = new IOException("denied");
        fileSystem.DirectoryErrorsAfterCount["/proc/21"] = new UnauthorizedAccessException("denied");

        // Act
        ProcessMetadataRead gone = metadata.ReadEnvironment(20);
        ProcessMetadataRead error = metadata.ReadEnvironment(21);

        // Assert
        Assert.Equal(ProcessMetadataState.Gone, gone.State);
        Assert.Equal(ProcessMetadataState.Error, error.State);
    }

    // Test kind: contract test for the real proc filesystem adapter.
    [Fact]
    public void RealProcFileSystemVerifiesDirectoriesAndReadsFiles()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var file = workspace.PathFor("file");
        File.WriteAllBytes(file, [1, 2, 3]);
        var fileSystem = new RealProcFileSystem();

        // Act
        fileSystem.VerifyDirectory(workspace.Root);
        byte[] bytes = fileSystem.ReadFile(file);
        Exception missingDirectory = Record.Exception(() => fileSystem.VerifyDirectory(workspace.PathFor("missing")));

        // Assert
        Assert.Equal([1, 2, 3], bytes);
        Assert.IsType<DirectoryNotFoundException>(missingDirectory);
    }

    // Test kind: state-based unit test for Darwin process-arguments parsing.
    [Fact]
    public void DarwinParseRejectsTruncatedAndMalformedBuffers()
    {
        // Act
        bool shortBuffer = DarwinProcessMetadata.TryParseProcessArguments([1, 2], out _, out _);
        bool negativeArgc = DarwinProcessMetadata.TryParseProcessArguments(BitConverter.GetBytes(-1), out _, out _);
        byte[] noExecTerminator = [1, 0, 0, 0, 65, 66];
        bool missingExec = DarwinProcessMetadata.TryParseProcessArguments(noExecTerminator, out _, out _);
        byte[] missingArg = [1, 0, 0, 0, (byte)'p', 0, 0, (byte)'a'];
        bool missingArgument = DarwinProcessMetadata.TryParseProcessArguments(missingArg, out _, out _);
        byte[] missingEnv = [1, 0, 0, 0, (byte)'p', 0, 0, (byte)'a', 0, (byte)'e'];
        bool missingEnvironment = DarwinProcessMetadata.TryParseProcessArguments(missingEnv, out _, out _);
        byte[] valid = BuildDarwinBuffer(1, ["node"], ["OC_FLEET_UI_ISOLATION_RUN=run-a"]);
        bool parsed = DarwinProcessMetadata.TryParseProcessArguments(valid, out byte[] args, out byte[] env);

        // Assert
        Assert.False(shortBuffer);
        Assert.False(negativeArgc);
        Assert.False(missingExec);
        Assert.False(missingArgument);
        Assert.False(missingEnvironment);
        Assert.True(parsed);
        Assert.Equal("node\0", Encoding.UTF8.GetString(args));
        Assert.Equal("OC_FLEET_UI_ISOLATION_RUN=run-a\0", Encoding.UTF8.GetString(env));
    }

    // Test kind: contract test for Darwin metadata adapter success and syscall failure states.
    [Fact]
    public void DarwinMetadataReadsEnvironmentAndArgumentsAndFailsClosed()
    {
        // Arrange
        byte[] buffer = BuildDarwinBuffer(2, ["node", "/tmp/run-a"], ["OC_FLEET_UI_ISOLATION_RUN=run-a"]);
        var success = new FakeSystemCalls();
        success.SysctlHandlers.Enqueue((IntPtr oldp, ref IntPtr length) =>
        {
            length = (IntPtr)buffer.Length;
            return 0;
        });
        success.SysctlHandlers.Enqueue((IntPtr target, ref IntPtr length) =>
        {
            Marshal.Copy(buffer, 0, target, buffer.Length);
            length = (IntPtr)buffer.Length;
            return 0;
        });
        success.SysctlHandlers.Enqueue((IntPtr oldp, ref IntPtr length) =>
        {
            length = (IntPtr)buffer.Length;
            return 0;
        });
        success.SysctlHandlers.Enqueue((IntPtr target, ref IntPtr length) =>
        {
            Marshal.Copy(buffer, 0, target, buffer.Length);
            length = (IntPtr)buffer.Length;
            return 0;
        });
        var metadata = new DarwinProcessMetadata(success);

        // Act
        ProcessMetadataRead environment = metadata.ReadEnvironment(10);
        ProcessMetadataRead arguments = metadata.ReadArguments(10);

        // Assert
        Assert.Equal("OC_FLEET_UI_ISOLATION_RUN=run-a\0", Encoding.UTF8.GetString(environment.Data!));
        Assert.Equal("node\0/tmp/run-a\0", Encoding.UTF8.GetString(arguments.Data!));
    }

    // Test kind: contract test for Darwin sysctl failures, malformed metadata, and process-existence checks.
    [Fact]
    public void DarwinMetadataFailsClosedForLookupErrorsAndMalformedBuffers()
    {
        // Arrange
        var gone = new FakeSystemCalls { KillResult = -1, LastErrorValue = 3 };
        gone.SysctlHandlers.Enqueue((IntPtr oldp, ref IntPtr length) => -1);
        var existing = new FakeSystemCalls { KillResult = 0 };
        existing.SysctlHandlers.Enqueue((IntPtr oldp, ref IntPtr length) => -1);
        var invalidSize = new FakeSystemCalls { KillResult = 0 };
        invalidSize.SysctlHandlers.Enqueue((IntPtr oldp, ref IntPtr length) =>
        {
            length = IntPtr.Zero;
            return 0;
        });
        var secondFailure = new FakeSystemCalls { KillResult = -1, LastErrorValue = 1 };
        secondFailure.SysctlHandlers.Enqueue((IntPtr oldp, ref IntPtr length) =>
        {
            length = (IntPtr)8;
            return 0;
        });
        secondFailure.SysctlHandlers.Enqueue((IntPtr oldp, ref IntPtr length) => -1);
        var invalidActual = new FakeSystemCalls { KillResult = -1, LastErrorValue = 3 };
        invalidActual.SysctlHandlers.Enqueue((IntPtr oldp, ref IntPtr length) =>
        {
            length = (IntPtr)8;
            return 0;
        });
        invalidActual.SysctlHandlers.Enqueue((IntPtr oldp, ref IntPtr length) =>
        {
            length = (IntPtr)16;
            return 0;
        });
        var malformed = new FakeSystemCalls();
        malformed.SysctlHandlers.Enqueue((IntPtr oldp, ref IntPtr length) =>
        {
            length = (IntPtr)2;
            return 0;
        });
        malformed.SysctlHandlers.Enqueue((IntPtr target, ref IntPtr length) =>
        {
            Marshal.Copy([1, 2], 0, target, 2);
            length = (IntPtr)2;
            return 0;
        });
        var zeroPid = new FakeSystemCalls();
        zeroPid.SysctlHandlers.Enqueue((IntPtr oldp, ref IntPtr length) => -1);

        // Act
        ProcessMetadataRead goneState = new DarwinProcessMetadata(gone).ReadEnvironment(1);
        ProcessMetadataRead existingState = new DarwinProcessMetadata(existing).ReadEnvironment(1);
        ProcessMetadataRead invalidSizeState = new DarwinProcessMetadata(invalidSize).ReadEnvironment(1);
        ProcessMetadataRead secondFailureState = new DarwinProcessMetadata(secondFailure).ReadEnvironment(1);
        ProcessMetadataRead invalidActualState = new DarwinProcessMetadata(invalidActual).ReadEnvironment(1);
        ProcessMetadataRead malformedState = new DarwinProcessMetadata(malformed).ReadEnvironment(1);
        ProcessMetadataRead zeroState = new DarwinProcessMetadata(zeroPid).ReadEnvironment(0);

        // Assert
        Assert.Equal(ProcessMetadataState.Gone, goneState.State);
        Assert.Equal(ProcessMetadataState.Error, existingState.State);
        Assert.Equal(ProcessMetadataState.Error, invalidSizeState.State);
        Assert.Equal(ProcessMetadataState.Error, secondFailureState.State);
        Assert.Equal(ProcessMetadataState.Gone, invalidActualState.State);
        Assert.Equal(ProcessMetadataState.Error, malformedState.State);
        Assert.Equal(ProcessMetadataState.Gone, zeroState.State);
    }

    // Test kind: state-based unit test for libc system call adapter delegates.
    [Fact]
    public void LibcSystemCallsDelegatesBehaviorAndCoversNativeEntryPoints()
    {
        // Arrange
        int[] seenMib = [];
        IntPtr seenLength = IntPtr.Zero;
        var calls = new LibcSystemCalls(
            (int[] name, uint namelen, IntPtr oldp, ref IntPtr oldlenp, IntPtr newp, IntPtr newlen) =>
            {
                seenMib = name;
                seenLength = oldlenp;
                oldlenp = (IntPtr)(namelen + 4);
                return 7;
            },
            (pid, signal) => pid + signal,
            () => 9);
        var defaults = new LibcSystemCalls();

        // Act
        int sysctl = calls.Sysctl([1, 49, 5], 3, IntPtr.Zero, ref seenLength, IntPtr.Zero, IntPtr.Zero);
        int kill = calls.Kill(3, 4);
        int lastError = calls.LastError();
        int defaultKill = defaults.Kill(Environment.ProcessId, 0);
        int defaultLastError = defaults.LastError();

        // Assert
        Assert.Equal(7, sysctl);
        Assert.Equal([1, 49, 5], seenMib);
        Assert.Equal((IntPtr)7, seenLength);
        Assert.Equal(7, kill);
        Assert.Equal(9, lastError);
        Assert.Equal(0, defaultKill);
        Assert.Equal(0, defaultLastError);
    }

    // Test kind: state-based unit test for probe program adapter selection and entry point.
    [Fact]
    public void ProgramRunSelectsAdapterAndMainReturnsFailureWithoutMarker()
    {
        // Arrange
        var metadata = new FakeMetadata();
        metadata.Environments[5] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("OC_FLEET_UI_ISOLATION_RUN=run-a\0"));
        using var output = new StringWriter();
        using var linuxOutput = new StringWriter();
        using var darwinOutput = new StringWriter();
        using var osLinuxOutput = new StringWriter();
        using var forcedOutput = new StringWriter();

        // Act
        int explicitAdapter = ProbeProgram.Run(
            new StringReader("5\n"), output, Marker, TempPath, GuestPath, "/proc", metadata);
        int linux = ProbeProgram.Run(
            new StringReader("\n"), linuxOutput, Marker, TempPath, GuestPath, "/custom-proc", linuxOverride: null, isLinux: () => false);
        int darwin = ProbeProgram.Run(
            new StringReader("\n"), darwinOutput, Marker, TempPath, GuestPath, "/proc", linuxOverride: null, isLinux: () => false);
        int osLinux = ProbeProgram.Run(
            new StringReader("\n"), osLinuxOutput, Marker, TempPath, GuestPath, "/proc", linuxOverride: null, isLinux: () => true);
        int forced = ProbeProgram.Run(
            new StringReader("\n"), forcedOutput, Marker, TempPath, GuestPath, "/proc", linuxOverride: true);
        int main = RunMainWithoutMarker();

        // Assert
        Assert.Equal(0, explicitAdapter);
        Assert.Equal("5 own\n", output.ToString());
        Assert.Equal(0, linux);
        Assert.Equal(string.Empty, linuxOutput.ToString());
        Assert.Equal(0, darwin);
        Assert.Equal(string.Empty, darwinOutput.ToString());
        Assert.Equal(0, osLinux);
        Assert.Equal(0, forced);
        Assert.Equal(2, main);
    }

    // Test kind: state-based unit test for probe payload creation and validation.
    [Fact]
    public void GuestProbePayloadCreatesHashesAndRejectsEmptyFiles()
    {
        // Act
        GuestProbePayload payload = GuestProbePayload.Create([1, 2, 3], [4, 5]);
        Exception emptyDll = Record.Exception(() => GuestProbePayload.CreateFile(GuestProbePayload.DllFileName, []));
        Exception emptyRuntime = Record.Exception(() => GuestProbePayload.Create([1], []));

        // Assert
        Assert.Equal(GuestProbePayload.DllFileName, payload.Dll.Name);
        Assert.Equal(GuestProbePayload.RuntimeConfigFileName, payload.RuntimeConfig.Name);
        Assert.Equal([payload.Dll, payload.RuntimeConfig], payload.Files);
        Assert.Equal(64, payload.Dll.Sha256.Length);
        Assert.Equal(payload.Dll.Sha256.ToLowerInvariant(), payload.Dll.Sha256);
        Assert.IsType<DriverUnavailableException>(emptyDll);
        Assert.IsType<DriverUnavailableException>(emptyRuntime);
    }

    // Test kind: contract test for loading the built probe payload and failing closed on missing or unreadable files.
    [Fact]
    public void GuestProbePayloadLoadsBuiltFilesAndFailsClosedWhenMissingOrUnreadable()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var payloadDirectory = Path.Combine(workspace.Root, GuestProbePayload.ProbeDirectoryName);
        Directory.CreateDirectory(payloadDirectory);
        File.WriteAllBytes(Path.Combine(payloadDirectory, GuestProbePayload.DllFileName), [9, 8]);
        File.WriteAllBytes(Path.Combine(payloadDirectory, GuestProbePayload.RuntimeConfigFileName), [7]);
        var missingDirectory = workspace.PathFor("missing");
        var emptyDirectory = workspace.PathFor("empty");
        Directory.CreateDirectory(Path.Combine(emptyDirectory, GuestProbePayload.ProbeDirectoryName));
        File.WriteAllBytes(Path.Combine(emptyDirectory, GuestProbePayload.ProbeDirectoryName, GuestProbePayload.DllFileName), []);
        File.WriteAllBytes(Path.Combine(emptyDirectory, GuestProbePayload.ProbeDirectoryName, GuestProbePayload.RuntimeConfigFileName), [1]);
        var unreadableDirectory = workspace.PathFor("unreadable");
        Directory.CreateDirectory(Path.Combine(unreadableDirectory, GuestProbePayload.ProbeDirectoryName, GuestProbePayload.DllFileName));
        File.WriteAllBytes(Path.Combine(unreadableDirectory, GuestProbePayload.ProbeDirectoryName, GuestProbePayload.RuntimeConfigFileName), [1]);

        // Act
        GuestProbePayload loaded = GuestProbePayload.Load(workspace.Root);
        GuestProbePayload built = GuestProbePayload.Load();
        Exception missing = Record.Exception(() => GuestProbePayload.Load(missingDirectory));
        Exception empty = Record.Exception(() => GuestProbePayload.Load(emptyDirectory));
        Exception unreadable = Record.Exception(() => GuestProbePayload.Load(unreadableDirectory));

        // Assert
        Assert.Equal([9, 8], loaded.Dll.Content);
        Assert.Equal([7], loaded.RuntimeConfig.Content);
        Assert.NotEmpty(built.Dll.Content);
        Assert.NotEmpty(built.RuntimeConfig.Content);
        Assert.IsType<DriverUnavailableException>(missing);
        Assert.IsType<DriverUnavailableException>(empty);
        Assert.IsType<DriverUnavailableException>(unreadable);
    }

    private static int RunMainWithoutMarker()
    {
        string? savedMarker = Environment.GetEnvironmentVariable("OC_REAP_MARKER");
        try
        {
            Environment.SetEnvironmentVariable("OC_REAP_MARKER", null);
            return ProbeProgram.Main();
        }
        finally
        {
            Environment.SetEnvironmentVariable("OC_REAP_MARKER", savedMarker);
        }
    }

    private static byte[] BuildDarwinBuffer(int argc, string[] arguments, string[] environment)
    {
        using var stream = new MemoryStream();
        stream.Write(BitConverter.GetBytes(argc));
        stream.Write(Encoding.UTF8.GetBytes("/usr/bin/node\0\0"));
        foreach (string argument in arguments)
        {
            stream.Write(Encoding.UTF8.GetBytes(argument));
            stream.WriteByte(0);
        }

        foreach (string entry in environment)
        {
            stream.Write(Encoding.UTF8.GetBytes(entry));
            stream.WriteByte(0);
        }

        return stream.ToArray();
    }

    private sealed class FakeMetadata : IProcessMetadataAdapter
    {
        public Dictionary<int, ProcessMetadataRead> Environments { get; } = [];

        public Dictionary<int, ProcessMetadataRead> Arguments { get; } = [];

        public List<int> ArgumentReads { get; } = [];

        public ProcessMetadataRead ReadEnvironment(int pid) =>
            Environments.TryGetValue(pid, out ProcessMetadataRead value) ? value : ProcessMetadataRead.Gone();

        public ProcessMetadataRead ReadArguments(int pid)
        {
            ArgumentReads.Add(pid);
            return Arguments.TryGetValue(pid, out ProcessMetadataRead value) ? value : ProcessMetadataRead.Gone();
        }
    }

    private sealed class FakePathResolver : IProbePathResolver
    {
        public Dictionary<string, string?> Paths { get; } = [];

        public string? Resolve(string absolutePath) =>
            Paths.TryGetValue(absolutePath, out string? resolved) ? resolved : absolutePath;
    }

    private sealed class FakeProcFileSystem : IProcFileSystem
    {
        public HashSet<string> ExistingDirectories { get; } = [];

        public HashSet<string> RemoveOnVerify { get; } = [];

        public Dictionary<string, byte[]> Files { get; } = [];

        public Dictionary<string, Exception> FileErrors { get; } = [];

        public Dictionary<string, Exception> DirectoryErrors { get; } = [];

        public Dictionary<string, Exception> DirectoryErrorsAfterCount { get; } = [];

        private readonly Dictionary<string, int> _verifyCounts = [];

        public void VerifyDirectory(string path)
        {
            int count = _verifyCounts.GetValueOrDefault(path) + 1;
            _verifyCounts[path] = count;
            if (DirectoryErrors.TryGetValue(path, out Exception? error))
            {
                throw error;
            }

            if (RemoveOnVerify.Contains(path))
            {
                ExistingDirectories.Remove(path);
                throw new DirectoryNotFoundException(path);
            }

            if (count > 1 && DirectoryErrorsAfterCount.TryGetValue(path, out Exception? afterError))
            {
                throw afterError;
            }

            if (!ExistingDirectories.Contains(path))
            {
                throw new DirectoryNotFoundException(path);
            }
        }

        public byte[] ReadFile(string path)
        {
            if (FileErrors.TryGetValue(path, out Exception? error))
            {
                throw error;
            }

            return Files.TryGetValue(path, out byte[]? content)
                ? content
                : throw new FileNotFoundException(path);
        }
    }

    private sealed class FakeSystemCalls : ISystemCalls
    {
        public delegate int SysctlHandler(IntPtr oldp, ref IntPtr oldlenp);

        public Queue<SysctlHandler> SysctlHandlers { get; } = [];

        public int KillResult { get; set; }

        public int LastErrorValue { get; set; }

        public int Sysctl(int[] name, uint namelen, IntPtr oldp, ref IntPtr oldlenp, IntPtr newp, IntPtr newlen) =>
            SysctlHandlers.Dequeue()(oldp, ref oldlenp);

        public int Kill(int pid, int sig) => KillResult;

        public int LastError() => LastErrorValue;
    }

    private sealed class ThrowingWriter : StringWriter
    {
        public override void Write(string? value) => throw new IOException("writer failed");
    }
}
