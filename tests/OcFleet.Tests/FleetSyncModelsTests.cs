using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

public sealed class FleetSyncModelsTests
{
    [Fact]
    public void ConfigAndReferencesHaveStableDefaults()
    {
        var reference = new SyncBoardRef();
        Assert.Null(reference.Owner);
        Assert.Null(reference.Repo);
        Assert.Null(reference.Number);
        Assert.Null(reference.Name);
        Assert.Null(reference.Url);

        var config = new FleetSyncConfig();
        Assert.Equal(1, config.Schema);
        Assert.False(config.Enabled);
        Assert.Equal("github", config.Provider);
        Assert.Equal("bidirectional", config.Mode);
        Assert.NotNull(config.Board);
        Assert.Equal(6, config.Mapping.Count);
        Assert.Equal("Todo", config.Mapping["backlog"]);
        Assert.Equal("In Progress", config.Mapping["doing"]);
        Assert.Equal("Done", config.Mapping["done"]);
        Assert.True(config.ImportNew);
        Assert.False(config.ExportNew);
        Assert.False(config.CloseRemoteOnDone);
        Assert.Equal("skip", config.ConflictPolicy);

        Dictionary<string, string> first = FleetSyncConfig.DefaultMapping();
        first["backlog"] = "Changed";
        Assert.Equal("Todo", FleetSyncConfig.DefaultMapping()["backlog"]);
    }

    [Fact]
    public void LinkAndStateRecordsExposeDefaults()
    {
        var link = new SyncLink { TaskId = "T-1", Provider = "github", RemoteId = "24" };
        Assert.Equal("T-1", link.TaskId);
        Assert.Equal("active", link.Status);
        Assert.Null(link.RemoteNumber);
        Assert.Null(link.RemoteUrl);
        Assert.Null(link.RemoteColumn);
        Assert.Null(link.LastFleetHash);
        Assert.Null(link.LastRemoteHash);
        Assert.Null(link.RemoteUpdatedAt);
        Assert.Null(link.LastSyncedAt);

        var book = new SyncLinkBook();
        Assert.Equal(1, book.Schema);
        Assert.Empty(book.Links);

        var state = new SyncState();
        Assert.Equal(1, state.Schema);
        Assert.Null(state.LastRunAt);
        Assert.Null(state.LastResult);
        Assert.Equal(0, state.Conflicts);
    }

    [Fact]
    public void RemoteAndRunRecordsExposeDefaults()
    {
        var board = new RemoteBoard
        {
            Provider = "github",
            Exists = true,
            Name = "Fleet",
            Url = "https://example.test/board",
            Owner = "acme",
            Repo = "repo",
            Number = 7,
            Error = "none",
            UsedIssuesFallback = true,
        };
        Assert.Equal("github", board.Provider);
        Assert.True(board.Exists);
        Assert.True(board.UsedIssuesFallback);
        Assert.Equal(7, board.Number);
        Assert.Contains("UsedIssuesFallback = True", board.ToString(), StringComparison.Ordinal);

        var item = new RemoteItem { Id = "24", Title = "Issue" };
        Assert.Equal(string.Empty, item.Body);
        Assert.Equal(string.Empty, item.Status);
        Assert.Equal(string.Empty, item.Url);
        Assert.Null(item.Number);
        Assert.Null(item.UpdatedAt);
        Assert.False(item.IsPullRequest);
        Assert.False(item.IsClosed);
        Assert.Empty(item.Labels);

        var draft = new RemoteDraft { Title = "Draft" };
        Assert.Equal(string.Empty, draft.Body);
        Assert.Equal("Todo", draft.Status);
        Assert.Empty(draft.Labels);

        var action = new SyncAction { Action = "import" };
        Assert.Equal(string.Empty, action.Reason);
        Assert.Null(action.TaskId);
        Assert.Null(action.RemoteId);
        Assert.Null(action.Title);

        var plan = new SyncPlan { Provider = "github", Board = board };
        Assert.False(plan.Enabled);
        Assert.False(plan.Discovered);
        Assert.Equal("bidirectional", plan.Mode);
        Assert.Equal(0, plan.RemoteCount);
        Assert.Equal(0, plan.LinkedCount);
        Assert.Empty(plan.Actions);
        Assert.Empty(plan.Warnings);
        Assert.True(plan.RequiresConfirmation);

        var result = new SyncRunResult { Provider = "github" };
        Assert.Equal(0, result.Imported);
        Assert.Equal(0, result.Pushed);
        Assert.Equal(0, result.Pulled);
        Assert.Equal(0, result.Conflicts);
        Assert.Equal(0, result.Skipped);
        Assert.Empty(result.Actions);
        Assert.Empty(result.Warnings);

        var status = new SyncStatus { Config = new FleetSyncConfig(), State = new SyncState() };
        Assert.False(status.ConfigExists);
        Assert.Equal(0, status.LinkCount);
        Assert.Empty(status.ByStatus);
    }

