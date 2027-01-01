using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using OcFleet.Core;

namespace OcFleet.VmRunner;

internal sealed record BoardAppOptions(
    string? Root,
    string? Identity = null,
    bool Install = false,
    string? InstallDirectory = null);

internal sealed record SigningIdentity(string Hash, string Name, string Team);

internal sealed record BoardAppVersion(string Numeric, string Full);

internal enum BoardInstallPlatform
{
    Windows,
    MacOs,
    Linux,
}

internal delegate int RenameExclusiveCall(string oldPath, string newPath, uint flags);

internal delegate int RenameAtExclusiveCall(
    int oldDirectory,
    string oldPath,
    int newDirectory,
    string newPath,
    uint flags);

internal delegate int MoveFileExCall(string existingPath, string newPath, uint flags);

/// <summary>Direct system imports for same-volume exclusive directory renames.</summary>
internal static partial class BoardInstallNativeCalls
{
    [LibraryImport("libc", EntryPoint = "renamex_np", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int RenameExclusiveMacOs(string oldPath, string newPath, uint flags);

    [LibraryImport("libc", EntryPoint = "renameat2", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int RenameNoReplaceLinux(
        int oldDirectory,
        string oldPath,
        int newDirectory,
        string newPath,
        uint flags);

    [LibraryImport("kernel32", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int MoveFileEx(string existingPath, string newPath, uint flags);

    [LibraryImport("libc", EntryPoint = "stat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static unsafe partial int Stat(string path, byte* buffer);
}

/// <summary>
/// Atomic exclusive directory renames. A destination occupant is reported as a
/// collision rather than replaced, and an unavailable native primitive fails
/// closed instead of falling back to a check-then-move sequence.
/// </summary>
internal sealed class BoardInstallRename(
    BoardInstallPlatform platform,
    RenameExclusiveCall renameExclusive,
    RenameAtExclusiveCall renameAtExclusive,
    MoveFileExCall moveFileEx)
{
    private const uint RenameExcl = 4;
    private const uint RenameNoReplace = 1;
    private const int AtFdcwd = -2;
    private const int UnixExists = 17;
    private const int WindowsFileExists = 80;
    private const int WindowsAlreadyExists = 183;

    public bool TryRename(string source, string destination)
    {
        int error;
        try
        {
            error = Invoke(source, destination);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new IOException($"exclusive directory rename is not supported: {exception.Message}", exception);
        }

        if (error == 0)
        {
            return true;
        }

        if (IsAlreadyExists(error))
        {
            return false;
        }

        throw new IOException($"exclusive directory rename failed with error {error}");
    }

    private int Invoke(string source, string destination) => platform switch
    {
        BoardInstallPlatform.Windows => moveFileEx(source, destination, 0) != 0 ? 0 : Marshal.GetLastPInvokeError(),
        BoardInstallPlatform.MacOs => renameExclusive(source, destination, RenameExcl) == 0 ? 0 : Marshal.GetLastPInvokeError(),
        _ => renameAtExclusive(AtFdcwd, source, AtFdcwd, destination, RenameNoReplace) == 0
            ? 0
            : Marshal.GetLastPInvokeError(),
    };

    private bool IsAlreadyExists(int error) => platform switch
    {
        BoardInstallPlatform.Windows => error is WindowsFileExists or WindowsAlreadyExists,
        _ => error == UnixExists,
    };
}

/// <summary>Owned filesystem and interprocess-lock boundary for app installation.</summary>
internal interface IBoardInstallFileSystem
{
    bool FileExists(string path);

    bool DirectoryExists(string path);

    bool IsSymbolicLink(string path);

    string Canonicalize(string path);

    void CreateDirectory(string path);

    void CreatePrivateDirectory(string path);

    void DeleteDirectory(string path);

    string ReadAllText(string path);

    void WriteAllText(string path, string contents);

    byte[] ReadAllBytes(string path);

    void WriteAllBytes(string path, byte[] contents);

    IReadOnlyList<string> EnumerateFiles(string directory);

    string ComputeFileHash(string path);

    /// <summary>Returns a stable device and inode identity for an existing directory.</summary>
    string GetDirectoryIdentity(string path);

    bool TryMoveDirectoryExclusive(string source, string destination);

    /// <summary>
    /// Acquires an exclusive interprocess lock for the install parent identified
    /// by the directory at <paramref name="canonicalDestination"/>, independent of
    /// temporary-directory settings, and holds it until disposal.
    /// </summary>
    IDisposable AcquireLock(string canonicalDestination);
}

/// <summary>Real filesystem adapter for app bundle build and installation.</summary>
internal sealed class SystemBoardInstallFileSystem : IBoardInstallFileSystem
{
    private const string LockDirectoryName = ".oc-fleet-board-app-locks";
    private const int LockRetryMilliseconds = 25;

    private readonly BoardInstallPlatform _platform;
    private readonly BoardInstallRename _rename;
    private readonly string _lockRoot;

    public SystemBoardInstallFileSystem()
        : this(null, null, null)
    {
    }

    internal SystemBoardInstallFileSystem(
        BoardInstallPlatform? platform,
        BoardInstallRename? rename,
        string? lockRoot = null)
    {
        _platform = platform ?? DetectPlatform(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());
        _rename = rename ?? new BoardInstallRename(
            _platform,
            BoardInstallNativeCalls.RenameExclusiveMacOs,
            BoardInstallNativeCalls.RenameNoReplaceLinux,
            BoardInstallNativeCalls.MoveFileEx);
        _lockRoot = lockRoot ?? DefaultLockRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    internal static BoardInstallPlatform DetectPlatform(bool windows, bool macOs)
    {
        if (windows)
        {
            return BoardInstallPlatform.Windows;
        }

        return macOs ? BoardInstallPlatform.MacOs : BoardInstallPlatform.Linux;
    }

    internal static bool IsLockContention(IOException error) =>
        error.HResult is 11 or 35 or unchecked((int)0x80070020) or unchecked((int)0x80070021);

    internal static string DefaultLockRoot(string home)
    {
        if (string.IsNullOrWhiteSpace(home))
        {
            throw new IOException("cannot determine the per-user lock directory");
        }

        return Path.Combine(Path.GetFullPath(home), LockDirectoryName);
    }

    internal static string ParseUnixIdentity(ReadOnlySpan<byte> buffer, BoardInstallPlatform platform)
    {
        ulong device;
        ulong inode;
        if (platform == BoardInstallPlatform.MacOs)
        {
            device = BinaryPrimitives.ReadUInt32LittleEndian(buffer[..4]);
            inode = BinaryPrimitives.ReadUInt64LittleEndian(buffer[8..16]);
        }
        else
        {
            device = BinaryPrimitives.ReadUInt64LittleEndian(buffer[..8]);
            inode = BinaryPrimitives.ReadUInt64LittleEndian(buffer[8..16]);
        }

        return string.Create(CultureInfo.InvariantCulture, $"{device:x}:{inode:x}");
    }

    internal static unsafe string ReadDirectoryIdentity(string path, BoardInstallPlatform platform)
    {
        if (platform == BoardInstallPlatform.Windows)
        {
            throw new IOException("directory identity is not supported on Windows");
        }

        byte* buffer = stackalloc byte[512];
        if (BoardInstallNativeCalls.Stat(path, buffer) != 0)
        {
            throw new IOException(
                $"cannot identify directory {path}: error {Marshal.GetLastPInvokeError()}");
        }

        return ParseUnixIdentity(new ReadOnlySpan<byte>(buffer, 512), platform);
    }

    public bool FileExists(string path) => File.Exists(path);

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public bool IsSymbolicLink(string path) => new FileInfo(path).LinkTarget is not null;

    public string Canonicalize(string path) => CanonicalPath.Resolve(path);

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public void CreatePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsWindows() || _platform == BoardInstallPlatform.Windows)
        {
            return;
        }

        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void DeleteDirectory(string path) => Directory.Delete(path, recursive: true);

    public string ReadAllText(string path) => File.ReadAllText(path);

    public void WriteAllText(string path, string contents) =>
        File.WriteAllText(path, contents, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

    public byte[] ReadAllBytes(string path) => File.ReadAllBytes(path);

    public void WriteAllBytes(string path, byte[] contents) => File.WriteAllBytes(path, contents);

    public IReadOnlyList<string> EnumerateFiles(string directory) =>
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories);

    public string ComputeFileHash(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public string GetDirectoryIdentity(string path) => ReadDirectoryIdentity(path, _platform);

    public bool TryMoveDirectoryExclusive(string source, string destination) =>
        _rename.TryRename(source, destination);

    internal IDisposable? TryAcquireLock(string directory)
    {
        var identity = GetDirectoryIdentity(directory);
        EnsureLockRoot(_lockRoot);
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var path = Path.Combine(_lockRoot, key + ".lock");
        try
        {
            return RunLockFiles.OpenOrCreateExclusive(path);
        }
        catch (IOException error) when (IsLockContention(error))
        {
            return null;
        }
    }

    public IDisposable AcquireLock(string canonicalDestination)
    {
        while (true)
        {
            IDisposable? lease = TryAcquireLock(canonicalDestination);
            if (lease is not null)
            {
                return lease;
            }

            Thread.Sleep(LockRetryMilliseconds);
        }
    }

    private void EnsureLockRoot(string root)
    {
        if (IsSymbolicLink(root) || FileExists(root))
        {
            throw new IOException($"lock directory {root} is not a safe directory");
        }

        if (!DirectoryExists(root))
        {
            CreatePrivateDirectory(root);
        }
    }
}

internal sealed partial class BoardAppBundle(
    string repoRoot,
    BoardCommandRunner commands,
    TextWriter output,
    bool isMacOs,
    IBoardProbe probe,
    IBoardInstallFileSystem files,
    string? hostRid = null,
    string defaultInstallDirectory = BoardAppBundle.DefaultInstallDirectory)
{
    internal const string AppBundleName = "BoardPrototype.app";
    internal const string BundleIdentifier = "dev.ocfleet.board";
    internal const string IconFileName = "AppIcon.icns";
    internal const string DefaultInstallDirectory = "/Applications";

    private const string SolutionPath = "apps/board-prototype/BoardPrototype.slnx";
    private const string AppProjectPath = "apps/board-prototype/BoardPrototype.Avalonia/BoardPrototype.Avalonia.csproj";
    private const string IconSourcePath = "apps/board-prototype/BoardPrototype.Avalonia/macos/AppIcon.icns";

    private readonly string _hostRid = hostRid ?? BoardMeasure.HostRid();
    private readonly string _defaultInstallDirectory = defaultInstallDirectory;

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex NumericVersionPattern();

    [GeneratedRegex(@"^\d+\)\s+(?<hash>[0-9A-Fa-f]{40})\s+""(?<name>.+)""$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentityLinePattern();

    [GeneratedRegex(@"(?:^|,\s*)OU=(?<team>[^,]+)", RegexOptions.CultureInvariant)]
    private static partial Regex CertificateTeamPattern();

    [GeneratedRegex(
        @"SHA-1 hash:\s*(?<hash>[0-9A-Fa-f]{40})\s*\r?\n-----BEGIN CERTIFICATE-----\r?\n(?<body>.*?)-----END CERTIFICATE-----",
        RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CertificateBlockPattern();

    public int Run(BoardAppOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var root = ValidateRoot(options.Root);
        if (!isMacOs)
        {
            throw new BoardException("board app packaging is supported only on macOS");
        }

        var buildDirectory = PrivateBuildDirectory();
        string? installDirectory = null;
        string? canonicalInstallDirectory = null;
        if (options.Install)
        {
            installDirectory = ResolveInstallDirectory(options.InstallDirectory);
            canonicalInstallDirectory = PrepareInstallDestination(buildDirectory, installDirectory);
        }

        SigningIdentity identity = ResolveIdentity(options.Identity);
        BoardAppVersion version = ReadDefaultVersion();
        var bundlePath = Path.Combine(buildDirectory, AppBundleName);
        BuildBundle(bundlePath, root, version, identity);
        if (options.Install)
        {
            var installedPath = Install(bundlePath, installDirectory!, canonicalInstallDirectory!, identity);
            output.WriteLine($"installed {AppBundleName} at {installedPath}");
        }

        output.WriteLine($"built {AppBundleName} at {bundlePath}");
        return 0;
    }

    private string PrivateBuildDirectory() =>
        Path.GetFullPath(
            Path.Combine(
                repoRoot,
                "artifacts",
                "board-app",
                "build-" + Guid.NewGuid().ToString("N")));

    private string PrepareInstallDestination(string buildDirectory, string installDirectory)
    {
        if (files.IsSymbolicLink(installDirectory))
        {
            throw new BoardException($"refusing to install into symbolic link {installDirectory}");
        }

        string canonicalInstall;
        try
        {
            canonicalInstall = files.Canonicalize(installDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot resolve install directory {installDirectory}: {error.Message}");
        }

        string canonicalBuild;
        try
        {
            canonicalBuild = files.Canonicalize(buildDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot resolve build directory {buildDirectory}: {error.Message}");
        }

        ValidateSafePath(canonicalInstall, "install directory");
        ValidateSafePath(canonicalBuild, "build directory");
        if (IsSameOrWithin(canonicalBuild, canonicalInstall)
            || IsSameOrWithin(canonicalInstall, canonicalBuild))
        {
            throw new BoardException(
                $"board app build output {canonicalBuild} overlaps install directory {canonicalInstall}");
        }

        return canonicalInstall;
    }

    private void ValidateSafePath(string canonicalPath, string description)
    {
        if (files.IsSymbolicLink(canonicalPath))
        {
            throw new BoardException($"refusing to use symbolic link {description} {canonicalPath}");
        }
    }

    internal static bool IsSameOrWithin(string candidate, string directory)
    {
        var child = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (string.Equals(child, parent, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = parent.EndsWith(Path.DirectorySeparatorChar) ? parent : parent + Path.DirectorySeparatorChar;
        return child.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal static string ValidateNumericVersion(string version)
    {
        if (!NumericVersionPattern().IsMatch(version))
        {
            throw new BoardException($"invalid board app version '{version}'");
        }

        return version;
    }

    internal static string CreateInfoPlist(BoardAppVersion version) =>
        $$"""
          <?xml version="1.0" encoding="UTF-8"?>
          <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
          <plist version="1.0">
          <dict>
              <key>CFBundleDevelopmentRegion</key>
              <string>en</string>
              <key>CFBundleDisplayName</key>
              <string>Fleet Board</string>
              <key>CFBundleExecutable</key>
              <string>BoardPrototype</string>
              <key>CFBundleIconFile</key>
              <string>AppIcon</string>
              <key>CFBundleIdentifier</key>
              <string>{{BundleIdentifier}}</string>
              <key>CFBundleInfoDictionaryVersion</key>
              <string>6.0</string>
              <key>CFBundleName</key>
              <string>BoardPrototype</string>
              <key>CFBundlePackageType</key>
              <string>APPL</string>
              <key>CFBundleShortVersionString</key>
              <string>{{version.Numeric}}</string>
              <key>CFBundleVersion</key>
              <string>{{version.Numeric}}</string>
              <key>LSMinimumSystemVersion</key>
              <string>12.0</string>
              <key>NSHighResolutionCapable</key>
              <true/>
              <key>board-version</key>
              <string>{{version.Full}}</string>
          </dict>
          </plist>
          """;

    internal static bool IsValidIconHeader(ReadOnlySpan<byte> data)
    {
        if (!HasIconMagic(data))
        {
            return false;
        }

        var declaredLength = BinaryPrimitives.ReadUInt32BigEndian(data[4..8]);
        return declaredLength == (uint)data.Length && HasValidIconChunks(data);
    }

    private static bool HasIconMagic(ReadOnlySpan<byte> data) =>
        data.Length >= 8
        && data[0] == (byte)'i'
        && data[1] == (byte)'c'
        && data[2] == (byte)'n'
        && data[3] == (byte)'s';

    private static bool HasValidIconChunks(ReadOnlySpan<byte> data)
    {
        var offset = 8;
        while (offset < data.Length)
        {
            var remaining = data.Length - offset;
            if (remaining < 8)
            {
                return false;
            }

            var chunkLength = BinaryPrimitives.ReadUInt32BigEndian(data[(offset + 4)..(offset + 8)]);
            if (chunkLength < 8 || chunkLength > (uint)remaining)
            {
                return false;
            }

            offset += (int)chunkLength;
        }

        return true;
    }

    internal static IReadOnlyList<SigningIdentity> ParseDevelopmentIdentities(string output)
    {
        var matches = new List<SigningIdentity>();
        foreach (var line in output.Split(
                     '\n',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            Match match = IdentityLinePattern().Match(line);
            if (!match.Success)
            {
                continue;
            }

            var name = match.Groups["name"].Value;
            if (!name.StartsWith("Apple Development", StringComparison.Ordinal))
            {
                continue;
            }

            matches.Add(new SigningIdentity(match.Groups["hash"].Value, name, string.Empty));
        }

        return matches;
    }

    internal static string? ReadHeaderValue(string output, string name)
    {
        var prefix = name + "=";
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
            {
                return trimmed[prefix.Length..];
            }
        }

        return null;
    }

    internal void SignBundle(string bundlePath, string macos, SigningIdentity identity)
    {
        var nested = files.EnumerateFiles(macos)
            .Select(path => (Path: path, Relative: Path.GetRelativePath(macos, path)))
            .Where(item => !string.Equals(item.Relative, "BoardPrototype", StringComparison.Ordinal))
            .OrderBy(item => item.Relative, StringComparer.Ordinal)
            .ToArray();
        foreach (var item in nested)
        {
            commands.Run(
                ["codesign", "--force", "--sign", identity.Hash, item.Path],
                repoRoot,
                label: $"sign {item.Relative}");
        }

        commands.Run(
            ["codesign", "--force", "--sign", identity.Hash, bundlePath],
            repoRoot,
            label: "sign board app bundle");
    }

    internal void VerifySignature(string bundlePath, SigningIdentity identity)
    {
        commands.Run(
            ["codesign", "--verify", "--deep", "--strict", bundlePath],
            repoRoot,
            label: "verify board app signature");
        ProcessResult details = commands.Run(
            ["codesign", "-d", "--verbose=4", bundlePath],
            repoRoot,
            label: "inspect board app signature");
        var text = $"{details.StdOut}\n{details.StdErr}";
        var authority = ReadHeaderValue(text, "Authority");
        if (!string.Equals(authority, identity.Name, StringComparison.Ordinal))
        {
            throw new BoardException(
                $"board app signature authority '{authority ?? "<missing>"}' does not match selected identity '{identity.Name}'");
        }

        var team = ReadHeaderValue(text, "TeamIdentifier");
        if (!string.Equals(team, identity.Team, StringComparison.Ordinal))
        {
            throw new BoardException(
                $"board app signature team '{team ?? "<missing>"}' does not match selected identity team '{identity.Team}'");
        }
    }

    internal void SignAndVerifyBundle(string bundlePath, string macos, SigningIdentity identity)
    {
        SignBundle(bundlePath, macos, identity);
        VerifySignature(bundlePath, identity);
    }

    private string ValidateRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new BoardException("board app --root must not be blank");
        }

        var trimmed = root.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
        {
            throw new BoardException("board app --root must be an absolute path");
        }

        if (!files.DirectoryExists(trimmed))
        {
            throw new BoardException($"board app --root directory does not exist: {trimmed}");
        }

        var fullPath = Path.GetFullPath(trimmed);
        if (!probe.HasBoard(fullPath))
        {
            throw new BoardException($"board app --root is not an initialized fleet board: {fullPath}");
        }

        return fullPath;
    }

    private BoardAppVersion ReadDefaultVersion()
    {
        var packagePath = Path.Combine(repoRoot, "plugin", "package.json");
        string packageVersion;
        try
        {
            using JsonDocument document = JsonDocument.Parse(files.ReadAllText(packagePath));
            if (!document.RootElement.TryGetProperty("version", out JsonElement versionElement)
                || versionElement.ValueKind != JsonValueKind.String)
            {
                throw new BoardException($"{packagePath} must declare a string version");
            }

            packageVersion = ValidateNumericVersion(versionElement.GetString()!);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new BoardException($"cannot read {packagePath}: {error.Message}");
        }

        ProcessResult commit = commands.Run(
            ["git", "rev-parse", "--short", "HEAD"],
            repoRoot,
            label: "read git commit hash");
        var hash = commit.StdOut.Trim();
        if (hash.Length == 0)
        {
            throw new BoardException("git rev-parse --short HEAD returned an empty commit hash");
        }

        return new BoardAppVersion(packageVersion, $"{packageVersion}+{hash}");
    }

    internal SigningIdentity ResolveIdentity(string? identity)
    {
        string? selector = null;
        if (identity is not null)
        {
            selector = identity.Trim();
            if (selector.Length == 0)
            {
                throw new BoardException("board app --identity must not be blank");
            }

            if (selector == "-")
            {
                throw new BoardException("board app refuses ad-hoc signing identity '-'");
            }
        }

        ProcessResult result = commands.Run(
            ["security", "find-identity", "-v", "-p", "codesigning"],
            repoRoot,
            label: "find signing identity");
        IReadOnlyList<SigningIdentity> matches = ParseDevelopmentIdentities(result.StdOut);
        SigningIdentity selected = selector is null ? SelectSoleIdentity(matches) : SelectIdentity(matches, selector);
        var team = ReadCertificateTeam(selected);
        if (team.Length == 0)
        {
            throw new BoardException(
                $"Apple Development signing identity '{selected.Name}' does not report a team identifier");
        }

        return selected with { Team = team };
    }

    private string ReadCertificateTeam(SigningIdentity identity)
    {
        ProcessResult result = commands.Run(
            ["security", "find-certificate", "-Z", "-a", "-c", identity.Name, "-p"],
            repoRoot,
            label: "read signing certificate");
        string pem = SelectCertificatePem(result.StdOut, identity.Hash, identity.Name);
        X509Certificate2 certificate;
        try
        {
            certificate = X509Certificate2.CreateFromPem(pem);
        }
        catch (CryptographicException error)
        {
            throw new BoardException(
                $"cannot parse signing certificate for '{identity.Name}': {error.Message}");
        }

        using (certificate)
        {
            Match match = CertificateTeamPattern().Match(certificate.Subject);
            return match.Success ? match.Groups["team"].Value : string.Empty;
        }
    }

    internal static string SelectCertificatePem(string output, string hash, string name)
    {
        Match[] matches = CertificateBlockPattern().Matches(output)
            .Where(match => string.Equals(
                match.Groups["hash"].Value,
                hash,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length == 0)
        {
            throw new BoardException(
                $"signing certificate for '{name}' with hash {hash} was not found");
        }

        if (matches.Length > 1)
        {
            throw new BoardException(
                $"signing certificate for '{name}' with hash {hash} is ambiguous");
        }

        return $"-----BEGIN CERTIFICATE-----\n{matches[0].Groups["body"].Value}-----END CERTIFICATE-----\n";
    }

    private static SigningIdentity SelectSoleIdentity(IReadOnlyList<SigningIdentity> matches)
    {
        if (matches.Count == 0)
        {
            throw new BoardException("no Apple Development signing identity is installed");
        }

        if (matches.Count > 1)
        {
            throw new BoardException("multiple Apple Development signing identities are installed; pass --identity");
        }

        return matches[0];
    }

    private static SigningIdentity SelectIdentity(IReadOnlyList<SigningIdentity> matches, string selector)
    {
        SigningIdentity[] selected = matches
            .Where(identity => string.Equals(identity.Hash, selector, StringComparison.OrdinalIgnoreCase)
                || string.Equals(identity.Name, selector, StringComparison.Ordinal))
            .ToArray();
        if (selected.Length == 0)
        {
            throw new BoardException($"Apple Development signing identity '{selector}' is not installed");
        }

        if (selected.Length > 1)
        {
            throw new BoardException($"Apple Development signing identity '{selector}' is ambiguous");
        }

        return selected[0];
    }

    private void BuildBundle(string bundlePath, string root, BoardAppVersion version, SigningIdentity identity)
    {
        var buildDirectory = Path.GetDirectoryName(bundlePath)!;
        files.CreatePrivateDirectory(buildDirectory);

        var contents = Path.Combine(bundlePath, "Contents");
        var macos = Path.Combine(contents, "MacOS");
        var resources = Path.Combine(contents, "Resources");
        files.CreateDirectory(macos);
        files.CreateDirectory(resources);

        Publish(macos);
        if (!files.FileExists(Path.Combine(macos, "BoardPrototype")))
        {
            throw new BoardException("board app publish did not produce Contents/MacOS/BoardPrototype");
        }

        files.WriteAllText(Path.Combine(contents, "Info.plist"), CreateInfoPlist(version));
        CopyIcon(resources);
        files.WriteAllText(Path.Combine(resources, "board-root"), root + "\n");
        files.WriteAllText(Path.Combine(resources, "board-version"), version.Full + "\n");
        SignAndVerifyBundle(bundlePath, macos, identity);
    }

    private void Publish(string macos)
    {
        var solution = Path.Combine(repoRoot, SolutionPath);
        var project = Path.Combine(repoRoot, AppProjectPath);
        commands.Run(
            ["dotnet", "restore", solution, "--locked-mode", "--nologo"],
            repoRoot,
            label: "restore board app solution");
        commands.Run(
            [
                "dotnet",
                "publish",
                project,
                "-c",
                "Release",
                "-r",
                _hostRid,
                "--self-contained",
                "true",
                "-o",
                macos,
                "--nologo",
                "-p:NuGetLockFilePath=obj/packages.lock.json",
                "-p:ContinuousIntegrationBuild=true",
                "-p:Deterministic=true",
            ],
            repoRoot,
            label: "publish board app");
    }

    private void CopyIcon(string resources)
    {
        var source = Path.Combine(repoRoot, IconSourcePath);
        byte[] icon;
        try
        {
            icon = files.ReadAllBytes(source);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot read app icon {source}: {error.Message}");
        }

        if (!IsValidIconHeader(icon))
        {
            throw new BoardException($"app icon {source} is not a valid .icns file");
        }

        files.WriteAllBytes(Path.Combine(resources, IconFileName), icon);
    }

    private string Install(
        string bundlePath,
        string installDirectory,
        string canonicalDirectory,
        SigningIdentity identity)
    {
        try
        {
            files.CreateDirectory(installDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot create install directory {installDirectory}: {error.Message}");
        }

        using IDisposable lease = AcquireInstallLock(canonicalDirectory);
        return InstallLocked(bundlePath, canonicalDirectory, identity);
    }

    private IDisposable AcquireInstallLock(string canonicalDirectory)
    {
        try
        {
            return files.AcquireLock(canonicalDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot lock install destination {canonicalDirectory}: {error.Message}");
        }
    }

    private string InstallLocked(string bundlePath, string directory, SigningIdentity identity)
    {
        var target = Path.Combine(directory, AppBundleName);
        if (files.IsSymbolicLink(target))
        {
            throw new BoardException($"refusing to replace symbolic link {target}");
        }

        if (files.FileExists(target))
        {
            throw new BoardException($"refusing to replace non-bundle path {target}");
        }

        string? existingIdentity = null;
        if (files.DirectoryExists(target))
        {
            existingIdentity = BindExistingBundle(target);
        }

        var staging = Path.Combine(directory, $".{AppBundleName}.staging-{Guid.NewGuid():N}");
        var backup = Path.Combine(directory, $".{AppBundleName}.backup-{Guid.NewGuid():N}");
        try
        {
            CreateStaging(staging);
            commands.Run(
                ["ditto", bundlePath, staging],
                repoRoot,
                label: "copy board app to install staging");
            VerifySignature(staging, identity);
            VerifyExactCopy(bundlePath, staging);
            if (existingIdentity is not null)
            {
                EnsureIdentity(target, existingIdentity, "existing bundle");
            }

            return Promote(staging, target, backup, existingIdentity);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            CleanupStagingAfterFailure(staging, error);
            throw;
        }
    }

    private string BindExistingBundle(string target)
    {
        string before = RequireIdentity(target, "existing bundle");
        var identifier = ReadBundleIdentifier(target);
        string after = RequireIdentity(target, "existing bundle");
        if (!string.Equals(before, after, StringComparison.Ordinal))
        {
            throw new BoardException($"existing bundle at {target} changed while validating its identity");
        }

        if (!string.Equals(identifier, BundleIdentifier, StringComparison.Ordinal))
        {
            throw new BoardException(
                $"refusing to replace existing bundle at {target}: bundle identifier is not {BundleIdentifier}");
        }

        return after;
    }

    private string RequireIdentity(string path, string description)
    {
        try
        {
            return files.GetDirectoryIdentity(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot identify {description} {path}: {error.Message}");
        }
    }

    private void EnsureIdentity(string path, string expected, string description)
    {
        var actual = RequireIdentity(path, description);
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new BoardException(
                $"{description} at {path} changed: expected identity {expected}, found {actual}");
        }
    }

    private void CreateStaging(string staging)
    {
        try
        {
            files.CreatePrivateDirectory(staging);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot create install staging {staging}: {error.Message}");
        }
    }

    private void CleanupStagingAfterFailure(string staging, Exception failure)
    {
        if (!files.DirectoryExists(staging))
        {
            return;
        }

        try
        {
            files.DeleteDirectory(staging);
        }
        catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
        {
            throw new BoardException(
                $"{failure.Message}; failed to remove staging {staging}: {cleanup.Message}");
        }
    }

    private void VerifyExactCopy(string source, string staging)
    {
        string[] sourceFiles = RelativeFiles(source);
        string[] stagedFiles = RelativeFiles(staging);
        if (!sourceFiles.SequenceEqual(stagedFiles, StringComparer.Ordinal))
        {
            throw new BoardException($"staged board app copy does not match {source}: file list differs");
        }

        foreach (var relative in sourceFiles)
        {
            var expected = files.ComputeFileHash(Path.Combine(source, relative));
            var actual = files.ComputeFileHash(Path.Combine(staging, relative));
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                throw new BoardException($"staged board app copy does not match {source}: {relative} differs");
            }
        }
    }

    private string[] RelativeFiles(string directory) =>
        files.EnumerateFiles(directory)
            .Select(path => Path.GetRelativePath(directory, path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

    private string Promote(
        string staging,
        string target,
        string backup,
        string? existingIdentity)
    {
        var movedExisting = false;
        if (existingIdentity is not null)
        {
            EnsureIdentity(target, existingIdentity, "existing bundle");
            movedExisting = TryMoveToBackup(target, backup);
            EnsureIdentity(backup, existingIdentity, "backup");
        }

        bool promoted;
        try
        {
            promoted = files.TryMoveDirectoryExclusive(staging, target);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var failure = new BoardException($"cannot replace {target}: {error.Message}");
            if (movedExisting)
            {
                RestoreBackupAfterFailedPromotion(failure, target, backup, existingIdentity!);
            }

            throw failure;
        }

        if (!promoted)
        {
            var collision = new BoardException($"cannot replace {target}: destination is occupied by another item");
            if (movedExisting)
            {
                RestoreBackupAfterFailedPromotion(collision, target, backup, existingIdentity!);
            }

            throw collision;
        }

        if (movedExisting)
        {
            RemoveBackup(target, backup, existingIdentity!);
        }

        return target;
    }

    private bool TryMoveToBackup(string target, string backup)
    {
        bool moved;
        try
        {
            moved = files.TryMoveDirectoryExclusive(target, backup);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new BoardException($"cannot replace {target}: cannot move existing bundle to backup: {error.Message}");
        }

        if (!moved)
        {
            throw new BoardException($"cannot replace {target}: backup destination {backup} is occupied");
        }

        return true;
    }

    private void RemoveBackup(string target, string backup, string existingIdentity)
    {
        try
        {
            EnsureIdentity(backup, existingIdentity, "backup");
        }
        catch (BoardException error)
        {
            throw new BoardException($"installed {target} but {error.Message}; backup retained at {backup}");
        }

        try
        {
            files.DeleteDirectory(backup);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"installed {target} but cannot remove backup {backup}: {error.Message}");
        }
    }

    private void RestoreBackupAfterFailedPromotion(
        BoardException failure,
        string target,
        string backup,
        string existingIdentity)
    {
        try
        {
            EnsureIdentity(backup, existingIdentity, "backup");
        }
        catch (BoardException error)
        {
            throw new BoardException(
                $"{failure.Message}; {error.Message}; backup retained at {backup}");
        }

        if (files.DirectoryExists(target) || files.FileExists(target) || files.IsSymbolicLink(target))
        {
            throw new BoardException(
                $"{failure.Message}; failed to restore the previous bundle: destination is occupied; backup retained at {backup}");
        }

        bool restored;
        try
        {
            restored = files.TryMoveDirectoryExclusive(backup, target);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new BoardException(
                $"{failure.Message}; failed to restore the previous bundle: {error.Message}; backup retained at {backup}");
        }

        if (!restored)
        {
            throw new BoardException(
                $"{failure.Message}; failed to restore the previous bundle: destination is occupied; backup retained at {backup}");
        }
    }

    private string ReadBundleIdentifier(string bundlePath)
    {
        var plistPath = Path.Combine(bundlePath, "Contents", "Info.plist");
        if (files.IsSymbolicLink(plistPath))
        {
            throw new BoardException($"cannot read existing bundle Info.plist {plistPath}: symbolic link");
        }

        string contents;
        try
        {
            contents = files.ReadAllText(plistPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot read existing bundle Info.plist {plistPath}: {error.Message}");
        }

        return ExtractBundleIdentifier(plistPath, ParsePlist(plistPath, contents));
    }

    private static XDocument ParsePlist(string plistPath, string contents)
    {
        try
        {
            using var text = new StringReader(contents);
            using var reader = XmlReader.Create(
                text,
                new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Ignore,
                    XmlResolver = null,
                });
            return XDocument.Load(reader);
        }
        catch (XmlException error)
        {
            throw MalformedPlist(plistPath, error.Message);
        }
    }

    private static string ExtractBundleIdentifier(string plistPath, XDocument document)
    {
        XElement dictionary = RequirePlistDictionary(plistPath, document);
        XElement[] entries = dictionary.Elements().ToArray();
        if (entries.Length % 2 != 0)
        {
            throw MalformedPlist(plistPath, "dictionary entries must be key/value pairs");
        }

        var identifiers = new List<string>();
        for (var index = 0; index < entries.Length; index += 2)
        {
            XElement key = entries[index];
            XElement value = entries[index + 1];
            ValidateEntry(plistPath, key, value);
            if (string.Equals(key.Value, "CFBundleIdentifier", StringComparison.Ordinal))
            {
                identifiers.Add(ReadIdentifier(plistPath, value));
            }
        }

        if (identifiers.Count == 0)
        {
            throw MalformedPlist(plistPath, "CFBundleIdentifier is missing");
        }

        if (identifiers.Count > 1)
        {
            throw MalformedPlist(plistPath, "CFBundleIdentifier must be unique");
        }

        return identifiers[0];
    }

    private static XElement RequirePlistDictionary(string plistPath, XDocument document)
    {
        XElement? root = document.Root;
        if (root is null || !NameIs(root, "plist"))
        {
            throw MalformedPlist(plistPath, "root element must be plist");
        }

        XElement[] children = root.Elements().ToArray();
        if (children.Length != 1 || !NameIs(children[0], "dict"))
        {
            throw MalformedPlist(plistPath, "plist must contain one dictionary");
        }

        return children[0];
    }

    private static void ValidateEntry(string plistPath, XElement key, XElement value)
    {
        if (!NameIs(key, "key"))
        {
            throw MalformedPlist(plistPath, "dictionary entries must start with key");
        }

        if (!IsPlistValue(value))
        {
            throw MalformedPlist(plistPath, "dictionary value is not a plist value");
        }
    }

    private static string ReadIdentifier(string plistPath, XElement value)
    {
        if (!NameIs(value, "string"))
        {
            throw MalformedPlist(plistPath, "CFBundleIdentifier must be a string");
        }

        var trimmed = value.Value.Trim();
        if (trimmed.Length == 0)
        {
            throw MalformedPlist(plistPath, "CFBundleIdentifier must not be blank");
        }

        return trimmed;
    }

    private static bool NameIs(XElement element, string name) =>
        element.Name == XName.Get(name);

    private static readonly HashSet<string> PlistValueNames = new(StringComparer.Ordinal)
    {
        "string",
        "integer",
        "real",
        "true",
        "false",
        "date",
        "data",
        "array",
        "dict",
    };

    private static bool IsPlistValue(XElement element) =>
        element.Name.Namespace == XNamespace.None
        && PlistValueNames.Contains(element.Name.LocalName);

    private static BoardException MalformedPlist(string path, string reason) =>
        new($"cannot read existing bundle Info.plist {path}: malformed plist: {reason}");

    private string ResolveInstallDirectory(string? installDirectory)
    {
        var directory = installDirectory ?? _defaultInstallDirectory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new BoardException("board app --install-dir must not be blank");
        }

        return Path.GetFullPath(directory.Trim());
    }
}
