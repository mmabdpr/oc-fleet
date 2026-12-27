using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OcFleet.VmRunner.Tests;

public sealed class BoardPackageTests
{
    private sealed class PackageFixture : IDisposable
    {
        public TestWorkspace Workspace { get; } = new();
        public FakeProcessPort Process { get; } = new();
        public FakeWaiter Waiter { get; } = new();
        public FakeClock Clock { get; } = new();
        public FakeHostGuard Guard { get; } = new();
        public StringWriter Output { get; } = new();
        public List<string> PublishedRids { get; } = [];
        public string DefaultVersion { get; set; } = "1.2.3";
        public bool WritePluginVersion { get; set; } = true;
        public bool CreateExecutable { get; set; } = true;
        public string PluginVersionJson { get; set; } = "{\"version\":\"1.2.3\"}";
        public bool GitHeadFails { get; set; }
        public string GitHeadOutput { get; set; } = "abc123\n";
        public string GitStatusOutput { get; set; } = "";
        public string GitLogOutput { get; set; } = "1700000000\n";
        public bool GitLogFails { get; set; }
        public bool GitLogUnavailable { get; set; }
        public int SmokeLaunchCount { get; private set; }

        public PackageFixture()
        {
            if (WritePluginVersion)
            {
                Directory.CreateDirectory(Workspace.PathFor("plugin"));
                File.WriteAllText(Workspace.PathFor("plugin/package.json"), PluginVersionJson);
            }

            Process.RunHandler = HandleRun;
            Process.StartHandler = HandleStart;
        }

        public string OutputDirectory => Workspace.PathFor("dist");

        public BoardPackage Build(string? hostRid = "osx-arm64") => new(
            Workspace.Root,
            new BoardCommandRunner(Process),
            new BoardAppLauncher(Process, Waiter, Clock, pollAttempts: 3),
            Guard,
            Output,
            hostRid);

        public PackageOptions Options(
            string? version = null,
            string? rids = "osx-arm64",
            string? outputDirectory = null,
            long? epoch = 1700000000,
            bool verify = false,
            bool smoke = false) =>
            new(version, rids, outputDirectory ?? OutputDirectory, epoch, verify, smoke);

        public string ManifestPath(string version = "1.2.3") =>
            Path.Combine(OutputDirectory, $"oc-fleet-board-{version}-manifest.json");

        public string ChecksumsPath(string version = "1.2.3") =>
            Path.Combine(OutputDirectory, $"oc-fleet-board-{version}-SHA256SUMS");

        private ProcessResult HandleRun(ProcessRequest request)
        {
            if (request.FileName == "git")
            {
                return HandleGitRun(request);
            }

            if (request.FileName == "dotnet" && IsCommand(request.Arguments, "publish"))
            {
                return HandlePublishRun(request);
            }

            return new ProcessResult(0, [], []);
        }

        private ProcessResult HandleGitRun(ProcessRequest request)
        {
            IReadOnlyList<string> args = request.Arguments;
            if (IsCommand(args, "rev-parse"))
            {
                if (GitHeadFails)
                {
                    return new ProcessResult(1, [], Encoding.UTF8.GetBytes("not a repo"));
                }

                return new ProcessResult(0, Encoding.UTF8.GetBytes(GitHeadOutput), []);
            }

            if (IsCommand(args, "status"))
            {
                return new ProcessResult(0, Encoding.UTF8.GetBytes(GitStatusOutput), []);
            }

            if (IsCommand(args, "log"))
            {
                if (GitLogUnavailable)
                {
                    throw new ProcessUnavailableException("git is unavailable");
                }

                if (GitLogFails)
                {
                    return new ProcessResult(1, [], []);
                }

                return new ProcessResult(0, Encoding.UTF8.GetBytes(GitLogOutput), []);
            }

            return new ProcessResult(0, [], []);
        }

