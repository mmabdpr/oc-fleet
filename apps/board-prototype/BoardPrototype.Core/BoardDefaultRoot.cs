using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>
/// Resolves the workspace root and build identity for an installed board app.
/// Metadata lives beside the executable's Contents/MacOS directory in
/// Contents/Resources and is read through the owned file port; the current
/// workspace is only consulted after an explicit or bundled root is absent or
/// unusable.
/// </summary>
public static class BoardDefaultRoot
{
    public const string BundledRootFileName = "board-root";

    public const string BundledVersionFileName = "board-version";

    public static string Resolve(
        string? explicitRoot,
        string? processPath,
        string currentDirectory,
        IFleetFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(currentDirectory);
        ArgumentNullException.ThrowIfNull(files);

        if (explicitRoot is not null)
        {
            if (string.IsNullOrWhiteSpace(explicitRoot))
            {
                throw new ArgumentException("board root must not be blank", nameof(explicitRoot));
            }

            return Path.GetFullPath(explicitRoot, currentDirectory);
        }

        return ReadBundledRoot(processPath, files) ?? Path.GetFullPath(currentDirectory);
    }

    public static string? ReadBundledVersion(string? processPath, IFleetFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(files);

        string? resources = ResourcesDirectory(processPath);
        if (resources is null)
        {
            return null;
        }

        string? contents = ReadOptional(files, Path.Combine(resources, BundledVersionFileName));
        if (contents is null)
        {
            return null;
        }

        var trimmed = contents.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static string? ReadBundledRoot(string? processPath, IFleetFileSystem files)
    {
        string? resources = ResourcesDirectory(processPath);
        if (resources is null)
        {
            return null;
        }

        string? contents = ReadOptional(files, Path.Combine(resources, BundledRootFileName));
        if (contents is null)
        {
            return null;
        }

        var trimmed = contents.Trim();
        if (trimmed.Length == 0 || !Path.IsPathFullyQualified(trimmed))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string? ResourcesDirectory(string? processPath)
    {
        if (string.IsNullOrWhiteSpace(processPath))
        {
            return null;
        }

        string fullPath = Path.GetFullPath(processPath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (directory is null)
        {
            return null;
        }

        return Path.GetFullPath(Path.Combine(directory, "..", "Resources"));
    }

    private static string? ReadOptional(IFleetFileSystem files, string path)
    {
        try
        {
            return files.ReadAllText(path);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
