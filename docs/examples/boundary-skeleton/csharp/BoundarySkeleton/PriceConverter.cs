namespace BoundarySkeleton;

/// <summary>
/// The application behavior. It depends on the narrow port and receives the
/// collaborator from the composition root; it never constructs an adapter.
/// </summary>
public sealed class PriceConverter(IExchangeRateSource rates)
{
    public decimal ConvertToBase(decimal amount, string currency)
    {
        var rate = rates.RateFor(currency);
        return Money.ConvertToBase(amount, rate);
    }
}
