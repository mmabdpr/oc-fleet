using System.Globalization;
using System.Text.Json;
using BoardPrototype.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// State-based unit tests for the runtime ready signal payload written by the
/// native host. The payload is deterministic and records only the screenshot
/// file name, not captured evidence.
/// </summary>
public sealed class BoardReadyPayloadTests
{
    // Test kind: state-based unit/microtest.
    [Fact]
    public void CreateProjectsBoardCountsProcessTimestampAndScreenshotName()
    {
        // Arrange
        BoardView view = View();
        var readyAt = DateTimeOffset.Parse("2026-01-01T12:00:00Z", CultureInfo.InvariantCulture);

        // Act
        var payload = BoardReadyPayload.Create(view, 4321, readyAt, "/tmp/evidence/board.png");

        // Assert
        Assert.Equal("example-board", payload.Board);
        Assert.Equal(2, payload.Columns);
        Assert.Equal(2, payload.Cards);
        Assert.Null(payload.Filter);
        Assert.Null(payload.DetailTask);
        Assert.True(payload.Sync);
        Assert.Null(payload.Error);
        Assert.Equal(4321, payload.Pid);
        Assert.Equal(readyAt, DateTimeOffset.Parse(payload.ReadyAt, CultureInfo.InvariantCulture));
        Assert.Equal("board.png", payload.Screenshot);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void CreateOmitsScreenshotWhenNoPathWasRequested()
    {
        // Arrange
        BoardView view = View();
        var readyAt = DateTimeOffset.Parse("2026-01-01T12:00:00Z", CultureInfo.InvariantCulture);

        // Act
        var payload = BoardReadyPayload.Create(view, 4321, readyAt, null);

        // Assert
        Assert.Null(payload.Screenshot);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void CreateCarriesFilterDetailSyncAndErrorState()
    {
        // Arrange
        BoardView view = View() with
        {
            FilterQuery = "  example  ",
            HasFilter = true,
            Detail = new BoardTaskDetailView("example-task-01", "doing", "First", [], []),
            SyncEnabled = false,
            SyncLabel = "Link sorts: off",
            Error = "refresh failed",
        };
        var readyAt = DateTimeOffset.Parse("2026-01-01T12:00:00Z", CultureInfo.InvariantCulture);

        // Act
        var payload = BoardReadyPayload.Create(view, 4321, readyAt, null);

        // Assert
        Assert.Equal("example", payload.Filter);
        Assert.Equal("example-task-01", payload.DetailTask);
        Assert.False(payload.Sync);
        Assert.Equal("refresh failed", payload.Error);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void CreateProjectsAttachedStatusSummaryModeAndCounts()
    {
        // Arrange
        BoardView view = View();
        var status = new BoardStatusItemView(
            BoardStatusItemState.Paused,
            BoardStatusGlyph.TwoBars,
            "Fleet status: Paused. Opens Fleet popover.",
            "Paused",
            "example-board",
            "/work/example-board",
            "Updated just now",
            new BoardStatusCounts(3, 2, 1, 4),
            "Fleet loop paused by user. No ticks run while paused.",
            null,
            null,
            "Refresh",
            true,
            false);
        var readyAt = DateTimeOffset.Parse("2026-01-01T12:00:00Z", CultureInfo.InvariantCulture);

        // Act
        var payload = BoardReadyPayload.Create(view, 4321, readyAt, null, status);

        // Assert
        Assert.Equal("paused", payload.Status);
        Assert.Equal("Paused", payload.StatusLabel);
        Assert.Equal(3, payload.Ready);
        Assert.Equal(2, payload.InProgress);
        Assert.Equal(1, payload.Review);
        Assert.Equal(4, payload.Blocked);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ToJsonIncludesStatusFieldsAndNullsWhenNoStatusWasAttached()
    {
        // Arrange
        var readyAt = DateTimeOffset.Parse("2026-01-01T12:00:00Z", CultureInfo.InvariantCulture);
        var status = new BoardStatusItemView(
            BoardStatusItemState.Running,
            BoardStatusGlyph.FilledCircle,
            "Fleet status: Running. 3 ready, 2 in progress, 1 in review, 4 blocked. Opens Fleet popover.",
            "Running",
            "example-board",
            "/work/example-board",
            "Updated just now",
            new BoardStatusCounts(3, 2, 1, 4),
            "Fleet loop not paused · 10 tasks",
            null,
            null,
            "Refresh",
            true,
            false);
        var withStatus = BoardReadyPayload.Create(View(), 4321, readyAt, null, status);
        var withoutStatus = BoardReadyPayload.Create(View(), 4321, readyAt, null);

        // Act
        using var withDocument = JsonDocument.Parse(withStatus.ToJson());
        using var withoutDocument = JsonDocument.Parse(withoutStatus.ToJson());

        // Assert
        JsonElement attached = withDocument.RootElement;
        Assert.Equal("running", attached.GetProperty("status").GetString());
        Assert.Equal("Running", attached.GetProperty("statusLabel").GetString());
        Assert.Equal(3, attached.GetProperty("ready").GetInt32());
        Assert.Equal(2, attached.GetProperty("inProgress").GetInt32());
        Assert.Equal(1, attached.GetProperty("review").GetInt32());
        Assert.Equal(4, attached.GetProperty("blocked").GetInt32());
        JsonElement detached = withoutDocument.RootElement;
        Assert.Equal(JsonValueKind.Null, detached.GetProperty("status").ValueKind);
        Assert.Equal(JsonValueKind.Null, detached.GetProperty("statusLabel").ValueKind);
        Assert.Equal(JsonValueKind.Null, detached.GetProperty("ready").ValueKind);
        Assert.Equal(JsonValueKind.Null, detached.GetProperty("inProgress").ValueKind);
        Assert.Equal(JsonValueKind.Null, detached.GetProperty("review").ValueKind);
        Assert.Equal(JsonValueKind.Null, detached.GetProperty("blocked").ValueKind);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void CreateProjectsStatusWithoutCountsForLoadingOrErrorState()
    {
        // Arrange
        BoardView view = View();
        var status = new BoardStatusItemView(
            BoardStatusItemState.Loading,
            BoardStatusGlyph.Spinner,
            "Fleet status: Loading board snapshot. Opens Fleet popover.",
            "Loading",
            "example-board",
            "/work/example-board",
            "Reading board…",
            null,
            "Reading the latest board snapshot…",
            null,
            null,
            "Refresh",
            false,
            true);
        var readyAt = DateTimeOffset.Parse("2026-01-01T12:00:00Z", CultureInfo.InvariantCulture);

        // Act
        var payload = BoardReadyPayload.Create(view, 4321, readyAt, null, status);

        // Assert
        Assert.Equal("loading", payload.Status);
        Assert.Equal("Loading", payload.StatusLabel);
        Assert.Null(payload.Ready);
        Assert.Null(payload.InProgress);
        Assert.Null(payload.Review);
        Assert.Null(payload.Blocked);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void CreateRejectsNullView()
    {
        // Arrange
        var readyAt = DateTimeOffset.Parse("2026-01-01T12:00:00Z", CultureInfo.InvariantCulture);

        // Act
        Exception exception = Record.Exception(() => BoardReadyPayload.Create(null!, 4321, readyAt, null));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ToJsonUsesTheRuntimeFieldNamesConsumedByLaunchChecks()
    {
        // Arrange
        BoardView view = View() with { HasFilter = true, FilterQuery = "example" };
        var readyAt = DateTimeOffset.Parse("2026-01-01T12:00:00Z", CultureInfo.InvariantCulture);
        var payload = BoardReadyPayload.Create(view, 4321, readyAt, "board.png");

        // Act
        var json = payload.ToJson();

        // Assert
        using var document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        Assert.Equal("example-board", root.GetProperty("board").GetString());
        Assert.Equal(2, root.GetProperty("columns").GetInt32());
        Assert.Equal(2, root.GetProperty("cards").GetInt32());
        Assert.Equal("example", root.GetProperty("filter").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("detail").ValueKind);
        Assert.True(root.GetProperty("sync").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
        Assert.Equal(4321, root.GetProperty("pid").GetInt32());
        Assert.Equal(payload.ReadyAt, root.GetProperty("readyAt").GetString());
        Assert.Equal("board.png", root.GetProperty("screenshot").GetString());
    }

    private static BoardView View() => new(
        "Fleet board — example-board",
        "example-board",
        "Doing 1/2",
        "Read-only board snapshot",
        "Sort: Last changed Desc ↓",
        "Link sorts: on",
        true,
        string.Empty,
        false,
        null,
        [
            new BoardColumnView(
                "doing",
                "DOING",
                1,
                "Sort In progress",
                "Last changed",
                "Desc ↓",
                [new BoardSortOptionView("default", "Default order", false)],
                [new BoardCardView("example-task-01", "First", "S", [], [])]),
            new BoardColumnView(
                "ready",
                "READY",
                1,
                "Sort Ready",
                "Last changed",
                "Desc ↓",
                [new BoardSortOptionView("default", "Default order", false)],
                [new BoardCardView("example-task-02", "Second", "S", [], [])]),
        ],
        null);
}
