// @vitest-environment node
import { describe, expect, it } from "vitest"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { createSolidBoardBundler } from "./harness/solid-board-bundle.ts"

describe("Solid board bundler (true external-boundary integration with the bundler)", () => {
    it("bundles the actual Solid board with the host shim in memory", async () => {
        // Arrange
        const bundle = createSolidBoardBundler()

        // Act
        const code = await bundle()

        // Assert
        expect(code).toContain("Fleet board")
        expect(code).toContain("solidBoardReady")
    }, 60000)

    it("rejects when the board entry cannot be bundled", async () => {
        // Arrange
        const bundle = createSolidBoardBundler({ boardEntry: join(tmpdir(), "missing-solid-board-entry.tsx") })

        // Act
        const result = bundle()

        // Assert
        await expect(result).rejects.toThrow()
    }, 60000)
})
