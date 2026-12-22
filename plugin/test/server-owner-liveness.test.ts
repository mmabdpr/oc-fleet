// Owner-session reconciliation collaboration tests: the plugin reads host
// sessions through the query port and hands readings to the engine, which owns
// the dead-or-alive decision.
import assert from "node:assert/strict"
import test from "node:test"
import { flush, harness, sessionInfo } from "./support/server-boundary.ts"

type Harness = Awaited<ReturnType<typeof harness>>

const IDLE_AT = Date.UTC(2026, 0, 2, 3, 4, 5)

const FLIGHT = [
    { id: "T-1", owner_session: "ses_gone" },
    { id: "T-2", owner_session: "ses_busy" },
    { id: "T-3", owner_session: "ses_idle" },
    { id: "T-4", owner_session: "ses_flaky" },
]

function installOwners(h: Harness, flight: unknown = FLIGHT): void {
    h.behavior.get = async (sessionID: string) => {
        if (sessionID === "ses_gone") throw Object.assign(new Error("gone"), { status: 404 })
        if (sessionID === "ses_busy") return sessionInfo(sessionID, { time: { busy: 9 } })
        if (sessionID === "ses_idle") return sessionInfo(sessionID, { time: { idle: IDLE_AT } })
        if (sessionID === "ses_flaky") throw new Error("socket hang up")
        return sessionInfo(sessionID)
    }
    h.setEngine("status", (params) => ({
        in_flight: (flight as Array<{ id: string; owner_session: string }>).map((task) => ({
            ...task,
            owner_liveness: params.owner_liveness ? "echo" : undefined,
        })),
    }))
    h.setEngine("recover", () => [
        { id: "T-1", cause: "dead_owner_requeued" },
        { id: "T-9", cause: "lease_expired" },
    ])
}

const EXPECTED_READINGS = {
    "T-1": { state: "missing" },
    "T-2": { state: "alive" },
    "T-3": { state: "idle", idle_since: "2026-01-02T03:04:05.000Z" },
    "T-4": { state: "unknown" },
}

test("fleet_tick sends owner readings to the engine and reports requeued owners", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)

        // Act
        const result = await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        const recover = h.engineCalls.find((call) => call.method === "recover")
        assert.deepEqual(recover?.params, { actor: "fleet-plugin", owner_liveness: EXPECTED_READINGS })
        const body = JSON.parse(result.content) as { dead_owner_requeued: string[]; owners: unknown[] }
        assert.deepEqual(body.dead_owner_requeued, ["T-1"])
        assert.equal(body.owners.length, 4)
        assert.deepEqual(body.owners[0], {
            id: "T-1",
            owner_session: "ses_gone",
            liveness: "echo",
            idle_since: null,
        })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick emits one dead owner log event per requeued task", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)

        // Act
        await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })
        await flush()

        // Assert
        const events = h.pluginRecords.map((entry) => entry.record as { event?: string; attrs?: { action?: string } })
        const requeued = events.filter((entry) => entry.attrs?.action === "dead_owner_requeued")
        assert.equal(requeued.length, 1)
        assert.equal(requeued[0]?.event, "plugin.tick")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick defaults a task without engine liveness to unknown", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [{ id: "T-5", owner_session: "ses_busy" }])
        h.setEngine("status", (params) => ({
            in_flight: params.owner_liveness ? [{ id: undefined }] : [{ id: "T-5", owner_session: "ses_busy" }],
        }))
        h.setEngine("recover", () => [])

        // Act
        const result = await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        const body = JSON.parse(result.content) as { owners: unknown[] }
        assert.deepEqual(body.owners, [{ id: null, owner_session: null, liveness: "unknown", idle_since: null }])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick tolerates an engine without recover results", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)
        h.setEngine("status", (params) => (params.owner_liveness ? {} : { in_flight: FLIGHT }))
        h.setEngine("recover", () => [])

        // Act
        const result = await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), {
            action: "proceed",
            paused: false,
            owners: [],
            dead_owner_requeued: [],
        })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick still proceeds when owner reconciliation fails", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)
        h.setEngine("recover", () => {
            throw new Error("engine down")
        })

        // Act
        const result = await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), { action: "proceed", paused: false })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick skips owner reconciliation while paused", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)
        h.setEngine("loop_preflight", () => ({ initialized: true, paused: true }))

        // Act
        const result = await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), { action: "paused", paused: true })
        assert.equal(
            h.engineCalls.some((call) => call.method === "recover"),
            false,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick sends no readings when the board status cannot be read", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("status", () => {
            throw new Error("board unreadable")
        })

        // Act
        const result = await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), {
            action: "proceed",
            paused: false,
            owners: [],
            dead_owner_requeued: [],
        })
        assert.equal(
            h.engineCalls.some((call) => call.method === "recover"),
            false,
        )
        assert.equal(
            h.logs.warn.some((line) => line.includes("could not read owner sessions")),
            true,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_recover carries owner readings to the engine tool call", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)

        // Act
        await h.tool("fleet_recover").execute({}, { sessionID: "ses_root" })

        // Assert
        const call = h.engineCalls.find((entry) => entry.method === "tool")
        const input = (call?.params as { input: Record<string, unknown> }).input
        assert.deepEqual(input.owner_liveness, EXPECTED_READINGS)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_status carries owner readings to the engine tool call", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)

        // Act
        await h.tool("fleet_status").execute({}, { sessionID: "ses_root" })

        // Assert
        const call = h.engineCalls.find((entry) => entry.method === "tool")
        const input = (call?.params as { input: Record<string, unknown> }).input
        assert.deepEqual(input.owner_liveness, EXPECTED_READINGS)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_model_recover reconciles owners after recovering models", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: "ses_root" })

        // Assert
        const body = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(body.action, "no-live-session")
        assert.deepEqual(body.dead_owner_requeued, ["T-1"])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_model_recover still reports recovery when owner reconciliation fails", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)
        h.setEngine("recover", () => {
            throw new Error("engine down")
        })

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: "ses_root" })

        // Assert
        const body = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(body.action, "no-live-session")
        assert.equal("dead_owner_requeued" in body, false)
    } finally {
        h.runCleanup()
        await flush()
    }
})
