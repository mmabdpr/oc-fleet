import assert from "node:assert/strict"
import { resolve } from "node:path"
import test from "node:test"
import { fileURLToPath } from "node:url"
import { createServer, type Logger } from "vite"

// Boundary kind (R-0003): true external-boundary integration for the Vite/esbuild
// transform configuration. It starts the real Vite server in middleware mode
// with the plugin vitest config, transforms the shipped TUI source, and records
// everything the transform logs so a JSX configuration warning cannot regress.

const pluginRoot = fileURLToPath(new URL("../", import.meta.url))

test("transforming the TUI source through the Vite test config emits no JSX warnings", async (t) => {
    // Arrange
    const warnings: string[] = []
    const errors: string[] = []
    const logger: Logger = {
        info() {},
        warn(message) {
            warnings.push(message)
        },
        warnOnce(message) {
            warnings.push(message)
        },
        error(message) {
            errors.push(message)
        },
        clearScreen() {},
        hasErrorLogged: () => false,
        hasWarned: false,
    }
    const server = await createServer({
        root: pluginRoot,
        configFile: resolve(pluginRoot, "vitest.config.ts"),
        mode: "test",
        appType: "custom",
        logLevel: "info",
        customLogger: logger,
        server: { middlewareMode: true, hmr: false },
    })
    t.after(async () => {
        await server.environments.client.waitForRequestsIdle()
        await server.close()
    })

    // Act
    const result = await server.transformRequest("/src/tui.tsx")

    // Assert
    assert.ok(result, "expected the TUI transform to produce a result")
    assert.ok(result.code.length > 0, "expected the TUI transform to produce code")
    assert.deepEqual(errors, [])
    assert.deepEqual(warnings, [])
})
