namespace CqrsSkeleton;

/// <summary>The handlers an application entry point receives from the root.</summary>
public sealed record OrderModule(PlaceOrderHandler PlaceOrder, ListOrdersHandler ListOrders);

/// <summary>
/// The only place that chooses an adapter and constructs handlers. Callers get
/// the handlers, never the store.
/// </summary>
public static class CompositionRoot
{
    public static OrderModule Create()
    {
        var store = new InMemoryOrderStore();
        return new OrderModule(new PlaceOrderHandler(store), new ListOrdersHandler(store));
    }
}
