namespace OcFleet.Core;

/// <summary>A file read from a task worktree, ready to become an attachment.</summary>
/// <param name="FileName">The file's base name, used when the caller supplies no name.</param>
/// <param name="Content">The file bytes.</param>
public sealed record AttachmentSource(string FileName, byte[] Content);

/// <summary>
/// Reads a file for attachment from inside a task worktree. The path may be
/// absolute or relative to the worktree. Symbolic links and <c>..</c> segments
/// are resolved before the containment check, so nothing outside the worktree
/// can be attached. The size cap is checked against the file length before any
/// byte is read.
/// </summary>
public static class AttachmentSourceResolver
{
    public static AttachmentSource Read(string worktreeRoot, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new FleetException("attachment path is required", "invalid_attachment_path");
        }

        var root = RealPath(worktreeRoot);
        var resolved = RealPath(Path.Combine(root, path));
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        if (!resolved.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new FleetException(
                "attachment path must stay inside the task worktree",
                "invalid_attachment_path");
        }

        if (Directory.Exists(resolved))
        {
            throw new FleetException("attachment path is a directory, not a file", "invalid_attachment_path");
        }

        if (!File.Exists(resolved))
        {
            throw new FleetException("attachment file does not exist", "attachment_source_missing");
        }

        AttachmentRules.ValidateSize(new FileInfo(resolved).Length);
        return new AttachmentSource(Path.GetFileName(resolved), File.ReadAllBytes(resolved));
    }

    /// <summary>
    /// Canonical absolute path with every existing symbolic link in the path
    /// replaced by its target. Components that do not exist are kept as is.
    /// </summary>
    private static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full)!;
        var segments = full[current.Length..].Split(
            Path.DirectorySeparatorChar,
            StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            var entry = new FileInfo(current);
            if (entry.LinkTarget is not null)
            {
                current = RealPath(entry.ResolveLinkTarget(returnFinalTarget: true)!.FullName);
            }
        }

        return current;
    }
}
