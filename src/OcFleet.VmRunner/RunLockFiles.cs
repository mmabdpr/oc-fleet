namespace OcFleet.VmRunner;

/// <summary>
/// Filesystem adapter for the per-VM run ownership records. It owns every exclusive record open
/// so the architecture guard can allow-list this single file instead of the lock policy code that
/// decides what a failure means.
/// </summary>
internal static class RunLockFiles
{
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
}
