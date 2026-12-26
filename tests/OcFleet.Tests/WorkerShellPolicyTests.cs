using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>State-based unit tests for the pure worker shell permission evaluator.</summary>
public sealed class WorkerShellPolicyTests
{
    private static ShellRule Rule(string resource, string effect) => new(resource, effect);

    [Fact]
    public void EvaluateGlobalAskThenWorkerAllowAllowsEveryProbe()
    {
        // Arrange
        ShellRule[] global = new[] { Rule("*", "ask") };
        ShellRule[] worker = new[] { Rule("*", "allow") };

        // Act
        IReadOnlyList<ShellProbeResult> results = WorkerShellPolicy.Evaluate(global, worker);

        // Assert
        Assert.All(results, result => Assert.Equal("allow", result.Effect));
    }

    [Fact]
    public void EvaluateGlobalAskWithoutWorkerRulesAsksEveryProbe()
    {
        // Arrange
        ShellRule[] global = new[] { Rule("*", "ask") };

        // Act
        IReadOnlyList<ShellProbeResult> results = WorkerShellPolicy.Evaluate(global, []);

        // Assert
        Assert.All(results, result =>
        {
            Assert.Equal("ask", result.Effect);
            Assert.Equal("*", result.BlockingRule);
        });
    }

    [Fact]
    public void EvaluateNoRulesAtAllAsksBecauseNothingMatches()
    {
        // Arrange / Act
        IReadOnlyList<ShellProbeResult> results = WorkerShellPolicy.Evaluate([], []);

        // Assert
        Assert.All(results, result =>
        {
            Assert.Equal("ask", result.Effect);
            Assert.Null(result.BlockingRule);
        });
    }

    [Fact]
    public void EvaluateWorkerDenyLastDeniesCommit()
    {
        // Arrange
        ShellRule[] worker = new[] { Rule("*", "allow"), Rule("git commit*", "deny") };

        // Act
        IReadOnlyList<ShellProbeResult> results = WorkerShellPolicy.Evaluate([], worker);

        // Assert
        Assert.Equal("allow", results[0].Effect);
        Assert.Equal("deny", results[1].Effect);
        Assert.Equal("git commit*", results[1].BlockingRule);
    }

    [Fact]
    public void EvaluateCommandCompoundWithDeniedPartDenies()
    {
        // Arrange
        ShellRule[] rules = new[] { Rule("*", "allow"), Rule("git push*", "deny") };

        // Act
        ShellProbeResult result = WorkerShellPolicy.EvaluateCommand(rules, "git add -A && git push origin x");

        // Assert
        Assert.Equal("deny", result.Effect);
        Assert.Equal("git push*", result.BlockingRule);
    }

    [Fact]
    public void EvaluateCommandCompoundWithAskedPartAsksUnlessDenied()
    {
        // Arrange
        ShellRule[] rules = new[] { Rule("git add *", "allow") };

        // Act
        ShellProbeResult result = WorkerShellPolicy.EvaluateCommand(rules, "git add -A; git commit -m x");

        // Assert
        Assert.Equal("ask", result.Effect);
    }

    [Fact]
    public void EvaluateCommandPipeAndQuotedSeparatorsSplitOnlyOutsideQuotes()
    {
        // Arrange
        ShellRule[] rules = new[] { Rule("*", "allow"), Rule("git push*", "deny") };

        // Act
        ShellProbeResult quoted = WorkerShellPolicy.EvaluateCommand(rules, "git commit -m 'a && git push' | cat");

        // Assert
        Assert.Equal("allow", quoted.Effect);
    }

    [Fact]
    public void EvaluateCommandCommitTextContainingPushMatchesLegacyBroadDenyOnly()
    {
        // Arrange
        ShellRule[] legacy = new[] { Rule("*", "allow"), Rule("git * push *", "deny") };
        ShellRule[] narrowed = new[] { Rule("*", "allow"), Rule("git -C * push *", "deny") };
        const string command = "git commit -m \"fix: push the retry\"";

        // Act
        ShellProbeResult before = WorkerShellPolicy.EvaluateCommand(legacy, command);
        ShellProbeResult after = WorkerShellPolicy.EvaluateCommand(narrowed, command);

        // Assert
        Assert.Equal("deny", before.Effect);
        Assert.Equal("allow", after.Effect);
    }

    [Theory]
    [InlineData("git status *", "git status", true)]
    [InlineData("git status *", "git status -s", true)]
    [InlineData("git status *", "git statusx", false)]
    [InlineData("git ?", "git git", false)]
    [InlineData("g?t add", "git add", true)]
    [InlineData("a*b*c", "aXXbYYc", true)]
    [InlineData("a*b", "aXXbY", false)]
    [InlineData("*", "", true)]
    [InlineData("**", "anything", true)]
    public void MatchesAppliesWholeValueWildcards(string pattern, string command, bool expected)
    {
        // Arrange / Act
        var matched = WorkerShellPolicy.Matches(pattern, command);

        // Assert
        Assert.Equal(expected, matched);
    }

    [Fact]
    public void SplitIgnoresEmptyParts()
    {
        // Arrange / Act
        IReadOnlyList<string> parts = WorkerShellPolicy.Split(" ; a && ; b ");

        // Assert
        Assert.Equal(["a", "b"], parts);
    }
}
