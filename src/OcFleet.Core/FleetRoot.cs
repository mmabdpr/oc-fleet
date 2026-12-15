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
    public const string BackupLockDirectoryName = "oc-fleet-backup-locks";
    public const string BackupStagingDirectoryName = "oc-fleet-backup-staging";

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

    public static string BackupLockDirectory =>
        Path.Combine(Path.GetTempPath(), BackupLockDirectoryName);

    public static string BackupStagingDirectory =>
        Path.Combine(Path.GetTempPath(), BackupStagingDirectoryName);

    public static string BackupLockPath(string root) =>
        BackupLockPath(root, BackupLockDirectory, OperatingSystem.IsWindows());

    internal static string BackupLockPath(string root, string lockDirectory) =>
        BackupLockPath(root, lockDirectory, OperatingSystem.IsWindows());

    internal static string BackupLockPath(string root, string lockDirectory, bool windows) =>
        Path.Combine(lockDirectory, RootKey(root, windows) + ".lock");

    public static string BackupStagingPath(string root) =>
        BackupStagingPath(root, BackupStagingDirectory, OperatingSystem.IsWindows());

    internal static string BackupStagingPath(string root, string stagingDirectory, bool windows) =>
        Path.Combine(stagingDirectory, RootKey(root, windows) + ".staging");

    private static string RootKey(string root, bool windows)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (windows)
        {
            full = full.ToUpperInvariant();
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full)));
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
