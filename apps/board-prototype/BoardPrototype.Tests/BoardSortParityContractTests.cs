using System.Text.RegularExpressions;
using BoardPrototype.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// Contract tests that pin the standalone board sort model to the shared
/// TypeScript sort table used by the terminal and in-host GUI surfaces.
/// </summary>
public sealed class BoardSortParityContractTests
{
    // Test kind: contract test (cross-surface parity).
    [Fact]
    public void SortChoicesMatchTheSharedUiModel()
    {
        // Arrange
        var expected = ParseSortChoices(ReadSharedUiModel());

        // Act
        var actual = BoardSortModel.All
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
        var shared = ParseColumnSortChoices(ReadSharedUiModel());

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
        var descending = ParseDescendingDefaultDirectionKeys(source);
        var expected = sortKeys.ToDictionary(
            key => key,
            key => descending.Contains(key) ? "desc" : "asc");

        // Act
        var actual = sortKeys.ToDictionary(key => key, BoardSortModel.DefaultDirection);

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
        var shared = ParseSortChoices(source)
            .ToDictionary(choice => choice.Key, StringComparer.Ordinal);
        var hints = ParseDirectionHints(source);
        var keys = new[] { "created", "completed", "started" };
        var snapshot = new BoardSnapshot("/work/demo", "demo", "summary", []);

        // Act
        var actual = keys.ToDictionary(
            key => key,
            key =>
            {
                var sort = BoardSortModel.ApplyShared(BoardSortModel.Default(), key);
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
    [Fact]
    public void SortDialogTitlesMatchTheSharedUiModel()
    {
        // Arrange
        var shared = ParseColumnSortTitles(ReadSharedUiModel());
        var columns = shared.Keys.Append("customlane").Append("Custom Lane").Append(string.Empty).ToArray();

        // Act
        var actual = columns.ToDictionary(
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
        var shared = ParseSortLinkLabels(ReadSharedUiModel());

        // Act
        var actual = (On: BoardSortModel.LinkSortsLabel(true), Off: BoardSortModel.LinkSortsLabel(false));

        // Assert
        Assert.Equal(shared, actual);
    }

    // Test kind: contract test (cross-surface parity).
    [Fact]
    public void DirectionHintsMatchTheSharedUiModel()
    {
        // Arrange
        var shared = ParseDirectionHints(ReadSharedUiModel());

        // Act
        var actual = (Asc: BoardSortModel.DirectionHint("asc"), Desc: BoardSortModel.DirectionHint("desc"));

        // Assert
        Assert.Equal(shared, actual);
    }

    // Test kind: contract test (cross-surface parity).
    [Fact]
    public void DetailMetaGroupsMatchTheSharedGroupsAndLabels()
    {
        // Arrange
        var expected = ParseDetailMetaGroups(ReadSharedUiModel());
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
        var view = BoardViewBuilder.Build(snapshot, BoardSortModel.Default(), null, detail, null);

        // Assert
        var rendered = Assert.IsType<BoardTaskDetailView>(view.Detail);
        var actual = rendered.MetaGroups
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
        var block = Regex.Match(
            source,
            @"const SORT_COLUMN_TITLES[^=]*=\s*\{(?<body>.*?)\r?\n\}",
            RegexOptions.Singleline);
        Assert.True(block.Success, "SORT_COLUMN_TITLES was not found in the shared UI model.");
        return Regex.Matches(
                block.Groups["body"].Value,
                @"^\s*(?<column>\w+):\s*""(?<title>[^""]+)""",
                RegexOptions.Multiline)
            .ToDictionary(
                match => match.Groups["column"].Value,
                match => match.Groups["title"].Value,
                StringComparer.Ordinal);
    }

    private static (string On, string Off) ParseSortLinkLabels(string source)
    {
        var block = Regex.Match(
            source,
            @"export function sortLinkLabel\(sync: boolean\): string \{(?<body>.*?)\r?\n\}",
            RegexOptions.Singleline);
        Assert.True(block.Success, "sortLinkLabel was not found in the shared UI model.");
        var values = Regex.Match(
            block.Groups["body"].Value,
            @"return sync \? ""(?<on>[^""]+)"" : ""(?<off>[^""]+)""");
        Assert.True(values.Success, "sortLinkLabel return values were not found.");
        return (values.Groups["on"].Value, values.Groups["off"].Value);
    }

    private static (string Asc, string Desc) ParseDirectionHints(string source)
    {
        var block = Regex.Match(
            source,
            @"export function directionHint\(direction: SortDirection\): string \{(?<body>.*?)\r?\n\}",
            RegexOptions.Singleline);
        Assert.True(block.Success, "directionHint was not found in the shared UI model.");
        var values = Regex.Match(
            block.Groups["body"].Value,
            @"return direction === ""asc"" \? ""(?<asc>[^""]+)"" : ""(?<desc>[^""]+)""");
        Assert.True(values.Success, "directionHint return values were not found.");
        return (values.Groups["asc"].Value, values.Groups["desc"].Value);
    }

    private static (string Key, string Title, string Labels)[] ParseDetailMetaGroups(string source)
    {
        var block = Regex.Match(
            source,
            @"export function detailMetaGroups\(.*?\): DetailMetaGroup\[\] \{(?<body>.*?)\r?\n\}",
            RegexOptions.Singleline);
        Assert.True(block.Success, "detailMetaGroups was not found in the shared UI model.");
        var groups = Regex.Matches(
            block.Groups["body"].Value,
            @"id:\s*""(?<id>\w+)"",\s*title:\s*""(?<title>[^""]+)"",\s*rows:\s*\[(?<rows>.*?)\],\s*\}",
            RegexOptions.Singleline);
        Assert.NotEmpty(groups);
        return groups.Select(group => (
                Key: group.Groups["id"].Value,
                Title: group.Groups["title"].Value,
                Labels: string.Join(",", Regex.Matches(group.Groups["rows"].Value, @"row\(""[^""]+"",\s*""(?<label>[^""]+)""")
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
        var block = Regex.Match(
            source,
            @"export const SORT_CHOICES[^=]*=\s*\[(?<body>.*?)\]",
            RegexOptions.Singleline);
        Assert.True(block.Success, "SORT_CHOICES was not found in the shared UI model.");
        return Regex.Matches(
                block.Groups["body"].Value,
                @"\{\s*id:\s*""(?<id>[^""]+)"",\s*label:\s*""(?<label>[^""]+)"",\s*short:\s*""(?<short>[^""]+)""\s*\}")
            .Select(match => (
                Key: match.Groups["id"].Value,
                Label: match.Groups["label"].Value,
                Short: match.Groups["short"].Value))
            .ToArray();
    }

    private static Dictionary<string, string[]> ParseColumnSortChoices(string source)
    {
        var block = Regex.Match(
            source,
            @"export const COLUMN_SORT_CHOICES[^=]*=\s*\{(?<body>.*?)\r?\n\}",
            RegexOptions.Singleline);
        Assert.True(block.Success, "COLUMN_SORT_CHOICES was not found in the shared UI model.");
        var entries = Regex.Matches(
            block.Groups["body"].Value,
            @"^\s*(?<column>\w+):\s*\[(?<choices>[^\]]*)\]",
            RegexOptions.Multiline);
        return entries.ToDictionary(
            entry => entry.Groups["column"].Value,
            entry => Regex.Matches(entry.Groups["choices"].Value, @"""(?<choice>[^""]+)""")
                .Select(choice => choice.Groups["choice"].Value)
                .ToArray(),
            StringComparer.Ordinal);
    }

    private static HashSet<string> ParseDescendingDefaultDirectionKeys(string source)
    {
        var block = Regex.Match(
            source,
            @"export function defaultDirection\(key: SortKey\): SortDirection \{(?<body>.*?)\r?\n\}",
            RegexOptions.Singleline);
        Assert.True(block.Success, "defaultDirection was not found in the shared UI model.");
        var cases = Regex.Match(
            block.Groups["body"].Value,
            @"(?<cases>(?:\s*case ""[a-z]+"":\s*)+)return ""desc""");
        Assert.True(cases.Success, "descending default directions were not found in defaultDirection.");
        return Regex.Matches(cases.Groups["cases"].Value, @"""(?<key>[a-z]+)""")
            .Select(match => match.Groups["key"].Value)
            .ToHashSet(StringComparer.Ordinal);
    }
}
