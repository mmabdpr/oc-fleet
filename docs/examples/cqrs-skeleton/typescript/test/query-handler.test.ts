import { describe, it } from "node:test"
import assert from "node:assert/strict"
import { ListOrdersHandler } from "../src/query-handler.ts"
import type { OrderReadStore } from "../src/ports/read.ts"
import type { OrderSummary } from "../src/read-model.ts"

class FixedReadStore implements OrderReadStore {
    private readonly orders: readonly OrderSummary[]

    constructor(orders: readonly OrderSummary[]) {
        this.orders = orders
    }

    list(): readonly OrderSummary[] {
        return this.orders
    }
}

void describe("ListOrdersHandler", () => {
    void it("returns the read model from the read store", () => {
        // Arrange
        const expected: readonly OrderSummary[] = [{ orderId: "o-1", customer: "Ada" }]
        const handler = new ListOrdersHandler(new FixedReadStore(expected))

        // Act
        const result = handler.handle()

        // Assert
        assert.equal(result, expected)
    })
})
