using System.Text.RegularExpressions;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;

namespace OcFleet.Tests;

/// <summary>Collaboration and concurrency tests for the ambient operation context.</summary>
public sealed class LoggingContextTests
{
    [Fact]
    public void BeginInstallsAndRestoresContextScopes()
    {
        // Arrange
        var accessor = new LogContextAccessor();
        var outer = LoggingFixtures.Context();
        var inner = LogCorrelation.Child(outer);
        var observed = new List<OperationContext?>();

        // Act
        using (accessor.Begin(outer))
        {
            observed.Add(accessor.Current);
            using (accessor.Begin(inner))
            {
                observed.Add(accessor.Current);
            }

            observed.Add(accessor.Current);
        }

        observed.Add(accessor.Current);

        // Assert
        Assert.Equal([outer, inner, outer, null], observed);
    }

    [Fact]
    public void BeginRejectsNullContext()
    {
        // Arrange
        var accessor = new LogContextAccessor();

        // Act / Assert
        Assert.Throws<ArgumentNullException>(() => accessor.Begin(null!));
    }

    [Fact]
    public void ScopeDisposeIsIdempotent()
    {
        // Arrange
        var accessor = new LogContextAccessor();
        var scope = accessor.Begin(LoggingFixtures.Context());

        // Act
        scope.Dispose();
        scope.Dispose();

        // Assert
        Assert.Null(accessor.Current);
    }

    [Fact]
    public async Task ContextFlowsAcrossAwaitAndStaysIsolatedPerTask()
    {
        // Arrange
        var accessor = new LogContextAccessor();
        var first = LoggingFixtures.Context(taskRef: "11111111111111111111111111111111");
        var second = LoggingFixtures.Context(taskRef: "22222222222222222222222222222222");

        // Act
        var observed = await Task.WhenAll(
            ObserveAsync(accessor, first),
            ObserveAsync(accessor, second));

        // Assert
        Assert.Equal(first.TaskRef, observed[0]);
        Assert.Equal(second.TaskRef, observed[1]);
        Assert.Null(accessor.Current);
    }

    [Fact]
    public void CorrelationMintsW3CShapedIdentifiers()
    {
        // Act
        var trace = LogCorrelation.NewTraceId();
        var span = LogCorrelation.NewSpanId();

        // Assert
        Assert.Matches(new Regex(@"\A[0-9a-f]{32}\z"), trace);
        Assert.Matches(new Regex(@"\A[0-9a-f]{16}\z"), span);
    }

    [Fact]
    public void ChildSpansInheritCorrelationAndReferences()
    {
        // Arrange
        var parent = LogCorrelation.NewRoot(
            "0123456789abcdef0123456789abcdef",
            "fedcba9876543210fedcba9876543210",
            "00112233445566778899aabbccddeeff");

        // Act
        var child = LogCorrelation.Child(parent);

        // Assert
        Assert.Equal(parent.CorrelationId, child.CorrelationId);
        Assert.NotEqual(parent.SpanId, child.SpanId);
        Assert.Equal(parent.SpanId, child.ParentSpanId);
        Assert.Equal(parent.WorkspaceRef, child.WorkspaceRef);
        Assert.Equal(parent.TaskRef, child.TaskRef);
        Assert.Equal(parent.SessionRef, child.SessionRef);
    }

    [Fact]
    public void CorrelationRejectsNullParent()
    {
        // Act / Assert
        Assert.Throws<ArgumentNullException>(() => LogCorrelation.Child(null!));
    }

    private static async Task<string?> ObserveAsync(LogContextAccessor accessor, OperationContext context)
    {
        using var scope = accessor.Begin(context);
        await Task.Delay(10);
        return accessor.Current?.TaskRef;
    }
}
