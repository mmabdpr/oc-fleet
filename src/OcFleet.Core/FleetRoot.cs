using System.Security.Cryptography;
using System.Text;

namespace OcFleet.Core;

public static class FleetRoot
{
    public const string FleetDir = ".fleet";
    public const string DbName = "board.sqlite3";
    public const string ConfigName = "config.json";
    public const string RulesName = "rules.json";
    public const string RulesMarkdownName = "RULES.md";
    public const string RuleReviewsName = "rules-review.json";
    public const string BoardReviewsName = "board-review.json";
    public const string ArchivesName = "archives.json";
    public const string DeliveriesName = "deliveries.json";
    public const string DeliveriesLockName = "deliveries.lock";
    public const string PostmortemsName = "postmortems.json";
    public const string PostmortemsMarkdownName = "POSTMORTEMS.md";
    public const string GlossaryName = "glossary.json";
    public const string GlossaryLockName = "glossary.lock";
    public const string LoopStateName = "state.json";
    public const string PauseName = "paused";
    public const string TickerName = "ticker.json";
    public const string TickerLockName = "ticker.lock";
    public const string SyncDirName = "sync";
    public const string SyncConfigName = "config.json";
    public const string SyncLinksName = "links.json";
    public const string SyncEventsName = "events.jsonl";
    public const string SyncStateName = "state.json";
    public const string SyncLockName = "sync.lock";

    /// <summary>
    /// Name of the per-user temporary lock directory. Lock files live outside
    /// the target root so a failed validation leaves the target untouched.
    /// </summary>
    public const string BackupLockDirectoryName = "oc-fleet-backup-locks";

    /// <summary>
    /// Name of the temporary parent for private per-root import staging trees.
    /// Staging never lives inside the target root.
    /// </summary>
    public const string BackupStagingDirectoryName = "oc-fleet-backup-staging";

    /// <summary>
    /// Name of the per-root restore directory placed beside <c>.fleet</c>.
    /// Keeping journals and rollback trees inside the target root keeps stash
    /// and restore moves on the same volume as the live state.
    /// </summary>
    public const string BackupRestoreDirectoryName = "oc-fleet-backup-restore";

    public static string Find(string? explicitRoot, IGitProbe git, IFleetFileSystem files) =>
        Find(
            explicitRoot,
            Environment.GetEnvironmentVariable("FLEET_ROOT"),
            Environment.CurrentDirectory,
            git,
            files);

    internal static string Find(
        string? explicitRoot,
        string? environmentRoot,
        string currentDirectory,
        IGitProbe git,
        IFleetFileSystem files)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            var root = Path.GetFullPath(ExpandHome(explicitRoot));
            if (!HasBoard(root, files))
            {
                throw new FleetException(
                    $"no fleet board under {root} (run `fleetctl init`)",
                    "not_initialized");
            }

