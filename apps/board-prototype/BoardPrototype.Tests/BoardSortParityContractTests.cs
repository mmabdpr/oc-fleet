using System.Text.RegularExpressions;
using BoardPrototype.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// Contract tests that pin the standalone board sort model to the shared
/// TypeScript sort table used by the terminal and in-host GUI surfaces.
/// </summary>
public sealed partial class BoardSortParityContractTests
{
    // Test kind: contract test (cross-surface parity).
    [Fact]
    public void SortChoicesMatchTheSharedUiModel()
    {
        // Arrange
        (string Key, string Label, string Short)[] expected = ParseSortChoices(ReadSharedUiModel());

        // Act
        (string Key, string Label, string ShortLabel)[] actual = BoardSortModel.All
            .Select(choice => (choice.Key, choice.Label, choice.ShortLabel))
            .ToArray();

        // Assert
        Assert.Equal(expected, actual);
    }

    // Test kind: contract test (cross-surface parity).
    [Fact]
    public void ColumnSortChoicesMatchTheSharedUiModel()
    {
        // Arrange
        Dictionary<string, string[]> shared = ParseColumnSortChoices(ReadSharedUiModel());

        // Act
        var actual = shared.Keys.ToDictionary(
            column => column,
            column => BoardSortModel.ChoicesFor(column).Select(choice => choice.Key).ToArray());

        // Assert
        Assert.Equal(
            shared.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => (pair.Key, string.Join(",", pair.Value))),
            actual.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => (pair.Key, string.Join(",", pair.Value))));
    }

    // Test kind: contract test (cross-surface parity).
    [Fact]
    public void DefaultSortDirectionsMatchTheSharedUiModel()
    {
        // Arrange
        var source = ReadSharedUiModel();
        var sortKeys = ParseSortChoices(source)
            .Where(choice => choice.Key != "default")
            .Select(choice => choice.Key)
            .ToArray();
        HashSet<string> descending = ParseDescendingDefaultDirectionKeys(source);
        Dictionary<string, string> expected = sortKeys.ToDictionary(
            key => key,
            key => descending.Contains(key) ? "desc" : "asc");

        // Act
        Dictionary<string, string> actual = sortKeys.ToDictionary(key => key, BoardSortModel.DefaultDirection);

        // Assert
        Assert.Equal(
            expected.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            actual.OrderBy(pair => pair.Key, StringComparer.Ordinal));
    }

    // Test kind: contract test (cross-surface parity).
    [Fact]
    public void SortSummariesUseSharedLabelsAndDirectionHints()
    {
        // Arrange
        var source = ReadSharedUiModel();
        Dictionary<string, (string Key, string Label, string Short)> shared = ParseSortChoices(source)
            .ToDictionary(choice => choice.Key, StringComparer.Ordinal);
        (string Asc, string Desc) hints = ParseDirectionHints(source);
        var keys = new[] { "created", "completed", "started" };
        var snapshot = new BoardSnapshot("/work/demo", "demo", "summary", []);

        // Act
        Dictionary<string, string> actual = keys.ToDictionary(
            key => key,
            key =>
            {
                BoardSortState sort = BoardSortModel.ApplyShared(BoardSortModel.Default(), key);
                return BoardViewBuilder.Build(snapshot, sort, null, null, null).SortSummary;
            },
            StringComparer.Ordinal);

        // Assert
        Assert.Equal(
            keys.ToDictionary(
                key => key,
                key => $"Sort: {shared[key].Label} {hints.Desc}",
                StringComparer.Ordinal),
            actual);
    }

    // Test kind: contract test (cross-surface parity).
    [Theory]
    [InlineData("direct")]
    [InlineData("transitive")]
    [InlineData("diamond")]
    [InlineData("unrelated priority")]
    [InlineData("ties")]
    [InlineData("missing dependency")]
    [InlineData("self loop")]
    [InlineData("cycle")]
    public void TopologicalOrderMatchesTheSharedParityCases(string name)
    {
        // Arrange
        (BoardCardSnapshot[] Cards, string[] Ids, bool Cycle) entry = TopologicalParityCase(name);

        // Act
        TopologicalSortResult actual = BoardSortModel.TopologicalOrder(entry.Cards);

        // Assert
        Assert.Equal(entry.Ids, actual.Ids.ToArray());
        Assert.Equal(entry.Cycle, actual.HasCycle);
    }

    private static (BoardCardSnapshot[] Cards, string[] Ids, bool Cycle) TopologicalParityCase(string name)
    {
        BoardCardSnapshot Card(string id, int priority, params string[] dependencies) =>
            new(
                id,
                id,
                "M",
                "standard",
                priority,
                0,
                0,
                dependencies,
                null,
                false,
                false,
                null,
                [],
                "2026-01-01T08:00:00Z",
                "2026-01-01T12:00:00Z",
                null,
                null);
        Dictionary<string, (BoardCardSnapshot[] Cards, string[] Ids, bool Cycle)> cases =
            new(StringComparer.Ordinal)
            {
                ["direct"] = ([Card("b", 100, "a"), Card("a", 1)], ["a", "b"], false),
                ["transitive"] = ([Card("c", 100, "b"), Card("b", 90, "a"), Card("a", 1)], ["a", "b", "c"], false),
                ["diamond"] = (
                    [Card("d", 100, "b", "c"), Card("b", 10, "a"), Card("c", 20, "a"), Card("a", 1)],
                    ["a", "c", "b", "d"],
                    false),
                ["unrelated priority"] = (
                    [Card("b", 50, "a"), Card("a", 1), Card("x", 100), Card("y", 75)],
                    ["x", "y", "a", "b"],
                    false),
                ["ties"] = ([Card("c", 99, "b"), Card("b", 5), Card("a", 5)], ["a", "b", "c"], false),
                ["missing dependency"] = ([Card("a", 5, "missing"), Card("b", 10)], ["b", "a"], false),
                ["self loop"] = ([Card("s", 5, "s"), Card("x", 10)], ["x", "s"], true),
                ["cycle"] = ([Card("a", 1, "b"), Card("b", 10, "a"), Card("x", 5)], ["b", "a", "x"], true),
            };
        return cases[name];
    }

    // Test kind: contract test (cross-surface parity).
    [Fact]
    public void SortDialogTitlesMatchTheSharedUiModel()
    {
        // Arrange
        Dictionary<string, string> shared = ParseColumnSortTitles(ReadSharedUiModel());
        var columns = shared.Keys.Append("customlane").Append("Custom Lane").Append(string.Empty).ToArray();

        // Act
        Dictionary<string, string> actual = columns.ToDictionary(
            column => column,
            BoardSortModel.DialogTitle,
            StringComparer.Ordinal);

        // Assert
        var expected = shared.ToDictionary(
            pair => pair.Key,
            pair => $"Sort {pair.Value}",
            StringComparer.Ordinal);
        expected["customlane"] = "Sort Customlane";
        expected["Custom Lane"] = "Sort Custom Lane";
        expected[string.Empty] = "Sort ";
        Assert.Equal(expected.OrderBy(pair => pair.Key, StringComparer.Ordinal), actual.OrderBy(pair => pair.Key, StringComparer.Ordinal));
    }

    // Test kind: contract test (cross-surface parity).
    [Fact]
    public void LinkSortLabelsMatchTheSharedUiModel()
    {
        // Arrange
        (string On, string Off) shared = ParseSortLinkLabels(ReadSharedUiModel());

        // Act
        (string On, string Off) actual = (On: BoardSortModel.LinkSortsLabel(true), Off: BoardSortModel.LinkSortsLabel(false));

        // Assert
        Assert.Equal(shared, actual);
    }

    // Test kind: contract test (cross-surface parity).
    [Fact]
    public void DirectionHintsMatchTheSharedUiModel()
    {
        // Arrange
        (string Asc, string Desc) shared = ParseDirectionHints(ReadSharedUiModel());

        // Act
        (string Asc, string Desc) actual = (Asc: BoardSortModel.DirectionHint("asc"), Desc: BoardSortModel.DirectionHint("desc"));

        // Assert
        Assert.Equal(shared, actual);
    }

    // Test kind: contract test (cross-surface parity).
    [Fact]
    public void DetailMetaGroupsMatchTheSharedGroupsAndLabels()
    {
        // Arrange
        (string Key, string Title, string Labels)[] expected = ParseDetailMetaGroups(ReadSharedUiModel());
        var snapshot = new BoardSnapshot("/work/demo", "demo", "summary", []);
        var detail = new BoardTaskDetailSnapshot(
            Id: "sample-task-01",
            Title: "Sample task",
            Status: "doing",
            Size: "S",
            Risk: "standard",
            Priority: 10,
            ParentId: null,
            Owner: null,
            LeaseUntil: null,
            CreatedAt: "2026-01-01T08:00:00Z",
            UpdatedAt: "2026-01-01T12:00:00Z",
            CompletedAt: null,
            IntegratedAt: null,
            SyncReference: null,
            HeadSha: "abcdef1234567890",
            Branch: null,
            Touches: [],
            Attempts: 0,
            BlockedReason: null,
            Acceptance: string.Empty,
            Checkpoint: string.Empty,
            Body: string.Empty,
            Dependencies: [],
            Children: [],
            Reviews: [],
            Verifications: [],
            Attachments: [],
            Activity: [],
            Delivery: null);

        // Act
        BoardView view = BoardViewBuilder.Build(snapshot, BoardSortModel.Default(), null, detail, null);

        // Assert
        BoardTaskDetailView rendered = Assert.IsType<BoardTaskDetailView>(view.Detail);
        (string Key, string Title, string)[] actual = rendered.MetaGroups
            .Select(group => (group.Key, group.Title, string.Join(",", group.Fields.Select(field => field.Label))))
            .ToArray();
        Assert.Equal(expected, actual);
        var labels = rendered.MetaGroups.SelectMany(group => group.Fields).Select(field => field.Label).ToArray();
        Assert.DoesNotContain("PR/MR", labels);
        Assert.DoesNotContain("Checks", labels);
        Assert.DoesNotContain("Merged", labels);
    }


    private static Dictionary<string, string> ParseColumnSortTitles(string source)
    {
        Match block = ColumnSortTitlesBlockRegex().Match(source);
        Assert.True(block.Success, "SORT_COLUMN_TITLES was not found in the shared UI model.");
        return ColumnSortTitlesEntryRegex().Matches(block.Groups["body"].Value)
            .ToDictionary(
                match => match.Groups["column"].Value,
                match => match.Groups["title"].Value,
                StringComparer.Ordinal);
    }

    private static (string On, string Off) ParseSortLinkLabels(string source)
    {
        Match block = SortLinkLabelBlockRegex().Match(source);
        Assert.True(block.Success, "sortLinkLabel was not found in the shared UI model.");
        Match values = SortLinkLabelValuesRegex().Match(block.Groups["body"].Value);
        Assert.True(values.Success, "sortLinkLabel return values were not found.");
        return (values.Groups["on"].Value, values.Groups["off"].Value);
    }

    private static (string Asc, string Desc) ParseDirectionHints(string source)
    {
        Match block = DirectionHintBlockRegex().Match(source);
        Assert.True(block.Success, "directionHint was not found in the shared UI model.");
        Match values = DirectionHintValuesRegex().Match(block.Groups["body"].Value);
        Assert.True(values.Success, "directionHint return values were not found.");
        return (values.Groups["asc"].Value, values.Groups["desc"].Value);
    }

    private static (string Key, string Title, string Labels)[] ParseDetailMetaGroups(string source)
    {
        Match block = DetailMetaGroupsBlockRegex().Match(source);
        Assert.True(block.Success, "detailMetaGroups was not found in the shared UI model.");
        MatchCollection groups = DetailMetaGroupEntriesRegex().Matches(block.Groups["body"].Value);
        Assert.NotEmpty(groups);
        return groups.Select(group => (
                Key: group.Groups["id"].Value,
                Title: group.Groups["title"].Value,
                Labels: string.Join(",", DetailMetaGroupRowsRegex().Matches(group.Groups["rows"].Value)
                    .Select(match => match.Groups["label"].Value))))
            .ToArray();
    }

    private static string ReadSharedUiModel()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
            {
                return File.ReadAllText(Path.Combine(directory.FullName, "plugin", "src", "ui-model.ts"));
            }
        }

        throw new InvalidOperationException(
            $"Could not find OcFleet.slnx above {AppContext.BaseDirectory}.");
    }

    private static (string Key, string Label, string Short)[] ParseSortChoices(string source)
    {
        Match block = SortChoicesBlockRegex().Match(source);
        Assert.True(block.Success, "SORT_CHOICES was not found in the shared UI model.");
        return SortChoicesEntriesRegex().Matches(block.Groups["body"].Value)
            .Select(match => (
                Key: match.Groups["id"].Value,
                Label: match.Groups["label"].Value,
                Short: match.Groups["short"].Value))
            .ToArray();
    }

    private static Dictionary<string, string[]> ParseColumnSortChoices(string source)
    {
        Match block = ColumnSortChoicesBlockRegex().Match(source);
        Assert.True(block.Success, "COLUMN_SORT_CHOICES was not found in the shared UI model.");
        MatchCollection entries = ColumnSortChoicesEntriesRegex().Matches(block.Groups["body"].Value);
        return entries.ToDictionary(
            entry => entry.Groups["column"].Value,
            entry => ColumnSortChoicesValuesRegex().Matches(entry.Groups["choices"].Value)
                .Select(choice => choice.Groups["choice"].Value)
                .ToArray(),
            StringComparer.Ordinal);
    }

    private static HashSet<string> ParseDescendingDefaultDirectionKeys(string source)
    {
        Match block = DefaultDirectionBlockRegex().Match(source);
        Assert.True(block.Success, "defaultDirection was not found in the shared UI model.");
        Match cases = DefaultDirectionCasesRegex().Match(block.Groups["body"].Value);
        Assert.True(cases.Success, "descending default directions were not found in defaultDirection.");
        return DefaultDirectionCaseKeysRegex().Matches(cases.Groups["cases"].Value)
            .Select(match => match.Groups["key"].Value)
            .ToHashSet(StringComparer.Ordinal);
    }

    [GeneratedRegex(@"const SORT_COLUMN_TITLES[^=]*=\s*\{(?<body>.*?)\r?\n\}", RegexOptions.Singleline)]
    private static partial Regex ColumnSortTitlesBlockRegex();

    [GeneratedRegex(@"^\s*(?<column>\w+):\s*""(?<title>[^""]+)""", RegexOptions.Multiline)]
    private static partial Regex ColumnSortTitlesEntryRegex();

    [GeneratedRegex(@"export function sortLinkLabel\(sync: boolean\): string \{(?<body>.*?)\r?\n\}", RegexOptions.Singleline)]
    private static partial Regex SortLinkLabelBlockRegex();

    [GeneratedRegex(@"return sync \? ""(?<on>[^""]+)"" : ""(?<off>[^""]+)""")]
    private static partial Regex SortLinkLabelValuesRegex();

    [GeneratedRegex(@"export function directionHint\(direction: SortDirection\): string \{(?<body>.*?)\r?\n\}", RegexOptions.Singleline)]
    private static partial Regex DirectionHintBlockRegex();

    [GeneratedRegex(@"return direction === ""asc"" \? ""(?<asc>[^""]+)"" : ""(?<desc>[^""]+)""")]
    private static partial Regex DirectionHintValuesRegex();

    [GeneratedRegex(@"export function detailMetaGroups\(.*?\): DetailMetaGroup\[\] \{(?<body>.*?)\r?\n\}", RegexOptions.Singleline)]
    private static partial Regex DetailMetaGroupsBlockRegex();

    [GeneratedRegex(@"id:\s*""(?<id>\w+)"",\s*title:\s*""(?<title>[^""]+)"",\s*rows:\s*\[(?<rows>.*?)\],\s*\}", RegexOptions.Singleline)]
    private static partial Regex DetailMetaGroupEntriesRegex();

    [GeneratedRegex(@"row\(""[^""]+"",\s*""(?<label>[^""]+)""")]
    private static partial Regex DetailMetaGroupRowsRegex();

    [GeneratedRegex(@"export const SORT_CHOICES[^=]*=\s*\[(?<body>.*?)\]", RegexOptions.Singleline)]
    private static partial Regex SortChoicesBlockRegex();

    [GeneratedRegex(@"\{\s*id:\s*""(?<id>[^""]+)"",\s*label:\s*""(?<label>[^""]+)"",\s*short:\s*""(?<short>[^""]+)""\s*\}")]
    private static partial Regex SortChoicesEntriesRegex();

    [GeneratedRegex(@"export const COLUMN_SORT_CHOICES[^=]*=\s*\{(?<body>.*?)\r?\n\}", RegexOptions.Singleline)]
    private static partial Regex ColumnSortChoicesBlockRegex();

    [GeneratedRegex(@"^\s*(?<column>\w+):\s*\[(?<choices>[^\]]*)\]", RegexOptions.Multiline)]
    private static partial Regex ColumnSortChoicesEntriesRegex();

    [GeneratedRegex(@"""(?<choice>[^""]+)""")]
    private static partial Regex ColumnSortChoicesValuesRegex();

    [GeneratedRegex(@"export function defaultDirection\(key: SortKey\): SortDirection \{(?<body>.*?)\r?\n\}", RegexOptions.Singleline)]
    private static partial Regex DefaultDirectionBlockRegex();

    [GeneratedRegex(@"(?<cases>(?:\s*case ""[a-z]+"":\s*)+)return ""desc""")]
    private static partial Regex DefaultDirectionCasesRegex();

    [GeneratedRegex(@"""(?<key>[a-z]+)""")]
    private static partial Regex DefaultDirectionCaseKeysRegex();
}
