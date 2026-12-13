namespace CqrsSkeleton;

/// <summary>The write-side aggregate. It is stored behind <see cref="IOrderWriteStore"/>.</summary>
public sealed record Order(string OrderId, string Customer);

/// <summary>The command that expresses the intent to place an order.</summary>
public sealed record PlaceOrder(string OrderId, string Customer);

/// <summary>
/// The immutable read model a query returns. It is deliberately separate from
/// <see cref="Order"/> so the read path cannot hand a caller the write model.
/// </summary>
public sealed record OrderSummary(string OrderId, string Customer);
