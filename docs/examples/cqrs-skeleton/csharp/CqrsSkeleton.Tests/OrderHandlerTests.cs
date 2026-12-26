using CqrsSkeleton;

namespace CqrsSkeleton.Tests;

/// <summary>
/// State-based and collaboration tests for the skeleton handlers. Each test
/// covers one behavior and is arranged, acted, and asserted in that order.
/// </summary>
public sealed class OrderHandlerTests
{
    [Fact]
    public void PlaceOrderSavesOrderThroughWriteStore()
    {
        // Arrange
        var writeStore = new RecordingWriteStore();
        var handler = new PlaceOrderHandler(writeStore);

        // Act
        handler.Handle(new PlaceOrder("o-1", "Ada"));

        // Assert
        Order saved = Assert.Single(writeStore.Saved);
        Assert.Equal("o-1", saved.OrderId);
        Assert.Equal("Ada", saved.Customer);
    }

    [Fact]
    public void ListOrdersReturnsTheReadModelFromTheReadStore()
    {
        // Arrange
        var expected = new OrderSummary("o-1", "Ada");
        var readStore = new FixedReadStore([expected]);
        var handler = new ListOrdersHandler(readStore);

        // Act
        IReadOnlyList<OrderSummary> result = handler.Handle();

        // Assert
        Assert.Same(expected, Assert.Single(result));
    }

    [Fact]
    public void CompositionRootWiresCommandAndQueryToTheSameStorage()
    {
        // Arrange
        OrderModule module = CompositionRoot.Create();

        // Act
        module.PlaceOrder.Handle(new PlaceOrder("o-1", "Ada"));
        IReadOnlyList<OrderSummary> result = module.ListOrders.Handle();

        // Assert
        OrderSummary summary = Assert.Single(result);
        Assert.Equal("o-1", summary.OrderId);
        Assert.Equal("Ada", summary.Customer);
    }

    private sealed class RecordingWriteStore : IOrderWriteStore
    {
        public List<Order> Saved { get; } = [];

        public void Save(Order order) => Saved.Add(order);
    }

    private sealed class FixedReadStore(IReadOnlyList<OrderSummary> orders) : IOrderReadStore
    {
        public IReadOnlyList<OrderSummary> List() => orders;
    }
}