    [Fact]
    public void ColumnForPrefersConfiguredMappingsThenDefaults()
    {
        var custom = new FleetSyncConfig
        {
            Mapping = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["backlog"] = " Backlog ",
                ["doing"] = "  ",
            },
        };
        Assert.Equal("Backlog", SyncMapping.ColumnFor(custom, TaskStatus.Backlog));
        Assert.Equal("In Progress", SyncMapping.ColumnFor(custom, TaskStatus.Doing));
        Assert.Equal("Done", SyncMapping.ColumnFor(custom, TaskStatus.Done));
        Assert.Equal(string.Empty, SyncMapping.ColumnFor(custom, TaskStatus.Cancelled));

        var withoutMapping = new FleetSyncConfig { Mapping = null! };
        Assert.Equal("Todo", SyncMapping.ColumnFor(withoutMapping, TaskStatus.Ready));
        Assert.Equal(string.Empty, SyncMapping.ColumnFor(withoutMapping, TaskStatus.Cancelled));

        var withCancelled = new FleetSyncConfig
        {
            Mapping = new Dictionary<string, string>(StringComparer.Ordinal) { ["cancelled"] = "Archived" },
        };
        Assert.Equal("Archived", SyncMapping.ColumnFor(withCancelled, TaskStatus.Cancelled));
    }

    [Fact]
    public void DefaultColumnFallsBackToTodo()
    {
        Assert.Equal("Todo", SyncMapping.DefaultColumn(new FleetSyncConfig()));
        Assert.Equal(
            "Backlog",
            SyncMapping.DefaultColumn(new FleetSyncConfig
            {
                Mapping = new Dictionary<string, string>(StringComparer.Ordinal) { ["backlog"] = "Backlog" },
            }));
        Assert.Equal(
            "Todo",
            SyncMapping.DefaultColumn(new FleetSyncConfig
            {
                Mapping = new Dictionary<string, string>(StringComparer.Ordinal) { ["backlog"] = "  " },
            }));
    }

    [Fact]
    public void ColumnFromLabelsMatchesTrimmedCaseInsensitiveValues()
    {
        Assert.Null(SyncMapping.ColumnFromLabels(new FleetSyncConfig { Mapping = null! }, ["Done"]));
        Assert.Null(SyncMapping.ColumnFromLabels(new FleetSyncConfig(), []));
        Assert.Null(SyncMapping.ColumnFromLabels(new FleetSyncConfig(), ["unknown"]));
        Assert.Equal(
            "In Review",
            SyncMapping.ColumnFromLabels(new FleetSyncConfig(), [" in review "]));
        Assert.Equal(
            "Done",
            SyncMapping.ColumnFromLabels(
                new FleetSyncConfig
                {
                    Mapping = new Dictionary<string, string>(StringComparer.Ordinal) { ["custom"] = " Done " },
                },
                ["done"]));
    }

    [Fact]
    public void IsDoneColumnIgnoresBlankAndAcceptsAliases()
    {
        var config = new FleetSyncConfig();
        Assert.False(SyncMapping.IsDoneColumn(config, null));
        Assert.False(SyncMapping.IsDoneColumn(config, " "));
        Assert.False(SyncMapping.IsDoneColumn(config, "Review"));
        Assert.True(SyncMapping.IsDoneColumn(config, " done "));
        Assert.True(SyncMapping.IsDoneColumn(config, "DONE"));
    }

    [Fact]
    public void NormalizeTrimsAndLowercases()
    {
        Assert.Equal(string.Empty, SyncMapping.Normalize(null));
        Assert.Equal(string.Empty, SyncMapping.Normalize("   "));
        Assert.Equal("in progress", SyncMapping.Normalize("  In Progress "));
    }
}
