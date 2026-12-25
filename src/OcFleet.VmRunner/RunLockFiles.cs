using System.Text;

namespace OcFleet.VmRunner;

/// <summary>
/// Filesystem adapter for the per-VM run ownership records. It owns every exclusive record open
/// so the architecture guard can allow-list this single file instead of the lock policy code that
/// decides what a failure means.
/// </summary>
internal static class RunLockFiles
{
    private const int MaxRecordBytes = 4096;
    private const string GuestRootPrefix = "guest_root=";

    /// <summary>Creates a new record exclusively; fails when the record already exists.</summary>
    public static FileStream CreateExclusive(string path) =>
        new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);

    /// <summary>Opens an existing record exclusively; fails when another holder has it open.</summary>
    public static FileStream OpenExistingExclusive(string path) =>
        new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    /// <summary>Opens or creates a persistent lock file exclusively for the per-VM power gate.</summary>
    public static FileStream OpenOrCreateExclusive(string path) =>
        new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    /// <summary>Deletes a record file or treats an already missing path as deleted.</summary>
    public static void Delete(string path) => File.Delete(path);

    /// <summary>
    /// Writes the run's guest root into its held record using the exact line format
    /// <c>guest_root=&lt;path&gt;</c> followed by a newline.
    /// </summary>
    public static void WriteGuestRoot(FileStream stream, string guestRoot)
    {
        var bytes = Encoding.UTF8.GetBytes($"{GuestRootPrefix}{guestRoot}\n");
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    /// <summary>
    /// Reads the recorded guest root through the held stream with a bounded read. Returns null
    /// when the record is empty, oversized, not exactly one well-formed guest_root line, or the
    /// stream cannot be read; callers validate path safety separately.
    /// </summary>
    public static string? ReadGuestRoot(FileStream stream)
    {
        var buffer = new byte[MaxRecordBytes + 1];
        stream.Seek(0, SeekOrigin.Begin);
        var total = 0;
        int read;
        while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
        {
            total += read;
        }

        if (total == 0 || total > MaxRecordBytes)
        {
            return null;
        }

        var content = Encoding.UTF8.GetString(buffer, 0, total);
        if (!content.StartsWith(GuestRootPrefix, StringComparison.Ordinal) || content[^1] != '\n')
        {
            return null;
        }

        var guestRoot = content[GuestRootPrefix.Length..^1];
        return guestRoot.Length == 0 || guestRoot.Contains('\n') ? null : guestRoot;
    }
}