        private ProcessResult HandlePublishRun(ProcessRequest request)
        {
            var args = request.Arguments.ToList();
            var ridIndex = args.IndexOf("-r");
            var rid = args[ridIndex + 1];
            var outputIndex = args.IndexOf("-o");
            var destination = args[outputIndex + 1];
            PublishedRids.Add(rid);
            Directory.CreateDirectory(destination);
            if (!CreateExecutable)
            {
                return new ProcessResult(0, [], []);
            }

            if (rid.StartsWith("win-", StringComparison.Ordinal))
            {
                File.WriteAllText(Path.Combine(destination, "BoardPrototype.exe"), "exe");
                File.WriteAllText(Path.Combine(destination, "createdump.exe"), "dump");
                File.WriteAllText(Path.Combine(destination, "readme.txt"), "readme");
            }
            else
            {
                File.WriteAllText(Path.Combine(destination, "BoardPrototype"), "exe");
                File.WriteAllText(Path.Combine(destination, "createdump"), "dump");
                File.WriteAllText(Path.Combine(destination, "lib.dylib"), "dylib");
                File.WriteAllText(Path.Combine(destination, "libfoo.so"), "so");
                File.WriteAllText(Path.Combine(destination, "libbar.so.1"), "so1");
                File.WriteAllText(Path.Combine(destination, "something.exe"), "exe2");
                File.WriteAllText(Path.Combine(destination, "readme.txt"), "readme");
            }

            return new ProcessResult(0, [], []);
        }

        private static bool IsCommand(IReadOnlyList<string> args, string command) =>
            args.Count > 0 && args[0] == command;

        private FakeProcessHandle HandleStart(ProcessRequest request)
        {
            SmokeLaunchCount++;
            var args = request.Arguments.ToList();
            var readyIndex = args.IndexOf("--ready-file");
            var ready = args[readyIndex + 1];
            var rootIndex = args.IndexOf("--root");
            var board = Path.GetFileName(Path.TrimEndingDirectorySeparator(args[rootIndex + 1]));
            File.WriteAllBytes(ready, BoardTestData.ReadyJson(payload => payload["board"] = board));
            var screenshotIndex = args.IndexOf("--screenshot");
            if (screenshotIndex >= 0)
            {
                File.WriteAllBytes(args[screenshotIndex + 1], BoardTestData.DefaultPng);
            }

            return new FakeProcessHandle { Id = 321 };
        }

        public void Dispose() => Workspace.Dispose();
    }

    private static string Read(JsonNode? node) => node?.GetValue<string>() ?? string.Empty;

