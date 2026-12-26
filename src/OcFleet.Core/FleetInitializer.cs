using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace OcFleet.Core;

public static class FleetInitializer
{
    public const int SchemaVersion = 1;

    public static InitResult Initialize(
        string root,
        IClock clock,
        IGitProbe git,
        IFleetFileSystem files,
        string? baseBranch = null,
        int? wipDoing = null,
        bool force = false) =>
        Initialize(root, baseBranch, wipDoing, force, clock, git, new SqliteBoardStoreFactory(), files);

    public static InitResult Initialize(
        string root,
        IClock clock,
        IGitProbe git,
        IFleetFileSystem files,
        string? baseBranch,
        int? wipDoing,
        bool force,
        IBoardStoreFactory stores) =>
        Initialize(root, baseBranch, wipDoing, force, clock, git, stores, files);

    internal static InitResult Initialize(
        string root,
        string? baseBranch,
        int? wipDoing,
        bool force,
        IClock clock,
        IGitProbe git,
        IBoardStoreFactory stores,
        IFleetFileSystem files)
    {
        if (!git.IsInsideWorkTree(root))
        {
            throw new FleetException($"{root} is not a git repository", "not_git");
        }

        var mainRoot = FleetRoot.CanonicalRoot(root, git);
        var boardPath = FleetRoot.BoardPath(mainRoot);
        if (files.FileExists(boardPath) && !force)
        {
            throw new FleetException($"fleet already initialized at {mainRoot}", "already_initialized");
        }

        var fleetDirectory = Path.Combine(mainRoot, FleetRoot.FleetDir);
        files.CreateDirectory(fleetDirectory);
        foreach (var child in new[] { "worktrees", "cache", "loop", "artifacts" })
        {
            files.CreateDirectory(Path.Combine(fleetDirectory, child));
        }

        files.WriteAllText(Path.Combine(fleetDirectory, ".gitignore"), "*\n");

        var config = FleetConfig.Load(mainRoot, files);
        var current = git.CurrentBranch(mainRoot) ?? string.Empty;
        var chosenBase = baseBranch ?? config.BaseBranch ?? (current.Length > 0 ? current : "main");
        config.BaseBranch = chosenBase;
        if (wipDoing is not null)
        {
            config.Wip.Doing = Math.Max(0, wipDoing.Value);
        }

        config.Save(mainRoot, files);
        AddExcludeEntry(mainRoot, git, files);
        SeedDefaultRules(mainRoot, clock, files);
        new FleetGlossary(mainRoot, clock, files).Seed();

        IBoardStore store = stores.Create(mainRoot);
        store.EnsureCreated();
        using (FleetDbContext database = store.Create())
        using (IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable))
        {
            SeedMetadata(database, clock, chosenBase);
            database.LogEvent(clock, null, "init", "fleetctl", new { base_branch = chosenBase });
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

    private static void SeedMetadata(FleetDbContext database, IClock clock, string baseBranch)
    {
        database.SetMeta("schema", SchemaVersion.ToString(CultureInfo.InvariantCulture));
        database.SetMeta("base_branch", baseBranch);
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
            database.SetMeta("initialized_at", FleetTime.Format(clock.UtcNow));
        }
    }

    /// <summary>
    /// A fresh project starts with the delivery-body and test-first prevention
    /// rules so every worker and reviewer brief carries them with no manual
    /// setup. An existing rule book is never touched, which keeps forced re-init
    /// idempotent and leaves boards created earlier without the newer rule.
    /// </summary>
    private static void SeedDefaultRules(string mainRoot, IClock clock, IFleetFileSystem files)
    {
        var rules = new FleetRules(mainRoot, clock, files);
        if (rules.List(includeInactive: true).Count > 0)
        {
            return;
        }

        rules.Add(
            "Explain commits and pull request bodies",
            "A commit message body and a pull/merge request body must explain why the change was made, "
            + "what it does in behavior terms, and its limits or trade-offs. A body that is empty, a "
            + "placeholder, or only a list of changed files (including a Changes heading followed by "
            + "paths) is S1 and must be rewritten from the real diff before delivery or merge.",
            kind: "prevention",
            severity: "must",
            enforcement: "command",
            check: "fleet_deliver and fleet_merge_pr reject such a body (set delivery_body; tune the gate with delivery_body in .fleet/config.json).",
            source: "agent");

        rules.Add(
            "Test first: record red/green evidence",
            "Work that changes testable behavior must be test-first. The worker records a failing test "
            + "(red) before the implementation and the same test command passing (green) afterwards, "
            + "and reviewers check that both results exist. Tests must be black-box and outcome-based: "
            + "derive each test from its acceptance criterion, exercise public behavior with real "
            + "inputs, and assert observable public outcomes rather than implementation details or "
            + "private structure unless that shape is a published contract. Map every acceptance "
            + "criterion to at least one test, record the map with fleet_tdd_map, and record the "
            + "revert-fails check with fleet_tdd_revert; those tools record claims and do not execute "
            + "tests. Work with no testable behavior records a reason instead. A change submitted "
            + "without red and green evidence, the acceptance-to-test map, or revert evidence is S1. "
            + "A project may relax this by setting tdd_enabled to false in .fleet/config.json.",
            kind: "prevention",
            severity: "must",
            enforcement: "review",
            source: "agent");
    }

    private static void AddExcludeEntry(string mainRoot, IGitProbe git, IFleetFileSystem files)
    {
        var common = git.Out(mainRoot, ["rev-parse", "--path-format=absolute", "--git-common-dir"]);
        if (string.IsNullOrWhiteSpace(common))
        {
            return;
        }

        var infoDirectory = Path.Combine(common, "info");
        files.CreateDirectory(infoDirectory);
        var excludePath = Path.Combine(infoDirectory, "exclude");
        var existing = files.FileExists(excludePath) ? files.ReadAllText(excludePath) : string.Empty;
        if (Array.Exists(existing.Split('\n'), static line => line.Trim() == ".fleet/"))
        {
            return;
        }

        var prefix = existing.Length == 0 || existing.EndsWith('\n', StringComparison.Ordinal)
            ? string.Empty
            : "\n";
        files.WriteAllText(excludePath, existing + prefix + ".fleet/\n");
    }
}
