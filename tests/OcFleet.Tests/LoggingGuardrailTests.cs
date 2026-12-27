using System.Reflection;
using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;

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
        MethodInfo[] methods = typeof(ILogQuery).GetMethods();

        // Act
        MethodInfo method = methods.Single();

        // Assert
        Assert.Single(methods);
        Assert.Equal("ReadPage", method.Name);
        Assert.Equal(typeof(LogPage), method.ReturnType);
        Assert.All(
            method.GetParameters().Select(parameter => parameter.ParameterType),
            type => Assert.DoesNotContain(
                type,
                new[]
                {
                    typeof(ILogWrite),
                    typeof(ILogSink),
                    typeof(ILogBuffer),
                    typeof(ILogRefHasher),
                    typeof(OcFleet.Engine.IEngineLogIngress),
                    typeof(FleetBoard),
                }));
    }

    // Test kind: architecture guardrail.
    [Fact]
    public void QueryModelsDependOnNoWriteOrBoardType()
    {
        // Arrange
        Type[] queryTypes = new[]
        {
            typeof(ILogQuery),
            typeof(LogFilter),
            typeof(LogCursor),
            typeof(LogPage),
            typeof(LogPageStatus),
        };
        Type[] forbidden = new[]
        {
            typeof(ILogWrite),
            typeof(ILogSink),
            typeof(ILogBuffer),
            typeof(ILogRefHasher),
            typeof(OcFleet.Engine.IEngineLogIngress),
            typeof(FleetBoard),
            typeof(FleetDbContext),
        };

        // Act
        Type[] dependencies = queryTypes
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
        Type[] expected = new[] { typeof(ILogWrite), typeof(IAsyncDisposable) }
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .ToArray();

        // Act
        Type[] interfaces = typeof(LogPipeline)
            .GetInterfaces()
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .ToArray();
        Type[] constructorDependencies = typeof(LogPipeline)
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
        Type[] forbidden = ForbiddenPipelineDependencies(typeof(LogPipeline));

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
        Type[] forbidden = ForbiddenPipelineDependencies(typeof(ForbiddenPipelineProbe));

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
            "ILogBuffer",
            "Directory.",
            "File.",
            "Sqlite",
        };

        // Act
        var queryTokens = forbidden.Where(
            token => querySource.Contains(token, StringComparison.Ordinal)).ToArray();
        var pipelineTokens = forbidden
            .Where(token => token is not ("ILogWrite" or "ILogSink" or "ILogBuffer")
                && pipelineSource.Contains(token, StringComparison.Ordinal))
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
        Type[] implementations = ProductionCode.Types()
            .Where(type => typeof(ILogQuery).IsAssignableFrom(type) && type != typeof(ILogQuery))
            .ToArray();

        // Act
        Type[] violations = WriteDependencyViolations(implementations);

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: architecture guardrail; negative probe proves the same scan
    // rejects an implementation that takes a board write port.
    [Fact]
    public void QueryImplementationGuardrailRejectsAWritePortProbe()
    {
        // Act
        Type[] violations = WriteDependencyViolations([typeof(ForbiddenQueryProbe)]);

        // Assert
        Assert.Contains(typeof(IBoardWritePort), violations);
    }

    // Test kind: architecture guardrail; negative probe proves a query-side
    // implementation cannot take the logging reference hasher port either.
    [Fact]
    public void QueryImplementationGuardrailRejectsAReferenceHasherProbe()
    {
        // Act
        Type[] violations = WriteDependencyViolations([typeof(ForbiddenQueryHasherProbe)]);

        // Assert
        Assert.Contains(typeof(ILogRefHasher), violations);
    }

    // Test kind: architecture guardrail; negative probe proves a query-side
    // implementation cannot take the write-only ingress port.
    [Fact]
    public void QueryImplementationGuardrailRejectsAnEngineIngressProbe()
    {
        // Act
        Type[] violations = WriteDependencyViolations([typeof(ForbiddenQueryIngressProbe)]);

        // Assert
        Assert.Contains(typeof(OcFleet.Engine.IEngineLogIngress), violations);
    }

    // Test kind: architecture guardrail. The read-only adapters contain no
    // storage write call and no write port or board dependency.
    [Fact]
    public void QueryAdapterSourcesContainNoWriteTokens()
    {
        // Arrange
        var root = FindRepositoryRoot();
        var sources = new[]
        {
            File.ReadAllText(Path.Combine(
                root, "src", "OcFleet.Diagnostics", "LogStorage", "JsonlLogQuery.cs")),
            File.ReadAllText(Path.Combine(
                root, "src", "OcFleet.Diagnostics", "LogStorage", "FileLogSegmentReader.cs")),
        };
        // Act
        var tokens = QueryAdapterWriteTokenViolations(sources);

        // Assert
        Assert.Empty(tokens);
    }

    // Test kind: architecture guardrail; negative probe proves the source scan
    // rejects every extended write token, including overloads that create,
    // append, copy, replace, truncate, or delete storage.
    [Fact]
    public void QueryAdapterTokenGuardrailRejectsWriteProbes()
    {
        // Arrange
        string[] probes =
        [
            "FileMode.Create",
            "FileMode.OpenOrCreate",
            "File.Create(path)",
            "File.WriteAllText(path, text)",
            "File.Replace(source, destination, backup)",
            "SetLength(0)",
            "FileAccess.Write",
            "Directory.Delete(path)",
            "File.Copy(source, destination)",
        ];

        // Act
        var violations = QueryAdapterWriteTokenViolations(probes);

        // Assert
        Assert.Equal(probes.Length, violations.Length);
    }

    // Test kind: architecture guardrail. The query adapter may depend only on
    // its owned read port, the catalog, the ambient clock, and the store handle.
    [Fact]
    public void QueryAdapterDependsOnlyOnReadDependencies()
    {
        // Arrange
        Type adapter = typeof(JsonlLogQuery);
        Type[] allowed = new[]
        {
            typeof(LogStoreDescriptor),
            typeof(ILogSegmentReader),
            typeof(LogCatalog),
            typeof(IClock),
        };

        // Act
        Type[] violations = ConstructorDependencies(adapter)
            .Where(dependency => !allowed.Contains(dependency))
            .ToArray();

        // Assert
        Assert.Empty(violations);
        Assert.False(typeof(ILogSink).IsAssignableFrom(adapter));
        Assert.False(typeof(ILogMaintenance).IsAssignableFrom(adapter));
        Assert.False(typeof(ILogWrite).IsAssignableFrom(adapter));
    }

    // Test kind: architecture guardrail; negative probe proves the same rule
    // rejects an adapter that tries to take a write port.
    [Fact]
    public void QueryAdapterDependencyGuardrailRejectsAWritePortProbe()
    {
        // Act
        Type[] violations = QueryAdapterDependencyViolations(
            typeof(ForbiddenQueryAdapterProbe));

        // Assert
        Assert.Contains(typeof(ILogSink), violations);
    }

    private static readonly Type[] AllowedPipelineDependencies =
    [
        typeof(ILogSink),
        typeof(ILogBuffer),
        typeof(ILogRedactor),
        typeof(ILogTimeSource),
        typeof(LogCatalog),
        typeof(IClock),
        typeof(LogPipelineOptions),
    ];

    private static Type[] ConstructorDependencies(Type type)
    {
        return type
            .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .SelectMany(constructor => constructor.GetParameters())
            .Select(parameter => parameter.ParameterType)
            .Distinct()
            .ToArray();
    }

    private static Type[] QueryAdapterDependencyViolations(Type adapter)
    {
        Type[] allowed = new[]
        {
            typeof(LogStoreDescriptor),
            typeof(ILogSegmentReader),
            typeof(LogCatalog),
            typeof(IClock),
        };
        return ConstructorDependencies(adapter)
            .Where(dependency => !allowed.Contains(dependency))
            .ToArray();
    }

    private static string[] QueryAdapterWriteTokenViolations(IEnumerable<string> sources)
    {
        string[] forbidden =
        [
            "FileMode.Create",
            "FileMode.OpenOrCreate",
            "FileMode.Append",
            "File.Delete",
            "File.Move",
            "File.Create(",
            "File.WriteAll",
            "File.Replace",
            "SetLength(",
            "FileAccess.Write",
            "Directory.Create",
            "Directory.Delete",
            "File.Copy",
            "Sqlite",
            "FleetBoard",
            "FleetDbContext",
            "ILogSink",
            "ILogMaintenance",
            "ILogWrite",
        ];
        return sources
            .SelectMany(source => source
                .Split('\n')
                .Where(line => !line.Contains("NotSupportedException", StringComparison.Ordinal))
                .SelectMany(line => forbidden.Where(
                    token => line.Contains(token, StringComparison.Ordinal))))
            .ToArray();
    }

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
        Type[] writeTypes = new[]
        {
            typeof(ILogWrite),
            typeof(ILogSink),
            typeof(ILogBuffer),
            typeof(ILogRefHasher),
            typeof(OcFleet.Engine.IEngineLogIngress),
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

    internal sealed class ForbiddenPipelineProbe(ILogSink sink, IBoardWritePort write)
    {
        public ValueTask AppendAsync(ReadOnlyMemory<LogRecord> records, CancellationToken token) =>
            sink.AppendBatchAsync(records, token);

        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);
    }

    internal sealed class ForbiddenQueryProbe(IBoardWritePort write) : ILogQuery
    {
        public LogPage ReadPage(LogFilter filter, LogCursor? cursor, int limit) =>
            new(Array.Empty<LogRecord>(), null, LogPageStatus.Unavailable);

        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);
    }

    internal sealed class ForbiddenQueryHasherProbe(ILogRefHasher refHasher) : ILogQuery
    {
        public LogPage ReadPage(LogFilter filter, LogCursor? cursor, int limit) =>
            new(Array.Empty<LogRecord>(), null, LogPageStatus.Unavailable);

        public string? HashTask() => refHasher.Hash(LogRefKind.Task, "raw-task");
    }

    internal sealed class ForbiddenQueryIngressProbe(
        OcFleet.Engine.IEngineLogIngress ingress) : ILogQuery
    {
        public LogPage ReadPage(LogFilter filter, LogCursor? cursor, int limit) =>
            new(Array.Empty<LogRecord>(), null, LogPageStatus.Unavailable);

        public OcFleet.Engine.IEngineLogIngress Port => ingress;
    }

    internal sealed class ForbiddenQueryAdapterProbe(
        ILogSegmentReader reader,
        ILogSink sink) : ILogQuery
    {
        public LogPage ReadPage(LogFilter filter, LogCursor? cursor, int limit) =>
            new(Array.Empty<LogRecord>(), null, LogPageStatus.Unavailable);

        public Stream Open(LogSegmentInfo segment) => reader.OpenRead(segment);

        public ValueTask AppendAsync(ReadOnlyMemory<LogRecord> records, CancellationToken token) =>
            sink.AppendBatchAsync(records, token);
    }

    private static IEnumerable<Type> MemberTypes(MemberInfo member)
    {
        if (member is PropertyInfo property)
        {
            yield return property.PropertyType;
        }

        if (member is ConstructorInfo constructor)
        {
            foreach (ParameterInfo parameter in constructor.GetParameters())
            {
                yield return parameter.ParameterType;
            }
        }

        if (member is MethodInfo method)
        {
            yield return method.ReturnType;
            foreach (ParameterInfo parameter in method.GetParameters())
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
