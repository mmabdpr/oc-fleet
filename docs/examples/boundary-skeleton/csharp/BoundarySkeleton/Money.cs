namespace BoundarySkeleton;

/// <summary>
/// A pure calculation with no collaborators. It is the subject of the
/// state-based microtest in the fixture.
/// </summary>
public static class Money
{
    public static decimal ConvertToBase(decimal amount, decimal rate) =>
        Math.Round(amount * rate, 2, MidpointRounding.ToEven);
}
