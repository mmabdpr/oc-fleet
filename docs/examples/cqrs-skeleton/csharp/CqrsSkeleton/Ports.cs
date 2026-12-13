namespace CqrsSkeleton;

/// <summary>
/// The narrow write port a command handler depends on. It has no read method, so
/// a command cannot grow a read side by receiving this interface.
/// </summary>
public interface IOrderWriteStore
{
    void Save(Order order);
}

/// <summary>
/// The narrow read port a query handler depends on. It has no mutation method, so
/// a query cannot grow a write side by receiving this interface.
/// </summary>
public interface IOrderReadStore
{
    IReadOnlyList<OrderSummary> List();
}
