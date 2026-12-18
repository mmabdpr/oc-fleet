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
    public void SortSummariesUseSharedLabelsForRenamedKeys()
    {
        // Arrange
        var shared = ParseSortChoices(ReadSharedUiModel())
            .ToDictionary(choice => choice.Key, StringComparer.Ordinal);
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
                key => $"Sort: {shared[key].Label} ↓",
                StringComparer.Ordinal),
            actual);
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
