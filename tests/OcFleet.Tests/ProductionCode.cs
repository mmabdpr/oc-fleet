using System.Reflection;
using System.Runtime.CompilerServices;
using OcFleet.Core;
using OcFleet.Diagnostics;

namespace OcFleet.Tests;

/// <summary>
/// Shared scan of the production assemblies for the architecture guardrails.
/// The assembly set and the generated-code exclusions live in one place so the
/// guards cannot drift into seeing different "production" types.
/// </summary>
internal static class ProductionCode
{
    public static readonly Assembly[] Assemblies =
    [
        typeof(FleetBoard).Assembly,
        typeof(LoggingComposition).Assembly,
        Assembly.Load("fleetctl"),
        Assembly.Load("fleetd"),
        Assembly.Load("oc-fleet-engine"),
        Assembly.Load("OcFleet.VmRunner"),
    ];

    private static readonly string[] ExcludedTypePrefixes =
    [
        "Coverlet.Core.Instrumentation",
        "OcFleet.Core.CompiledModels",
    ];

    public static IEnumerable<Type> Types()
    {
        return Assemblies
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type =>
                !type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
                && (type.FullName is not { } name
                    || !Array.Exists(
                        ExcludedTypePrefixes,
                        prefix => name.StartsWith(prefix, StringComparison.Ordinal))));
    }
}
