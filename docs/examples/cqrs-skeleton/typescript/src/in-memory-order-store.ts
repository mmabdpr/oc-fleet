import type { OrderSummary } from "./read-model.ts"
import type { OrderReadStore } from "./ports/read.ts"
import type { OrderWriteStore } from "./ports/write.ts"
import type { Order } from "./write-model.ts"

/**
 * One storage mechanism may implement both halves of the boundary, but each
 * handler still receives only its narrow half.
 */
export class InMemoryOrderStore implements OrderReadStore, OrderWriteStore {
    private readonly orders: Order[] = []

    save(order: Order): void {
        this.orders.push(order)
    }

    list(): readonly OrderSummary[] {
        return this.orders.map((order) => ({
            orderId: order.orderId,
            customer: order.customer,
        }))
    }
}
