using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OcFleet.VmRunner;

internal sealed record PackageArtifact(
    string Rid,
    string Platform,
    string Architecture,
    string Format,
    string File,
    long SizeBytes,
    string Sha256);

internal sealed record PackageOptions(
    string? Version,
    string? Rids,
    string? OutputDirectory,
    long? SourceDateEpoch,
    bool Verify,
    bool Smoke);

internal sealed partial class BoardPackage(
    string repoRoot,
    BoardCommandRunner commands,
    BoardAppLauncher launcher,
    IHostGuard guard,
    TextWriter output,
    string? hostRid = null)
{
    internal const string AppName = "oc-fleet-board";
    private readonly string _hostRid = hostRid ?? BoardMeasure.HostRid();
    private const string DefaultRids = "osx-arm64,osx-x64,linux-arm64,linux-x64,win-x64";
    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z][0-9A-Za-z.-]*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex DigestPattern();
    private static readonly JsonSerializerOptions ManifestOptions = new()
    {
        WriteIndented = true,
    };

    public int Run(PackageOptions options)
    {
        VerifySmokeIsolation(options);
        var version = options.Version is null ? ReadDefaultVersion() : ValidateVersion(options.Version);
        var outputDirectory = Path.GetFullPath(
            options.OutputDirectory ?? Path.Combine(repoRoot, "artifacts", "board-app"));
        return options.Verify
            ? RunVerify(options, outputDirectory, version)
            : RunBuild(options, outputDirectory, version);
    }

    private void VerifySmokeIsolation(PackageOptions options)
    {
        if (!options.Smoke)
        {
            return;
        }

        GuardResult guardResult = guard.Verify("package-smoke");
        if (guardResult.ExitCode != 0)
        {
            throw new BoardException((guardResult.StandardError ?? "packaged smoke launch is not isolated").Trim());
        }
    }

    private int RunVerify(PackageOptions options, string outputDirectory, string version)
    {
        List<PackageArtifact> verified = Verify(outputDirectory, version);
        output.WriteLine($"Package manifest verified: {verified.Count} artifact(s) in {outputDirectory}");
        if (options.Smoke)
        {
            Smoke(outputDirectory, version, verified);
        }

        return 0;
    }

    private int RunBuild(PackageOptions options, string outputDirectory, string version)
    {
        var epoch = ResolveSourceEpoch(options.SourceDateEpoch);
        List<string> rids = ParseRids(options.Rids ?? DefaultRids);
        List<PackageArtifact> built = Build(outputDirectory, version, rids, epoch);
        List<PackageArtifact> manifest = Verify(outputDirectory, version);
        foreach (PackageArtifact artifact in built.OrderBy(item => item.Rid, StringComparer.Ordinal))
        {
            output.WriteLine($"  {artifact.File}  {artifact.Sha256}  ({artifact.SizeBytes} bytes)");
        }

        output.WriteLine($"Package manifest verified: {manifest.Count} artifact(s) in {outputDirectory}");
        if (options.Smoke)
        {
            Smoke(outputDirectory, version, manifest);
        }

        return 0;
    }

    private string ReadDefaultVersion()
    {
        var packageJson = Path.Combine(repoRoot, "plugin", "package.json");
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(packageJson));
            if (!document.RootElement.TryGetProperty("version", out JsonElement version)
                || version.ValueKind != JsonValueKind.String)
            {
                throw new BoardException($"{packageJson} has no version");
            }

            return ValidateVersion(version.GetString()!);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new BoardException($"cannot read {packageJson}: {error.Message}");
        }
    }

    internal static string ValidateVersion(string version)
    {
        if (!VersionPattern().IsMatch(version))
        {
            throw new BoardException($"invalid package version '{version}'");
        }

        return version;
    }

    private List<string> ParseRids(string raw)
    {
        var result = new List<string>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var token = part.Trim();
            if (token.Length == 0)
            {
                continue;
            }

            var rid = token == "host" ? _hostRid : token;
            _ = Metadata(rid);
            if (!result.Contains(rid, StringComparer.Ordinal))
            {
                result.Add(rid);
            }
        }

        if (result.Count == 0)
        {
            throw new BoardException("at least one runtime identifier is required");
        }

        return result;
    }

    private long ResolveSourceEpoch(long? explicitEpoch)
    {
        if (explicitEpoch is not null)
        {
            if (explicitEpoch < 0)
            {
                throw new BoardException("source date epoch must not be negative");
            }

            return explicitEpoch.Value;
        }

        var environment = Environment.GetEnvironmentVariable("SOURCE_DATE_EPOCH");
        if (!string.IsNullOrWhiteSpace(environment))
        {
            if (!long.TryParse(environment, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                || parsed < 0)
            {
                throw new BoardException($"invalid SOURCE_DATE_EPOCH '{environment}'");
            }

            return parsed;
        }

        ProcessResult result;
        try
        {
            result = commands.Run(
                ["git", "log", "-1", "--format=%ct", "HEAD"],
                repoRoot,
                label: "read commit timestamp");
        }
        catch (VmRunnerException)
        {
            return 0;
        }

        return long.TryParse(result.StdOut.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch)
            ? epoch
            : 0;
    }

    private string? GitCommit()
    {
        ProcessResult head;
        try
        {
            head = commands.Run(["git", "rev-parse", "HEAD"], repoRoot, label: "read commit");
        }
        catch (BoardException)
        {
            return null;
        }

        var commit = head.StdOut.Trim();
        if (commit.Length == 0)
        {
            return null;
        }

        ProcessResult status = commands.Run(["git", "status", "--porcelain", "--untracked-files=no"], repoRoot, label: "read working tree");
        return status.StdOut.Trim().Length == 0 ? commit : commit + "-dirty";
    }

    private List<PackageArtifact> Build(
        string outputDirectory,
        string version,
        IReadOnlyList<string> rids,
        long epoch)
    {
        Directory.CreateDirectory(outputDirectory);
        var solution = Path.Combine(repoRoot, "apps", "board-prototype", "BoardPrototype.slnx");
        var project = Path.Combine(repoRoot, "apps", "board-prototype", "BoardPrototype.Avalonia", "BoardPrototype.Avalonia.csproj");
        commands.Run(
            ["dotnet", "restore", solution, "--locked-mode", "--nologo"],
            repoRoot,
            label: "restore board solution");
        var artifacts = new List<PackageArtifact>();
        foreach (var rid in rids.OrderBy(value => value, StringComparer.Ordinal))
        {
            artifacts.Add(BuildArtifact(project, outputDirectory, version, rid, epoch));
        }

        WriteMetadata(outputDirectory, version, artifacts, GitCommit());
        return artifacts;
    }

    private PackageArtifact BuildArtifact(
        string project,
        string outputDirectory,
        string version,
        string rid,
        long epoch)
    {
        (string Platform, string Architecture, string Format, string Extension) metadata = Metadata(rid);
        var staging = Path.Combine(Path.GetTempPath(), $"oc-fleet-package-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            commands.Run(
                [
                    "dotnet",
                    "publish",
                    project,
                    "-c",
                    "Release",
                    "-r",
                    rid,
                    "--self-contained",
                    "true",
                    "-o",
                    staging,
                    "--nologo",
                    "-p:ContinuousIntegrationBuild=true",
                    "-p:Deterministic=true",
                    "-p:NuGetLockFilePath=obj/packages.lock.json",
                ],
                repoRoot,
                label: "publish board app");
            var executableName = rid.StartsWith("win-", StringComparison.Ordinal) ? "BoardPrototype.exe" : "BoardPrototype";
            if (!File.Exists(Path.Combine(staging, executableName)))
            {
                throw new BoardException($"publish did not produce {executableName} for {rid}");
            }

            var file = $"{AppName}-{version}-{rid}{metadata.Extension}";
            var stem = $"{AppName}-{version}-{rid}";
            var archivePath = Path.Combine(outputDirectory, file);
            (string Path, string Relative)[] files = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                .Select(path => (Path: path, Relative: Path.GetRelativePath(staging, path).Replace(Path.DirectorySeparatorChar, '/')))
                .OrderBy(entry => entry.Relative, StringComparer.Ordinal)
                .ToArray();
            if (metadata.Format == "zip")
            {
                CreateZip(archivePath, stem, files);
            }
            else
            {
                CreateTarGz(archivePath, stem, files, epoch);
            }

            var bytes = File.ReadAllBytes(archivePath);
            return new PackageArtifact(
                rid,
                metadata.Platform,
                metadata.Architecture,
                metadata.Format,
                file,
                bytes.LongLength,
                Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    private static UnixFileMode NormalizedMode(string relativePath)
    {
        var name = Path.GetFileName(relativePath);
        var executable = name is "BoardPrototype" or "BoardPrototype.exe" or "createdump" or "createdump.exe"
            || name.EndsWith(".dylib", StringComparison.Ordinal)
            || name.EndsWith(".exe", StringComparison.Ordinal)
            || name.EndsWith(".so", StringComparison.Ordinal)
            || name.Contains(".so.", StringComparison.Ordinal);
        return executable
            ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute
            : UnixFileMode.UserRead | UnixFileMode.UserWrite
                | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    }

    private static void CreateTarGz(
        string archivePath,
        string stem,
        (string Path, string Relative)[] files,
        long epoch)
    {
        using FileStream file = File.Create(archivePath);
        using var gzip = new GZipStream(file, CompressionLevel.Optimal);
        using var writer = new TarWriter(gzip, leaveOpen: false);
        for (var index = 0; index < files.Length; index++)
        {
            var path = files[index].Path;
            var relative = files[index].Relative;
            var entry = new UstarTarEntry(TarEntryType.RegularFile, $"{stem}/{relative}");
            using var data = new MemoryStream(File.ReadAllBytes(path));
            entry.DataStream = data;
            entry.Mode = NormalizedMode(relative);
            entry.ModificationTime = DateTimeOffset.FromUnixTimeSeconds(epoch);
            entry.Uid = 0;
            entry.Gid = 0;
            entry.UserName = string.Empty;
            entry.GroupName = string.Empty;
            writer.WriteEntry(entry);
        }
    }

    private static void CreateZip(
        string archivePath,
        string stem,
        (string Path, string Relative)[] files)
    {
        using FileStream file = File.Create(archivePath);
        using var archive = new ZipArchive(file, ZipArchiveMode.Create);
        for (var index = 0; index < files.Length; index++)
        {
            var path = files[index].Path;
            var relative = files[index].Relative;
            ZipArchiveEntry entry = archive.CreateEntry($"{stem}/{relative}", CompressionLevel.Optimal);
            entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
            entry.ExternalAttributes = (0x8000 | (int)NormalizedMode(relative)) << 16;
            using Stream target = entry.Open();
            target.Write(File.ReadAllBytes(path));
        }
    }

    private static void WriteMetadata(
        string outputDirectory,
        string version,
        IReadOnlyList<PackageArtifact> artifacts,
        string? commit)
    {
        PackageArtifact[] ordered = artifacts.OrderBy(item => item.Rid, StringComparer.Ordinal).ToArray();
        var manifest = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        if (commit is not null)
        {
            manifest["commit"] = commit;
        }

        manifest["artifacts"] = ordered.Select(artifact => new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["architecture"] = artifact.Architecture,
            ["file"] = artifact.File,
            ["format"] = artifact.Format,
            ["platform"] = artifact.Platform,
            ["rid"] = artifact.Rid,
            ["sha256"] = artifact.Sha256,
            ["sizeBytes"] = artifact.SizeBytes,
        }).ToArray();
        manifest["configuration"] = "Release";
        manifest["name"] = AppName;
        manifest["schemaVersion"] = 1;
        manifest["selfContained"] = true;
        manifest["version"] = version;
        File.WriteAllText(
            Path.Combine(outputDirectory, $"{AppName}-{version}-manifest.json"),
            JsonSerializer.Serialize(manifest, ManifestOptions) + "\n",
            new UTF8Encoding(false));
        var checksums = string.Concat(ordered.Select(artifact => $"{artifact.Sha256}  {artifact.File}\n"));
        File.WriteAllText(
            Path.Combine(outputDirectory, $"{AppName}-{version}-SHA256SUMS"),
            checksums,
            new UTF8Encoding(false));
    }

    private static List<PackageArtifact> Verify(string outputDirectory, string version)
    {
        var manifestPath = Path.Combine(outputDirectory, $"{AppName}-{version}-manifest.json");
        JsonDocument manifestDocument = ReadManifest(manifestPath);
        List<PackageArtifact> artifacts;
        using (manifestDocument)
        {
            artifacts = ParseManifestArtifacts(manifestDocument.RootElement, manifestPath, version);
        }

        var checksumPath = Path.Combine(outputDirectory, $"{AppName}-{version}-SHA256SUMS");
        Dictionary<string, string> checksums = ParseChecksums(checksumPath);
        VerifyChecksumNames(checksums, artifacts, checksumPath);
        VerifyArtifactFiles(outputDirectory, artifacts, checksums);
        return artifacts;
    }

    private static JsonDocument ReadManifest(string manifestPath)
    {
        try
        {
            return JsonDocument.Parse(File.ReadAllText(manifestPath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new BoardException($"cannot read package manifest {manifestPath}: {error.Message}");
        }
    }

    private static List<PackageArtifact> ParseManifestArtifacts(
        JsonElement root,
        string manifestPath,
        string version)
    {
        ValidateManifestHeader(root, manifestPath, version);
        if (!root.TryGetProperty("artifacts", out JsonElement entries) || entries.ValueKind != JsonValueKind.Array
            || entries.GetArrayLength() == 0)
        {
            throw new BoardException($"package manifest {manifestPath} does not list any artifacts");
        }

        var artifacts = new List<PackageArtifact>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                throw new BoardException($"package manifest {manifestPath} contains a non-object artifact entry");
            }

            var rid = StringProperty(entry, "rid");
            if (rid is null)
            {
                throw new BoardException($"package manifest {manifestPath} has an artifact without a rid");
            }

            (string Platform, string Architecture, string Format, string Extension) metadata = Metadata(rid);
            if (!seen.Add(rid))
            {
                throw new BoardException($"package manifest {manifestPath} repeats runtime identifier {rid}");
            }

            artifacts.Add(ParseArtifact(entry, rid, metadata, manifestPath, version));
        }

        return artifacts;
    }

    private static void ValidateManifestHeader(JsonElement root, string manifestPath, string version)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new BoardException($"package manifest {manifestPath} must contain a JSON object");
        }

        if (!StringEquals(root, "name", AppName))
        {
            throw new BoardException($"package manifest {manifestPath} has unexpected name");
        }

        if (!StringEquals(root, "version", version))
        {
            throw new BoardException($"package manifest {manifestPath} version does not match {version}");
        }
    }

    private static PackageArtifact ParseArtifact(
        JsonElement entry,
        string rid,
        (string Platform, string Architecture, string Format, string Extension) metadata,
        string manifestPath,
        string version)
    {
        var expectedFile = $"{AppName}-{version}-{rid}{metadata.Extension}";
        if (!StringEquals(entry, "file", expectedFile))
        {
            throw new BoardException($"package manifest {manifestPath} entry for {rid} names an unexpected file");
        }

        if (!StringEquals(entry, "platform", metadata.Platform)
            || !StringEquals(entry, "architecture", metadata.Architecture)
            || !StringEquals(entry, "format", metadata.Format))
        {
            throw new BoardException($"package manifest {manifestPath} entry for {rid} has inconsistent metadata");
        }

        if (!entry.TryGetProperty("sizeBytes", out JsonElement sizeElement)
            || sizeElement.ValueKind != JsonValueKind.Number
            || !sizeElement.TryGetInt64(out var size)
            || size <= 0)
        {
            throw new BoardException($"package manifest {manifestPath} entry for {rid} has invalid sizeBytes");
        }

        return new PackageArtifact(
            rid,
            metadata.Platform,
            metadata.Architecture,
            metadata.Format,
            expectedFile,
            size,
            ParseDigest(entry, manifestPath, rid));
    }

    private static string ParseDigest(JsonElement entry, string manifestPath, string rid)
    {
        var digest = StringProperty(entry, "sha256");
        if (digest is null || !DigestPattern().IsMatch(digest))
        {
            throw new BoardException($"package manifest {manifestPath} entry for {rid} has invalid sha256");
        }

        return digest;
    }

    private static void VerifyChecksumNames(
        Dictionary<string, string> checksums,
        List<PackageArtifact> artifacts,
        string checksumPath)
    {
        var expectedNames = artifacts.Select(artifact => artifact.File).ToHashSet(StringComparer.Ordinal);
        if (!checksums.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(expectedNames))
        {
            throw new BoardException($"checksum file {checksumPath} does not match the manifest");
        }
    }

    private static void VerifyArtifactFiles(
        string outputDirectory,
        List<PackageArtifact> artifacts,
        Dictionary<string, string> checksums)
    {
        foreach (PackageArtifact artifact in artifacts)
        {
            var artifactPath = Path.Combine(outputDirectory, artifact.File);
            if (!File.Exists(artifactPath))
            {
                throw new BoardException($"packaged artifact {artifact.File} is missing");
            }

            var bytes = File.ReadAllBytes(artifactPath);
            if (bytes.LongLength != artifact.SizeBytes)
            {
                throw new BoardException($"packaged artifact {artifact.File} size does not match the manifest");
            }

            var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!string.Equals(digest, artifact.Sha256, StringComparison.Ordinal)
                || !string.Equals(checksums[artifact.File], artifact.Sha256, StringComparison.Ordinal))
            {
                throw new BoardException($"packaged artifact {artifact.File} SHA-256 does not match the manifest");
            }
        }
    }

    private static Dictionary<string, string> ParseChecksums(string path)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot read checksum file {path}: {error.Message}");
        }

        var checksums = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var parts = line.Split("  ");
            if (parts.Length != 2
                || !DigestPattern().IsMatch(parts[0])
                || parts[1].Length == 0
                || parts[1].Contains('/', StringComparison.Ordinal)
                || parts[1].Contains('\\', StringComparison.Ordinal)
                || checksums.ContainsKey(parts[1]))
            {
                throw new BoardException($"checksum file {path} has an invalid line");
            }

            checksums[parts[1]] = parts[0];
        }

        return checksums;
    }

    internal void Smoke(string outputDirectory, string version, IReadOnlyList<PackageArtifact> artifacts)
    {
        PackageArtifact? artifact = artifacts.FirstOrDefault(item => item.Rid == _hostRid);
        if (artifact is null)
        {
            throw new BoardException($"package does not contain the host runtime identifier {_hostRid}");
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), $"oc-fleet-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var archivePath = Path.Combine(outputDirectory, artifact.File);
            var bytes = File.ReadAllBytes(archivePath);
            if (artifact.Format == "zip")
            {
                WorkspaceTar.ExtractZip(bytes, tempRoot, tempRoot, skipModes: false);
            }
            else
            {
                using var compressed = new MemoryStream(bytes, writable: false);
                using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
                using var tar = new MemoryStream();
                gzip.CopyTo(tar);
                WorkspaceTar.Extract(tar.ToArray(), tempRoot, tempRoot, skipModes: false);
            }

            var stem = $"{AppName}-{version}-{artifact.Rid}";
            var executableName = artifact.Rid.StartsWith("win-", StringComparison.Ordinal) ? "BoardPrototype.exe" : "BoardPrototype";
            var app = Path.Combine(tempRoot, stem, executableName);
            if (!File.Exists(app))
            {
                throw new BoardException($"packaged archive does not contain {executableName}");
            }

            var solution = Path.Combine(repoRoot, "apps", "board-prototype", "BoardPrototype.slnx");
            var fixtureProject = Path.Combine(repoRoot, "apps", "board-prototype", "BoardPrototype.Fixture", "BoardPrototype.Fixture.csproj");
            var fixtureDll = Path.Combine(
                repoRoot,
                "apps",
                "board-prototype",
                "BoardPrototype.Fixture",
                "bin",
                "Release",
                "net11.0",
                "BoardFixture.dll");
            commands.Run(["dotnet", "restore", solution, "--locked-mode", "--nologo"], repoRoot, label: "restore fixture");
            commands.Run(
                ["dotnet", "build", fixtureProject, "-c", "Release", "--no-restore", "--nologo"],
                repoRoot,
                label: "build fixture");
            var root = Path.Combine(tempRoot, "root");
            Directory.CreateDirectory(root);
            commands.Run(["dotnet", fixtureDll, "--root", root], repoRoot, label: "seed smoke root");
            ReadyExpectation expectation = ReadyExpectation.DefaultPayloadForRoot(root);
            var readyFile = Path.Combine(tempRoot, "ready.json");
            var screenshot = Path.Combine(tempRoot, "board.png");
            using IProcessHandle handle = launcher.Start(
                app,
                ["--root", root, "--ready-file", readyFile, "--screenshot", screenshot, "--exit-after-ms", "900"],
                Path.GetDirectoryName(app)!);
            _ = launcher.WaitForReady(handle, readyFile, expectation);
            BoardAppLauncher.WaitForExit(handle, 20_000, "packaged smoke launch");
            PngValidator.ValidateHeader(File.ReadAllBytes(screenshot), "packaged smoke");
            output.WriteLine($"Packaged smoke launch verified for {artifact.File}");
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static bool StringEquals(JsonElement root, string name, string expected) =>
        root.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.String
        && string.Equals(value.GetString(), expected, StringComparison.Ordinal);

    private static string? StringProperty(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static (string Platform, string Architecture, string Format, string Extension) Metadata(string rid) =>
        rid switch
        {
            "osx-arm64" => ("macOS", "arm64", "tar.gz", ".tar.gz"),
            "osx-x64" => ("macOS", "x64", "tar.gz", ".tar.gz"),
            "linux-arm64" => ("Linux", "arm64", "tar.gz", ".tar.gz"),
            "linux-x64" => ("Linux", "x64", "tar.gz", ".tar.gz"),
            "win-x64" => ("Windows", "x64", "zip", ".zip"),
            _ => throw new BoardException($"unsupported runtime identifier '{rid}'"),
        };
}
