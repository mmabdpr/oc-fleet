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
        var method = Assert.Single(methods);

        // Assert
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
        var interfaces = typeof(LogPipeline).GetInterfaces();
        var constructorDependencies = typeof(LogPipeline)
            .GetConstructors()
            .SelectMany(constructor => constructor.GetParameters())
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        // Act
        var writeInterfaces = interfaces
            .Where(type => type == typeof(ILogWrite) || type == typeof(IAsyncDisposable))
            .ToArray();

        // Assert
        Assert.Contains(typeof(ILogWrite), interfaces);
        Assert.DoesNotContain(typeof(ILogQuery), interfaces);
        Assert.Equal(2, writeInterfaces.Length);
        Assert.DoesNotContain(typeof(FleetBoard), constructorDependencies);
        Assert.DoesNotContain(typeof(FleetDbContext), constructorDependencies);
        Assert.DoesNotContain(typeof(ILogQuery), constructorDependencies);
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
        var pipelineTokens = forbidden.Where(
            token => pipelineSource.Contains(token, StringComparison.Ordinal)).ToArray();

        // Assert
        Assert.Empty(queryTokens);
        Assert.DoesNotContain("FleetBoard", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("FleetDbContext", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SaveChanges", pipelineSource, StringComparison.Ordinal);
        Assert.Contains("ILogSink", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ILogQuery", pipelineSource, StringComparison.Ordinal);
    }

    // Test kind: architecture guardrail.
    [Fact]
    public void QueryImplementationsIfAnyHaveNoWriteDependency()
    {
        // Arrange
        var implementations = ProductionCode.Types()
            .Where(type => typeof(ILogQuery).IsAssignableFrom(type) && type != typeof(ILogQuery))
            .ToArray();
        var writeTypes = new[]
        {
            typeof(ILogWrite),
            typeof(ILogSink),
            typeof(ILogQueue),
            typeof(LogPipeline),
            typeof(FleetBoard),
            typeof(FleetDbContext),
        };

        // Act
        var violations = implementations
            .SelectMany(type => type.GetConstructors())
            .SelectMany(constructor => constructor.GetParameters())
            .Where(parameter => writeTypes.Contains(parameter.ParameterType))
            .ToArray();

        // Assert
        Assert.Empty(violations);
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
