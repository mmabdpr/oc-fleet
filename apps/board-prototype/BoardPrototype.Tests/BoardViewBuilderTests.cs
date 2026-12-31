using BoardPrototype.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// State-based unit tests for the pure view and detail mapping. They assert
/// the framework-neutral descriptors that every UI host renders.
/// </summary>
public sealed class BoardViewBuilderTests
{
    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildMapsHeadingSummaryFooterSortStateColumnsAndCardText()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "Doing 1/2 · Ready 0",
            [
                new BoardColumnSnapshot(
                    "doing",
                    "DOING",
                    [
                        Card(
                            "sample-task-01",
                            "Ship the prototype",
                            blockedReason: "waiting on review",
                            dependencies: ["sample-task-09", "sample-task-10"],
                            leaseExpired: true,
                            unmerged: true),
                    ]),
                new BoardColumnSnapshot("ready", "READY", []),
            ]);

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot);

        // Assert
        Assert.Equal("Fleet board — demo", view.Heading);
        Assert.Equal("demo", view.BoardName);
        Assert.Equal("Doing 1/2 · Ready 0", view.StatusLine);
        Assert.Equal("Read-only board snapshot · 1 card in 2 columns", view.Footer);
        Assert.Equal("Sort: Last changed Desc ↓", view.SortSummary);
        Assert.Equal("Link sorts: on", view.SyncLabel);
        Assert.True(view.SyncEnabled);
        Assert.Equal(string.Empty, view.FilterQuery);
        Assert.False(view.HasFilter);
        Assert.Null(view.Error);
        Assert.Null(view.Detail);
        Assert.Equal(2, view.Columns.Count);

        BoardColumnView doing = view.Columns[0];
        Assert.Equal("doing", doing.AccentKey);
        Assert.Equal("DOING", doing.Heading);
        Assert.Equal(1, doing.Count);
        Assert.Equal("Sort In progress", doing.SortDialogTitle);
        Assert.Equal("Last changed", doing.SortLabel);
        Assert.Equal("Desc ↓", doing.SortDirectionHint);
        Assert.Equal(8, doing.SortOptions.Count);
        Assert.Equal("updated", Assert.Single(doing.SortOptions, option => option.Selected).Key);
        BoardCardView card = Assert.Single(doing.Cards);
        Assert.Equal("sample-task-01", card.Id);
        Assert.Equal("Ship the prototype", card.Title);
        Assert.Equal("M · risky · P12 · reviews 1/2", card.Meta);
        Assert.Equal(["deps: sample-task-09, sample-task-10", "blocked: waiting on review"], card.Details);
        Assert.Equal(["lease expired", "unmerged"], card.Warnings);

        BoardColumnView ready = view.Columns[1];
        Assert.Equal("ready", ready.AccentKey);
        Assert.Equal("READY", ready.Heading);
        Assert.Equal(0, ready.Count);
        Assert.Empty(ready.Cards);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildOmitsEmptyDetailsAndWarningsAndPluralizesCards()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "empty",
            [
                new BoardColumnSnapshot(
                    "backlog",
                    "BACKLOG",
                    [
                        Card("sample-task-01", "First", priority: 50),
                        Card("sample-task-02", "Second", priority: 60),
                    ]),
            ]);

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot);

        // Assert
        Assert.Equal("Read-only board snapshot · 2 cards in 1 column", view.Footer);
        Assert.All(view.Columns[0].Cards, card =>
        {
            Assert.Empty(card.Details);
            Assert.Empty(card.Warnings);
        });
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildFiltersCardsAndUpdatesColumnAndFooterCounts()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot(
                    "doing",
                    "DOING",
                    [
                        Card("sample-task-01", "Alpha work", owner: "worker-a"),
                        Card("sample-task-02", "Beta work", owner: "worker-b"),
                    ]),
                new BoardColumnSnapshot("ready", "READY", [Card("sample-task-03", "Gamma work")]),
            ]);

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot, BoardSortModel.Default(), " ALPHA ", null, null);

        // Assert
        Assert.Equal(" ALPHA ", view.FilterQuery);
        Assert.True(view.HasFilter);
        Assert.Equal("Read-only board snapshot · 1 card matches 'ALPHA' of 3 in 2 columns", view.Footer);
        Assert.Equal(1, view.Columns[0].Count);
        Assert.Equal("sample-task-01", Assert.Single(view.Columns[0].Cards).Id);
        Assert.Equal(0, view.Columns[1].Count);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildPluralizesFilteredCardsAndColumns()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot(
                    "doing",
                    "DOING",
                    [
                        Card("sample-task-01", "Alpha work"),
                        Card("sample-task-02", "Alpha follow-up"),
                    ]),
            ]);

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot, BoardSortModel.Default(), "alpha", null, null);

        // Assert
        Assert.Equal("Read-only board snapshot · 2 cards match 'alpha' of 2 in 1 column", view.Footer);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildShowsDefaultOrderWhenNoSortIsActive()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot(
                    "doing",
                    "DOING",
                    [Card("b", "Second", priority: 20), Card("a", "First", priority: 10)]),
            ]);
        BoardSortState sort = BoardSortModel.Apply(BoardSortModel.Default(), "doing", "default");

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot, sort, null, null, null);

        // Assert
        Assert.Equal("Sort: Default order", view.SortSummary);
        Assert.Equal("Sort In progress", view.Columns[0].SortDialogTitle);
        Assert.Equal("Sort", view.Columns[0].SortLabel);
        Assert.Equal(string.Empty, view.Columns[0].SortDirectionHint);
        Assert.Equal("default", Assert.Single(view.Columns[0].SortOptions, option => option.Selected).Key);
        Assert.Equal(["b", "a"], view.Columns[0].Cards.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildShowsUnsynchronizedAscendingSortAndSelectedOptions()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot(
                    "doing",
                    "DOING",
                    [Card("a", "Second", priority: 20, updatedAt: "2026-01-01T09:00:00Z"), Card("b", "First", priority: 10, updatedAt: "2026-01-01T08:00:00Z")]),
            ]);
        BoardSortState sort = BoardSortModel.Flip(BoardSortModel.ToggleSync(BoardSortModel.Default()), "doing");

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot, sort, null, null, null);

        // Assert
        Assert.Equal("Sort: Last changed Asc ↑", view.SortSummary);
        Assert.Equal("Link sorts: off", view.SyncLabel);
        Assert.False(view.SyncEnabled);
        Assert.Equal("Sort In progress", view.Columns[0].SortDialogTitle);
        Assert.Equal("Last changed", view.Columns[0].SortLabel);
        Assert.Equal("Asc ↑", view.Columns[0].SortDirectionHint);
        Assert.Equal("updated", Assert.Single(view.Columns[0].SortOptions, option => option.Selected).Key);
        Assert.Equal(["b", "a"], view.Columns[0].Cards.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildLeavesNoSelectedOptionWhenSharedSortIsNotAllowedForColumn()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot("backlog", "BACKLOG", [Card("a", "One")]),
            ]);
        BoardSortState sort = BoardSortModel.Apply(BoardSortModel.Default(), "doing", "completed");

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot, sort, null, null, null);

        // Assert
        Assert.Equal("Sort Backlog", view.Columns[0].SortDialogTitle);
        Assert.Equal("Completed", view.Columns[0].SortLabel);
        Assert.Equal("Desc ↓", view.Columns[0].SortDirectionHint);
        Assert.DoesNotContain(view.Columns[0].SortOptions, option => option.Selected);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildPreservesTheErrorTextWhenPresent()
    {
        // Arrange
        var snapshot = new BoardSnapshot("/work/demo", "demo", "summary", []);

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot, BoardSortModel.Default(), null, null, "board unavailable");

        // Assert
        Assert.Equal("board unavailable", view.Error);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BuildNormalizesBlankErrorsToNull(string? error)
    {
        // Arrange
        var snapshot = new BoardSnapshot("/work/demo", "demo", "summary", []);

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot, BoardSortModel.Default(), null, null, error);

        // Assert
        Assert.Null(view.Error);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildRejectsNullSnapshot()
    {
        // Arrange
        BoardSnapshot snapshot = null!;

        // Act
        Exception exception = Record.Exception(() => BoardViewBuilder.Build(snapshot));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildRejectsNullSortState()
    {
        // Arrange
        var snapshot = new BoardSnapshot("/work/demo", "demo", "summary", []);
        BoardSortState sort = null!;

        // Act
        Exception exception = Record.Exception(
            () => BoardViewBuilder.Build(snapshot, sort, null, null, null));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildDetailMapsFieldsAndAllOptionalSections()
    {
        // Arrange
        var snapshot = new BoardSnapshot("/work/demo", "demo", "summary", []);
        var detail = new BoardTaskDetailSnapshot(
            "sample-task-01",
            "Sample detail task",
            "review",
            "M",
            "risky",
            7,
            "sample-task-00",
            "worker-a",
            "2026-01-01T12:00:00Z",
            "2026-01-01T08:00:00Z",
            "2026-01-01T12:00:00Z",
            "2026-01-01T11:00:00Z",
            "2026-01-01T11:05:00Z",
            "org/repo#7",
            "abcdef1234567890abcdef",
            "fleet/sample-task-01",
            ["plugin/src/a.ts", "plugin/src/b.ts"],
            2,
            "waiting on review",
            "Acceptance text",
            "Checkpoint text",
            "Body text",
            ["sample-task-02"],
            [new BoardTaskLinkSnapshot("sample-task-11", "Child task", "ready")],
            [
                new BoardReviewSnapshot("APPROVE", "primary", "2026-01-01T10:00:00Z", "looks good", "none"),
                new BoardReviewSnapshot("BLOCK", "secondary", "2026-01-01T10:30:00Z", "needs work", ""),
            ],
            [new BoardVerificationSnapshot("PASS", "2026-01-01T10:45:00Z", "checks passed")],
            [new BoardAttachmentSnapshot("shot.png", "image/png", 42, ".fleet/attachments/T-0001/A-0001/shot.png")],
            [
                new BoardActivitySnapshot("review", "actor", "2026-01-01T10:00:00Z", "{\"verdict\":\"APPROVE\"}"),
                new BoardActivitySnapshot("status", null, "2026-01-01T09:00:00Z", null),
            ],
            new BoardDeliverySnapshot(
                PullRequestNumber: 12,
                Url: "https://example.test/pr/12",
                Branch: "fleet/sample-task-01",
                ChecksState: "success",
                ChecksPassing: 3,
                ChecksTotal: 3,
                ReviewState: "approved",
                Mergeable: "MERGEABLE",
                Merged: true));

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot, BoardSortModel.Default(), null, detail, null);

        // Assert
        BoardTaskDetailView rendered = Assert.IsType<BoardTaskDetailView>(view.Detail);
        Assert.Equal("sample-task-01", rendered.Id);
        Assert.Equal("review", rendered.Status);
        Assert.Equal("Sample detail task", rendered.Title);
        Assert.Equal(["task", "timeline", "code", "tracking"], rendered.MetaGroups.Select(group => group.Key));
        Assert.Equal(["Task", "Timeline", "Code", "Tracking"], rendered.MetaGroups.Select(group => group.Title));
        Assert.Equal(
            [
                ("Priority", "P7"),
                ("Size", "M"),
                ("Risk", "risky"),
                ("Parent", "sample-task-00"),
                ("Owner", "worker-a"),
                ("Lease", "2026-01-01 12:00:00"),
            ],
            rendered.MetaGroups[0].Fields.Select(field => (field.Label, field.Value)));
        Assert.Equal(
            [
                ("Created", "2026-01-01 08:00:00"),
                ("Updated", "2026-01-01 12:00:00"),
                ("Completed", "2026-01-01 11:00:00"),
                ("Integrated", "2026-01-01 11:05:00"),
            ],
            rendered.MetaGroups[1].Fields.Select(field => (field.Label, field.Value)));
        Assert.Equal(
            [
                ("Head", "abcdef123456789…"),
                ("Branch", "fleet/sample-task-01"),
                ("Touches", "plugin/src/a.ts, plugin/src/b.ts"),
            ],
            rendered.MetaGroups[2].Fields.Select(field => (field.Label, field.Value)));
        Assert.Equal(
            [
                ("Attempts", "2"),
                ("Remote reference", "org/repo#7"),
            ],
            rendered.MetaGroups[3].Fields.Select(field => (field.Label, field.Value)));
        Assert.Equal(
            [
                "blocked",
                "acceptance",
                "checkpoint",
                "description",
                "attachments",
                "dependencies",
                "children",
                "reviews",
                "verification",
                "sync",
                "delivery",
                "activity",
            ],
            rendered.Sections.Select(section => section.Key));
        var sections = rendered.Sections.ToDictionary(section => section.Key, StringComparer.Ordinal);
        Assert.Equal(["waiting on review"], sections["blocked"].Lines);
        Assert.Equal(["Acceptance text"], sections["acceptance"].Lines);
        Assert.Equal(["Checkpoint text"], sections["checkpoint"].Lines);
        Assert.Equal(["Body text"], sections["description"].Lines);
        Assert.Equal(
            ["shot.png · image/png · 42 bytes · .fleet/attachments/T-0001/A-0001/shot.png"],
            sections["attachments"].Lines);
        Assert.Equal(["depends on sample-task-02"], sections["dependencies"].Lines);
        Assert.Equal(["sample-task-11 · ready · Child task"], sections["children"].Lines);
        Assert.Equal(
            [
                "APPROVE · primary · 2026-01-01T10:00:00Z · looks good",
                "findings: none",
                "BLOCK · secondary · 2026-01-01T10:30:00Z · needs work",
            ],
            sections["reviews"].Lines);
        Assert.Equal(
            ["PASS · 2026-01-01T10:45:00Z · checks passed"],
            sections["verification"].Lines);
        Assert.Equal(["org/repo#7"], sections["sync"].Lines);
        Assert.Equal(
            ["PR/MR #12 · https://example.test/pr/12 · branch fleet/sample-task-01 · checks 3/3 success · review approved · mergeable MERGEABLE · merged"],
            sections["delivery"].Lines);
        Assert.Equal(
            [
                "review · actor · 2026-01-01T10:00:00Z · {\"verdict\":\"APPROVE\"}",
                "status · system · 2026-01-01T09:00:00Z",
            ],
            sections["activity"].Lines);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildDetailUsesDashesAndSkipsOptionalSectionsAndMinimalDelivery()
    {
        // Arrange
        var snapshot = new BoardSnapshot("/work/demo", "demo", "summary", []);
        var detail = new BoardTaskDetailSnapshot(
            "sample-task-01",
            "Minimal task",
            "ready",
            "S",
            "standard",
            10,
            null,
            null,
            null,
            "2026-01-01T08:00:00",
            "2026-01-01T12:00:00",
            null,
            null,
            null,
            null,
            null,
            [],
            0,
            "   ",
            " ",
            "",
            "\t",
            [],
            [],
            [],
            [],
            [],
            [],
            new BoardDeliverySnapshot(null, null, "main", "pending", 0, 0, "pending", null, false));

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot, BoardSortModel.Default(), null, detail, null);

        // Assert
        BoardTaskDetailView rendered = Assert.IsType<BoardTaskDetailView>(view.Detail);
        Assert.Equal(["task", "timeline", "code", "tracking"], rendered.MetaGroups.Select(group => group.Key));
        var fields = rendered.MetaGroups.SelectMany(group => group.Fields)
            .ToDictionary(field => field.Label, field => field.Value, StringComparer.Ordinal);
        Assert.Equal("—", fields["Parent"]);
        Assert.Equal("—", fields["Owner"]);
        Assert.Equal("—", fields["Lease"]);
        Assert.Equal("2026-01-01 08:00:00", fields["Created"]);
        Assert.Equal("2026-01-01 12:00:00", fields["Updated"]);
        Assert.Equal("—", fields["Completed"]);
        Assert.Equal("—", fields["Integrated"]);
        Assert.Equal("—", fields["Head"]);
        Assert.Equal("—", fields["Branch"]);
        Assert.Equal("—", fields["Touches"]);
        Assert.Equal("0", fields["Attempts"]);
        Assert.Equal("—", fields["Remote reference"]);
        BoardDetailSectionView delivery = Assert.Single(rendered.Sections);
        Assert.Equal("delivery", delivery.Key);
        Assert.Equal(["branch main · checks 0/0 pending · review pending · unmerged"], delivery.Lines);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData("0123456789abcdef", "0123456789abcdef")]
    [InlineData("0123456789abcdefg", "0123456789abcde…")]
    public void BuildDetailKeepsTheHeadValueUpToSixteenCharactersAndTruncatesLongerValues(
        string headSha,
        string expectedHead)
    {
        // Arrange
        var snapshot = new BoardSnapshot("/work/demo", "demo", "summary", []);
        var detail = new BoardTaskDetailSnapshot(
            "sample-task-01",
            "Head boundary task",
            "ready",
            "S",
            "standard",
            10,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            headSha,
            null,
            [],
            0,
            null,
            string.Empty,
            string.Empty,
            string.Empty,
            [],
            [],
            [],
            [],
            [],
            [],
            null);

        // Act
        var view = BoardViewBuilder.Build(snapshot, BoardSortModel.Default(), null, detail, null);

        // Assert
        var rendered = Assert.IsType<BoardTaskDetailView>(view.Detail);
        var fields = rendered.MetaGroups.SelectMany(group => group.Fields)
            .ToDictionary(field => field.Label, field => field.Value, StringComparer.Ordinal);
        Assert.Equal(expectedHead, fields["Head"]);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildMapsEightOrderedLanesWithZeroCountsForEmptyTerminalLanes()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot("doing", "DOING", []),
                new BoardColumnSnapshot("ready", "READY", []),
                new BoardColumnSnapshot("review", "REVIEW", []),
                new BoardColumnSnapshot("blocked", "BLOCKED", []),
                new BoardColumnSnapshot("backlog", "BACKLOG", []),
                new BoardColumnSnapshot("done", "DONE", []),
                new BoardColumnSnapshot("cancelled", "CANCELLED", []),
                new BoardColumnSnapshot("archived", "ARCHIVED", []),
            ]);

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot);

        // Assert
        Assert.Equal(
            ["doing", "ready", "review", "blocked", "backlog", "done", "cancelled", "archived"],
            view.Columns.Select(column => column.AccentKey));
        Assert.Equal(
            ["DOING", "READY", "REVIEW", "BLOCKED", "BACKLOG", "DONE", "CANCELLED", "ARCHIVED"],
            view.Columns.Select(column => column.Heading));
        Assert.All(view.Columns, column => Assert.Equal(0, column.Count));
        Assert.All(view.Columns, column => Assert.Empty(column.Cards));
        Assert.Equal("Read-only board snapshot · 0 cards in 8 columns", view.Footer);
        Assert.Equal("Sort Cancelled", view.Columns[6].SortDialogTitle);
        Assert.Equal("Sort Archived", view.Columns[7].SortDialogTitle);
        Assert.Equal(
            ["default", "priority", "created", "updated", "started", "title", "size", "topological"],
            view.Columns[6].SortOptions.Select(option => option.Key));
        Assert.Equal(
            ["default", "priority", "created", "updated", "completed", "started", "title", "size", "topological"],
            view.Columns[7].SortOptions.Select(option => option.Key));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildFiltersTerminalLaneCardsAndUpdatesCounts()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot(
                    "cancelled",
                    "CANCELLED",
                    [
                        Card("sample-task-06", "Terminal cancelled task", priority: 10),
                        Card("sample-task-07", "Other cancelled task", priority: 20),
                    ]),
                new BoardColumnSnapshot(
                    "archived",
                    "ARCHIVED",
                    [
                        Card("sample-task-08", "Terminal archived task", priority: 30),
                        Card("sample-task-09", "Other archived task", priority: 40),
                    ]),
            ]);

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot, BoardSortModel.Default(), " terminal ", null, null);

        // Assert
        Assert.Equal(
            "Read-only board snapshot · 2 cards match 'terminal' of 4 in 2 columns",
            view.Footer);
        Assert.Equal(1, view.Columns[0].Count);
        Assert.Equal(["sample-task-06"], view.Columns[0].Cards.Select(card => card.Id));
        Assert.Equal(1, view.Columns[1].Count);
        Assert.Equal(["sample-task-08"], view.Columns[1].Cards.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildSortsCancelledAndArchivedTerminalCardsIndependently()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot(
                    "cancelled",
                    "CANCELLED",
                    [
                        Card("sample-task-06", "Second cancelled", priority: 30),
                        Card("sample-task-07", "First cancelled", priority: 10),
                    ]),
                new BoardColumnSnapshot(
                    "archived",
                    "ARCHIVED",
                    [
                        Card("sample-task-08", "Zeta archived", priority: 20),
                        Card("sample-task-09", "Alpha archived", priority: 40),
                    ]),
            ]);
        BoardSortState sort = BoardSortModel.Apply(
            BoardSortModel.Apply(
                BoardSortModel.ToggleSync(BoardSortModel.Default()),
                "cancelled",
                "priority",
                "asc"),
            "archived",
            "title");

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot, sort, null, null, null);

        // Assert
        Assert.Equal("Link sorts: off", view.SyncLabel);
        Assert.Equal("Priority", view.Columns[0].SortLabel);
        Assert.Equal("Asc ↑", view.Columns[0].SortDirectionHint);
        Assert.Equal(
            ["sample-task-07", "sample-task-06"],
            view.Columns[0].Cards.Select(card => card.Id));
        Assert.Equal("priority", Assert.Single(view.Columns[0].SortOptions, option => option.Selected).Key);
        Assert.Equal("Title", view.Columns[1].SortLabel);
        Assert.Equal("Asc ↑", view.Columns[1].SortDirectionHint);
        Assert.Equal(
            ["sample-task-09", "sample-task-08"],
            view.Columns[1].Cards.Select(card => card.Id));
        Assert.Equal("title", Assert.Single(view.Columns[1].SortOptions, option => option.Selected).Key);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildTopologicalSortRanksTheFullSnapshotBeforeFilteringAndHidesFlip()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot(
                    "done",
                    "DONE",
                    [Card("sample-task-01", "Alpha prerequisite", priority: 1)]),
                new BoardColumnSnapshot(
                    "ready",
                    "READY",
                    [
                        Card(
                            "sample-task-02",
                            "Zeta dependent",
                            priority: 100,
                            dependencies: ["sample-task-01"]),
                        Card("sample-task-03", "Beta unrelated", priority: 50),
                    ]),
            ]);
        BoardSortState sort = BoardSortModel.ApplyShared(BoardSortModel.Default(), BoardSortModel.TopologicalKey);

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot, sort, "eta", null, null);

        // Assert
        Assert.Equal("Sort: Topological sort", view.SortSummary);
        Assert.Null(view.SortWarning);
        Assert.Equal(["sample-task-03", "sample-task-02"], view.Columns[1].Cards.Select(card => card.Id));
        Assert.All(view.Columns, column =>
        {
            Assert.Equal("Topological sort", column.SortLabel);
            Assert.Equal(string.Empty, column.SortDirectionHint);
            Assert.False(column.CanFlipSort);
            Assert.Contains(column.SortOptions, option => option.Key == BoardSortModel.TopologicalKey && option.Selected);
        });
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildTopologicalCycleWarningAppearsAlongsideReadErrors()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot(
                    "doing",
                    "DOING",
                    [Card("sample-task-01", "Alpha", priority: 1, dependencies: ["sample-task-02"])]),
                new BoardColumnSnapshot(
                    "ready",
                    "READY",
                    [Card("sample-task-02", "Beta", priority: 10, dependencies: ["sample-task-01"])]),
            ]);
        BoardSortState sort = BoardSortModel.ApplyShared(BoardSortModel.Default(), BoardSortModel.TopologicalKey);

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot, sort, null, null, "board unavailable");

        // Assert
        Assert.Equal("board unavailable", view.Error);
        Assert.Equal(BoardSortModel.TopologicalCycleWarning, view.SortWarning);
        Assert.Equal(["sample-task-02"], view.Columns[1].Cards.Select(card => card.Id));
        Assert.Equal(["sample-task-01"], view.Columns[0].Cards.Select(card => card.Id));
    }

    private static BoardCardSnapshot Card(
        string id,
        string title,
        int priority = 12,
        string? owner = null,
        string? blockedReason = null,
        IReadOnlyList<string>? dependencies = null,
        bool leaseExpired = false,
        bool unmerged = false,
        string updatedAt = "2026-01-01T12:00:00Z") =>
        new(
            id,
            title,
            "M",
            "risky",
            priority,
            1,
            2,
            dependencies ?? [],
            blockedReason,
            leaseExpired,
            unmerged,
            owner,
            [],
            "2026-01-01T08:00:00Z",
            updatedAt,
            null,
            null);
}
