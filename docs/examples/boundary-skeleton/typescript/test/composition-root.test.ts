import { describe, it } from "node:test"
import assert from "node:assert/strict"
import { mkdtempSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { compose } from "../src/composition-root.ts"

/**
 * True external-boundary integration: the composition root must wire the real
 * file adapter, so this test writes a real rates file and reads it back through
 * the production adapter. It is one behavior and covers a filesystem boundary
 * that the port double cannot exercise.
 */
describe("compose", () => {
    it("wires the file adapter into the converter", () => {
        // Arrange
        let directory = ""

        try {
            directory = mkdtempSync(join(tmpdir(), "boundary-skeleton-"))
            const path = join(directory, "rates.json")
            writeFileSync(path, '{"USD":1.25}')
            const converter = compose(path)

            // Act
            const result = converter.convertToBase(4, "USD")

            // Assert
            assert.equal(result, 5)
        } finally {
            rmSync(directory, { recursive: true, force: true })
        }
    })
})
