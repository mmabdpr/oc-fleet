import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import test from "node:test"
import { fileURLToPath } from "node:url"
import { launchChromeGuiHost } from "./e2e/harness/chrome-host.ts"
import { type IsolationChannel } from "./e2e/harness/isolation-channel.ts"
import {
    createRuntimeIsolationVerifier,
    UI_ISOLATION_CHANNEL_ENV,
    UI_ISOLATION_RUN_ENV,
    type IsolationVerifier,
} from "./e2e/harness/runtime-isolation.ts"
import { launchTuiHost, resolveTerminalAdapters } from "./e2e/harness/terminal-host.ts"
import {
    createUiExecutionGuard,
    HostUiExecutionError,
    HostUiIsolationUnverifiedError,
    ISOLATED_UI_ENVIRONMENTS,
    permitUiExecutionGuard,
    UI_ISOLATION_ENV,
} from "./e2e/harness/ui-execution-guard.ts"

// Boundary kinds (R-0003): state-based unit tests for the owned guard,
// collaboration tests for the two launch composition roots that depend on it,
// and a contract guardrail over the real UI suites' imports.

function pluginTestFile(relativePath: string): string {
    return fileURLToPath(new URL(relativePath, import.meta.url))
}

function verifiedIsolation(): IsolationVerifier {
    return { verify: async () => null }
}

function unverifiedIsolation(reason = "the runner-owned isolation channel did not attest this run"): IsolationVerifier {
    return { verify: async () => reason }
}

for (const marker of ISOLATED_UI_ENVIRONMENTS) {
    test(`the guard allows the ${marker} marker when runtime isolation is verified`, async () => {
        // Arrange
        const guard = createUiExecutionGuard({ [UI_ISOLATION_ENV]: marker }, verifiedIsolation())

        // Act
        const decision = await guard.assertAllowed(marker === "vm" ? "terminal" : "browser")

        // Assert
        assert.equal(decision, undefined)
    })
}

for (const marker of ISOLATED_UI_ENVIRONMENTS) {
    test(`the guard refuses the ${marker} marker when runtime isolation is unverified`, async () => {
        // Arrange
        const guard = createUiExecutionGuard({ [UI_ISOLATION_ENV]: marker }, unverifiedIsolation())

        // Act
        const decision = guard.assertAllowed("browser")

        // Assert
        await assert.rejects(decision, HostUiIsolationUnverifiedError)
    })
}

test("the guard refuses a host browser launch with an actionable error", async () => {
    // Arrange
    const guard = createUiExecutionGuard({}, verifiedIsolation())

    // Act
    const launch = guard.assertAllowed("browser")

    // Assert
    await assert.rejects(launch, (error: unknown) => {
        assert.ok(error instanceof HostUiExecutionError)
        assert.match(error.message, /refusing to launch a host browser UI process/)
        assert.match(error.message, /scripts\/oc-fleet-vm\.sh/)
        assert.doesNotMatch(error.message, /=ci/)
        return true
    })
})

test("the guard refuses a host terminal launch for any other marker value", async () => {
    // Arrange
    const guard = createUiExecutionGuard({ [UI_ISOLATION_ENV]: "desktop" }, verifiedIsolation())

    // Act
    const launch = guard.assertAllowed("terminal")

    // Assert
    await assert.rejects(launch, HostUiExecutionError)
})

test("the permit guard is an explicit no-op for an injected browser double", async () => {
    // Act
    const decision = await permitUiExecutionGuard.assertAllowed("browser")

    // Assert
    assert.equal(decision, undefined)
})

test("the permit guard is an explicit no-op for an injected terminal double", async () => {
    // Act
    const decision = await permitUiExecutionGuard.assertAllowed("terminal")

    // Assert
    assert.equal(decision, undefined)
})

test("the browser composition root refuses a self-issued vm marker on a bare-metal host before resolving an executable", async () => {
    // Arrange
    const env = {
        [UI_ISOLATION_ENV]: "vm",
        OC_FLEET_UI_ISOLATION_PROOF: "/guest/run-1/isolation/proof.json",
        [UI_ISOLATION_RUN_ENV]: "run-1",
    }
    const channel: IsolationChannel = {
        attest: async () => ({ run: "run-1", repo: "/guest/run-1/repo", nonce: "forged" }),
    }
    const guard = createUiExecutionGuard(
        env,
        createRuntimeIsolationVerifier({
            env,
            cwd: "/guest/run-1/repo/plugin",
            channel,
            probe: { virtualization: () => null },
        }),
    )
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
    await assert.rejects(launch, HostUiIsolationUnverifiedError)
    assert.equal(resolved, false)
})

