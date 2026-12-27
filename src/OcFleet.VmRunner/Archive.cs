using System.Formats.Tar;
using System.IO.Compression;

namespace OcFleet.VmRunner;

internal static class SafeArchivePath
{
    public static string Validate(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArchiveException("unsafe_archive", "archive member name is empty");
        }

        if (name[0] == '/' || name.Contains('\\', StringComparison.Ordinal))
        {
            throw new ArchiveException("unsafe_archive", $"archive member path is not relative: {name}");
        }

        var normalized = name.TrimEnd('/');
        var parts = normalized.Split('/');
        var safeParts = new List<string>();
        foreach (var part in parts)
        {
            if (part.Length == 0 || part == ".." || (part == "." && safeParts.Count > 0))
            {
                throw new ArchiveException("unsafe_archive", $"archive member path is unsafe: {name}");
            }

            if (part == ".")
            {
                continue;
            }

            safeParts.Add(part);
        }

        return string.Join('/', safeParts);
    }

    public static string Resolve(string destination, string relative)
    {
        var root = Path.GetFullPath(destination);
        var target = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = root[^1] == Path.DirectorySeparatorChar
            ? root
            : root + Path.DirectorySeparatorChar;
        if (!target.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new ArchiveException("unsafe_archive", $"archive member escapes the destination: {relative}");
        }

        return target;
    }
}

internal sealed class WorkspaceTar
{
    private readonly IReadOnlyList<string> _excludes;

    public WorkspaceTar(IReadOnlyList<string> excludes)
    {
        _excludes = excludes;
    }

    public byte[] Create(string directory, string? excludeRelativePrefix = null, bool isWindows = false)
    {
        if (!Directory.Exists(directory))
        {
            throw new ArchiveException("archive_missing", $"source directory does not exist: {directory}");
        }

        var root = Path.GetFullPath(directory);
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            foreach (var path in EnumerateFiles(root, excludeRelativePrefix))
            {
                var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                var entry = new UstarTarEntry(TarEntryType.RegularFile, relative);
                using var data = new MemoryStream(ReadFile(path));
                entry.DataStream = data;
                entry.Mode = (UnixFileMode)Convert.ToInt32(GetMode(path, isWindows), 8);
                entry.ModificationTime = DateTimeOffset.UnixEpoch;
                entry.Uid = 0;
                entry.Gid = 0;
                entry.UserName = string.Empty;
                entry.GroupName = string.Empty;
                writer.WriteEntry(entry);
            }
        }

