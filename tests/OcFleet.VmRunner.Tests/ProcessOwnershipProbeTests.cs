using System.Runtime.InteropServices;
using System.Runtime.Versioning;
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
        string[] entries = environment.Split('\0', StringSplitOptions.RemoveEmptyEntries);

        // Act
        OwnershipState state = ProcessOwnershipProbe.ClassifyEnvironment(entries, Marker);

        // Assert
        Assert.Equal(expected, state.ToString());
    }

    // Test kind: state-based unit test for NUL-delimited metadata parsing.
    [Theory]
    [InlineData("a\0\0bc\0", true, new[] { "a", "bc" })]
    [InlineData("a\0bc", false, new string[0])]
    [InlineData("", true, new string[0])]
    public void TrySplitNulRequiresTerminatorAndSkipsEmptyEntries(string data, bool expectedValid, string[] expected)
    {
        // Arrange
        byte[] bytes = Encoding.UTF8.GetBytes(data);

        // Act
        bool valid = ProcessOwnershipProbe.TrySplitNul(bytes, out List<string> entries);

        // Assert
        Assert.Equal(expectedValid, valid);
        Assert.Equal(expected, entries);
    }

    // Test kind: state-based unit test for metadata state propagation during classification.
    [Theory]
    [InlineData("gone", null, "Gone")]
    [InlineData("error", null, "Error")]
    [InlineData("unterminated", null, "Error")]
    [InlineData("FOO=bar\0", "gone", "Gone")]
    [InlineData("FOO=bar\0", "error", "Error")]
    [InlineData("FOO=bar\0", "unterminated", "Error")]
    public void ClassifyPropagatesGoneAndErrorMetadata(string environment, string? arguments, string expected)
    {
        // Arrange
        var metadata = new FakeMetadata();
        metadata.Environments[1] = Read(environment);
        if (arguments is not null)
        {
            metadata.Arguments[1] = Read(arguments);
        }

        // Act
        OwnershipState state = ProcessOwnershipProbe.Classify(1, Marker, TempPath, GuestPath, metadata, new FakePathResolver());

        // Assert
        Assert.Equal(expected, state.ToString());
    }

    // Test kind: state-based unit test for marker ownership and argv path fallback.
    [Theory]
    [InlineData("OC_FLEET_UI_ISOLATION_RUN=run-a\0", "node\0/tmp/other\0", "Own")]
    [InlineData("OC_FLEET_UI_ISOLATION_RUN=run-b\0", "node\0/tmp/oc-fleet-ui-tmp-run-a\0", "Foreign")]
    [InlineData("FOO=bar\0", "node\0/tmp/oc-fleet-ui-tmp-run-a/profile\0", "Path")]
    [InlineData("FOO=bar\0", "node\0/tmp/other\0", "None")]
    public void ClassifyUsesMarkerAndArgvPathOwnership(string environment, string arguments, string expected)
    {
        // Arrange
        var metadata = new FakeMetadata();
        metadata.Environments[10] = Read(environment);
        metadata.Arguments[10] = Read(arguments);

        // Act
        OwnershipState state = ProcessOwnershipProbe.Classify(10, Marker, TempPath, GuestPath, metadata, new FakePathResolver());

        // Assert
        Assert.Equal(expected, state.ToString());
    }

    // Test kind: state-based unit test for the marker short-circuit before argument reads.
    [Theory]
    [InlineData("gone")]
    [InlineData("OC_FLEET_UI_ISOLATION_RUN=run-a\0")]
    [InlineData("OC_FLEET_UI_ISOLATION_RUN=run-b\0")]
    public void ClassifySkipsArgumentsWhenTheEnvironmentDecides(string environment)
    {
        // Arrange
        var metadata = new FakeMetadata();
        metadata.Environments[10] = Read(environment);

        // Act
        ProcessOwnershipProbe.Classify(10, Marker, TempPath, GuestPath, metadata, new FakePathResolver());

        // Assert
        Assert.Empty(metadata.ArgumentReads);
    }

    // Test kind: contract test for whole operands, validated options, delimiters, and traversal.
    [Theory]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a", true)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a/profile", true)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a/", true)]
    [InlineData("/tmp/oc-fleet-ui/run-a", true)]
    [InlineData("/tmp/oc-fleet-ui/run-a/repo", true)]
    [InlineData("--user-data-dir=/tmp/oc-fleet-ui-tmp-run-a/profile", true)]
    [InlineData("--user_data-dir2=/tmp/oc-fleet-ui/run-a", true)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a backup", false)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a2", false)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a/../run-b/repo", false)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a/./repo", false)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a//repo", false)]
    [InlineData("//tmp/oc-fleet-ui-tmp-run-a", false)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a\n", false)]
    [InlineData("/", false)]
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

    // Test kind: contract test for option parsing after the argument terminator.
    [Theory]
    [InlineData("--user-data-dir=/tmp/oc-fleet-ui-tmp-run-a", false)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a/repo", true)]
    public void MatchesArgumentsStopsOptionParsingAfterDoubleDash(string argument, bool expected)
    {
        // Arrange
        var resolver = new FakePathResolver();

        // Act
        bool matched = ProcessOwnershipProbe.MatchesArguments(["--", argument], TempPath, GuestPath, resolver);

        // Assert
        Assert.Equal(expected, matched);
    }

    // Test kind: contract test for run path validation.
    [Theory]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a", "relative", GuestPath, false)]
    [InlineData("/tmp/oc-fleet-ui/run-a/repo", "relative", GuestPath, true)]
    [InlineData("/tmp/oc-fleet-ui-tmp-run-a", "relative", "also-relative", false)]
    public void MatchesArgumentsIgnoresInvalidRunPaths(string argument, string temp, string guest, bool expected)
    {
        // Arrange
        var resolver = new FakePathResolver();

        // Act
        bool matched = ProcessOwnershipProbe.MatchesArguments([argument], temp, guest, resolver);

        // Assert
        Assert.Equal(expected, matched);
    }

    // Test kind: contract test; /private/tmp and /tmp name the same directory only when /tmp links there.
    [Theory]
    [InlineData("/private/tmp", "/private/tmp/oc-fleet-ui/run-a/repo", GuestPath, true)]
    [InlineData(null, "/private/tmp/oc-fleet-ui/run-a/repo", GuestPath, false)]
    [InlineData("/private/tmp", "/tmp/oc-fleet-ui", "/private/tmp/oc-fleet-ui", true)]
    [InlineData(null, "/tmp/oc-fleet-ui", "/private/tmp/oc-fleet-ui", false)]
    [UnsupportedOSPlatform("windows")]
    public void MatchesArgumentsAliasesPrivateTmpOnlyThroughTheTmpLink(
        string? tmpTarget, string argument, string guest, bool expected)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var resolver = new SystemPathResolver(path => path == "/tmp" ? tmpTarget : null);

        // Act
        bool matched = ProcessOwnershipProbe.MatchesArguments([argument], "/tmp/other", guest, resolver);

        // Assert
        Assert.Equal(expected, matched);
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
    [Theory]
    [InlineData("--user-data-dir=/tmp/x", true, "/tmp/x")]
    [InlineData("--=x", false, "")]
    [InlineData("--bad.name=/tmp/x", false, "")]
    [InlineData("---bad=/tmp/x", false, "")]
    [InlineData("--user-data-dir", false, "")]
    [InlineData("note=/tmp/x", false, "")]
    public void TryExtractOptionValueParsesOnlyValidLongOptions(string argument, bool expected, string expectedValue)
    {
        // Act
        bool extracted = ProcessOwnershipProbe.TryExtractOptionValue(argument, out string value);

        // Assert
        Assert.Equal(expected, extracted);
        Assert.Equal(expectedValue, value);
    }

    // Test kind: true external-boundary integration test for symlink escape rejection.
    [Theory]
    [InlineData("escape", false)]
    [InlineData("stay", true)]
    [UnsupportedOSPlatform("windows")]
    public void MatchesArgumentsRejectsSymlinkEscapesOutsideTheRunDirectory(string link, bool expected)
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
        bool matched = ProcessOwnershipProbe.MatchesArguments(
            ["node", Path.Combine(runA, link, "repo")], runA, "/tmp/other", resolver);

        // Assert
        Assert.Equal(expected, matched);
    }

    // Test kind: state-based unit test for the path resolver's symlink and missing-segment behavior.
    [Theory]
    [InlineData("link", "target")]
    [InlineData("link/missing/child", "target/missing/child")]
    [InlineData("absent", "absent")]
    [UnsupportedOSPlatform("windows")]
    public void SystemPathResolverResolvesSymlinksAndContinuesPastMissingSegments(string path, string equivalent)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var target = workspace.PathFor("target");
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(workspace.PathFor("link"), target);
        var resolver = new SystemPathResolver();
        var suffix = Path.Combine(Path.GetFileName(workspace.Root), equivalent);

        // Act
        string? resolved = resolver.Resolve(workspace.PathFor(path));

        // Assert
        Assert.EndsWith("/" + suffix, resolved, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for resolver target handling and lookup failures.
    [Theory]
    [InlineData("target", "/tmp/link", "/tmp/target")]
    [InlineData("file-not-found", "/tmp/link", "/tmp/link")]
    [InlineData("directory-not-found", "/tmp/link", "/tmp/link")]
    [InlineData("io", "/tmp/link", null)]
    [InlineData("denied", "/tmp/link", null)]
    [InlineData("loop", "/loop", null)]
    public void SystemPathResolverHandlesMissingLinksAndPropagatesLookupFailures(string lookup, string path, string? expected)
    {
        // Arrange
        var resolver = new SystemPathResolver(candidate => lookup switch
        {
            "target" => candidate == "/tmp/link" ? "/tmp/target" : null,
            "file-not-found" => throw new FileNotFoundException("missing"),
            "directory-not-found" => throw new DirectoryNotFoundException("missing"),
            "io" => throw new IOException("io"),
            "denied" => throw new UnauthorizedAccessException("denied"),
            _ => "/loop",
        });

        // Act
        string? resolved = resolver.Resolve(path);

        // Assert
        Assert.Equal(expected is null ? null : Path.GetFullPath(expected), resolved);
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
    [Theory]
    [InlineData(null, TempPath, GuestPath, "1\n", 2, "")]
    [InlineData(Marker, null, GuestPath, "1\n", 2, "")]
    [InlineData(Marker, TempPath, null, "1\n", 2, "")]
    [InlineData(Marker, TempPath, GuestPath, " \n", 0, "")]
    [InlineData(Marker, TempPath, GuestPath, "abc\n", 2, "")]
    [InlineData(Marker, TempPath, GuestPath, "0\n", 2, "")]
    [InlineData(Marker, TempPath, GuestPath, "1\n", 2, "")]
    [InlineData(Marker, TempPath, GuestPath, "2\n", 0, "2 gone\n")]
    public void RunValidatesConfigurationInputAndMetadata(
        string? marker, string? temp, string? guest, string input, int expectedExit, string expectedOutput)
    {
        // Arrange
        var metadata = new FakeMetadata();
        metadata.Environments[1] = ProcessMetadataRead.Error();
        metadata.Environments[2] = ProcessMetadataRead.Gone();
        using var output = new StringWriter();

        // Act
        int exit = ProcessOwnershipProbe.Run(new StringReader(input), output, marker, temp, guest, metadata);

        // Assert
        Assert.Equal(expectedExit, exit);
        Assert.Equal(expectedOutput, output.ToString());
    }

    // Test kind: state-based unit test for a failing result writer.
    [Fact]
    public void RunReturnsFailureWhenTheOutputCannotBeWritten()
    {
        // Arrange
        var metadata = new FakeMetadata();
        using var output = new ThrowingWriter();

        // Act
        int exit = ProcessOwnershipProbe.Run(new StringReader("2\n"), output, Marker, TempPath, GuestPath, metadata);

        // Assert
        Assert.Equal(2, exit);
    }

    // Test kind: state-based unit test for state names.
    [Theory]
    [InlineData("Own", "own")]
    [InlineData("Path", "path")]
    [InlineData("Foreign", "foreign")]
    [InlineData("None", "none")]
    [InlineData("Gone", "gone")]
    [InlineData("Error", "error")]
    public void StateNameCoversEveryOwnershipState(string state, string expected)
    {
        // Arrange
        OwnershipState value = Enum.Parse<OwnershipState>(state);

        // Act
        string name = ProcessOwnershipProbe.StateName(value);

        // Assert
        Assert.Equal(expected, name);
    }

    // Test kind: state-based unit test for Linux proc metadata adapter states.
    [Theory]
    [InlineData(10, false, "Available", "OC_FLEET_UI_ISOLATION_RUN=run-a\0")]
    [InlineData(10, true, "Available", "node\0")]
    [InlineData(11, true, "Error", null)]
    [InlineData(12, false, "Gone", null)]
    [InlineData(13, false, "Error", null)]
    [InlineData(14, false, "Error", null)]
    public void LinuxProcMetadataReadsFilesAndDistinguishesGoneFromErrors(
        int pid, bool arguments, string expectedState, string? expectedData)
    {
        // Arrange
        var fileSystem = new FakeProcFileSystem();
        var metadata = new LinuxProcMetadata("/proc", fileSystem);
        fileSystem.ExistingDirectories.Add("/proc/10");
        fileSystem.ExistingDirectories.Add("/proc/11");
        fileSystem.Files["/proc/10/environ"] = Encoding.UTF8.GetBytes("OC_FLEET_UI_ISOLATION_RUN=run-a\0");
        fileSystem.Files["/proc/10/cmdline"] = Encoding.UTF8.GetBytes("node\0");
        fileSystem.FileErrors["/proc/11/cmdline"] = new UnauthorizedAccessException("denied");
        fileSystem.DirectoryErrors["/proc/12"] = new DirectoryNotFoundException("gone");
        fileSystem.DirectoryErrors["/proc/13"] = new IOException("io");
        fileSystem.DirectoryErrors["/proc/14"] = new UnauthorizedAccessException("denied");

        // Act
        ProcessMetadataRead read = arguments ? metadata.ReadArguments(pid) : metadata.ReadEnvironment(pid);

        // Assert
        Assert.Equal(expectedState, read.State.ToString());
        Assert.Equal(expectedData, read.Data is null ? null : Encoding.UTF8.GetString(read.Data));
    }

    // Test kind: contract test for Linux proc metadata after a racing process exit or directory loss.
    [Theory]
    [InlineData(20, "Gone")]
    [InlineData(21, "Error")]
    public void LinuxProcMetadataRechecksDirectoryAfterReadFailure(int pid, string expected)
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
        ProcessMetadataRead read = metadata.ReadEnvironment(pid);

        // Assert
        Assert.Equal(expected, read.State.ToString());
    }

    // Test kind: contract test for reading a file through the real proc filesystem adapter.
    [Fact]
    public void RealProcFileSystemReadsFiles()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var file = workspace.PathFor("file");
        File.WriteAllBytes(file, [1, 2, 3]);
        var fileSystem = new RealProcFileSystem();

        // Act
        byte[] bytes = fileSystem.ReadFile(file);

        // Assert
        Assert.Equal([1, 2, 3], bytes);
    }

    // Test kind: contract test for directory verification through the real proc filesystem adapter.
    [Theory]
    [InlineData(".", null)]
    [InlineData("missing", typeof(DirectoryNotFoundException))]
    public void RealProcFileSystemVerifiesDirectories(string name, Type? expected)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var fileSystem = new RealProcFileSystem();

        // Act
        Exception? failure = Record.Exception(() => fileSystem.VerifyDirectory(workspace.PathFor(name)));

        // Assert
        Assert.Equal(expected, failure?.GetType());
    }

    // Test kind: state-based unit test for rejected Darwin process-arguments buffers.
    [Theory]
    [InlineData(new byte[] { 1, 2 })]
    [InlineData(new byte[] { 255, 255, 255, 255 })]
    [InlineData(new byte[] { 1, 0, 0, 0, 65, 66 })]
    [InlineData(new byte[] { 1, 0, 0, 0, 112, 0, 0, 97 })]
    [InlineData(new byte[] { 1, 0, 0, 0, 112, 0, 0, 97, 0, 101 })]
    public void DarwinParseRejectsTruncatedAndMalformedBuffers(byte[] buffer)
    {
        // Act
        bool parsed = DarwinProcessMetadata.TryParseProcessArguments(buffer, out _, out _);

        // Assert
        Assert.False(parsed);
    }

    // Test kind: state-based unit test for Darwin process-arguments parsing.
    [Fact]
    public void DarwinParseSeparatesArgumentsFromEnvironment()
    {
        // Arrange
        byte[] buffer = BuildDarwinBuffer(1, ["node"], ["OC_FLEET_UI_ISOLATION_RUN=run-a"]);

        // Act
        bool parsed = DarwinProcessMetadata.TryParseProcessArguments(buffer, out byte[] args, out byte[] env);

        // Assert
        Assert.True(parsed);
        Assert.Equal("node\0", Encoding.UTF8.GetString(args));
        Assert.Equal("OC_FLEET_UI_ISOLATION_RUN=run-a\0", Encoding.UTF8.GetString(env));
    }

    // Test kind: contract test for Darwin metadata adapter reads.
    [Theory]
    [InlineData(false, "OC_FLEET_UI_ISOLATION_RUN=run-a\0")]
    [InlineData(true, "node\0/tmp/run-a\0")]
    public void DarwinMetadataReadsEnvironmentAndArguments(bool arguments, string expected)
    {
        // Arrange
        byte[] buffer = BuildDarwinBuffer(2, ["node", "/tmp/run-a"], ["OC_FLEET_UI_ISOLATION_RUN=run-a"]);
        var system = new FakeSystemCalls();
        system.SysctlHandlers.Enqueue(Size(buffer.Length));
        system.SysctlHandlers.Enqueue(Copy(buffer));
        var metadata = new DarwinProcessMetadata(system);

        // Act
        ProcessMetadataRead read = arguments ? metadata.ReadArguments(10) : metadata.ReadEnvironment(10);

        // Assert
        Assert.Equal(expected, Encoding.UTF8.GetString(read.Data!));
    }

    // Test kind: contract test for Darwin sysctl failures, malformed metadata, and process-existence checks.
    [Theory]
    [InlineData("lookup-failed-process-gone", 1, "Gone")]
    [InlineData("lookup-failed-process-exists", 1, "Error")]
    [InlineData("empty-size", 1, "Error")]
    [InlineData("read-failed-process-exists", 1, "Error")]
    [InlineData("grown-size-process-gone", 1, "Gone")]
    [InlineData("malformed", 1, "Error")]
    [InlineData("invalid-pid", 0, "Gone")]
    public void DarwinMetadataFailsClosedForLookupErrorsAndMalformedBuffers(string scenario, int pid, string expected)
    {
        // Arrange
        var system = DarwinFailure(scenario);
        var metadata = new DarwinProcessMetadata(system);

        // Act
        ProcessMetadataRead read = metadata.ReadEnvironment(pid);

        // Assert
        Assert.Equal(expected, read.State.ToString());
    }

    // Test kind: state-based unit test for the libc sysctl delegate.
    [Fact]
    public void LibcSystemCallsForwardsSysctlArguments()
    {
        // Arrange
        int[] seenMib = [];
        IntPtr seenLength = IntPtr.Zero;
        IntPtr length = IntPtr.Zero;
        var calls = new LibcSystemCalls(
            (int[] name, uint namelen, IntPtr oldp, ref IntPtr oldlenp, IntPtr newp, IntPtr newlen) =>
            {
                seenMib = name;
                seenLength = (IntPtr)namelen;
                oldlenp = (IntPtr)(namelen + 4);
                return 7;
            });

        // Act
        int result = calls.Sysctl([1, 49, 5], 3, IntPtr.Zero, ref length, IntPtr.Zero, IntPtr.Zero);

        // Assert
        Assert.Equal(7, result);
        Assert.Equal([1, 49, 5], seenMib);
        Assert.Equal((IntPtr)3, seenLength);
        Assert.Equal((IntPtr)7, length);
    }

    // Test kind: state-based unit test for the injected libc kill delegate.
    [Fact]
    public void LibcSystemCallsForwardsKill()
    {
        // Arrange
        var calls = new LibcSystemCalls(kill: (pid, signal) => pid + signal);

        // Act
        int result = calls.Kill(3, 4);

        // Assert
        Assert.Equal(7, result);
    }

    // Test kind: state-based unit test for the injected last-error delegate.
    [Fact]
    public void LibcSystemCallsForwardsLastError()
    {
        // Arrange
        var calls = new LibcSystemCalls(lastError: () => 9);

        // Act
        int error = calls.LastError();

        // Assert
        Assert.Equal(9, error);
    }

    // Test kind: true external-boundary integration test for the native POSIX kill entry point.
    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void LibcSystemCallsProbesTheCurrentProcessWithNativeKill()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var calls = new LibcSystemCalls();

        // Act
        int result = calls.Kill(Environment.ProcessId, 0);

        // Assert
        Assert.Equal(0, result);
    }

    // Test kind: state-based unit test for probe program use of an explicit adapter.
    [Fact]
    public void ProgramRunUsesTheSuppliedAdapter()
    {
        // Arrange
        var metadata = new FakeMetadata();
        metadata.Environments[5] = ProcessMetadataRead.Available(Encoding.UTF8.GetBytes("OC_FLEET_UI_ISOLATION_RUN=run-a\0"));
        using var output = new StringWriter();

        // Act
        int exit = ProbeProgram.Run(new StringReader("5\n"), output, Marker, TempPath, GuestPath, "/proc", metadata);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal("5 own\n", output.ToString());
    }

    // Test kind: state-based unit test for probe program adapter selection.
    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData(true, false)]
    public void ProgramRunSelectsAnAdapter(bool? linuxOverride, bool isLinux)
    {
        // Arrange
        using var output = new StringWriter();

        // Act
        int exit = ProbeProgram.Run(
            new StringReader("\n"), output, Marker, TempPath, GuestPath, "/proc", linuxOverride: linuxOverride, isLinux: () => isLinux);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, output.ToString());
    }

    // Test kind: state-based unit test for the probe entry point without a marker.
    [Fact]
    public void ProgramMainReturnsFailureWithoutMarker()
    {
        // Act
        int exit = RunMainWithoutMarker();

        // Assert
        Assert.Equal(2, exit);
    }

    // Test kind: state-based unit test for probe payload creation.
    [Fact]
    public void GuestProbePayloadCreatesHashedFiles()
    {
        // Act
        GuestProbePayload payload = GuestProbePayload.Create([1, 2, 3], [4, 5]);

        // Assert
        Assert.Equal(GuestProbePayload.DllFileName, payload.Dll.Name);
        Assert.Equal(GuestProbePayload.RuntimeConfigFileName, payload.RuntimeConfig.Name);
        Assert.Equal([payload.Dll, payload.RuntimeConfig], payload.Files);
        Assert.Equal(64, payload.Dll.Sha256.Length);
        Assert.Equal(payload.Dll.Sha256.ToLowerInvariant(), payload.Dll.Sha256);
    }

    // Test kind: state-based unit test for probe payload validation.
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void GuestProbePayloadRejectsEmptyFiles(int dllLength, int runtimeLength)
    {
        // Act
        Exception? failure = Record.Exception(() => GuestProbePayload.Create(new byte[dllLength], new byte[runtimeLength]));

        // Assert
        Assert.IsType<DriverUnavailableException>(failure);
    }

    // Test kind: contract test for loading a probe payload from a directory.
    [Fact]
    public void GuestProbePayloadLoadsFiles()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var payloadDirectory = Path.Combine(workspace.Root, GuestProbePayload.ProbeDirectoryName);
        Directory.CreateDirectory(payloadDirectory);
        File.WriteAllBytes(Path.Combine(payloadDirectory, GuestProbePayload.DllFileName), [9, 8]);
        File.WriteAllBytes(Path.Combine(payloadDirectory, GuestProbePayload.RuntimeConfigFileName), [7]);

        // Act
        GuestProbePayload loaded = GuestProbePayload.Load(workspace.Root);

        // Assert
        Assert.Equal([9, 8], loaded.Dll.Content);
        Assert.Equal([7], loaded.RuntimeConfig.Content);
    }

    // Test kind: contract test for loading the built probe payload.
    [Fact]
    public void GuestProbePayloadLoadsBuiltFiles()
    {
        // Act
        GuestProbePayload built = GuestProbePayload.Load();

        // Assert
        Assert.NotEmpty(built.Dll.Content);
        Assert.NotEmpty(built.RuntimeConfig.Content);
    }

    // Test kind: contract test for failing closed on a missing, empty, or unreadable probe payload.
    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("unreadable")]
    public void GuestProbePayloadFailsClosedForUnusableFiles(string scenario)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var directory = Path.Combine(workspace.Root, GuestProbePayload.ProbeDirectoryName);
        if (scenario == "empty")
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, GuestProbePayload.DllFileName), []);
            File.WriteAllBytes(Path.Combine(directory, GuestProbePayload.RuntimeConfigFileName), [1]);
        }
        else if (scenario == "unreadable")
        {
            Directory.CreateDirectory(Path.Combine(directory, GuestProbePayload.DllFileName));
            File.WriteAllBytes(Path.Combine(directory, GuestProbePayload.RuntimeConfigFileName), [1]);
        }

        // Act
        Exception? failure = Record.Exception(() => GuestProbePayload.Load(workspace.Root));

        // Assert
        Assert.IsType<DriverUnavailableException>(failure);
    }

    private static ProcessMetadataRead Read(string value) => value switch
    {
        "gone" => ProcessMetadataRead.Gone(),
        "error" => ProcessMetadataRead.Error(),
        _ => ProcessMetadataRead.Available(Encoding.UTF8.GetBytes(value)),
    };

    private static FakeSystemCalls.SysctlHandler Size(int size) =>
        (IntPtr oldp, ref IntPtr length) =>
        {
            length = size;
            return 0;
        };

    private static FakeSystemCalls.SysctlHandler Copy(byte[] buffer) =>
        (IntPtr target, ref IntPtr length) =>
        {
            Marshal.Copy(buffer, 0, target, buffer.Length);
            length = buffer.Length;
            return 0;
        };

    private static FakeSystemCalls DarwinFailure(string scenario)
    {
        FakeSystemCalls.SysctlHandler fail = (IntPtr oldp, ref IntPtr length) => -1;
        var processGone = scenario.EndsWith("process-gone", StringComparison.Ordinal);
        var system = new FakeSystemCalls { KillResult = processGone ? -1 : 0, LastErrorValue = processGone ? 3 : 0 };
        FakeSystemCalls.SysctlHandler[] handlers = scenario switch
        {
            "empty-size" => [Size(0)],
            "read-failed-process-exists" => [Size(8), fail],
            "grown-size-process-gone" => [Size(8), Size(16)],
            "malformed" => [Size(2), Copy([1, 2])],
            _ => [fail],
        };
        foreach (FakeSystemCalls.SysctlHandler handler in handlers)
        {
            system.SysctlHandlers.Enqueue(handler);
        }

        return system;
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
