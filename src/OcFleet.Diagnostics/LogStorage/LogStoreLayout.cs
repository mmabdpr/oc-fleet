using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics.LogStorage;

/// <summary>
/// Owner-only file restriction applied when a writer creates or seals a
/// segment. Implemented by the standard layout and by test layouts that inject
/// restriction failures.
/// </summary>
internal interface ILogFileRestrictor
{
    void RestrictFile(string path);
}

/// <summary>
/// Operating-system path resolution for the user-local log store. The store is
/// owner-only and lives outside the repository, the board directory, backups,
/// and sync state. Path resolution is pure; directory creation is a writer-only
/// operation.
/// </summary>
public sealed class LogStoreLayout : ILogStoreLayout, ILogFileRestrictor
{
    public LogStoreLayout(string root, bool? windows = null)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("the log store root must be a non-empty path", nameof(root));
        }

        Root = Path.GetFullPath(root);
        Windows = windows ?? OperatingSystem.IsWindows();
    }

    public string Root { get; }

    public string SegmentsDirectory => Path.Combine(Root, "segments");

    public string PositionsStatePath => Path.Combine(Root, "positions.state");

    public string LockPath => Path.Combine(Root, "collector.lock");

    public string RetiredPath => Path.Combine(Root, "retired");

    /// <summary>True when Unix owner-only modes are skipped.</summary>
    public bool Windows { get; }

    /// <summary>Resolves the default platform state root.</summary>
    public static LogStoreLayout CreateDefault()
    {
        var root = ResolveRoot(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetEnvironmentVariable("XDG_STATE_HOME"),
            OperatingSystem.IsWindows(),
            OperatingSystem.IsMacOS());
        return new LogStoreLayout(root);
    }

    /// <summary>
    /// Pure platform root rule: Windows local application data, macOS
    /// application support, or the XDG state home with a Linux fallback. An
    /// explicit root constructor bypasses this rule for tests and embedding.
    /// </summary>
    public static string ResolveRoot(
        string home,
        string? xdgStateHome,
        bool windows,
        bool macOS)
    {
        if (string.IsNullOrWhiteSpace(home))
        {
            throw new ArgumentException("the user home directory must be known", nameof(home));
        }

        if (windows)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "oc-fleet", "logging");
        }

        if (macOS)
        {
            return Path.Combine(home, "Library", "Application Support", "oc-fleet", "logging");
        }

        return !string.IsNullOrWhiteSpace(xdgStateHome)
            ? Path.Combine(xdgStateHome, "oc-fleet", "logging")
            : Path.Combine(home, ".local", "state", "oc-fleet", "logging");
    }

    /// <summary>
    /// Creates the store and segment directories and restricts them to the
    /// current user. The writer calls this once while holding the store lock;
    /// read paths never call it.
    /// </summary>
    public void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(SegmentsDirectory);
        SetOwnerOnly(Root, Windows, directory: true);
        SetOwnerOnly(SegmentsDirectory, Windows, directory: true);
    }

    /// <summary>Restricts an existing file to the current user on Unix.</summary>
    public void RestrictFile(string path) => SetOwnerOnly(path, Windows, directory: false);

    /// <summary>
    /// Owner-only mode helper. The platform flag is explicit so both the Unix
    /// and Windows decisions are unit tested on every host.
    /// </summary>
    public static void SetOwnerOnly(string path, bool windows, bool directory)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (windows || OperatingSystem.IsWindows())
        {
            return;
        }

        UnixFileMode mode = directory
            ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(path, mode);
    }
}
