namespace CqrsSkeleton;

/// <summary>
/// One storage mechanism may implement both halves of the boundary, but each
/// handler still receives only its narrow half.
/// </summary>
public sealed class InMemoryOrderStore : IOrderReadStore, IOrderWriteStore
{
    private readonly List<Order> orders = [];

    public void Save(Order order) => orders.Add(order);

    public IReadOnlyList<OrderSummary> List() =>
        [.. orders.Select(order => new OrderSummary(order.OrderId, order.Customer))];
}
