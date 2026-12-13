namespace BoundarySkeleton;

/// <summary>
/// The composition root for this slice: the only place that chooses the file
/// adapter and constructs the use case. Entry points receive the converter,
/// never the adapter, and keep no business logic of their own.
/// </summary>
public static class CompositionRoot
{
    public static PriceConverter Create(string rateFilePath) =>
        new(new FileExchangeRateSource(rateFilePath));
}
