// The VM runner host and guests are POSIX (macOS/Linux); Unix mode calls are
// only reached on those platforms.
#pragma warning disable CA1416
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

    public byte[] Create(string directory, string? excludeRelativePrefix = null)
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
                var entry = new UstarTarEntry(TarEntryType.RegularFile, relative)
                {
                    DataStream = new MemoryStream(ReadFile(path)),
                    Mode = (UnixFileMode)Convert.ToInt32(GetMode(path), 8),
                    ModificationTime = DateTimeOffset.UnixEpoch,
                    Uid = 0,
                    Gid = 0,
                    UserName = string.Empty,
                    GroupName = string.Empty,
                };
                writer.WriteEntry(entry);
            }
        }

        return output.ToArray();
    }

    public static void Extract(byte[] payload, string destination, bool skipModes)
    {
        Directory.CreateDirectory(destination);
        using var input = new MemoryStream(payload, writable: false);
        using var reader = new TarReader(input);
        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            var relative = SafeArchivePath.Validate(entry.Name);
            if (relative.Length == 0)
            {
                if (entry.EntryType is TarEntryType.Directory)
                {
                    continue;
                }

                throw new ArchiveException("unsafe_archive", $"archive member is not a directory at the archive root: {entry.Name}");
            }

            var target = SafeArchivePath.Resolve(destination, relative);
            if (entry.EntryType is TarEntryType.Directory)
            {
                Directory.CreateDirectory(target);
                continue;
            }

            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
            {
                throw new ArchiveException("unsafe_archive", $"archive member is not a regular file: {entry.Name}");
            }

            var parent = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(parent);
            using var file = File.Create(target);
            if (entry.DataStream is not null)
            {
                entry.DataStream.CopyTo(file);
            }

            if (!skipModes)
            {
                File.SetUnixFileMode(target, entry.Mode);
            }
        }
    }

    public static void ExtractZip(byte[] payload, string destination, bool skipModes)
    {
        Directory.CreateDirectory(destination);
        using var input = new MemoryStream(payload, writable: false);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            var isDirectory = entry.FullName.EndsWith('/', StringComparison.Ordinal);
            var relative = SafeArchivePath.Validate(entry.FullName);
            if (relative.Length == 0)
            {
                if (isDirectory)
                {
                    continue;
                }

                throw new ArchiveException("unsafe_archive", $"archive member is not a directory at the archive root: {entry.FullName}");
            }

            var target = SafeArchivePath.Resolve(destination, relative);
            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }

            var parent = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(parent);
            using var source = entry.Open();
            using var file = File.Create(target);
            source.CopyTo(file);
            if (!skipModes)
            {
                File.SetUnixFileMode(target, ToUnixMode(entry.ExternalAttributes));
            }
        }
    }

    public static int ToExternalAttributes(UnixFileMode mode) => (int)((0x8000 | (int)mode) << 16);

    public static UnixFileMode ToUnixMode(int externalAttributes)
    {
        var mode = (externalAttributes >> 16) & 0x1FF;
        return mode == 0 ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead : (UnixFileMode)mode;
    }



    private IEnumerable<string> EnumerateFiles(string root, string? excludePrefix)
    {
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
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

    private static string GetMode(string path)
    {
        var mode = File.GetUnixFileMode(path);
        return Convert.ToString((int)mode, 8);
    }
}
