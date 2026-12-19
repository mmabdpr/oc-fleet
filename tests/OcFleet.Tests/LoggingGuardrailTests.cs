using System.Reflection;
using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;

namespace OcFleet.Tests;

/// <summary>
/// Architecture guardrail: logging is a write-only command path through the
/// owned producer and sink ports. Query models and query readers may contain
/// no write port, board store, EF context, or mutable pipeline dependency, and
/// the producer pipeline may not depend on the query side.
/// </summary>
public sealed class LoggingGuardrailTests
{
    // Test kind: architecture guardrail.
    [Fact]
    public void QueryPortExposesOnlyReadPage()
    {
        // Arrange
        var methods = typeof(ILogQuery).GetMethods();

        // Act
        var method = methods.Single();

        // Assert
        Assert.Single(methods);
        Assert.Equal("ReadPage", method.Name);
        Assert.Equal(typeof(LogPage), method.ReturnType);
        Assert.All(
            method.GetParameters().Select(parameter => parameter.ParameterType),
            type => Assert.DoesNotContain(
                type,
                new[] { typeof(ILogWrite), typeof(ILogSink), typeof(ILogQueue), typeof(FleetBoard) }));
    }

    // Test kind: architecture guardrail.
    [Fact]
    public void QueryModelsDependOnNoWriteOrBoardType()
    {
        // Arrange
        var queryTypes = new[]
        {
            typeof(ILogQuery),
            typeof(LogFilter),
            typeof(LogCursor),
            typeof(LogPage),
            typeof(LogPageStatus),
        };
        var forbidden = new[]
        {
            typeof(ILogWrite),
            typeof(ILogSink),
            typeof(ILogQueue),
            typeof(FleetBoard),
            typeof(FleetDbContext),
        };

        // Act
        var dependencies = queryTypes
            .SelectMany(type => type.GetMembers(BindingFlags.Public | BindingFlags.Instance))
            .SelectMany(MemberTypes)
            .Distinct()
            .ToArray();

        // Assert
        Assert.All(dependencies, dependency => Assert.DoesNotContain(dependency, forbidden));
    }

    // Test kind: architecture guardrail.
    [Fact]
    public void ProducerPipelineImplementsOnlyTheWritePort()
    {
        // Arrange
        var expected = new[] { typeof(ILogWrite), typeof(IAsyncDisposable) }
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .ToArray();

        // Act
        var interfaces = typeof(LogPipeline)
            .GetInterfaces()
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .ToArray();
        var constructorDependencies = typeof(LogPipeline)
            .GetConstructors()
            .SelectMany(constructor => constructor.GetParameters())
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        // Assert
        Assert.Equal(expected, interfaces);
        Assert.DoesNotContain(typeof(ILogQuery), constructorDependencies);
        Assert.DoesNotContain(typeof(IBoardWritePort), constructorDependencies);
        Assert.DoesNotContain(typeof(FleetBoard), constructorDependencies);
        Assert.DoesNotContain(typeof(FleetDbContext), constructorDependencies);
        Assert.Contains(typeof(ILogSink), constructorDependencies);
    }

    // Test kind: architecture guardrail.
    [Fact]
    public void PipelineDependsOnlyOnOwnedLoggingPorts()
    {
        // Act
        var forbidden = ForbiddenPipelineDependencies(typeof(LogPipeline));

        // Assert
        Assert.Empty(forbidden);
    }

    // Test kind: architecture guardrail; negative probe proves the dependency
    // scan rejects a board write port even when the type is otherwise a valid
    // disposable command object.
    [Fact]
    public void PipelineDependencyGuardrailRejectsAForbiddenBoardDependency()
    {
        // Act
        var forbidden = ForbiddenPipelineDependencies(typeof(ForbiddenPipelineProbe));

        // Assert
        Assert.Contains(typeof(IBoardWritePort), forbidden);
        Assert.DoesNotContain(typeof(ILogSink), forbidden);
    }