        return output.ToArray();
    }

    public static void Extract(byte[] payload, string approvedRoot, string destination, bool skipModes, bool isWindows = false)
    {
        using var input = new MemoryStream(payload, writable: false);
        ValidateTar(input);
        var fullDestination = ResolveApprovedDestination(approvedRoot, destination);
        var staging = CreateStagingDirectory(fullDestination);
        try
        {
            input.Position = 0;
            WriteTarToStaging(input, staging, skipModes, isWindows);
            PublishStaging(staging, fullDestination);
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    public static void ExtractZip(byte[] payload, string approvedRoot, string destination, bool skipModes, bool isWindows = false)
    {
        using var input = new MemoryStream(payload, writable: false);
        ValidateZip(input);
        var fullDestination = ResolveApprovedDestination(approvedRoot, destination);
        var staging = CreateStagingDirectory(fullDestination);
        try
        {
            input.Position = 0;
            WriteZipToStaging(input, staging, skipModes, isWindows);
            PublishStaging(staging, fullDestination);
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    private static void ValidateTar(Stream input)
    {
        try
        {
            using var reader = new TarReader(input, leaveOpen: true);
            while (reader.GetNextEntry(copyData: true) is { } entry)
            {
                if (entry.Format is not (TarEntryFormat.Ustar or TarEntryFormat.Pax or TarEntryFormat.Gnu))
                {
                    throw new ArchiveException(
                        "unsafe_archive",
                        $"the archive uses an unsupported tar format: {entry.Format}");
                }

                _ = ValidateEntry(
                    entry.Name,
                    entry.EntryType is TarEntryType.Directory,
                    entry.EntryType is TarEntryType.RegularFile);
            }
        }
        catch (InvalidDataException error)
        {
            throw new ArchiveException("unsafe_archive", $"the archive is not a valid tar: {error.Message}");
        }
        catch (EndOfStreamException error)
        {
            throw new ArchiveException("unsafe_archive", $"the archive is not a valid tar: {error.Message}");
        }
    }

    private static void ValidateZip(Stream input)
    {
        try
        {
            using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                _ = ValidateEntry(entry.FullName, IsZipDirectory(entry), true);
            }
        }
        catch (InvalidDataException error)
        {
            throw new ArchiveException("unsafe_archive", $"the archive is not a valid zip: {error.Message}");
        }
    }

    private static void WriteTarToStaging(Stream input, string staging, bool skipModes, bool isWindows)
    {
        using var reader = new TarReader(input, leaveOpen: true);
        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            var isDirectory = entry.EntryType is TarEntryType.Directory;
            var relative = ValidateEntry(
                entry.Name,
                isDirectory,
                entry.EntryType is TarEntryType.RegularFile);
            if (relative.Length == 0)
            {
                continue;
            }

            var target = SafeArchivePath.Resolve(staging, relative);
            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }

            var parent = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(parent);
            using (FileStream file = File.Create(target))
            {
                entry.DataStream?.CopyTo(file);
            }

            if (!skipModes)
            {
                ApplyUnixMode(target, entry.Mode, isWindows);
            }
        }
    }

    private static void WriteZipToStaging(Stream input, string staging, bool skipModes, bool isWindows)
    {
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            var isDirectory = IsZipDirectory(entry);
            var relative = ValidateEntry(entry.FullName, isDirectory, true);
            if (relative.Length == 0)
            {
                continue;
            }

            var target = SafeArchivePath.Resolve(staging, relative);
            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }

            var parent = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(parent);
            using (Stream source = entry.Open())
            using (FileStream file = File.Create(target))
            {
                source.CopyTo(file);
            }

            if (!skipModes)
            {
                ApplyUnixMode(target, ToUnixMode(entry.ExternalAttributes), isWindows);
            }
        }
    }

    private static string ValidateEntry(string name, bool isDirectory, bool isRegularFile)
    {
        var relative = SafeArchivePath.Validate(name);
        if (relative.Length == 0)
        {
            if (isDirectory)
            {
                return relative;
            }

            throw new ArchiveException("unsafe_archive", $"archive member is not a directory at the archive root: {name}");
        }

        if (!isDirectory && !isRegularFile)
        {
            throw new ArchiveException("unsafe_archive", $"archive member is not a regular file: {name}");
        }

        return relative;
    }

    private static bool IsZipDirectory(ZipArchiveEntry entry) =>
        entry.FullName.EndsWith('/', StringComparison.Ordinal);

    private static string ResolveApprovedDestination(string approvedRoot, string destination)
    {
        var fullRoot = Path.GetFullPath(approvedRoot);
        var fullDestination = Path.GetFullPath(destination);
        if (string.Equals(fullDestination, fullRoot, StringComparison.Ordinal))
        {
            return fullDestination;
        }

        var prefix = fullRoot[^1] == Path.DirectorySeparatorChar
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        if (!fullDestination.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new ArchiveException("unsafe_archive", $"archive destination is outside the approved root: {destination}");
        }

        var relative = Path.GetRelativePath(fullRoot, fullDestination).Replace(Path.DirectorySeparatorChar, '/');
        EnsurePathHasNoLinks(fullRoot, relative);
        return fullDestination;
    }

    private static string CreateStagingDirectory(string fullDestination)
    {
        Directory.CreateDirectory(fullDestination);
        var staging = Path.Combine(fullDestination, $".oc-fleet-staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        return staging;
    }

    private static void PublishStaging(string staging, string fullDestination)
    {
        var directories = Directory.EnumerateDirectories(staging, "*", SearchOption.AllDirectories)
            .Select(path => RelativePath(staging, path))
            .ToArray();
        Array.Sort(directories, StringComparer.Ordinal);
        var files = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
            .Select(path => RelativePath(staging, path))
            .ToArray();
        Array.Sort(files, StringComparer.Ordinal);
        foreach (var relative in directories)
        {
            EnsurePathHasNoLinks(fullDestination, relative);
        }

        foreach (var relative in files)
        {
            EnsurePathHasNoLinks(fullDestination, relative);
        }

        foreach (var relative in directories)
        {
            Directory.CreateDirectory(SafeArchivePath.Resolve(fullDestination, relative));
        }

        foreach (var relative in files)
        {
            var source = SafeArchivePath.Resolve(staging, relative);
            var target = SafeArchivePath.Resolve(fullDestination, relative);
            // The preflight above rejected any existing link on the target path.
            // Removing an existing regular target before copying replaces the
            // directory entry instead of writing through any other hard link.
            if (File.Exists(target))
            {
                File.Delete(target);
            }

            File.Copy(source, target);
            File.Delete(source);
        }
    }

    private static string RelativePath(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

    private static void EnsurePathHasNoLinks(string root, string relative)
    {
        var current = root;
        foreach (var part in relative.Split('/'))
        {
            current = Path.Combine(current, part);
            if (IsLink(current))
            {
                throw new ArchiveException("unsafe_archive", $"archive destination path is a link: {relative}");
            }
        }
    }

    private static bool IsLink(string path) =>
        new FileInfo(path).LinkTarget is not null;

    public static int ToExternalAttributes(UnixFileMode mode) => (0x8000 | (int)mode) << 16;

    public static UnixFileMode ToUnixMode(int externalAttributes)
    {
        var mode = (externalAttributes >> 16) & 0x1FF;
        return mode == 0 ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead : (UnixFileMode)mode;
    }



    private IEnumerable<string> EnumerateFiles(string root, string? excludePrefix)
    {
        IEnumerable<string> files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !IsExcluded(root, path, excludePrefix))
            .OrderBy(path => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'), StringComparer.Ordinal);
        return files;
    }

    private bool IsExcluded(string root, string path, string? excludePrefix)
    {
        var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
        if (excludePrefix is not null && relative.StartsWith(excludePrefix, StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var exclude in _excludes)
        {
            if (relative == exclude || relative.StartsWith(exclude + "/", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static byte[] ReadFile(string path) => File.ReadAllBytes(path);

    private static string GetMode(string path, bool isWindows)
    {
        if (OperatingSystem.IsWindows() || isWindows)
        {
            throw new PlatformNotSupportedException("Unix file modes are not supported on this platform.");
        }

        UnixFileMode mode = File.GetUnixFileMode(path);
        return Convert.ToString((int)mode, 8);
    }

    private static void ApplyUnixMode(string path, UnixFileMode mode, bool isWindows)
    {
        if (OperatingSystem.IsWindows() || isWindows)
        {
            throw new PlatformNotSupportedException("Unix file modes are not supported on this platform.");
        }

        File.SetUnixFileMode(path, mode);
    }
}
