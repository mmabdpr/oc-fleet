import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import test from "node:test"
import { fileURLToPath } from "node:url"
import { launchChromeGuiHost } from "./e2e/harness/chrome-host.ts"
import { launchTuiHost, resolveTerminalAdapters } from "./e2e/harness/terminal-host.ts"
import {
    createUiExecutionGuard,
    HostUiExecutionError,
    permitUiExecutionGuard,
    UI_ISOLATION_ENV,
} from "./e2e/harness/ui-execution-guard.ts"

// Boundary kinds (R-0003): state-based unit tests for the owned guard,
// collaboration tests for the two launch composition roots that depend on it,
// and a contract guardrail over the real UI suites' imports.

function pluginTestFile(relativePath: string): string {
    return fileURLToPath(new URL(relativePath, import.meta.url))
}

test("the guard allows the vm and ci isolation markers", () => {
    // Arrange
    const vmGuard = createUiExecutionGuard({ [UI_ISOLATION_ENV]: "vm" })
    const ciGuard = createUiExecutionGuard({ [UI_ISOLATION_ENV]: "ci" })

    // Act
    const vmDecision = () => vmGuard.assertAllowed("terminal")
    const ciDecision = () => ciGuard.assertAllowed("browser")

    // Assert
    assert.doesNotThrow(vmDecision)
    assert.doesNotThrow(ciDecision)
})

test("the guard refuses a host browser launch with an actionable error", () => {
    // Arrange
    const guard = createUiExecutionGuard({})

    // Act
    const launch = () => guard.assertAllowed("browser")

    // Assert
    assert.throws(launch, (error: unknown) => {
        assert.ok(error instanceof HostUiExecutionError)
        assert.match(error.message, /refusing to launch a host browser UI process/)
        assert.match(error.message, /run_ui_tests_vm\.py/)
        assert.match(error.message, new RegExp(`${UI_ISOLATION_ENV}=vm`))
        return true
    })
})

test("the guard refuses a host terminal launch for any other marker value", () => {
    // Arrange
    const guard = createUiExecutionGuard({ [UI_ISOLATION_ENV]: "desktop" })

    // Act
    const launch = () => guard.assertAllowed("terminal")

    // Assert
    assert.throws(launch, HostUiExecutionError)
})

test("the permit guard is an explicit no-op for injected process doubles", () => {
    // Arrange
    const surfaces = ["browser", "terminal"] as const

    // Act
    const decisions = surfaces.map((surface) => () => permitUiExecutionGuard.assertAllowed(surface))

    // Assert
    for (const decision of decisions) assert.doesNotThrow(decision)
})

test("the browser composition root refuses to launch before resolving an executable", async () => {
    // Arrange
    const guard = createUiExecutionGuard({})
    let resolved = false

    // Act
    const launch = launchChromeGuiHost({
        uiExecutionGuard: guard,
        platform: "win32",
        env: {},
        exists: () => {
            resolved = true
            return false
        },
    })

    // Assert
    await assert.rejects(launch, HostUiExecutionError)
    assert.equal(resolved, false)
})

test("the browser composition root defaults to the environment guard", async () => {
    // Arrange
    const previous = process.env[UI_ISOLATION_ENV]
    delete process.env[UI_ISOLATION_ENV]

    try {
        // Act
        const launch = launchChromeGuiHost({ platform: "win32", env: {}, exists: () => false })

        // Assert
        await assert.rejects(launch, HostUiExecutionError)
    } finally {
        if (previous === undefined) delete process.env[UI_ISOLATION_ENV]
        else process.env[UI_ISOLATION_ENV] = previous
    }
})

test("the terminal composition root refuses to launch before spawning a process", async () => {
    // Arrange
    const guard = createUiExecutionGuard({})
    let spawned = false

    // Act
    const launch = launchTuiHost(
        {},
        {
            uiExecutionGuard: guard,
            spawnProcess: () => {
                spawned = true
                throw new Error("spawn must not be called")
            },
        },
    )

    // Assert
    await assert.rejects(launch, HostUiExecutionError)
    assert.equal(spawned, false)
})

test("the default terminal adapters keep the environment guard, not the permit double", () => {
    // Arrange
    const adapters = {}

    // Act
    const resolved = resolveTerminalAdapters(adapters)

    // Assert
    assert.notEqual(resolved.uiExecutionGuard, permitUiExecutionGuard)
})

test("every real UI suite runs through the environment guard and none imports the permit double", () => {
    // Arrange
    const realUiSuites = [
        "e2e/desktop-interaction.test.tsx",
        "e2e/desktop-workflow.test.tsx",
        "e2e/gui-presentation-regression.test.tsx",
        "e2e/tui-interaction.test.tsx",
        "e2e/tui-workflow.test.tsx",
        "e2e/visual-regression.test.tsx",
    ]
    const compositionRoots = ["e2e/harness/chrome-host.ts", "e2e/harness/terminal-host.ts"]

    // Act
    const permitImports = realUiSuites.filter((path) =>
        readFileSync(pluginTestFile(path), "utf8").includes("permitUiExecutionGuard"),
    )
    const unguardedRoots = compositionRoots.filter(
        (path) => !readFileSync(pluginTestFile(path), "utf8").includes("assertAllowed("),
    )

    // Assert
    assert.deepEqual(permitImports, [])
    assert.deepEqual(unguardedRoots, [])
})
