using System.Reflection;
using System.Runtime.CompilerServices;

namespace BoundarySkeleton.Tests;

/// <summary>
/// The executable architecture guard for the fixture. It reads the constructor
/// wiring and type metadata and reports two classes of violation: a test double
/// for a type we do not own, and static mutable state (a singleton dependency).
/// Keep the owned-port catalog explicit; the guard must not guess.
/// </summary>
internal static class ArchitectureGuardrail
{
    private const BindingFlags StaticDeclared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private const string CoverageTrackerNamespace = "Coverlet.Core.Instrumentation.Tracker";

    private static readonly Type[] OwnedPorts = [typeof(IExchangeRateSource)];

    /// <summary>Returns one violation per interface a double implements outside the owned ports.</summary>
    public static IReadOnlyList<string> UnownedMockViolations(IEnumerable<Type> doubles)
    {
        List<string> violations = [];

        foreach (Type type in doubles)
        {
            foreach (Type implemented in type.GetInterfaces())
            {
                if (!OwnedPorts.Contains(implemented))
                {
                    violations.Add($"{type.Name} doubles {implemented.Name}, which is not an owned port");
                }
            }
        }

        return violations;
    }

    /// <summary>Returns one violation per mutable static field or static setter.</summary>
    public static IReadOnlyList<string> StaticMutableViolations(IEnumerable<Type> types)
    {
        List<string> violations = [];

        foreach (Type type in types)
        {
            if (IsCoverageInstrumentationType(type))
            {
                continue;
            }

            violations.AddRange(MutableStaticFields(type));
            violations.AddRange(MutableStaticProperties(type));
        }

        return violations;
    }

    private static IEnumerable<string> MutableStaticFields(Type type)
    {
        foreach (FieldInfo field in type.GetFields(StaticDeclared))
        {
            if (field.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            {
                continue;
            }

            if (!field.IsLiteral && !field.IsInitOnly)
            {
                yield return $"{type.Name}.{field.Name} is mutable static state";
            }
        }
    }

    private static IEnumerable<string> MutableStaticProperties(Type type)
    {
        foreach (PropertyInfo property in type.GetProperties(StaticDeclared))
        {
            if (property.GetSetMethod(nonPublic: true) is not null)
            {
                yield return $"{type.Name}.{property.Name} has a static setter";
            }
        }
    }

    /// <summary>
    /// Coverage tools inject a tracker type named
    /// <c>&lt;assembly&gt;_&lt;guid&gt;</c> in the
    /// <c>Coverlet.Core.Instrumentation.Tracker</c> namespace, with mutable hit
    /// counters. It is test tooling, not production state, so the scan ignores
    /// it.
    /// </summary>
    private static bool IsCoverageInstrumentationType(Type type)
    {
        if (type.Namespace != CoverageTrackerNamespace)
        {
            return false;
        }

        var assemblyName = type.Assembly.GetName().Name ?? string.Empty;
        var prefix = $"{assemblyName}_";

        if (!type.Name.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var suffix = type.Name[prefix.Length..];
        return Guid.TryParse(suffix, out _);
    }
}
