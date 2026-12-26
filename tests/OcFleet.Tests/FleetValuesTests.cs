using System.Globalization;
using System.Text.Json;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

public sealed class FleetValuesTests
{
    [Fact]
    public void TaskStatusMapsBothDirections()
    {
        Assert.Equal("backlog", TaskStatus.Backlog.ToDb());
        Assert.Equal("ready", TaskStatus.Ready.ToDb());
        Assert.Equal("doing", TaskStatus.Doing.ToDb());
        Assert.Equal("review", TaskStatus.Review.ToDb());
        Assert.Equal("done", TaskStatus.Done.ToDb());
        Assert.Equal("blocked", TaskStatus.Blocked.ToDb());
        Assert.Equal("cancelled", TaskStatus.Cancelled.ToDb());

        foreach (TaskStatus status in Enum.GetValues<TaskStatus>())
        {
            Assert.Equal(status, FleetValues.ParseStatus(status.ToDb()));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => ((TaskStatus)99).ToDb());
        FleetException error = Assert.Throws<FleetException>(() => FleetValues.ParseStatus("unknown"));
        Assert.Equal("invalid_task", error.Code);
    }

    [Fact]
    public void TaskSizeMapsBothDirections()
    {
        Assert.Equal("XS", TaskSize.Xs.ToDb());
        Assert.Equal("S", TaskSize.S.ToDb());
        Assert.Equal("M", TaskSize.M.ToDb());
        Assert.Equal("L", TaskSize.L.ToDb());

        Assert.Equal(TaskSize.Xs, FleetValues.ParseSize("xs"));
        Assert.Equal(TaskSize.S, FleetValues.ParseSize("S"));
        Assert.Equal(TaskSize.M, FleetValues.ParseSize("m"));
        Assert.Equal(TaskSize.L, FleetValues.ParseSize("L"));

        Assert.Throws<ArgumentOutOfRangeException>(() => ((TaskSize)99).ToDb());
        FleetException error = Assert.Throws<FleetException>(() => FleetValues.ParseSize("XL"));
        Assert.Equal("invalid_task", error.Code);
    }

    [Fact]
    public void TaskRiskMapsBothDirections()
    {
        Assert.Equal("trivial", TaskRisk.Trivial.ToDb());
        Assert.Equal("standard", TaskRisk.Standard.ToDb());
        Assert.Equal("risky", TaskRisk.Risky.ToDb());

        Assert.Equal(TaskRisk.Trivial, FleetValues.ParseRisk("Trivial"));
        Assert.Equal(TaskRisk.Standard, FleetValues.ParseRisk("STANDARD"));
        Assert.Equal(TaskRisk.Risky, FleetValues.ParseRisk("risky"));

        Assert.Throws<ArgumentOutOfRangeException>(() => ((TaskRisk)99).ToDb());
        FleetException error = Assert.Throws<FleetException>(() => FleetValues.ParseRisk("extreme"));
        Assert.Equal("invalid_task", error.Code);
    }

    [Fact]
    public void VerdictMapsBothDirections()
    {
        Assert.Equal("APPROVE", ReviewVerdict.Approve.ToDb());
        Assert.Equal("APPROVE_WITH_NOTES", ReviewVerdict.ApproveWithNotes.ToDb());
        Assert.Equal("BLOCK", ReviewVerdict.Block.ToDb());
        Assert.Equal("INSUFFICIENT", ReviewVerdict.Insufficient.ToDb());

        Assert.Equal(ReviewVerdict.Approve, FleetValues.ParseVerdict("approve"));
        Assert.Equal(ReviewVerdict.ApproveWithNotes, FleetValues.ParseVerdict(" approve with notes "));
        Assert.Equal(ReviewVerdict.Block, FleetValues.ParseVerdict("BLOCK"));
        Assert.Equal(ReviewVerdict.Insufficient, FleetValues.ParseVerdict("insufficient"));

        Assert.Throws<ArgumentOutOfRangeException>(() => ((ReviewVerdict)99).ToDb());
        FleetException error = Assert.Throws<FleetException>(() => FleetValues.ParseVerdict("maybe"));
        Assert.Equal("invalid_verdict", error.Code);
    }

