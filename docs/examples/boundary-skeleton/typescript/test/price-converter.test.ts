import { describe, it } from "node:test"
import assert from "node:assert/strict"
import { PriceConverter } from "../src/price-converter.ts"
import { RecordingExchangeRateSource } from "./fakes.ts"

/**
 * Collaboration test: the subject is {@link PriceConverter} and the double
 * records the conversation the client has with its port.
 */
describe("PriceConverter", () => {
    it("looks up the currency and converts the amount", () => {
        // Arrange
        const rates = new RecordingExchangeRateSource({ USD: 1.25 })
        const converter = new PriceConverter(rates)

        // Act
        const result = converter.convertToBase(9.99, "USD")

        // Assert
        assert.equal(result, 12.49)
        assert.deepEqual(rates.requested, ["USD"])
    })
})
