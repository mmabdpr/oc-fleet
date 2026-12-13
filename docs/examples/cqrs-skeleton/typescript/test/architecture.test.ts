import { describe, it } from "node:test"
import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import { join } from "node:path"
import {
    commandHandlerViolations,
    extractImports,
    queryHandlerViolations,
} from "../src/architecture.ts"

const sourceImports = (relativePath: string): readonly string[] =>
    extractImports(readFileSync(join(import.meta.dirname, "..", relativePath), "utf8"))

describe("architecture guard", () => {
    it("accepts the reference query handler", () => {
        // Arrange
        const imports = sourceImports("src/query-handler.ts")

        // Act
        const violations = queryHandlerViolations(imports)

        // Assert
        assert.deepEqual(violations, [])
    })

    it("rejects a query handler that imports a write store", () => {
        // Arrange
        const imports = extractImports('import type { OrderWriteStore } from "./ports/write.ts"')

        // Act
        const violations = queryHandlerViolations(imports)

        // Assert
        assert.deepEqual(violations, [
            "query handler imports ./ports/write.ts, which is on the write side",
        ])
    })

    it("accepts the reference command handler", () => {
        // Arrange
        const imports = sourceImports("src/command-handler.ts")

        // Act
        const violations = commandHandlerViolations(imports)

        // Assert
        assert.deepEqual(violations, [])
    })

    it("rejects a command handler with no write-side import", () => {
        // Arrange
        const imports = extractImports('import type { OrderReadStore } from "./ports/read.ts"')

        // Act
        const violations = commandHandlerViolations(imports)

        // Assert
        assert.deepEqual(violations, [
            "command handler imports no write-side module",
            "command handler imports ./ports/read.ts, which is on the read side",
        ])
    })
})