    // Test kind: collaboration test for deterministic packaging, metadata, archives, and verification.
    [Fact]
    public void BuildProducesDeterministicArchivesManifestAndChecksumsForAllRids()
    {
        // Arrange
        using var fixture = new PackageFixture();
        var firstDirectory = fixture.Workspace.PathFor("dist-one");
        var secondDirectory = fixture.Workspace.PathFor("dist-two");
        BoardPackage package = fixture.Build();
        var baseline = package.Run(fixture.Options(rids: null, outputDirectory: firstDirectory));

        // Act
        var rebuilt = package.Run(fixture.Options(rids: null, outputDirectory: secondDirectory));

        // Assert
        Assert.Equal(0, baseline);
        Assert.Equal(0, rebuilt);
        Assert.Equal(5, fixture.PublishedRids.Distinct(StringComparer.Ordinal).Count());
        JsonObject manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(firstDirectory, "oc-fleet-board-1.2.3-manifest.json")))!.AsObject();
        Assert.Equal("abc123", Read(manifest["commit"]));
        Assert.Equal("Release", Read(manifest["configuration"]));
        Assert.Equal("oc-fleet-board", Read(manifest["name"]));
        Assert.Equal(1, manifest["schemaVersion"]!.GetValue<int>());
        Assert.True(manifest["selfContained"]!.GetValue<bool>());
        Assert.Equal("1.2.3", Read(manifest["version"]));
        JsonArray artifacts = manifest["artifacts"]!.AsArray();
        Assert.Equal(5, artifacts.Count);
        Assert.Equal("macOS", Read(artifacts[2]!["platform"]));
        Assert.Equal("arm64", Read(artifacts[2]!["architecture"]));
        Assert.Equal("tar.gz", Read(artifacts[2]!["format"]));
        Assert.Equal("oc-fleet-board-1.2.3-osx-arm64.tar.gz", Read(artifacts[2]!["file"]));
        Assert.Equal("win-x64", Read(artifacts[4]!["rid"]));
        Assert.Equal("Windows", Read(artifacts[4]!["platform"]));
        Assert.Equal("x64", Read(artifacts[4]!["architecture"]));
        Assert.Equal("zip", Read(artifacts[4]!["format"]));
        Assert.True(artifacts[0]!["sizeBytes"]!.GetValue<long>() > 0);
        Assert.Matches("^[0-9a-f]{64}$", Read(artifacts[0]!["sha256"]));
        foreach (var name in new[] { "oc-fleet-board-1.2.3-manifest.json", "oc-fleet-board-1.2.3-SHA256SUMS", "oc-fleet-board-1.2.3-osx-arm64.tar.gz", "oc-fleet-board-1.2.3-win-x64.zip" })
        {
            Assert.Equal(
                File.ReadAllBytes(Path.Combine(firstDirectory, name)),
                File.ReadAllBytes(Path.Combine(secondDirectory, name)));
        }
    }

    // Test kind: collaboration test for host RID selection and deduplication.
    [Fact]
    public void BuildResolvesHostRidAndSkipsDuplicates()
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();

        // Act
        var build = package.Run(fixture.Options(version: "2.0.0", rids: "host,osx-arm64,,  ,linux-x64"));

        // Assert
        Assert.Equal(0, build);
        Assert.Equal(2, fixture.PublishedRids.Count);
    }

    // Test kind: collaboration test for the default host RID taken from the running platform.
    [Fact]
    public void BuildDefaultsHostRidToCurrentPlatform()
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build(hostRid: null);

        // Act
        var build = package.Run(fixture.Options(version: "2.0.0", rids: "host"));

        // Assert
        Assert.Equal(0, build);
        Assert.Equal([BoardMeasure.HostRid()], fixture.PublishedRids);
    }

    // Test kind: collaboration test for manifest verification output.
    [Fact]
    public void VerifyReportsArtifactCount()
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();
        _ = package.Run(fixture.Options(version: "2.0.0", rids: "host,osx-arm64,,  ,linux-x64"));

        // Act
        var verify = package.Run(fixture.Options(version: "2.0.0", verify: true));

        // Assert
        Assert.Equal(0, verify);
        Assert.Equal(2, fixture.PublishedRids.Count);
        Assert.Contains("Package manifest verified: 2 artifact(s)", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for invalid runtime identifier input.
    [Theory]
    [InlineData(",,", "at least one runtime identifier")]
    [InlineData("unknown-rid", "unsupported runtime identifier")]
    public void PackageRejectsInvalidRids(string rids, string expected)
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => package.Run(fixture.Options(rids: rids)));

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for version validation.
    [Fact]
    public void PackageRejectsInvalidVersion()
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => package.Run(fixture.Options(version: "bad")));

        // Assert
        Assert.Contains("invalid package version", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for default version reading failures.
    [Theory]
    [InlineData("missing-file", "cannot read")]
    [InlineData("bad-json", "cannot read")]
    [InlineData("no-version", "has no version")]
    [InlineData("numeric-version", "has no version")]
    public void PackageRejectsBadPluginVersionFile(string mode, string expected)
    {
        // Arrange
        using var fixture = new PackageFixture();
        if (mode == "missing-file")
        {
            File.Delete(fixture.Workspace.PathFor("plugin/package.json"));
        }
        else if (mode == "bad-json")
        {
            File.WriteAllText(fixture.Workspace.PathFor("plugin/package.json"), "{");
        }
        else if (mode == "no-version")
        {
            File.WriteAllText(fixture.Workspace.PathFor("plugin/package.json"), "{}");
        }
        else
        {
            File.WriteAllText(fixture.Workspace.PathFor("plugin/package.json"), "{\"version\":3}");
        }

        BoardPackage package = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => package.Run(fixture.Options(version: null, rids: "osx-arm64")));

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for source date epoch from environment.
    [Fact]
    public void PackageUsesEnvironmentSourceDateEpoch()
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();
        var previous = Environment.GetEnvironmentVariable("SOURCE_DATE_EPOCH");
        Environment.SetEnvironmentVariable("SOURCE_DATE_EPOCH", "1234");
        try
        {
            // Act
            var exit = package.Run(fixture.Options(rids: "osx-arm64", epoch: null));

            // Assert
            Assert.Equal(0, exit);
            Assert.DoesNotContain(fixture.Process.Requests, request => request.FileName == "git" && request.Arguments[0] == "log");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SOURCE_DATE_EPOCH", previous);
        }
    }

    // Test kind: state-based unit test for invalid environment source date epoch.
    [Theory]
    [InlineData("-1")]
    [InlineData("abc")]
    public void PackageRejectsInvalidEnvironmentSourceDateEpoch(string value)
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();
        var previous = Environment.GetEnvironmentVariable("SOURCE_DATE_EPOCH");
        Environment.SetEnvironmentVariable("SOURCE_DATE_EPOCH", value);
        try
        {
            // Act
            BoardException error = Assert.Throws<BoardException>(() => package.Run(fixture.Options(rids: "osx-arm64", epoch: null)));

            // Assert
            Assert.Contains("invalid SOURCE_DATE_EPOCH", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SOURCE_DATE_EPOCH", previous);
        }
    }

    // Test kind: state-based unit test for git commit timestamp fallback.
    [Fact]
    public void PackageUsesGitCommitTimestampWhenNoExplicitOrEnvironmentEpoch()
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();
        var previous = Environment.GetEnvironmentVariable("SOURCE_DATE_EPOCH");
        Environment.SetEnvironmentVariable("SOURCE_DATE_EPOCH", null);
        try
        {
            // Act
            var exit = package.Run(fixture.Options(rids: "osx-arm64", epoch: null));

            // Assert
            Assert.Equal(0, exit);
            Assert.Contains(fixture.Process.Requests, request => request.FileName == "git" && request.Arguments[0] == "log");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SOURCE_DATE_EPOCH", previous);
        }
    }

    // Test kind: state-based unit test for negative explicit epoch rejection.
    [Fact]
    public void PackageRejectsNegativeExplicitEpoch()
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => package.Run(fixture.Options(rids: "osx-arm64", epoch: -1)));

        // Assert
        Assert.Contains("must not be negative", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for invalid git log timestamp fallback.
    [Fact]
    public void PackageFallsBackToEpochZeroWhenGitLogTimestampIsInvalid()
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();
        var previous = Environment.GetEnvironmentVariable("SOURCE_DATE_EPOCH");
        Environment.SetEnvironmentVariable("SOURCE_DATE_EPOCH", null);
        fixture.GitLogOutput = "not-a-number\n";
        try
        {
            // Act
            var exit = package.Run(fixture.Options(rids: "osx-arm64", epoch: null));

            // Assert
            Assert.Equal(0, exit);
            using FileStream stream = File.OpenRead(Path.Combine(fixture.OutputDirectory, "oc-fleet-board-1.2.3-osx-arm64.tar.gz"));
            using var gzip = new GZipStream(stream, CompressionMode.Decompress);
            using var reader = new TarReader(gzip);
            TarEntry? entry = reader.GetNextEntry();
            Assert.NotNull(entry);
            Assert.Equal(0, entry.ModificationTime.ToUnixTimeSeconds());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SOURCE_DATE_EPOCH", previous);
        }
    }

    // Test kind: state-based unit test for unavailable git executable fallback.
    [Fact]
    public void PackageFallsBackToEpochZeroWhenGitCommandIsUnavailable()
    {
        // Arrange
        using var fixture = new PackageFixture { GitLogUnavailable = true };
        BoardPackage package = fixture.Build();
        var previous = Environment.GetEnvironmentVariable("SOURCE_DATE_EPOCH");
        Environment.SetEnvironmentVariable("SOURCE_DATE_EPOCH", null);
        try
        {
            // Act
            var exit = package.Run(fixture.Options(rids: "osx-arm64", epoch: null));

            // Assert
            Assert.Equal(0, exit);
            using FileStream stream = File.OpenRead(Path.Combine(fixture.OutputDirectory, "oc-fleet-board-1.2.3-osx-arm64.tar.gz"));
            using var gzip = new GZipStream(stream, CompressionMode.Decompress);
            using var reader = new TarReader(gzip);
            TarEntry? entry = reader.GetNextEntry();
            Assert.NotNull(entry);
            Assert.Equal(0, entry.ModificationTime.ToUnixTimeSeconds());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SOURCE_DATE_EPOCH", previous);
        }
    }

    // Test kind: state-based unit test for packaged guest copies without git metadata.
    [Fact]
    public void PackageFallsBackToEpochZeroWhenGitLogIsUnavailable()
    {
        // Arrange
        using var fixture = new PackageFixture { GitLogFails = true };
        BoardPackage package = fixture.Build();
        var previous = Environment.GetEnvironmentVariable("SOURCE_DATE_EPOCH");
        Environment.SetEnvironmentVariable("SOURCE_DATE_EPOCH", null);
        try
        {
            // Act
            var exit = package.Run(fixture.Options(rids: "osx-arm64", epoch: null));

            // Assert
            Assert.Equal(0, exit);
            using FileStream stream = File.OpenRead(Path.Combine(fixture.OutputDirectory, "oc-fleet-board-1.2.3-osx-arm64.tar.gz"));
            using var gzip = new GZipStream(stream, CompressionMode.Decompress);
            using var reader = new TarReader(gzip);
            TarEntry? entry = reader.GetNextEntry();
            Assert.NotNull(entry);
            Assert.Equal(0, entry.ModificationTime.ToUnixTimeSeconds());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SOURCE_DATE_EPOCH", previous);
        }
    }

    // Test kind: state-based unit test for git commit metadata branches.
    [Theory]
    [InlineData("dirty", " M file\n", "abc123-dirty")]
    [InlineData("clean", "", "abc123")]
    public void PackageRecordsDirtyOrCleanCommitMetadata(string mode, string status, string expected)
    {
        // Arrange
        using var fixture = new PackageFixture { GitStatusOutput = status };
        BoardPackage package = fixture.Build();

        // Act
        var exit = package.Run(fixture.Options(rids: "osx-arm64"));

        // Assert
        Assert.Equal(0, exit);
        JsonObject manifest = JsonNode.Parse(File.ReadAllText(fixture.ManifestPath()))!.AsObject();
        Assert.Equal(expected, Read(manifest["commit"]));
        Assert.Equal(mode == "dirty", expected.EndsWith("-dirty", StringComparison.Ordinal));
    }

    // Test kind: state-based unit test for absent commit metadata.
    [Theory]
    [InlineData(true, "")]
    [InlineData(false, "")]
    public void PackageOmitsCommitWhenGitHeadIsUnavailable(bool headFails, string headOutput)
    {
        // Arrange
        using var fixture = new PackageFixture { GitHeadFails = headFails, GitHeadOutput = headOutput };
        BoardPackage package = fixture.Build();

        // Act
        var exit = package.Run(fixture.Options(rids: "osx-arm64"));

        // Assert
        Assert.Equal(0, exit);
        JsonObject manifest = JsonNode.Parse(File.ReadAllText(fixture.ManifestPath()))!.AsObject();
        Assert.False(manifest.ContainsKey("commit"));
    }

    // Test kind: collaboration test for host-isolated smoke launch with tar archive.
    [Fact]
    public void PackageSmokeLaunchesPackagedTarArtifact()
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();

        // Act
        var exit = package.Run(fixture.Options(rids: "osx-arm64", smoke: true));

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(1, fixture.SmokeLaunchCount);
        Assert.Contains("Packaged smoke launch verified for oc-fleet-board-1.2.3-osx-arm64.tar.gz", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Equal("package-smoke", fixture.Guard.Surface);
    }

    // Test kind: collaboration test for host-isolated smoke launch with zip archive.
    [Fact]
    public void PackageSmokeLaunchesPackagedZipArtifact()
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build(hostRid: "win-x64");

        // Act
        var exit = package.Run(fixture.Options(rids: "win-x64", smoke: true));

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(1, fixture.SmokeLaunchCount);
        Assert.Contains("oc-fleet-board-1.2.3-win-x64.zip", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test for combined manifest verification and smoke launch.
    [Fact]
    public void PackageVerifyAndSmokeVerifiesThenLaunchesPackagedArtifact()
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();
        _ = package.Run(fixture.Options(rids: "osx-arm64"));

        // Act
        var exit = package.Run(fixture.Options(rids: "osx-arm64", verify: true, smoke: true));

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(1, fixture.SmokeLaunchCount);
        Assert.Equal("package-smoke", fixture.Guard.Surface);
        var text = fixture.Output.ToString();
        Assert.Contains("Package manifest verified: 1 artifact(s)", text, StringComparison.Ordinal);
        Assert.Contains("Packaged smoke launch verified for oc-fleet-board-1.2.3-osx-arm64.tar.gz", text, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for smoke guard refusal before any work.
    [Fact]
    public void PackageSmokeRefusesHostGuardBeforePackaging()
    {
        // Arrange
        using var fixture = new PackageFixture();
        fixture.Guard.Result = new GuardResult(3, null, "refused smoke");
        BoardPackage package = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => package.Run(fixture.Options(rids: "osx-arm64", smoke: true)));

        // Assert
        Assert.Contains("refused smoke", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
        Assert.False(Directory.Exists(fixture.OutputDirectory));
    }

    // Test kind: state-based unit test for generic smoke guard refusal message.
    [Fact]
    public void PackageSmokeUsesGenericGuardMessageWithoutError()
    {
        // Arrange
        using var fixture = new PackageFixture();
        fixture.Guard.Result = new GuardResult(3, null, null);
        BoardPackage package = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => package.Run(fixture.Options(rids: "osx-arm64", smoke: true)));

        // Assert
        Assert.Contains("not isolated", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for missing host artifact during smoke.
    [Fact]
    public void PackageSmokeFailsWhenHostArtifactIsMissing()
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => package.Run(fixture.Options(rids: "linux-x64", smoke: true)));

        // Assert
        Assert.Contains("does not contain the host runtime identifier", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for manifest and checksum verification failures.
    [Theory]
    [InlineData("missing-manifest")]
    [InlineData("bad-json")]
    [InlineData("root-array")]
    [InlineData("name")]
    [InlineData("name-missing")]
    [InlineData("name-number")]
    [InlineData("version")]
    [InlineData("artifacts-missing")]
    [InlineData("artifacts-not-array")]
    [InlineData("artifacts-empty")]
    [InlineData("entry-not-object")]
    [InlineData("rid-missing")]
    [InlineData("rid-unsupported")]
    [InlineData("duplicate-rid")]
    [InlineData("file")]
    [InlineData("platform")]
    [InlineData("architecture")]
    [InlineData("format")]
    [InlineData("size-missing")]
    [InlineData("size-string")]
    [InlineData("size-zero")]
    [InlineData("sha-missing")]
    [InlineData("sha-invalid")]
    [InlineData("checksum-missing-file")]
    [InlineData("checksum-bad-line")]
    [InlineData("checksum-bad-digest")]
    [InlineData("checksum-empty-name")]
    [InlineData("checksum-slash")]
    [InlineData("checksum-backslash")]
    [InlineData("checksum-duplicate")]
    [InlineData("checksum-set-mismatch")]
    [InlineData("artifact-missing")]
    [InlineData("artifact-size")]
    [InlineData("artifact-digest")]
    public void VerifyRejectsCorruptedPackageMetadataAndArtifacts(string caseName)
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();
        _ = package.Run(fixture.Options());
        var manifestPath = fixture.ManifestPath();
        var checksumsPath = fixture.ChecksumsPath();
        var archivePath = Path.Combine(fixture.OutputDirectory, "oc-fleet-board-1.2.3-osx-arm64.tar.gz");
        JsonObject manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        ApplyCorruptedPackageCase(caseName, manifest, manifestPath, checksumsPath, archivePath);

        // Act
        BoardException error = Assert.Throws<BoardException>(() => package.Run(fixture.Options(verify: true)));

        // Assert
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    // Test kind: state-based unit test for missing publish output.
    [Fact]
    public void PackageFailsWhenPublishDoesNotProduceExecutable()
    {
        // Arrange
        using var fixture = new PackageFixture { CreateExecutable = false };
        BoardPackage package = fixture.Build();

        // Act
        BoardException error = Assert.Throws<BoardException>(() => package.Run(fixture.Options()));

        // Assert
        Assert.Contains("publish did not produce BoardPrototype", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for default output directory.
    [Fact]
    public void PackageUsesRepositoryDefaultOutputDirectory()
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();
        var options = new PackageOptions("1.2.3", "osx-arm64", null, null, Verify: true, Smoke: false);

        // Act
        BoardException error = Assert.Throws<BoardException>(() => package.Run(options));

        // Assert
        Assert.Contains(Path.Combine(fixture.Workspace.Root, "artifacts", "board-app"), error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for smoke archive without executable.
    [Fact]
    public void PackageSmokeFailsWhenArchiveLacksExecutable()
    {
        // Arrange
        using var fixture = new PackageFixture();
        Directory.CreateDirectory(fixture.OutputDirectory);
        var archivePath = Path.Combine(fixture.OutputDirectory, "oc-fleet-board-1.2.3-osx-arm64.tar.gz");
        using (FileStream file = File.Create(archivePath))
        using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
        using (var tar = new TarWriter(gzip, leaveOpen: false))
        {
            tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "oc-fleet-board-1.2.3-osx-arm64/readme.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("readme")),
            });
        }

        BoardPackage package = fixture.Build();
        var artifact = new PackageArtifact(
            "osx-arm64",
            "macOS",
            "arm64",
            "tar.gz",
            "oc-fleet-board-1.2.3-osx-arm64.tar.gz",
            new FileInfo(archivePath).Length,
            new string('f', 64));

        // Act
        BoardException error = Assert.Throws<BoardException>(() => package.Smoke(fixture.OutputDirectory, "1.2.3", [artifact]));

        // Assert
        Assert.Contains("does not contain BoardPrototype", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for package artifact metadata and output.
    [Fact]
    public void PackageArtifactsExposeParsedManifestFields()
    {
        // Arrange
        using var fixture = new PackageFixture();
        BoardPackage package = fixture.Build();
        _ = package.Run(fixture.Options(rids: "osx-arm64,osx-x64,win-x64"));

        // Act
        var verify = package.Run(fixture.Options(rids: "osx-arm64", verify: true));

        // Assert
        Assert.Equal(0, verify);
        Assert.Contains("Package manifest verified: 3 artifact(s)", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Equal(3, fixture.PublishedRids.Count);
    }

    private static void ApplyCorruptedPackageCase(
        string caseName,
        JsonObject manifest,
        string manifestPath,
        string checksumsPath,
        string archivePath)
    {
        ApplyManifestCorruptionCaseGroupA(caseName, manifest, manifestPath);
        ApplyManifestCorruptionCaseGroupB(caseName, manifest, manifestPath);
        ApplyManifestCorruptionCaseGroupC(caseName, manifest, manifestPath);
        ApplyChecksumCorruptionCase(caseName, checksumsPath);
        ApplyArtifactCorruptionCase(caseName, manifest, manifestPath, checksumsPath, archivePath);
    }

    private static void ApplyManifestCorruptionCaseGroupA(
        string caseName,
        JsonObject manifest,
        string manifestPath)
    {
        switch (caseName)
        {
            case "missing-manifest":
                File.Delete(manifestPath);
                break;
            case "bad-json":
                File.WriteAllText(manifestPath, "{");
                break;
            case "root-array":
                File.WriteAllText(manifestPath, "[]");
                break;
            case "name":
                manifest["name"] = "other";
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "name-missing":
                manifest.Remove("name");
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "name-number":
                manifest["name"] = 3;
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "version":
                manifest["version"] = "9.9.9";
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
        }
    }

    private static void ApplyManifestCorruptionCaseGroupB(
        string caseName,
        JsonObject manifest,
        string manifestPath)
    {
        switch (caseName)
        {
            case "artifacts-missing":
                manifest.Remove("artifacts");
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "artifacts-not-array":
                manifest["artifacts"] = "bad";
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "artifacts-empty":
                manifest["artifacts"] = new JsonArray();
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "entry-not-object":
                manifest["artifacts"]![0] = 1;
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "rid-missing":
                manifest["artifacts"]![0]!.AsObject().Remove("rid");
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "rid-unsupported":
                manifest["artifacts"]![0]!["rid"] = "bad-rid";
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "duplicate-rid":
                manifest["artifacts"]!.AsArray().Add(manifest["artifacts"]![0]!.DeepClone());
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "file":
                manifest["artifacts"]![0]!["file"] = "wrong.tar.gz";
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
        }
    }

    private static void ApplyManifestCorruptionCaseGroupC(
        string caseName,
        JsonObject manifest,
        string manifestPath)
    {
        switch (caseName)
        {
            case "platform":
                manifest["artifacts"]![0]!["platform"] = "Linux";
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "architecture":
                manifest["artifacts"]![0]!["architecture"] = "x64";
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "format":
                manifest["artifacts"]![0]!["format"] = "zip";
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "size-missing":
                manifest["artifacts"]![0]!.AsObject().Remove("sizeBytes");
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "size-string":
                manifest["artifacts"]![0]!["sizeBytes"] = "1";
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "size-zero":
                manifest["artifacts"]![0]!["sizeBytes"] = 0;
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "sha-missing":
                manifest["artifacts"]![0]!.AsObject().Remove("sha256");
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "sha-invalid":
                manifest["artifacts"]![0]!["sha256"] = "xyz";
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
        }
    }

    private static void ApplyChecksumCorruptionCase(string caseName, string checksumsPath)
    {
        switch (caseName)
        {
            case "checksum-missing-file":
                File.Delete(checksumsPath);
                break;
            case "checksum-bad-line":
                File.WriteAllText(checksumsPath, "not-a-checksum\n");
                break;
            case "checksum-bad-digest":
                File.WriteAllText(checksumsPath, "xyz  oc-fleet-board-1.2.3-osx-arm64.tar.gz\n");
                break;
            case "checksum-empty-name":
                File.WriteAllText(checksumsPath, new string('a', 64) + "  \n");
                break;
            case "checksum-slash":
                File.WriteAllText(checksumsPath, new string('a', 64) + "  dir/file\n");
                break;
            case "checksum-backslash":
                File.WriteAllText(checksumsPath, new string('a', 64) + "  dir\\file\n");
                break;
            case "checksum-duplicate":
                File.WriteAllText(checksumsPath, new string('a', 64) + "  f\n" + new string('b', 64) + "  f\n");
                break;
            case "checksum-set-mismatch":
                File.WriteAllText(checksumsPath, "");
                break;
        }
    }

    private static void ApplyArtifactCorruptionCase(
        string caseName,
        JsonObject manifest,
        string manifestPath,
        string checksumsPath,
        string archivePath)
    {
        switch (caseName)
        {
            case "artifact-missing":
                File.Delete(archivePath);
                break;
            case "artifact-size":
                File.AppendAllText(archivePath, "x");
                break;
            case "artifact-digest":
                var digest = new string('f', 64);
                manifest["artifacts"]![0]!["sha256"] = digest;
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                var checksum = File.ReadAllText(checksumsPath).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                checksum[0] = digest + "  " + manifest["artifacts"]![0]!["file"]!.GetValue<string>();
                File.WriteAllText(checksumsPath, string.Join('\n', checksum) + "\n");
                break;
        }
    }
}
