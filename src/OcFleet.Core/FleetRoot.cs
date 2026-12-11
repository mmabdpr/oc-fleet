using Microsoft.Data.Sqlite;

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

    public static string Find(string? explicitRoot = null) =>
        Find(
            explicitRoot,
            Environment.GetEnvironmentVariable("FLEET_ROOT"),
            Environment.CurrentDirectory,
            SystemGitProbe.Instance);

    internal static string Find(
        string? explicitRoot,
        string? environmentRoot,
        string currentDirectory,
        IGitProbe git)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            var root = Path.GetFullPath(ExpandHome(explicitRoot));
            if (!HasBoard(root))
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
            if (HasBoard(root))
            {
                return root;
            }
        }

        var current = Path.GetFullPath(currentDirectory);
        var directory = new DirectoryInfo(current);
        while (directory is not null)
        {
            if (HasBoard(directory.FullName))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        var common = git.Out(current, ["rev-parse", "--path-format=absolute", "--git-common-dir"]);
        if (!string.IsNullOrWhiteSpace(common))
        {
            var candidate = Path.GetDirectoryName(Path.GetFullPath(common));
            if (candidate is not null && HasBoard(candidate))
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

    public static string CanonicalRoot(string start) => CanonicalRoot(start, SystemGitProbe.Instance);

    internal static string CanonicalRoot(string start, IGitProbe git)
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

    public static bool HasBoard(string root)
    {
        var path = BoardPath(root);
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length == 0) return false;
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
            }.ToString();
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'tasks' LIMIT 1";
            return command.ExecuteScalar() is not null;
        }
        catch
        {
            return false;
        }
    }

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

internal interface IGitProbe
{
    string? Out(string root, IReadOnlyList<string> arguments);

    bool IsInsideWorkTree(string root);

    string? CurrentBranch(string root);
}

internal sealed class SystemGitProbe : IGitProbe
{
    public static SystemGitProbe Instance { get; } = new();

    public string? Out(string root, IReadOnlyList<string> arguments) => GitRunner.Out(root, arguments);

    public bool IsInsideWorkTree(string root) => GitRunner.IsInsideWorkTree(root);

    public string? CurrentBranch(string root) => GitRunner.CurrentBranch(root);
}
