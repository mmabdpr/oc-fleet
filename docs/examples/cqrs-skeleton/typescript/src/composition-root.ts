import { ListOrdersHandler } from "./query-handler.ts"
import { PlaceOrderHandler } from "./command-handler.ts"
import { InMemoryOrderStore } from "./in-memory-order-store.ts"

export interface OrderModule {
    readonly placeOrder: PlaceOrderHandler
    readonly listOrders: ListOrdersHandler
}

/**
 * The only place that chooses an adapter and constructs handlers. Callers get
 * the handlers, never the store.
 */
export function compose(): OrderModule {
    const store = new InMemoryOrderStore()
    return {
        placeOrder: new PlaceOrderHandler(store),
        listOrders: new ListOrdersHandler(store),
    }
}
