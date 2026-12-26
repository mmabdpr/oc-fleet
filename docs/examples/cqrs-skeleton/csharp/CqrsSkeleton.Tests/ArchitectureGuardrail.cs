namespace CqrsSkeleton.Tests;

/// <summary>
/// A reusable architecture guard for the skeleton. It reads the constructor
/// dependency graph of a handler type and classifies each dependency against the
/// read and write port catalogs. Keep the catalogs explicit: adding a port is a
/// design decision, and the guard must not guess whether an unknown type reads
/// or writes.
/// </summary>
internal static class ArchitectureGuardrail
{
    private static readonly Type[] ReadPorts = [typeof(IOrderReadStore)];

    private static readonly Type[] WritePorts = [typeof(IOrderWriteStore)];

    /// <summary>Returns one message per query-handler violation, or none.</summary>
    public static IReadOnlyList<string> QueryHandlerViolations(Type handler) =>
        [.. ConstructorDependencies(handler)
            .Where(dependency => !ReadPorts.Contains(dependency))
            .Select(dependency =>
                $"{handler.Name} query handler depends on {dependency.Name}, which is not a read port")];

    /// <summary>
    /// Returns one message per command-handler violation, or none. A command
    /// handler must also depend on at least one write port.
    /// </summary>
    public static IReadOnlyList<string> CommandHandlerViolations(Type handler)
    {
        Type[] dependencies = ConstructorDependencies(handler);
        List<string> violations =
        [
            .. dependencies
                .Where(dependency => !WritePorts.Contains(dependency))
                .Select(dependency =>
                    $"{handler.Name} command handler depends on {dependency.Name}, which is not a write port"),
        ];

        if (!Array.Exists(dependencies, WritePorts.Contains))
        {
            violations.Insert(0, $"{handler.Name} command handler has no write port dependency");
        }

        return violations;
    }

    private static Type[] ConstructorDependencies(Type handler) =>
        [.. handler
            .GetConstructors()
            .SelectMany(constructor => constructor.GetParameters())
            .Select(parameter => parameter.ParameterType)];
}