            return root;
        }

        if (!string.IsNullOrWhiteSpace(environmentRoot))
        {
            var root = Path.GetFullPath(ExpandHome(environmentRoot));
            if (HasBoard(root, files))
            {
                return root;
            }
        }

        var current = Path.GetFullPath(currentDirectory);
        var directory = new DirectoryInfo(current);
        while (directory is not null)
        {
            if (HasBoard(directory.FullName, files))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        var common = git.Out(current, ["rev-parse", "--path-format=absolute", "--git-common-dir"]);
        if (!string.IsNullOrWhiteSpace(common))
        {
            var candidate = Path.GetDirectoryName(Path.GetFullPath(common));
            if (candidate is not null && HasBoard(candidate, files))
            {
                return candidate;
            }
        }

        throw new FleetException(
            $"no fleet board found from {current}; run `fleetctl init` in the repository root",
            "not_initialized");
    }

    public static string ResolveForInit(string? root = null) =>
        string.IsNullOrWhiteSpace(root)
            ? Path.GetFullPath(Environment.CurrentDirectory)
            : Path.GetFullPath(ExpandHome(root));

    public static string CanonicalRoot(string start, IGitProbe git)
    {
        var current = Path.GetFullPath(start);
        var common = git.Out(current, ["rev-parse", "--path-format=absolute", "--git-common-dir"]);
        if (!string.IsNullOrWhiteSpace(common))
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(common));
            if (parent is not null)
            {
                return parent;
            }
        }

        return current;
    }

    public static string BoardPath(string root) => Path.Combine(root, FleetDir, DbName);

    public static string FleetDirPath(string root) => Path.Combine(root, FleetDir);

    /// <summary>
    /// Temporary directory holding stable per-root backup lock marker files.
    /// Marker files are intentionally left in place after release so every
    /// process acquires the same path without inode races; stale empty marker
    /// files are harmless.
    /// </summary>
    public static string BackupLockDirectory =>
        Path.Combine(Path.GetTempPath(), BackupLockDirectoryName);

    /// <summary>
    /// Temporary parent for private per-root import staging directories.
    /// </summary>
    public static string BackupStagingDirectory =>
        Path.Combine(Path.GetTempPath(), BackupStagingDirectoryName);

    /// <summary>
    /// Per-root directory holding restore journals and rollback trees. It is
    /// placed beside <c>.fleet</c> inside the target root so journal writes and
    /// stash moves stay on the same filesystem as the live board and can use
    /// atomic renames instead of cross-volume copies.
    /// </summary>
    public static string BackupRestoreDirectory(string root) =>
        Path.Combine(root, BackupRestoreDirectoryName);

    /// <summary>
    /// True when the default platform filesystem comparison folds ASCII case
    /// (Windows and default macOS APFS volumes), so aliases of the same root
    /// share one lock and staging key.
    /// </summary>
    internal static bool CaseInsensitivePaths =>
        OperatingSystem.IsWindows() ^ OperatingSystem.IsMacOS();

    /// <summary>Stable lock file path for <paramref name="root"/>.</summary>
    public static string BackupLockPath(string root) =>
        BackupLockPath(root, BackupLockDirectory, CaseInsensitivePaths);

    internal static string BackupLockPath(string root, string lockDirectory) =>
        BackupLockPath(root, lockDirectory, CaseInsensitivePaths);

    internal static string BackupLockPath(string root, string lockDirectory, bool caseInsensitive) =>
        Path.Combine(lockDirectory, RootKey(root, caseInsensitive) + ".lock");

    /// <summary>Private staging directory path for importing into <paramref name="root"/>.</summary>
    public static string BackupStagingPath(string root) =>
        BackupStagingPath(root, BackupStagingDirectory, CaseInsensitivePaths);

    internal static string BackupStagingPath(string root, string stagingDirectory, bool caseInsensitive) =>
        Path.Combine(stagingDirectory, RootKey(root, caseInsensitive) + ".staging");

    /// <summary>Journal marker path for a replace restore into <paramref name="root"/>.</summary>
    public static string BackupRestoreJournalPath(string root) =>
        BackupRestoreJournalPath(root, BackupRestoreDirectory(root), CaseInsensitivePaths);

    internal static string BackupRestoreJournalPath(string root, string restoreDirectory) =>
        BackupRestoreJournalPath(root, restoreDirectory, CaseInsensitivePaths);

    internal static string BackupRestoreJournalPath(
        string root,
        string restoreDirectory,
        bool caseInsensitive) =>
        Path.Combine(restoreDirectory, RootKey(root, caseInsensitive) + ".journal");

    /// <summary>Rollback tree path for a replace restore into <paramref name="root"/>.</summary>
    public static string BackupRollbackPath(string root) =>
        BackupRollbackPath(root, BackupRestoreDirectory(root), CaseInsensitivePaths);

    internal static string BackupRollbackPath(string root, string restoreDirectory) =>
        BackupRollbackPath(root, restoreDirectory, CaseInsensitivePaths);

    internal static string BackupRollbackPath(string root, string restoreDirectory, bool caseInsensitive) =>
        Path.Combine(restoreDirectory, RootKey(root, caseInsensitive) + ".rollback");

    /// <summary>
    /// Restricts an existing directory to the current user on Unix. Windows
    /// callers rely on the platform's default ACL and skip the Unix chmod.
    /// </summary>
    internal static void RestrictDirectoryToOwner(string path, bool windows)
    {
        if (OperatingSystem.IsWindows() || windows)
        {
            return;
        }

        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string RootKey(string root, bool caseInsensitive)
    {
        var full = ResolveExistingPath(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));
        if (caseInsensitive)
        {
            full = full.ToUpperInvariant();
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full)));
    }

    private static string ResolveExistingPath(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath)!;
        var parts = fullPath[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        foreach (var part in parts)
        {
            var candidate = Path.Combine(current, part);
            if (Directory.Exists(candidate))
            {
                FileSystemInfo? resolved = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
                if (resolved is not null)
                {
                    candidate = ResolveExistingPath(Path.TrimEndingDirectorySeparator(resolved.FullName));
                }
            }

            current = candidate;
        }

        return Path.TrimEndingDirectorySeparator(current);
    }

    public static string ConfigPath(string root) => Path.Combine(root, FleetDir, ConfigName);

    public static string RulesPath(string root) => Path.Combine(root, FleetDir, RulesName);

    public static string RulesMarkdownPath(string root) => Path.Combine(root, FleetDir, RulesMarkdownName);

    public static string RuleReviewsPath(string root) => Path.Combine(root, FleetDir, RuleReviewsName);

    public static string BoardReviewsPath(string root) => Path.Combine(root, FleetDir, BoardReviewsName);

    public static string ArchivesPath(string root) => Path.Combine(root, FleetDir, ArchivesName);

    public static string DeliveriesPath(string root) => Path.Combine(root, FleetDir, DeliveriesName);

    public static string DeliveriesLockPath(string root) => Path.Combine(root, FleetDir, DeliveriesLockName);

    public static string PostmortemsPath(string root) => Path.Combine(root, FleetDir, PostmortemsName);

    public static string PostmortemsMarkdownPath(string root) => Path.Combine(root, FleetDir, PostmortemsMarkdownName);

    public static string GlossaryPath(string root) => Path.Combine(root, FleetDir, GlossaryName);

    public static string LoopDir(string root) => Path.Combine(root, FleetDir, "loop");

    public static string LoopStatePath(string root) => Path.Combine(LoopDir(root), LoopStateName);

    public static string PausePath(string root) => Path.Combine(LoopDir(root), PauseName);

    public static string TickerPath(string root) => Path.Combine(LoopDir(root), TickerName);

    public static string TickerLockPath(string root) => Path.Combine(LoopDir(root), TickerLockName);

    public static string SyncDir(string root) => Path.Combine(root, FleetDir, SyncDirName);

    public static string SyncConfigPath(string root) => Path.Combine(SyncDir(root), SyncConfigName);

    public static string SyncLinksPath(string root) => Path.Combine(SyncDir(root), SyncLinksName);

    public static string SyncEventsPath(string root) => Path.Combine(SyncDir(root), SyncEventsName);

    public static string SyncStatePath(string root) => Path.Combine(SyncDir(root), SyncStateName);

    public static string SyncLockPath(string root) => Path.Combine(SyncDir(root), SyncLockName);

    public static bool HasBoard(string root, IFleetFileSystem files) =>
        HasBoard(root, new SqliteBoardProbe(files));

    internal static bool HasBoard(string root, IBoardProbe probe) => probe.HasBoard(root);

    public static string ExpandHome(string value)
    {
        if (value == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (value.StartsWith("~/", StringComparison.Ordinal))
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                value[2..]);
        }

        return value;
    }
}

public interface IGitProbe
{
    string? Out(string root, IReadOnlyList<string> arguments);

    bool IsInsideWorkTree(string root);

    string? CurrentBranch(string root);
}

/// <summary>
/// System git adapter. Composition roots own one instance and inject it into
/// the board, capacity, sync, and initialization graphs; Core has no default
/// adapter.
/// </summary>
public sealed class SystemGitProbe : IGit, IGitProbe
{
    public GitResult Run(string root, params string[] arguments) => GitRunner.Run(root, arguments);

    public string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null) =>
        GitRunner.Out(root, arguments, fallback);

    string? IGitProbe.Out(string root, IReadOnlyList<string> arguments) =>
        GitRunner.Out(root, arguments);

    public bool BranchExists(string root, string branch) => GitRunner.BranchExists(root, branch);

    public bool RefExists(string root, string reference) => GitRunner.RefExists(root, reference);

    public string? CurrentBranch(string root) => GitRunner.CurrentBranch(root);

    public PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000) =>
        GitRunner.ListPaths(root, sampleLimit, timeoutMilliseconds);

    public bool IsInsideWorkTree(string root) => GitRunner.IsInsideWorkTree(root);
}
