namespace BoundarySkeleton;

/// <summary>
/// The narrow port the application depends on. It exposes only the behavior
/// this slice needs, so the file adapter and every test double stay small.
/// </summary>
public interface IExchangeRateSource
{
    decimal RateFor(string currency);
}
