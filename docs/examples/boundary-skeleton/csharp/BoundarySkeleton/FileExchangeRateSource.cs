using System.Text.Json;

namespace BoundarySkeleton;

/// <summary>
/// Adapter over the real filesystem boundary. File access, JSON parsing, and
/// error translation live here so the application only sees the port.
/// </summary>
public sealed class FileExchangeRateSource(string path) : IExchangeRateSource
{
    public decimal RateFor(string currency)
    {
        var json = File.ReadAllText(path);
        Dictionary<string, decimal>? rates = JsonSerializer.Deserialize<Dictionary<string, decimal>>(json);

        if (rates is null)
        {
            throw new InvalidDataException("Rate file has no rate table.");
        }

        return rates.TryGetValue(currency, out var rate)
            ? rate
            : throw new KeyNotFoundException($"No exchange rate for {currency}.");
    }
}
