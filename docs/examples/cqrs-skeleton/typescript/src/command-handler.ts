import type { PlaceOrder } from "./write-model.ts"
import type { OrderWriteStore } from "./ports/write.ts"

/**
 * Write side: mutates only through {@link OrderWriteStore} and returns nothing.
 * It never reads.
 */
export class PlaceOrderHandler {
    private readonly writeStore: OrderWriteStore

    constructor(writeStore: OrderWriteStore) {
        this.writeStore = writeStore
    }

    handle(command: PlaceOrder): void {
        this.writeStore.save({
            orderId: command.orderId,
            customer: command.customer,
        })
    }
}
