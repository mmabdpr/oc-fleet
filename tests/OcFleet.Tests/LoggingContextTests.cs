using System.Text.RegularExpressions;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;

namespace OcFleet.Tests;

/// <summary>Collaboration and concurrency tests for the ambient operation context.</summary>
public sealed partial class LoggingContextTests
{
    [Fact]
    public void BeginInstallsTheContextScope()
    {
        // Arrange
        var accessor = new LogContextAccessor();
        OperationContext outer = LoggingFixtures.Context();
        using IDisposable scope = accessor.Begin(outer);

        // Act
        OperationContext? observed = accessor.Current;

        // Assert
        Assert.Same(outer, observed);
    }

    [Fact]
    public void BeginRestoresThePreviousContext()
    {
        // Arrange
        var accessor = new LogContextAccessor();
        OperationContext outer = LoggingFixtures.Context();
        OperationContext inner = LogCorrelation.Child(outer);
        using IDisposable outerScope = accessor.Begin(outer);
        IDisposable innerScope = accessor.Begin(inner);

        // Act
        innerScope.Dispose();

        // Assert
        Assert.Same(outer, accessor.Current);
    }

    [Fact]
    public void BeginRestoresNullAfterTheOutermostScopeDisposes()
    {
        // Arrange
        var accessor = new LogContextAccessor();
        IDisposable scope = accessor.Begin(LoggingFixtures.Context());

        // Act
        scope.Dispose();

        // Assert
        Assert.Null(accessor.Current);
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
        IDisposable scope = accessor.Begin(LoggingFixtures.Context());

        // Act
        Exception exception = Record.Exception(() =>
        {
            scope.Dispose();
            DisposeAgain(scope);
        });

        // Assert
        Assert.Null(exception);
        Assert.Null(accessor.Current);
    }