    // Test kind: architecture guardrail.
    [Fact]
    public void LoggingSourceContainsNoBoardOrQueryWritePath()
    {
        // Arrange
        var root = FindRepositoryRoot();
        var querySource = File.ReadAllText(
            Path.Combine(root, "src", "OcFleet.Core", "Logging", "LogQueryModels.cs"));
        var pipelineSource = File.ReadAllText(
            Path.Combine(root, "src", "OcFleet.Diagnostics", "LogPipeline.cs"));
        var forbidden = new[]
        {
            "FleetBoard",
            "FleetDbContext",
            "DbSet",
            "SaveChanges",
            "IBoardWritePort",
            "BoardCommandHandler",
            "ILogWrite",
            "ILogSink",
            "ILogQueue",
            "Directory.",
            "File.",
            "Sqlite",
        };

        // Act
        var queryTokens = forbidden.Where(
            token => querySource.Contains(token, StringComparison.Ordinal)).ToArray();
        var pipelineTokens = forbidden
            .Where(token => token is not "ILogWrite" and not "ILogSink" and not "ILogQueue")
            .Where(token => pipelineSource.Contains(token, StringComparison.Ordinal))
            .ToArray();

        // Assert
        Assert.Empty(queryTokens);
        Assert.Empty(pipelineTokens);
        Assert.Contains("ILogSink", pipelineSource, StringComparison.Ordinal);
        Assert.Contains("ILogWrite", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ILogQuery", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IBoardWritePort", pipelineSource, StringComparison.Ordinal);
    }

    // Test kind: architecture guardrail.
    [Fact]
    public void QueryImplementationsIfAnyHaveNoWriteDependency()
    {
        // Arrange
        var implementations = ProductionCode.Types()
            .Where(type => typeof(ILogQuery).IsAssignableFrom(type) && type != typeof(ILogQuery))
            .ToArray();

        // Act
        var violations = WriteDependencyViolations(implementations);

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: architecture guardrail; negative probe proves the same scan
    // rejects an implementation that takes a board write port.
    [Fact]
    public void QueryImplementationGuardrailRejectsAWritePortProbe()
    {
        // Act
        var violations = WriteDependencyViolations([typeof(ForbiddenQueryProbe)]);

        // Assert
        Assert.Contains(typeof(IBoardWritePort), violations);
    }

    private static readonly Type[] AllowedPipelineDependencies =
    [
        typeof(ILogSink),
        typeof(ILogQueue),
        typeof(ILogRedactor),
        typeof(ILogTimeSource),
        typeof(LogCatalog),
        typeof(IClock),
        typeof(LogPipelineOptions),
    ];

    private static Type[] ForbiddenPipelineDependencies(Type type)
    {
        return type
            .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .SelectMany(constructor => constructor.GetParameters())
            .Select(parameter => parameter.ParameterType)
            .Where(dependency => !AllowedPipelineDependencies.Contains(dependency))
            .Distinct()
            .ToArray();
    }

    private static Type[] WriteDependencyViolations(IEnumerable<Type> implementations)
    {
        var writeTypes = new[]
        {
            typeof(ILogWrite),
            typeof(ILogSink),
            typeof(ILogQueue),
            typeof(LogPipeline),
            typeof(IBoardWritePort),
            typeof(FleetBoard),
            typeof(FleetDbContext),
        };

        return implementations
            .SelectMany(type => type.GetConstructors(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            .SelectMany(constructor => constructor.GetParameters())
            .Select(parameter => parameter.ParameterType)
            .Where(writeTypes.Contains)
            .Distinct()
            .ToArray();
    }

    private sealed class ForbiddenPipelineProbe(ILogSink sink, IBoardWritePort write)
    {
        public ValueTask AppendAsync(ReadOnlyMemory<LogRecord> records, CancellationToken token) =>
            sink.AppendBatchAsync(records, token);

        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);
    }

    private sealed class ForbiddenQueryProbe(IBoardWritePort write) : ILogQuery
    {
        public LogPage ReadPage(LogFilter filter, LogCursor? cursor, int limit) =>
            new(Array.Empty<LogRecord>(), null, LogPageStatus.Unavailable);

        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);
    }

    private static IEnumerable<Type> MemberTypes(MemberInfo member)
    {
        if (member is PropertyInfo property)
        {
            yield return property.PropertyType;
        }

        if (member is ConstructorInfo constructor)
        {
            foreach (var parameter in constructor.GetParameters())
            {
                yield return parameter.ParameterType;
            }
        }

        if (member is MethodInfo method)
        {
            yield return method.ReturnType;
            foreach (var parameter in method.GetParameters())
            {
                yield return parameter.ParameterType;
            }
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("repository root not found");
    }
}
