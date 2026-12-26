namespace BoundarySkeleton.Tests;

/// <summary>
/// Deliberate negative controls. They are inputs to the guard tests only and
/// are never part of the reference wiring, so the passing path stays clean.
/// </summary>
public sealed class UnownedTypeDouble : ICloneable
{
    public object Clone() => MemberwiseClone();
}

/// <summary>A deliberate singleton: a static property with a setter.</summary>
public sealed class SingletonProbe
{
    private SingletonProbe()
    {
    }

    public static SingletonProbe Instance { get; set; } = new();
}

/// <summary>Exercises every static-member branch of the guard.</summary>
public static class StaticStateProbe
{
    public const int Constant = 1;

    public static readonly int ReadOnly = 2;

    internal static int Mutable = 3;

    public static int GetOnly { get; } = 4;
}