    [Fact]
    public void VerificationMapsBothDirections()
    {
        Assert.Equal("PASS", VerificationStatus.Pass.ToDb());
        Assert.Equal("FAIL", VerificationStatus.Fail.ToDb());

        Assert.Equal(VerificationStatus.Pass, FleetValues.ParseVerification("pass"));
        Assert.Equal(VerificationStatus.Fail, FleetValues.ParseVerification(" FAIL "));

        Assert.Throws<ArgumentOutOfRangeException>(() => ((VerificationStatus)99).ToDb());
        FleetException error = Assert.Throws<FleetException>(() => FleetValues.ParseVerification("unknown"));
        Assert.Equal("invalid_verdict", error.Code);
    }

    [Fact]
    public void OnlyApproveVerdictsAreApproving()
    {
        Assert.True(ReviewVerdict.Approve.IsApproving());
        Assert.True(ReviewVerdict.ApproveWithNotes.IsApproving());
        Assert.False(ReviewVerdict.Block.IsApproving());
        Assert.False(ReviewVerdict.Insufficient.IsApproving());
    }

    [Theory]
    [InlineData(null, new string[0])]
    [InlineData("   ", new string[0])]
    [InlineData(".src/", new[] { ".src/" })]
    [InlineData("./A.cs,\t.//docs//; src/", new[] { "A.cs", "docs//;", "src/" })]
    [InlineData(".github/workflows/ci.yml,./.fleet/config.json,/.fleet/x", new[] { ".fleet/config.json", ".fleet/x", ".github/workflows/ci.yml" })]
    public void NormalizeTouchesTextKeepsLeadingDotsOfNames(string? text, string[] expected)
    {
        IReadOnlyList<string> result = FleetValues.NormalizeTouches(text);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(new string[0], new string[0])]
    [InlineData(new[] { "", ".", "/" }, new string[0])]
    [InlineData(new[] { "aaaa", " aaaa , bbbb ", "cccc/dddd", "", "  " }, new[] { "aaaa", "bbbb", "cccc/dddd" })]
    [InlineData(new[] { ".github/workflows/ci.yml", ".fleet/config.json", "./.fleet/config.json", "/.fleet/x" }, new[] { ".fleet/config.json", ".fleet/x", ".github/workflows/ci.yml" })]
    public void NormalizeTouchesSequenceKeepsLeadingDotsOfNames(string[] values, string[] expected)
    {
        IReadOnlyList<string> result = FleetValues.NormalizeTouches((IEnumerable<string>)values);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void NormalizeTouchesNullSequenceIsEmpty()
    {
        IReadOnlyList<string> result = FleetValues.NormalizeTouches((IEnumerable<string>?)null);

        Assert.Empty(result);
    }

    [Theory]
    [InlineData(".fleet/config.json", "./.fleet/config.json", true)]
    [InlineData(".github/**", ".github/workflows/ci.yml", true)]
    [InlineData(".fleet/config.json", "fleet/config.json", false)]
    [InlineData("github/workflows/ci.yml", ".github/workflows/ci.yml", false)]
    public void TouchesOverlapDistinguishesDottedPathsFromLookalikes(string left, string right, bool expected)
    {
        var result = FleetValues.TouchesOverlap([left], [right]);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void TouchesOverlapMatchesEqualParentsAndGlobs()
    {
        Assert.True(FleetValues.TouchesOverlap(["src/core/file.cs"], ["src/core/file.cs"]));
        Assert.True(FleetValues.TouchesOverlap(["src/core/file.cs"], ["src"]));
        Assert.True(FleetValues.TouchesOverlap(["src"], ["src/core/file.cs"]));
        Assert.True(FleetValues.TouchesOverlap(["src/"], ["src/core/file.cs"]));
        Assert.True(FleetValues.TouchesOverlap(["src//"], ["src/core/file.cs"]));
        Assert.True(FleetValues.TouchesOverlap(["src/*.cs"], ["src/core/file.cs"]));
        Assert.True(FleetValues.TouchesOverlap(["src/?.cs"], ["src/a.cs"]));
        Assert.True(FleetValues.TouchesOverlap(["src/core/file.cs"], ["src/*.cs"]));
        Assert.True(FleetValues.TouchesOverlap(["src/a*b*"], ["src/ab"]));
        Assert.True(FleetValues.TouchesOverlap(["a*c"], ["abc"]));
        Assert.True(FleetValues.TouchesOverlap(["a*c"], ["ac"]));
        Assert.True(FleetValues.TouchesOverlap(["a*b*c"], ["axbyc"]));
        Assert.True(FleetValues.TouchesOverlap(["a**"], ["abc"]));
        Assert.True(FleetValues.TouchesOverlap(["a?"], ["ab"]));

        Assert.False(FleetValues.TouchesOverlap(["src/a.cs"], ["docs/b.cs"]));
        Assert.False(FleetValues.TouchesOverlap(["a?.cs"], ["b.cs"]));
        Assert.False(FleetValues.TouchesOverlap(["a*c"], ["ab"]));
        Assert.False(FleetValues.TouchesOverlap(["abc"], ["ab"]));
        Assert.False(FleetValues.TouchesOverlap(["", "."], ["src"]));
        Assert.False(FleetValues.TouchesOverlap(["*"], ["src"]));
        Assert.False(FleetValues.TouchesOverlap(["src"], ["*"]));
        Assert.False(FleetValues.TouchesOverlap(["src"], ["", "/"]));
        Assert.False(FleetValues.TouchesOverlap(["a*b*c"], ["axby"]));
        Assert.False(FleetValues.TouchesOverlap(["src/*/x"], ["src/deep/y"]));
        Assert.False(FleetValues.TouchesOverlap(["a*x"], ["a"]));
    }

    [Fact]
    public void TouchesOverlapTreatsTrailingWildcardsThroughTrimmedBases()
    {
        Assert.True(FleetValues.TouchesOverlap(["src/**"], ["src"]));
        Assert.True(FleetValues.TouchesOverlap(["src/core/**"], ["src"]));
        Assert.True(FleetValues.TouchesOverlap(["src/core/*"], ["src/core/file.cs"]));
        Assert.True(FleetValues.TouchesOverlap(["src/core/file.cs"], ["src/core/*"]));
        Assert.False(FleetValues.TouchesOverlap(["src/**"], ["src2"]));
        Assert.False(FleetValues.TouchesOverlap(["src/core/**"], ["src/core2"]));
        Assert.False(FleetValues.TouchesOverlap(["src/core/*"], ["src/core2/file.cs"]));
    }

    [Fact]
    public void TouchesOverlapHandlesWildcardsAndLazyEnumerables()
    {
        Assert.True(FleetValues.TouchesOverlap(["src/*/x"], ["src/deep/x/y"]));
        Assert.True(FleetValues.TouchesOverlap(["src/deep/x/y"], ["src/*/x"]));
        Assert.True(FleetValues.TouchesOverlap(["s*/x"], ["src/x/y"]));

        IEnumerable<string> right = LazyRight();
        Assert.True(FleetValues.TouchesOverlap(["src"], right));

        IEnumerable<string> emptyLeft = Array.Empty<string>();
        Assert.False(FleetValues.TouchesOverlap(emptyLeft, ["src"]));
    }

    [Theory]
    [InlineData("T-0012: feat(core): add thing", "feat(core): add thing")]
    [InlineData("T-0012: fleet board sync", "chore: fleet board sync")]
    [InlineData("fleet task T-12 board worktree kanban sync", "chore: fleet task board worktree kanban sync")]
    [InlineData("T-0012: fix: handle UTF-8 and SHA-256 output", "fix: handle UTF-8 and SHA-256 output")]
    [InlineData("Add support for", "chore: Add support")]
    [InlineData("---::: ", "chore: update repository")]
    [InlineData(null, "chore: update repository")]
    [InlineData("fix: keep this", "fix: keep this")]
    [InlineData("Fix: uppercase", "Fix: uppercase")]
    [InlineData("random words", "chore: random words")]
    public void CommitSubjectStripsTaskIdentifiersAndKeepsDescriptiveWords(string? title, string expected)
    {
        // Arrange
        var input = title!;

        // Act
        var subject = FleetValues.CommitSubject(input);

        // Assert
        Assert.Equal(expected, subject);
        Assert.DoesNotContain("[redacted]", subject, StringComparison.Ordinal);
    }

    [Fact]
    public void CommitSubjectShortensLongTitles()
    {
        var subject = FleetValues.CommitSubject("Add " + new string('x', 240));

        Assert.Equal(FleetValues.CommitSubjectWidth, subject.Length);
        Assert.EndsWith("…", subject, StringComparison.Ordinal);
        Assert.StartsWith("chore: Add ", subject, StringComparison.Ordinal);
    }

    [Fact]
    public void CommitMessageAppendsRemoteReferences()
    {
        Assert.Equal("chore: fix (#24)", FleetValues.CommitMessage("fix", " 24 "));
        Assert.Equal("chore: fix (#25)", FleetValues.CommitMessage("fix", "#25"));
        Assert.Equal("chore: fix (!26)", FleetValues.CommitMessage("fix", "!26"));
        Assert.Equal("chore: fix (gh-27)", FleetValues.CommitMessage("fix", "gh-27"));
        Assert.Equal("chore: fix (gl-28)", FleetValues.CommitMessage("fix", "gl-28"));
        Assert.Equal("chore: fix (GITHUB-29)", FleetValues.CommitMessage("fix", "GITHUB-29"));
        Assert.Equal("chore: fix (gitlab-30)", FleetValues.CommitMessage("fix", "gitlab-30"));
        Assert.Equal("chore: fix", FleetValues.CommitMessage("fix", null));
        Assert.Equal("chore: fix", FleetValues.CommitMessage("fix", "   "));
        Assert.Equal("chore: fix", FleetValues.CommitMessage("fix", "not-a-reference"));
        Assert.Equal("chore: fix", FleetValues.CommitMessage("fix", "#"));
        Assert.Equal("chore: fix", FleetValues.CommitMessage("fix", "!x"));
        Assert.Equal("chore: fix", FleetValues.CommitMessage("fix", "gh-"));
        Assert.Equal("chore: fix", FleetValues.CommitMessage("fix", "gh-x"));
        Assert.Equal("chore: fix", FleetValues.CommitMessage("fix", new string('1', 33)));
        Assert.Equal("chore: fix", FleetValues.CommitMessage("fix", "1 2"));
    }

    [Fact]
    public void CommitMessageDoesNotDoubleReferences()
    {
        Assert.Equal("chore: fix #24", FleetValues.CommitMessage("chore: fix #24", "#24"));
        Assert.Equal("chore: fix (#24)", FleetValues.CommitMessage("chore: fix (#24)", "24"));
        Assert.Equal("chore: fix Refs #24", FleetValues.CommitMessage("chore: fix Refs #24", "#24"));
    }

    [Fact]
    public void CommitMessageShortensToLeaveRoomForReference()
    {
        var subject = FleetValues.CommitMessage("chore: " + new string('y', 200), "github-123456");

        Assert.EndsWith(" (github-123456)", subject, StringComparison.Ordinal);
        Assert.True(subject.Length <= FleetValues.CommitSubjectWidth);
    }

    [Fact]
    public void ShortenCollapsesWhitespaceAndTruncates()
    {
        Assert.Equal("alpha beta", FleetValues.Shorten("  alpha beta  ", 20));
        Assert.Equal("alpha beta", FleetValues.Shorten("alpha   beta", 20));
        Assert.Equal("a b", FleetValues.Shorten("a\tb", 10));
        Assert.Equal("a b", FleetValues.Shorten("a\nb", 10));
        Assert.Equal("abc…", FleetValues.Shorten("abcdef", 4));
        Assert.Equal("…", FleetValues.Shorten("a", 0));
        Assert.Equal(string.Empty, FleetValues.Shorten(string.Empty, 5));
        Assert.Equal("abc", FleetValues.Shorten("abc", 3));
    }

    [Fact]
    public void FleetTimeFormatsAndParsesUtc()
    {
        var local = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2));
        Assert.Equal("2026-01-02T01:04:05Z", FleetTime.Format(local));

        DateTimeOffset? now = FleetTime.Parse(FleetTime.Format(DateTimeOffset.UtcNow));
        Assert.NotNull(now);
        Assert.Equal(TimeSpan.Zero, now.Value.Offset);

        DateTimeOffset? offset = FleetTime.Parse("2026-01-02T03:04:05+02:00");
        Assert.NotNull(offset);
        Assert.Equal(TimeSpan.Zero, offset.Value.Offset);
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 1, 4, 5, TimeSpan.Zero), offset.Value);

        Assert.Null(FleetTime.Parse(null));
        Assert.Null(FleetTime.Parse("  "));
        Assert.Null(FleetTime.Parse("not a date"));
        Assert.Equal(
            new DateTimeOffset(2026, 12, 10, 19, 0, 0, TimeSpan.Zero),
            FleetTime.Parse("2026-12-10T19:00:00Z"));
    }

    [Fact]
    public void FleetJsonRoundTripsEnumsWithConverters()
    {
        JsonSerializerOptions options = FleetJson.Options;
        Assert.True(options.WriteIndented);
        Assert.Equal(JsonNamingPolicy.SnakeCaseLower, options.PropertyNamingPolicy);
        Assert.True(FleetJson.ConfigOptions.PropertyNameCaseInsensitive);
        Assert.Equal(JsonCommentHandling.Skip, FleetJson.ConfigOptions.ReadCommentHandling);
        Assert.True(FleetJson.ConfigOptions.AllowTrailingCommas);

        var carrier = new JsonCarrier
        {
            TaskStatus = TaskStatus.Review,
            TaskSize = TaskSize.M,
            TaskRisk = TaskRisk.Risky,
            Verdict = ReviewVerdict.ApproveWithNotes,
            Verification = VerificationStatus.Pass,
        };
        var json = JsonSerializer.Serialize(carrier, options);
        Assert.Contains("\"task_status\": \"review\"", json, StringComparison.Ordinal);
        Assert.Contains("\"task_size\": \"M\"", json, StringComparison.Ordinal);
        Assert.Contains("\"task_risk\": \"risky\"", json, StringComparison.Ordinal);
        Assert.Contains("\"verdict\": \"APPROVE_WITH_NOTES\"", json, StringComparison.Ordinal);
        Assert.Contains("\"verification\": \"PASS\"", json, StringComparison.Ordinal);

        JsonCarrier? restored = JsonSerializer.Deserialize<JsonCarrier>(json, options);
        Assert.NotNull(restored);
        Assert.Equal(TaskStatus.Review, restored.TaskStatus);
        Assert.Equal(TaskSize.M, restored.TaskSize);
        Assert.Equal(TaskRisk.Risky, restored.TaskRisk);
        Assert.Equal(ReviewVerdict.ApproveWithNotes, restored.Verdict);
        Assert.Equal(VerificationStatus.Pass, restored.Verification);

        JsonCarrier? lenient = JsonSerializer.Deserialize<JsonCarrier>(
            """
            {
              // comments and trailing commas are accepted
              "task_status": "doing",
              "task_size": "XS",
              "task_risk": "trivial",
              "verdict": "block",
              "verification": "fail",
            }
            """,
            FleetJson.ConfigOptions);
        Assert.NotNull(lenient);
        Assert.Equal(TaskStatus.Doing, lenient.TaskStatus);
        Assert.Equal(TaskSize.Xs, lenient.TaskSize);
        Assert.Equal(ReviewVerdict.Block, lenient.Verdict);
    }

    [Fact]
    public void JsonConvertersRejectNullAndUnknownValues()
    {
        AssertConverterError<TaskStatus>("null", "invalid_task");
        AssertConverterError<TaskStatus>("\"nope\"", "invalid_task");
        AssertConverterError<TaskSize>("null", "invalid_task");
        AssertConverterError<TaskSize>("\"nope\"", "invalid_task");
        AssertConverterError<TaskRisk>("null", "invalid_task");
        AssertConverterError<TaskRisk>("\"nope\"", "invalid_task");
        AssertConverterError<ReviewVerdict>("null", "invalid_verdict");
        AssertConverterError<ReviewVerdict>("\"nope\"", "invalid_verdict");
        AssertConverterError<VerificationStatus>("null", "invalid_verdict");
        AssertConverterError<VerificationStatus>("\"nope\"", "invalid_verdict");
    }

    private static void AssertConverterError<T>(string json, string code)
    {
        FleetException error = Assert.Throws<FleetException>(() => JsonSerializer.Deserialize<T>(json, FleetJson.Options));
        Assert.Equal(code, error.Code);
    }

    private static IEnumerable<string> LazyRight()
    {
        yield return "src/core/file.cs";
    }

    private sealed record JsonCarrier
    {
        public TaskStatus TaskStatus { get; init; }
        public TaskSize TaskSize { get; init; }
        public TaskRisk TaskRisk { get; init; }
        public ReviewVerdict Verdict { get; init; }
        public VerificationStatus Verification { get; init; }
    }
}
