namespace BoundarySkeleton;

/// <summary>
/// A pure calculation with no collaborators. It is the subject of the
/// state-based microtest in the fixture. Midpoints round away from zero; the
/// TypeScript fixture applies the same policy, so both stacks agree on ties.
/// </summary>
public static class Money
{
    public static decimal ConvertToBase(decimal amount, decimal rate) =>
        Math.Round(amount * rate, 2, MidpointRounding.AwayFromZero);
}