test("the browser composition root refuses a virtualized workstation with a self-issued marker and proof before resolving an executable", async () => {
    // Arrange
    const env = {
        [UI_ISOLATION_ENV]: "vm",
        OC_FLEET_UI_ISOLATION_PROOF: "/home/developer/run-1/isolation/proof.json",
        [UI_ISOLATION_RUN_ENV]: "run-1",
    }
    const guard = createUiExecutionGuard(
        env,
        createRuntimeIsolationVerifier({
            env,
            cwd: "/home/developer/repo/plugin",
            channel: { attest: async () => undefined },
            probe: { virtualization: () => "hypervisor" },
        }),
    )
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
    await assert.rejects(launch, HostUiIsolationUnverifiedError)
    assert.equal(resolved, false)
})

test("the browser composition root refuses an unverified vm marker before resolving an executable", async () => {
    // Arrange
    const guard = createUiExecutionGuard({ [UI_ISOLATION_ENV]: "vm" }, unverifiedIsolation("channel is missing"))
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
    await assert.rejects(launch, HostUiIsolationUnverifiedError)
    assert.equal(resolved, false)
})

test("the terminal composition root refuses a hosted ci marker before spawning a process", async () => {
    // Arrange
    const guard = createUiExecutionGuard({ [UI_ISOLATION_ENV]: "ci" }, verifiedIsolation())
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
    await assert.rejects(launch, (error: unknown) => {
        assert.ok(error instanceof HostUiExecutionError)
        assert.ok(!(error instanceof HostUiIsolationUnverifiedError))
        return true
    })
    assert.equal(spawned, false)
})

test("the guarded UI environments expose only the vm marker", () => {
    // Arrange
    const expected = ["vm"]

    // Act
    const markers = [...ISOLATED_UI_ENVIRONMENTS]

    // Assert
    assert.deepEqual(markers, expected)
})

test("the browser composition root refuses to launch before resolving an executable", async () => {
    // Arrange
    const guard = createUiExecutionGuard({}, verifiedIsolation())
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

test("the browser composition root defaults to the runtime environment guard", async () => {
    // Arrange
    const previousMarker = process.env[UI_ISOLATION_ENV]
    const previousChannel = process.env[UI_ISOLATION_CHANNEL_ENV]
    const previousRun = process.env[UI_ISOLATION_RUN_ENV]
    process.env[UI_ISOLATION_ENV] = "vm"
    delete process.env[UI_ISOLATION_CHANNEL_ENV]
    delete process.env[UI_ISOLATION_RUN_ENV]
    let resolved = false

    try {
        // Act
        const launch = launchChromeGuiHost({
            platform: "win32",
            env: {},
            exists: () => {
                resolved = true
                return false
            },
        })

        // Assert
        await assert.rejects(launch, HostUiIsolationUnverifiedError)
        assert.equal(resolved, false)
    } finally {
        for (const [name, value] of [
            [UI_ISOLATION_ENV, previousMarker],
            [UI_ISOLATION_CHANNEL_ENV, previousChannel],
            [UI_ISOLATION_RUN_ENV, previousRun],
        ] as const) {
            if (value === undefined) delete process.env[name]
            else process.env[name] = value
        }
    }
})

test("the default terminal adapters keep the environment guard, not the permit double", () => {
    // Arrange
    const adapters = {}

    // Act
    const resolved = resolveTerminalAdapters(adapters)

    // Assert
    assert.ok(resolved.uiExecutionGuard)
    assert.equal(typeof resolved.uiExecutionGuard.assertAllowed, "function")
    assert.notEqual(resolved.uiExecutionGuard, permitUiExecutionGuard)
    assert.notEqual(resolved.uiExecutionGuard.assertAllowed, permitUiExecutionGuard.assertAllowed)
})

test("the runtime verifier runs before the composition root resolves an executable", async () => {
    // Arrange
    const markers: string[] = []
    const verifier: IsolationVerifier = {
        async verify(marker) {
            markers.push(marker)
            return "the runner-owned isolation channel did not attest this run"
        },
    }
    const guard = createUiExecutionGuard({ [UI_ISOLATION_ENV]: "vm" }, verifier)

    // Act
    const launch = launchChromeGuiHost({ uiExecutionGuard: guard, platform: "win32", env: {}, exists: () => false })

    // Assert
    await assert.rejects(launch, HostUiIsolationUnverifiedError)
    assert.deepEqual(markers, ["vm"])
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
    const unguardedRoots = compositionRoots.filter((path) => {
        const source = readFileSync(pluginTestFile(path), "utf8")
        return (
            !source.includes("await uiExecutionGuard.assertAllowed(") && !source.includes("await guard.assertAllowed(")
        )
    })

    // Assert
    assert.deepEqual(permitImports, [])
    assert.deepEqual(unguardedRoots, [])
})
