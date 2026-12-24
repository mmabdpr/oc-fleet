namespace OcFleet.VmRunner;

/// <summary>
/// Filesystem adapter for the per-VM run lock. It owns the exclusive lock-file open and the
/// shared marker probe so the architecture guard can allow-list this single file instead of
/// the lock policy code that decides what a failure means.
/// </summary>
internal static class RunLockFiles
{
    /// <summary>Opens the lock file so that no other handle can hold it at the same time.</summary>
    public static FileStream OpenExclusive(string path) =>
        new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    /// <summary>Opens a marker for reading while tolerating concurrent readers and removal.</summary>
    public static FileStream OpenMarkerProbe(string marker) =>
        new(marker, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
}
