using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;

namespace OcFleet.Core;

public static class FleetInitializer
{
    public const int SchemaVersion = 1;

    public static InitResult Initialize(
        string root,
        string? baseBranch = null,
        int? wipDoing = null,
        bool force = false) =>
        Initialize(root, baseBranch, wipDoing, force, new SystemGitProbe());

    public static InitResult Initialize(
        string root,
        string? baseBranch,
        int? wipDoing,
        bool force,
        IBoardStoreFactory stores) =>
        Initialize(root, baseBranch, wipDoing, force, new SystemGitProbe(), stores);

    internal static InitResult Initialize(
        string root,
        string? baseBranch,
        int? wipDoing,
        bool force,
        IGitProbe git) =>
        Initialize(root, baseBranch, wipDoing, force, git, new SqliteBoardStoreFactory());

    internal static InitResult Initialize(
        string root,
        string? baseBranch,
        int? wipDoing,
        bool force,
        IGitProbe git,
        IBoardStoreFactory stores)
    {
        if (!git.IsInsideWorkTree(root))
        {
            throw new FleetException($"{root} is not a git repository", "not_git");
        }

        var mainRoot = FleetRoot.CanonicalRoot(root, git);
        var boardPath = FleetRoot.BoardPath(mainRoot);
        if (File.Exists(boardPath) && !force)
        {
            throw new FleetException($"fleet already initialized at {mainRoot}", "already_initialized");
        }

        var fleetDirectory = Path.Combine(mainRoot, FleetRoot.FleetDir);
        Directory.CreateDirectory(fleetDirectory);
        foreach (var child in new[] { "worktrees", "cache", "loop", "artifacts" })
        {
            Directory.CreateDirectory(Path.Combine(fleetDirectory, child));
        }

        File.WriteAllText(Path.Combine(fleetDirectory, ".gitignore"), "*\n");

        var config = FleetConfig.Load(mainRoot);
        var current = git.CurrentBranch(mainRoot) ?? string.Empty;
        var chosenBase = baseBranch ?? config.BaseBranch ?? (current.Length > 0 ? current : "main");
        config.BaseBranch = chosenBase;
        if (wipDoing is not null)
        {
            config.Wip.Doing = Math.Max(0, wipDoing.Value);
        }

        config.Save(mainRoot);
        AddExcludeEntry(mainRoot, git);

        var store = stores.Create(mainRoot);
        store.EnsureCreated();
        using (var database = store.Create())
        using (var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable))
        {
            database.SetMeta("schema", SchemaVersion.ToString(CultureInfo.InvariantCulture));
            database.SetMeta("base_branch", chosenBase);
            if (database.GetMeta("next_task") is null)
            {
                database.SetMeta("next_task", "1");
            }

            if (database.GetMeta("current_iteration") is null)
            {
                database.SetMeta("current_iteration", "1");
            }

            if (database.GetMeta("initialized_at") is null)
            {
                database.SetMeta("initialized_at", FleetTime.UtcNow());
            }

            database.LogEvent(null, "init", "fleetctl", new { base_branch = chosenBase });
            database.SaveChanges();
            transaction.Commit();
        }

        return new InitResult
        {
            Root = mainRoot,
            Board = boardPath,
            BaseBranch = chosenBase,
            WipDoing = config.Wip.Doing,
        };
    }

    private static void AddExcludeEntry(string mainRoot, IGitProbe git)
    {
        var common = git.Out(mainRoot, ["rev-parse", "--path-format=absolute", "--git-common-dir"]);
        if (string.IsNullOrWhiteSpace(common))
        {
            return;
        }

        var infoDirectory = Path.Combine(common, "info");
        Directory.CreateDirectory(infoDirectory);
        var excludePath = Path.Combine(infoDirectory, "exclude");
        var existing = File.Exists(excludePath) ? File.ReadAllText(excludePath) : string.Empty;
        if (existing.Split('\n').Any(static line => line.Trim() == ".fleet/"))
        {
            return;
        }

        var prefix = existing.Length == 0 || existing.EndsWith('\n', StringComparison.Ordinal)
            ? string.Empty
            : "\n";
        File.WriteAllText(excludePath, existing + prefix + ".fleet/\n");
    }
}