    [Fact]
    public async Task ContextFlowsAcrossAwaitAndStaysIsolatedPerTask()
    {
        // Arrange
        var accessor = new LogContextAccessor();
        OperationContext first = LoggingFixtures.Context(taskRef: "11111111111111111111111111111111");
        OperationContext second = LoggingFixtures.Context(taskRef: "22222222222222222222222222222222");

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
    public void CorrelationMintsW3CShapedTraceIdentifiers()
    {
        // Act
        var trace = LogCorrelation.NewTraceId();

        // Assert
        Assert.Matches(TraceIdRegex(), trace);
    }

    [Fact]
    public void CorrelationMintsW3CShapedSpanIdentifiers()
    {
        // Act
        var span = LogCorrelation.NewSpanId();

        // Assert
        Assert.Matches(SpanIdRegex(), span);
    }

    [Fact]
    public void ChildSpansInheritCorrelationAndReferences()
    {
        // Arrange
        OperationContext parent = LogCorrelation.NewRoot(
            "0123456789abcdef0123456789abcdef",
            "fedcba9876543210fedcba9876543210",
            "00112233445566778899aabbccddeeff");

        // Act
        OperationContext child = LogCorrelation.Child(parent);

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

    // Test kind: state-based unit test. Valid client tracing identifiers and
    // hashed references flow through the ingress context factory unchanged.
    [Fact]
    public void FromIngressPreservesValidTracingAndReferences()
    {
        // Arrange
        const string correlation = "0123456789abcdef0123456789abcdef";
        const string span = "0123456789abcdef";
        const string parent = "fedcba9876543210";
        const string workspace = "11111111111111111111111111111111";
        const string task = "22222222222222222222222222222222";
        const string session = "33333333333333333333333333333333";

        // Act
        OperationContext context = LogCorrelation.FromIngress(
            correlation,
            span,
            parent,
            workspace,
            task,
            session);

        // Assert
        Assert.Equal(correlation, context.CorrelationId);
        Assert.Equal(span, context.SpanId);
        Assert.Equal(parent, context.ParentSpanId);
        Assert.Equal(workspace, context.WorkspaceRef);
        Assert.Equal(task, context.TaskRef);
        Assert.Equal(session, context.SessionRef);
    }

    // Test kind: state-based unit test. A valid correlation and span without a
    // parent span are accepted and references stay optional.
    [Fact]
    public void FromIngressAllowsMissingParentSpanAndNullReferences()
    {
        // Arrange
        const string correlation = "0123456789abcdef0123456789abcdef";
        const string span = "0123456789abcdef";

        // Act
        OperationContext context = LogCorrelation.FromIngress(correlation, span);

        // Assert
        Assert.Equal(correlation, context.CorrelationId);
        Assert.Equal(span, context.SpanId);
        Assert.Null(context.ParentSpanId);
        Assert.Null(context.WorkspaceRef);
        Assert.Null(context.TaskRef);
        Assert.Null(context.SessionRef);
    }

    // Test kind: state-based unit test. Absent client correlation or span
    // values start a fresh root while preserving hashed references.
    [Theory]
    [InlineData(null, "0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef", null)]
    [InlineData(null, null)]
    public void FromIngressStartsAFreshRootWhenTracingIsAbsent(
        string? correlation,
        string? span)
    {
        // Arrange
        const string workspace = "11111111111111111111111111111111";
        const string task = "22222222222222222222222222222222";
        const string session = "33333333333333333333333333333333";

        // Act
        OperationContext context = LogCorrelation.FromIngress(
            correlation,
            span,
            workspaceRef: workspace,
            taskRef: task,
            sessionRef: session);

        // Assert
        Assert.Matches(TraceIdRegex(), context.CorrelationId);
        Assert.Matches(SpanIdRegex(), context.SpanId);
        Assert.NotEqual(correlation, context.CorrelationId);
        Assert.NotEqual(span, context.SpanId);
        Assert.Null(context.ParentSpanId);
        Assert.Equal(workspace, context.WorkspaceRef);
        Assert.Equal(task, context.TaskRef);
        Assert.Equal(session, context.SessionRef);
    }

    // Test kind: state-based unit test. Malformed client tracing values start
    // a fresh root while preserving hashed references.
    [Theory]
    [InlineData("not-hex", "0123456789abcdef", null)]
    [InlineData("00000000000000000000000000000000", "0123456789abcdef", null)]
    [InlineData("0123456789abcdef0123456789abcdef", "", null)]
    [InlineData("0123456789abcdef0123456789abcdef", "not-hex", null)]
    [InlineData("0123456789abcdef0123456789abcdef", "0000000000000000", null)]
    [InlineData("0123456789abcdef0123456789abcdef", "0123456789abcdef", "")]
    [InlineData("0123456789abcdef0123456789abcdef", "0123456789abcdef", "not-hex")]
    [InlineData("0123456789abcdef0123456789abcdef", "0123456789abcdef", "0000000000000000")]
    public void FromIngressStartsAFreshRootWhenTracingIsInvalid(
        string? correlation,
        string? span,
        string? parent)
    {
        // Arrange
        const string workspace = "11111111111111111111111111111111";
        const string task = "22222222222222222222222222222222";
        const string session = "33333333333333333333333333333333";

        // Act
        OperationContext context = LogCorrelation.FromIngress(
            correlation,
            span,
            parent,
            workspace,
            task,
            session);

        // Assert
        Assert.Matches(TraceIdRegex(), context.CorrelationId);
        Assert.Matches(SpanIdRegex(), context.SpanId);
        Assert.NotEqual(correlation, context.CorrelationId);
        Assert.NotEqual(span, context.SpanId);
        Assert.Null(context.ParentSpanId);
        Assert.Equal(workspace, context.WorkspaceRef);
        Assert.Equal(task, context.TaskRef);
        Assert.Equal(session, context.SessionRef);
    }

    // Test kind: state-based unit test. Invalid references are never accepted
    // through the fresh-root recovery path.
    [Fact]
    public void FromIngressRejectsInvalidReferences()
    {
        // Arrange
        const string correlation = "0123456789abcdef0123456789abcdef";
        const string span = "0123456789abcdef";

        // Act
        ArgumentException exception = Assert.Throws<ArgumentException>(
            () => LogCorrelation.FromIngress(
                correlation,
                span,
                workspaceRef: "short"));

        // Assert
        Assert.Equal("workspaceRef", exception.ParamName);
    }

    private static async Task<string?> ObserveAsync(LogContextAccessor accessor, OperationContext context)
    {
        using IDisposable scope = accessor.Begin(context);
        await Task.Delay(10);
        return accessor.Current?.TaskRef;
    }

    private static void DisposeAgain(IDisposable disposable) => disposable.Dispose();

    [GeneratedRegex(@"\A[0-9a-f]{32}\z")]
    private static partial Regex TraceIdRegex();

    [GeneratedRegex(@"\A[0-9a-f]{16}\z")]
    private static partial Regex SpanIdRegex();
}
