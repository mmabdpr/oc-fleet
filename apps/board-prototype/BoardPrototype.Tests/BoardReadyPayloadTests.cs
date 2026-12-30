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
