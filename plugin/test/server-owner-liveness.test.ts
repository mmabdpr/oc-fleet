// Owner-session reconciliation collaboration tests: the plugin reads host
// sessions through the query port and hands claim-bound readings to the engine,
// which owns the dead-or-alive decision. The engine double removes released
// rows, as the real board does.
import assert from "node:assert/strict"
import test from "node:test"
import { ROOT, flush, harness, sessionInfo } from "./support/server-boundary.ts"

type Harness = Awaited<ReturnType<typeof harness>>
type Row = { id: string; owner_session: string | null; lease_until: string; attempts: number }
type Reading = { state: string; owner_session: string | null; lease_until: string | null; attempts: number }

const IDLE_AT = Date.UTC(2026, 0, 2, 3, 4, 5)
const LEASE = "2099-01-01T00:00:00Z"

const ROWS: Row[] = [
    { id: "T-1", owner_session: "ses_gone", lease_until: LEASE, attempts: 1 },
    { id: "T-2", owner_session: "ses_busy", lease_until: LEASE, attempts: 1 },
    { id: "T-3", owner_session: "ses_idle", lease_until: LEASE, attempts: 2 },
    { id: "T-4", owner_session: "ses_flaky", lease_until: LEASE, attempts: 1 },
    { id: "T-5", owner_session: null, lease_until: LEASE, attempts: 1 },
]

/** Installs host sessions and an engine whose recover removes missing-owner rows. */
function installOwners(h: Harness, rows: Row[] = ROWS.map((row) => ({ ...row }))): { rows: Row[]; recovers: number } {
    const board = { rows, recovers: 0 }
    h.behavior.get = async (sessionID: string) => {
        if (sessionID === "ses_gone") throw { _tag: "SessionNotFoundError", sessionID }
        if (sessionID === "ses_busy") return sessionInfo(sessionID, { time: { busy: 9 } })
        if (sessionID === "ses_idle") return sessionInfo(sessionID, { time: { idle: IDLE_AT } })
        if (sessionID === "ses_flaky") throw new Error("socket hang up")
        return sessionInfo(sessionID)
    }
    h.setEngine("status", () => ({ in_flight: board.rows.map((row) => ({ ...row })) }))
    h.setEngine("recover", (params) => {
        board.recovers += 1
        const readings = params.owner_liveness as Record<string, Reading>
        const released = board.rows.filter(
            (row) => readings[row.id]?.state === "missing" && readings[row.id]?.owner_session === row.owner_session,
        )
        board.rows = board.rows.filter((row) => !released.includes(row))
        return released.map((row) => ({
            id: row.id,
            status: row.attempts >= 2 ? "blocked" : "ready",
            cause: "dead_owner_requeued",
        }))
    })
    return board
}

const EXPECTED_READINGS = {
    "T-1": { state: "missing", owner_session: "ses_gone", lease_until: LEASE, attempts: 1 },
    "T-2": { state: "alive", owner_session: "ses_busy", lease_until: LEASE, attempts: 1 },
    "T-3": {
        state: "idle",
        idle_since: "2026-01-02T03:04:05.000Z",
        owner_session: "ses_idle",
        lease_until: LEASE,
        attempts: 2,
    },
    "T-4": { state: "unknown", owner_session: "ses_flaky", lease_until: LEASE, attempts: 1 },
    "T-5": { state: "unknown", owner_session: null, lease_until: LEASE, attempts: 1 },
}

const SETTLED_READINGS = Object.fromEntries(Object.entries(EXPECTED_READINGS).filter(([id]) => id !== "T-3"))

/** The reading the engine was last sent for a task, whichever recover call carried it. */
function sentReading(h: Harness, id: string): Reading | undefined {
    return h.engineCalls
        .filter((call) => call.method === "recover")
        .map((call) => (call.params.owner_liveness as Record<string, Reading>)[id])
        .find((reading) => reading !== undefined)
}

async function tickBody(h: Harness) {
    const result = await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })
    return JSON.parse(result.content) as {
        dead_owner_requeued: string[]
        owners: Array<{ id: string; liveness: string; disposition: string; owner_session: string | null }>
    }
}

