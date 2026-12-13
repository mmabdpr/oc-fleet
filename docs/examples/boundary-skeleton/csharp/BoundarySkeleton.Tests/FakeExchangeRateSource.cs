using BoundarySkeleton;

namespace BoundarySkeleton.Tests;

/// <summary>
/// Owned test double for collaboration tests. It implements our narrow port,
/// never a third-party type, so the architecture guard accepts it.
/// </summary>
public sealed class FakeExchangeRateSource(IReadOnlyDictionary<string, decimal>? rates) : IExchangeRateSource
{
    public decimal RateFor(string currency)
    {
        if (rates is null)
        {
            throw new InvalidDataException("Rate source has no rate table.");
        }

        return rates.TryGetValue(currency, out var rate)
            ? rate
            : throw new KeyNotFoundException($"No exchange rate for {currency}.");
    }
}

/// <summary>
/// Owned recording double used by the collaboration test. It records the
/// conversation the client has with its port.
/// </summary>
public sealed class RecordingExchangeRateSource(IReadOnlyDictionary<string, decimal> rates) : IExchangeRateSource
{
    public List<string> RequestedCurrencies { get; } = [];

    public decimal RateFor(string currency)
    {
        RequestedCurrencies.Add(currency);
        return rates[currency];
    }
}
