import type { OrderSummary } from "./read-model.ts"
import type { OrderReadStore } from "./ports/read.ts"

/**
 * Read side: returns a read model from {@link OrderReadStore} and never mutates.
 */
export class ListOrdersHandler {
    private readonly readStore: OrderReadStore

    constructor(readStore: OrderReadStore) {
        this.readStore = readStore
    }

    handle(): readonly OrderSummary[] {
        return this.readStore.list()
    }
}
