namespace CqrsSkeleton;

/// <summary>
/// Write side: mutates only through <see cref="IOrderWriteStore"/> and returns
/// nothing. It never reads.
/// </summary>
public sealed class PlaceOrderHandler(IOrderWriteStore writeStore)
{
    public void Handle(PlaceOrder command) =>
        writeStore.Save(new Order(command.OrderId, command.Customer));
}

/// <summary>
/// Read side: returns a read model from <see cref="IOrderReadStore"/> and never
/// mutates.
/// </summary>
public sealed class ListOrdersHandler(IOrderReadStore readStore)
{
    public IReadOnlyList<OrderSummary> Handle() => readStore.List();
}
