import { describe, it } from "node:test"
import assert from "node:assert/strict"
import { PlaceOrderHandler } from "../src/command-handler.ts"
import type { OrderWriteStore } from "../src/ports/write.ts"
import type { Order } from "../src/write-model.ts"

class RecordingWriteStore implements OrderWriteStore {
    readonly saved: Order[] = []

    save(order: Order): void {
        this.saved.push(order)
    }
}

void describe("PlaceOrderHandler", () => {
    void it("delegates a place-order command to the write store", () => {
        // Arrange
        const writeStore = new RecordingWriteStore()
        const handler = new PlaceOrderHandler(writeStore)

        // Act
        handler.handle({ orderId: "o-1", customer: "Ada" })

        // Assert
        assert.deepEqual(writeStore.saved, [{ orderId: "o-1", customer: "Ada" }])
    })
})