test("fleet_tick sends claim-bound readings to the engine before recovery", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)

        // Act
        await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        const recovers = h.engineCalls.filter((call) => call.method === "recover")
        assert.deepEqual(
            recovers.map((call) => call.params),
            [
                { actor: "fleet-plugin", owner_liveness: SETTLED_READINGS },
                { actor: "fleet-plugin", owner_liveness: { "T-3": EXPECTED_READINGS["T-3"] } },
            ],
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick reports released tasks even though recovery removes their rows", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)

        // Act
        const body = await tickBody(h)

        // Assert
        assert.deepEqual(body.dead_owner_requeued, ["T-1"])
        assert.deepEqual(
            body.owners.map((owner) => [owner.id, owner.liveness, owner.disposition]),
            [
                ["T-1", "missing", "requeued"],
                ["T-2", "alive", "alive"],
                ["T-3", "idle", "idle"],
                ["T-4", "unknown", "unknown"],
                ["T-5", "unknown", "unknown"],
            ],
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick reports a task without an owner session as unknown instead of omitting it", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [{ id: "T-5", owner_session: null, lease_until: LEASE, attempts: 1 }])

        // Act
        const body = await tickBody(h)

        // Assert
        assert.deepEqual(body.owners, [
            { id: "T-5", owner_session: null, liveness: "unknown", idle_since: null, disposition: "unknown" },
        ])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick reports a task whose attempts are exhausted as blocked, not requeued", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [{ id: "T-7", owner_session: "ses_gone", lease_until: LEASE, attempts: 2 }])

        // Act
        const body = await tickBody(h)

        // Assert
        assert.equal(body.owners[0]?.disposition, "blocked")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick emits one task-correlated event per released task with its disposition", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [
            { id: "T-1", owner_session: "ses_gone", lease_until: LEASE, attempts: 1 },
            { id: "T-7", owner_session: "ses_gone", lease_until: LEASE, attempts: 2 },
        ])

        // Act
        await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })
        await flush()

        // Assert
        const events = h.pluginRecords
            .map((entry) => entry.record as { event?: string; task?: string; attrs?: { action?: string } })
            .filter((entry) => entry.event === "plugin.tick" && entry.attrs?.action?.startsWith("dead_owner"))
        assert.deepEqual(
            events.map((entry) => [entry.task, entry.attrs?.action]),
            [
                ["T-1", "dead_owner_requeued"],
                ["T-7", "dead_owner_blocked"],
            ],
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_recover emits the same task-correlated event as the tick", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)
        h.setEngine("tool", () => ({
            content: JSON.stringify([{ id: "T-1", status: "ready", cause: "dead_owner_requeued" }]),
        }))

        // Act
        await h.tool("fleet_recover").execute({}, { sessionID: "ses_root" })
        await flush()

        // Assert
        const events = h.pluginRecords
            .map((entry) => entry.record as { task?: string; attrs?: { action?: string } })
            .filter((entry) => entry.attrs?.action === "dead_owner_requeued")
        assert.deepEqual(
            events.map((entry) => entry.task),
            ["T-1"],
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

for (const [shape, reply] of [
    ["text", "not json"],
    ["object", '{"not":"a list"}'],
] as const) {
    test(`fleet_recover returns a ${shape} reply that is not a list of tasks unchanged`, async () => {
        // Arrange
        const h = await harness()
        try {
            installOwners(h)
            h.setEngine("tool", () => ({ content: reply }))

            // Act
            const result = await h.tool("fleet_recover").execute({}, { sessionID: "ses_root" })

            // Assert
            assert.equal(result.content, reply)
        } finally {
            h.runCleanup()
            await flush()
        }
    })
}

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
        assert.deepEqual(input.owner_liveness, SETTLED_READINGS)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_status stays read-only with a missing owner", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)

        // Act
        await h.tool("fleet_status").execute({}, { sessionID: "ses_root" })

        // Assert
        const methods = h.engineCalls.map((call) => call.method)
        assert.deepEqual(methods, ["status", "tool"])
        const call = h.engineCalls.find((entry) => entry.method === "tool")
        assert.deepEqual((call?.params as { input: Record<string, unknown> }).input.owner_liveness, EXPECTED_READINGS)
        assert.deepEqual(h.sessionCalls.update, [])
        assert.deepEqual(h.sessionCalls.remove, [])
        assert.deepEqual(h.sessionCalls.switchAgent, [])
        assert.deepEqual(h.storage.sets, [])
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
        const body = await tickBody(h)

        // Assert
        assert.deepEqual(body, { dead_owner_requeued: [], owners: [], action: "proceed", paused: false })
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

test("fleet_tick warns and still proceeds when owner reconciliation fails", async () => {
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
        assert.equal(
            h.logs.warn.some((line) => line.includes("owner reconciliation failed: engine down")),
            true,
        )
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

test("fleet_model_recover still reports recovery and warns when owner reconciliation fails", async () => {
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
        assert.equal(
            h.logs.warn.some((line) => line.includes("owner reconciliation failed")),
            true,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_recover tolerates an engine reply without content", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)
        h.setEngine("tool", () => ({}))

        // Act
        const result = await h.tool("fleet_recover").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.equal(result.content, "")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick admission reconciles owners before deciding, with one in-progress task and nothing else actionable", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [{ id: "T-1", owner_session: "ses_gone", lease_until: LEASE, attempts: 1 }])

        // Act
        await h.handlers().tick({ root: ROOT })

        // Assert
        const methods = h.engineCalls.map((call) => call.method)
        assert.ok(methods.indexOf("recover") >= 0)
        assert.ok(methods.indexOf("recover") < methods.indexOf("loop_decision"))
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("the next fleet_tick report keeps a task released at tick admission", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [{ id: "T-1", owner_session: "ses_gone", lease_until: LEASE, attempts: 1 }])
        await h.handlers().tick({ root: ROOT })

        // Act
        const body = await tickBody(h)

        // Assert
        assert.deepEqual(body.dead_owner_requeued, ["T-1"])
        assert.deepEqual(
            body.owners.map((owner) => [owner.id, owner.disposition]),
            [["T-1", "requeued"]],
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("a tick report merges admission releases with fresh readings and does not repeat them", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [
            { id: "T-1", owner_session: "ses_gone", lease_until: LEASE, attempts: 1 },
            { id: "T-2", owner_session: "ses_busy", lease_until: LEASE, attempts: 1 },
        ])
        await h.handlers().tick({ root: ROOT })

        // Act
        const body = await tickBody(h)

        // Assert
        assert.deepEqual(body.dead_owner_requeued, ["T-1"])
        assert.deepEqual(
            body.owners.map((owner) => [owner.id, owner.disposition]),
            [
                ["T-2", "alive"],
                ["T-1", "requeued"],
            ],
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("a tick report keeps an admission release when the later reconciliation fails", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [
            { id: "T-1", owner_session: "ses_gone", lease_until: LEASE, attempts: 1 },
            { id: "T-2", owner_session: "ses_busy", lease_until: LEASE, attempts: 1 },
        ])
        await h.handlers().tick({ root: ROOT })
        h.setEngine("recover", () => {
            throw new Error("engine offline")
        })

        // Act
        const body = await tickBody(h)

        // Assert
        assert.deepEqual(body.dead_owner_requeued, ["T-1"])
        assert.deepEqual(
            body.owners.map((owner) => owner.id),
            ["T-1", "T-2"],
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("an idle owner that resumed after the first lookup is sent as alive", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [{ id: "T-3", owner_session: "ses_idle", lease_until: LEASE, attempts: 1 }])
        let lookups = 0
        h.behavior.get = async (sessionID: string) => {
            if (sessionID !== "ses_idle") return sessionInfo(sessionID)
            lookups += 1
            return lookups === 1
                ? sessionInfo(sessionID, { time: { idle: IDLE_AT } })
                : sessionInfo(sessionID, { time: { busy: IDLE_AT + 1 } })
        }

        // Act
        await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.equal(sentReading(h, "T-3")?.state, "alive")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("an idle owner that is still idle since the same moment stays idle", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [{ id: "T-3", owner_session: "ses_idle", lease_until: LEASE, attempts: 1 }])

        // Act
        await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.equal(sentReading(h, "T-3")?.state, "idle")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("an owner that vanished between the two lookups is sent as missing", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [{ id: "T-3", owner_session: "ses_idle", lease_until: LEASE, attempts: 1 }])
        let lookups = 0
        h.behavior.get = async (sessionID: string) => {
            if (sessionID !== "ses_idle") return sessionInfo(sessionID)
            lookups += 1
            if (lookups > 1) throw { _tag: "SessionNotFoundError", sessionID }
            return sessionInfo(sessionID, { time: { idle: IDLE_AT } })
        }

        // Act
        await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.deepEqual(sentReading(h, "T-3"), {
            state: "missing",
            owner_session: "ses_idle",
            lease_until: LEASE,
            attempts: 1,
        })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("an idle owner's confirmed reading reaches the engine without waiting for a slow peer lookup", async () => {
    // Arrange
    const h = await harness()
    let release: () => void = () => undefined
    const gate = new Promise<void>((resolve) => {
        release = resolve
    })
    try {
        installOwners(h, [
            { id: "T-3", owner_session: "ses_idle", lease_until: LEASE, attempts: 1 },
            { id: "T-6", owner_session: "ses_slow", lease_until: LEASE, attempts: 1 },
        ])
        let slowLookups = 0
        const base = h.behavior.get
        h.behavior.get = async (sessionID: string) => {
            if (sessionID !== "ses_slow") return await base(sessionID)
            slowLookups += 1
            if (slowLookups > 1) await gate
            return sessionInfo(sessionID, { time: { idle: IDLE_AT } })
        }

        // Act
        const pending = h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })
        await flush(12)

        // Assert
        try {
            assert.equal(sentReading(h, "T-3")?.state, "idle")
            assert.equal(sentReading(h, "T-6"), undefined)
        } finally {
            release()
            await pending
        }
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("the next fleet_tick report keeps a task blocked at admission when nothing was requeued", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [{ id: "T-7", owner_session: "ses_gone", lease_until: LEASE, attempts: 2 }])
        await h.handlers().tick({ root: ROOT })

        // Act
        const body = await tickBody(h)

        // Assert
        assert.deepEqual(
            body.owners.map((owner) => [owner.id, owner.disposition]),
            [["T-7", "blocked"]],
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("the requeued list leaves out tasks the engine blocked", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [
            { id: "T-1", owner_session: "ses_gone", lease_until: LEASE, attempts: 1 },
            { id: "T-7", owner_session: "ses_gone", lease_until: LEASE, attempts: 2 },
        ])

        // Act
        const body = await tickBody(h)

        // Assert
        assert.deepEqual(body.dead_owner_requeued, ["T-1"])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick admission proceeds and keeps no report when reconciliation fails", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h)
        h.setEngine("recover", () => {
            throw new Error("engine offline")
        })

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("a release made at admission survives a poll that does not start the loop", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [{ id: "T-7", owner_session: "ses_gone", lease_until: LEASE, attempts: 2 }])
        h.setEngine("loop_decision", () => ({ action: "wait", reason: "no actionable board work" }))
        await h.handlers().tick({ root: ROOT })
        await h.handlers().tick({ root: ROOT })

        // Act
        const body = await tickBody(h)

        // Assert
        assert.deepEqual(
            body.owners.map((owner) => [owner.id, owner.disposition]),
            [["T-7", "blocked"]],
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("one idle owner's failed release keeps the other owner's release in the report and warns", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [
            { id: "T-3", owner_session: "ses_idle", lease_until: LEASE, attempts: 1 },
            { id: "T-8", owner_session: "ses_idle_two", lease_until: LEASE, attempts: 1 },
        ])
        const base = h.behavior.get
        h.behavior.get = async (sessionID: string) =>
            sessionID === "ses_idle_two" ? sessionInfo(sessionID, { time: { idle: IDLE_AT } }) : await base(sessionID)
        h.setEngine("recover", (params) => {
            const readings = params.owner_liveness as Record<string, Reading>
            if (readings["T-8"]) throw new Error("engine offline for T-8")
            return readings["T-3"] ? [{ id: "T-3", status: "ready", cause: "dead_owner_requeued" }] : []
        })

        // Act
        const body = await tickBody(h)

        // Assert
        assert.deepEqual(body.dead_owner_requeued, ["T-3"])
        assert.ok(h.logs.warn.some((line) => line.includes("owner release failed: engine offline for T-8")))
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("an archived owner restored and resumed during a slow peer lookup is not released", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [
            { id: "T-1", owner_session: "ses_archived", lease_until: LEASE, attempts: 1 },
            { id: "T-6", owner_session: "ses_peer", lease_until: LEASE, attempts: 1 },
        ])
        let archivedRestored = false
        let markArchivedRead: () => void = () => undefined
        const archivedRead = new Promise<void>((resolve) => {
            markArchivedRead = resolve
        })
        h.behavior.get = async (sessionID: string) => {
            if (sessionID === "ses_archived") {
                if (archivedRestored) {
                    return sessionInfo(sessionID, { time: { busy: IDLE_AT + 2 } })
                }
                markArchivedRead()
                return sessionInfo(sessionID, { time: { archived: 1 } })
            }
            if (sessionID === "ses_peer") {
                await archivedRead
                archivedRestored = true
                return sessionInfo(sessionID, { time: { busy: IDLE_AT + 1 } })
            }
            return sessionInfo(sessionID)
        }

        // Act
        const body = await tickBody(h)

        // Assert
        assert.equal(sentReading(h, "T-1")?.state, "alive")
        assert.deepEqual(body.dead_owner_requeued, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_recover returns the tasks released by idle-owner calls along with the engine reply", async () => {
    // Arrange
    const h = await harness()
    try {
        installOwners(h, [{ id: "T-3", owner_session: "ses_idle", lease_until: LEASE, attempts: 1 }])
        h.setEngine("tool", () => ({ content: JSON.stringify([{ id: "T-1", status: "ready" }]) }))
        h.setEngine("recover", () => [{ id: "T-3", status: "ready", cause: "dead_owner_requeued" }])

        // Act
        const result = await h.tool("fleet_recover").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), [
            { id: "T-1", status: "ready" },
            { id: "T-3", status: "ready", cause: "dead_owner_requeued" },
        ])
    } finally {
        h.runCleanup()
        await flush()
    }
})
