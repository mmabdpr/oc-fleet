import { describe, it } from "node:test"
import assert from "node:assert/strict"
import { compose } from "../src/composition-root.ts"

void describe("compose", () => {
    void it("wires the command and query handlers to the same storage", () => {
        // Arrange
        const module = compose()

        // Act
        module.placeOrder.handle({ orderId: "o-1", customer: "Ada" })
        const result = module.listOrders.handle()

        // Assert
        assert.deepEqual(result, [{ orderId: "o-1", customer: "Ada" }])
    })
})
