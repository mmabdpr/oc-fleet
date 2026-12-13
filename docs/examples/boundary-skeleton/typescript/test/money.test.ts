import { describe, it } from "node:test"
import assert from "node:assert/strict"
import { convertToBase } from "../src/money.ts"

/**
 * State-based microtest: one pure calculation, no collaborators. This is the
 * canonical Arrange-Act-Assert example in the fixture.
 */
describe("convertToBase", () => {
    it("rounds the converted amount to two decimals", () => {
        // Arrange
        const amount = 9.99
        const rate = 1.25

        // Act
        const result = convertToBase(amount, rate)

        // Assert
        assert.equal(result, 12.49)
    })

    it("rounds midpoints away from zero", () => {
        // Arrange
        const amount = 0.125
        const rate = 1

        // Act
        const result = convertToBase(amount, rate)

        // Assert
        assert.equal(result, 0.13)
    })

    it("rounds negative midpoints away from zero", () => {
        // Arrange
        const amount = -0.125
        const rate = 1

        // Act
        const result = convertToBase(amount, rate)

        // Assert
        assert.equal(result, -0.13)
    })

    it("keeps an exact result", () => {
        // Arrange
        const amount = 4
        const rate = 1

        // Act
        const result = convertToBase(amount, rate)

        // Assert
        assert.equal(result, 4)
    })
})
