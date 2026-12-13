import { describe, it } from "node:test"
import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import { join } from "node:path"
import { staticMutableViolations, unownedMockViolations } from "../src/architecture.ts"

const source = (relativePath: string): string =>
    readFileSync(join(import.meta.dirname, "..", relativePath), "utf8")

const REFERENCE_SOURCES: readonly string[] = [
    "src/money.ts",
    "src/price-converter.ts",
    "src/file-exchange-rate-source.ts",
    "src/composition-root.ts",
]

/**
 * State-based tests over the guard. The reference wiring passes and each
 * deliberate negative control is rejected, so the guard cannot be weakened
 * without a failure.
 */
describe("architecture guard", () => {
    it("accepts the reference production sources", () => {
        // Arrange
        const sources = REFERENCE_SOURCES.map(source)

        // Act
        const violations = sources.flatMap(staticMutableViolations)

        // Assert
        assert.deepEqual(violations, [])
    })

    it("accepts the reference test doubles", () => {
        // Arrange
        const doubles = source("test/fakes.ts")

        // Act
        const violations = unownedMockViolations(doubles)

        // Assert
        assert.deepEqual(violations, [])
    })

    it("rejects a double for a type we do not own", () => {
        // Arrange
        const probe = "class UnownedDouble implements EventEmitter {}"

        // Act
        const violations = unownedMockViolations(probe)

        // Assert
        assert.deepEqual(violations, [
            "test double implements EventEmitter, which is not an owned port",
        ])
    })

    it("rejects an unowned interface that follows an owned port", () => {
        // Arrange
        const probe =
            "class MixedDouble implements ExchangeRateSource, EventEmitter {}"

        // Act
        const violations = unownedMockViolations(probe)

        // Assert
        assert.deepEqual(violations, [
            "test double implements EventEmitter, which is not an owned port",
        ])
    })

    it("rejects static mutable state", () => {
        // Arrange
        const probe = "class Registry { static instance: Registry = new Registry() }"

        // Act
        const violations = staticMutableViolations(probe)

        // Assert
        assert.deepEqual(violations, [
            "static mutable member instance is not allowed",
        ])
    })

    it("rejects a static accessor", () => {
        // Arrange
        const probe = "class Registry { static get instance(): Registry { return new Registry() } }"

        // Act
        const violations = staticMutableViolations(probe)

        // Assert
        assert.deepEqual(violations, [
            "static mutable member instance is not allowed",
        ])
    })
})
