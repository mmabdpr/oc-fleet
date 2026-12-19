// RPC handler collaboration/contract tests: each handler is exercised through
// the narrow FleetServerRpcHandlers contract with a fake host and injected
// engine/logging ports.
import assert from "node:assert/strict"
import test from "node:test"
import { ENGINE_PROTOCOL, ENGINE_VERSION } from "../src/engine.ts"
import { LOOP_PARENT_KEY, LOOP_TITLE, loopParentKey, loopSessionKey } from "../src/loop-session.ts"
import { nodeFilesystem } from "../src/ports.ts"
import { loadPluginVersion } from "../src/version.ts"
import { ROOT, engineMethods, harness, sessionInfo } from "./support/server-boundary.ts"
import { readProjectConfig } from "../src/server.ts"
import { memoryFilesystem } from "./contracts/filesystem.ts"

const PLUGIN_VERSION = loadPluginVersion(nodeFilesystem)

// ---------------------------------------------------------------------------
// RPC handlers
// ---------------------------------------------------------------------------

test("ping returns engine metadata and logs start and end", async () => {
    const h = await harness()
    try {
        h.setEngine("ping", () => ({
            ok: true,
            root: "",
            initialized: true,
            version: "9.9.9",
            protocol: 12,
        }))
        const result = (await h.handlers().ping({ root: " /repo " })) as Record<string, unknown>
        assert.equal(result.root, ROOT)
        assert.equal(result.engine, "running")
        assert.equal(result.plugin_version, PLUGIN_VERSION)
        assert.equal(result.loading_log, `${ROOT}/.fleet/logs/loading.jsonl`)
        assert.deepEqual(
            h.loading.filter((entry) => entry.event.startsWith("rpc_ping")).map((entry) => entry.event),
            ["rpc_ping_start", "rpc_ping_end"],
        )
        assert.equal(h.loading.find((entry) => entry.event === "rpc_ping_end")?.data?.ok, true)
    } finally {
        h.runCleanup()
    }
})

test("ping reports engine failures and rejects requests without a root", async () => {
    const h = await harness()
    try {
        h.setEngine("ping", () => {
            throw "engine offline"
        })
        const result = (await h.handlers().ping({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.ok, false)
        assert.equal(result.engine, "engine offline")
        assert.equal(result.initialized, false)
        assert.equal(result.plugin_version, PLUGIN_VERSION)
        const end = h.loading.find((entry) => entry.event === "rpc_ping_end")
        assert.equal(end?.data?.ok, false)

        await assert.rejects(h.handlers().ping({}), /missing its project root/)
        await assert.rejects(h.handlers().ping({ root: "   " }), /missing its project root/)
        await assert.rejects(h.handlers().ping({ root: 42 }), /missing its project root/)
        await assert.rejects(h.handlers().ping(null), /missing its project root/)
    } finally {
        h.runCleanup()
    }
})

test("ensure returns the engine payload with the plugin version and rethrows failures", async () => {
    const h = await harness()
    try {
        h.setEngine("ensure", () => ({
            ok: true,
            root: ROOT,
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
            restarted: true,
        }))
        const result = (await h.handlers().ensure({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.plugin_version, PLUGIN_VERSION)
        assert.equal(result.restarted, true)
        assert.equal(result.loading_log, `${ROOT}/.fleet/logs/loading.jsonl`)

        h.setEngine("ensure", () => {
            throw "no engine"
        })
        await assert.rejects(h.handlers().ensure({ root: ROOT }), (error: unknown) => error === "no engine")
        const end = h.loading.findLast((entry) => entry.event === "ensure_end")
        assert.equal(end?.data?.ok, false)
    } finally {
        h.runCleanup()
    }
})

test("call logs an explicit plugin event", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const logged = await h.handlers().call({
            root: ROOT,
            method: "log",
            params: { event: "custom", method: "ping", value: 1 },
        })

        // Assert
        assert.deepEqual(logged, { result: { ok: true } })
        assert.ok(h.loading.some((entry) => entry.event === "custom" && entry.data?.method === "ping"))
    } finally {
        h.runCleanup()
    }
})

test("call logs a default plugin event when no event name is supplied", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const logged = (await h.handlers().call({ root: ROOT, method: "log" })) as { result: unknown }

        // Assert
        assert.deepEqual(logged, { result: { ok: true } })
        assert.ok(h.loading.some((entry) => entry.event === "plugin_event" && entry.data?.method === "log"))
    } finally {
        h.runCleanup()
    }
})

test("call ensure returns the engine payload with the plugin version", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("ensure", () => ({
            ok: true,
            root: ROOT,
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
            restarted: false,
        }))

        // Act
        const ensured = (await h.handlers().call({ root: ROOT, method: "ensure" })) as {
            result: Record<string, unknown>
        }

        // Assert
        assert.equal(ensured.result.plugin_version, PLUGIN_VERSION)
    } finally {
        h.runCleanup()
    }
})

test("call board returns the rows and logs the row count", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("board", () => ["a", "b"])

        // Act
        const rows = (await h.handlers().call({ root: ROOT, method: "board" })) as { result: unknown }

        // Assert
        assert.deepEqual(rows.result, ["a", "b"])
        assert.equal(h.loading.findLast((entry) => entry.event === "rpc_call_end")?.data?.rows, 2)
    } finally {
        h.runCleanup()
    }
})

test("call list returns the payload and logs row and count dimensions", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("list", () => ({ tasks: [1, 2, 3], counts: { doing: 1 } }))

        // Act
        const listed = (await h.handlers().call({
            root: ROOT,
            method: "list",
            params: { ready: true },
        })) as { result: unknown }

        // Assert
        assert.deepEqual(listed.result, { tasks: [1, 2, 3], counts: { doing: 1 } })
        const listEnd = h.loading.findLast((entry) => entry.event === "rpc_call_end")
        assert.equal(listEnd?.data?.rows, 3)
        assert.deepEqual(listEnd?.data?.counts, { doing: 1 })
    } finally {
        h.runCleanup()
    }
})

test("call counts omits dimensions for a non-board payload", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("counts", () => ({ tasks: "not-an-array", counts: 5 }))

        // Act
        await h.handlers().call({ root: ROOT, method: "counts" })

        // Assert
        const countEnd = h.loading.findLast((entry) => entry.event === "rpc_call_end")
        assert.equal(countEnd?.data?.rows, undefined)
        assert.equal(countEnd?.data?.counts, undefined)
    } finally {
        h.runCleanup()
    }
})

test("call passes a scalar result through without dimensions", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("scalar", () => 5)

        // Act
        const scalar = (await h.handlers().call({ root: ROOT, method: "scalar" })) as { result: unknown }

        // Assert
        assert.equal(scalar.result, 5)
        const scalarEnd = h.loading.findLast((entry) => entry.event === "rpc_call_end")
        assert.equal(scalarEnd?.data?.rows, undefined)
        assert.equal(scalarEnd?.data?.counts, undefined)
    } finally {
        h.runCleanup()
    }
})

test("call passes an empty result through without dimensions", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("empty", () => null)

        // Act
        const empty = (await h.handlers().call({ root: ROOT, method: "empty" })) as { result: unknown }

        // Assert
        assert.equal(empty.result, null)
        const emptyEnd = h.loading.findLast((entry) => entry.event === "rpc_call_end")
        assert.equal(emptyEnd?.data?.rows, undefined)
        assert.equal(emptyEnd?.data?.counts, undefined)
    } finally {
        h.runCleanup()
    }
})

test("call status attaches the plugin version and loading log", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("status", () => ({ initialized: true }))

        // Act
        const status = (await h.handlers().call({ root: ROOT, method: "status" })) as {
            result: Record<string, unknown>
        }

        // Assert
        assert.equal(status.result.plugin_version, PLUGIN_VERSION)
        assert.equal(status.result.loading_log, `${ROOT}/.fleet/logs/loading.jsonl`)
    } finally {
        h.runCleanup()
    }
})

test("call omits the session from the start log when the request has no params", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        await h.handlers().call({ root: ROOT, method: "status" })

        // Assert
        const start = h.loading.findLast((entry) => entry.event === "rpc_call_start")
        assert.equal(start?.data?.session, undefined)
    } finally {
        h.runCleanup()
    }
})

test("call omits the session from the start log when params carry none", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        await h.handlers().call({ root: ROOT, method: "status", params: { ready: true } })

        // Assert
        const start = h.loading.findLast((entry) => entry.event === "rpc_call_start")
        assert.equal(start?.data?.session, undefined)
    } finally {
        h.runCleanup()
    }
})

test("call forwards a session from params to the start log", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        await h.handlers().call({ root: ROOT, method: "status", params: { session: "ses_rpc" } })

        // Assert
        const start = h.loading.findLast((entry) => entry.event === "rpc_call_start")
        assert.equal(start?.data?.session, "ses_rpc")
    } finally {
        h.runCleanup()
    }
})

test("call passes a null status through unchanged", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("status", () => null)

        // Act
        const nullStatus = (await h.handlers().call({ root: ROOT, method: "status" })) as { result: unknown }

        // Assert
        assert.equal(nullStatus.result, null)
    } finally {
        h.runCleanup()
    }
})

test("call rethrows engine failures and logs them", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("explode", () => {
            throw { message: "board unavailable" }
        })

        // Act
        const call = h.handlers().call({ root: ROOT, method: "explode" })

        // Assert
        await assert.rejects(call, (error: unknown) => {
            return (error as { message?: string }).message === "board unavailable"
        })
        assert.equal(h.loading.findLast((entry) => entry.event === "rpc_call_end")?.data?.ok, false)
    } finally {
        h.runCleanup()
    }
})

test("pause and resume drive the loop engine and interrupt an owned session", async () => {
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { title: "Loop" })
        const paused = (await h.handlers().pause({ root: ROOT })) as Record<string, unknown>
        assert.deepEqual(paused, { paused: true, session: "ses_live" })
        assert.deepEqual(h.sessionCalls.interrupt, ["ses_live"])
        assert.ok(engineMethods(h).includes("loop_pause"))

        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { title: "Loop" })
        h.behavior.interrupt = async () => {
            throw new Error("interrupt denied")
        }
        const stillPaused = (await h.handlers().pause({ root: ROOT })) as Record<string, unknown>
        assert.deepEqual(stillPaused, { paused: true, session: "ses_live" })
        assert.match(h.logs.error.find((line) => line.includes("pause interrupt failed")) ?? "", /interrupt denied/)

        h.storage.values.clear()
        h.sessionCalls.interrupt.length = 0
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_live") throw new Error("session gone")
            return sessionInfo(sessionID)
        }
        const noSession = (await h.handlers().pause({ root: ROOT })) as Record<string, unknown>
        assert.deepEqual(noSession, { paused: true })
        assert.deepEqual(h.sessionCalls.interrupt, [])

        const resumed = await h.handlers().resume({ root: ROOT })
        assert.deepEqual(resumed, { paused: false })
        assert.ok(engineMethods(h).includes("loop_resume"))
    } finally {
        h.runCleanup()
    }
})

test("loop reports a live session with status detail and parent resolution", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live"
                ? sessionInfo("ses_live", { title: null, parentID: "ses_parent" })
                : sessionInfo(sessionID)
        h.setEngine("loop_status", () => ({
            paused: true,
            paused_reason: "maintenance",
            phase: "working",
            ticks: 5,
            waiting_for: "user",
            next_tick_at: "next",
            last_tick_at: "last",
        }))

        // Act
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.session, "ses_live")
        assert.equal(result.title, LOOP_TITLE)
        assert.equal(result.running, true)
        assert.equal(result.phase, "working")
        assert.equal(result.paused_reason, "maintenance")
        assert.equal(result.ticks, 5)
        assert.equal(result.waiting_for, "user")
        assert.equal(result.next_tick_at, "next")
        assert.equal(result.last_tick_at, "last")
        assert.equal(result.parent, "ses_parent")
        assert.deepEqual(h.sessionCalls.context, [])
    } finally {
        h.runCleanup()
    }
})

test("loop rejects when the live status query fails", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) => sessionInfo(sessionID)
        h.setEngine("loop_status", () => {
            throw new Error("status offline")
        })

        // Act
        const result = h.handlers().loop({ root: ROOT })

        // Assert
        await assert.rejects(result, /status offline/)
    } finally {
        h.runCleanup()
    }
})

test("loop degrades when every parent candidate lookup fails", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.setEngine("loop_status", () => ({ ticks: 4 }))
        h.behavior.storageGet = async (key) => {
            if (key === loopParentKey(ROOT) || key === LOOP_PARENT_KEY) throw new Error("storage offline")
            return h.storage.values.get(key)
        }
        h.behavior.get = async (sessionID) => sessionInfo(sessionID)

        // Act
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.parent, undefined)
        assert.equal(result.ticks, 4)
    } finally {
        h.runCleanup()
    }
})

test("pause stays successful when loop inspection fails after the pause is recorded", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) => sessionInfo(sessionID)
        h.setEngine("loop_status", () => {
            throw new Error("status offline")
        })

        // Act
        const paused = (await h.handlers().pause({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(paused, { paused: true })
        assert.match(
            h.logs.warn.find((line) => line.includes("cannot inspect loop state after pause")) ?? "",
            /status offline/,
        )
    } finally {
        h.runCleanup()
    }
})

test("loop returns status defaults when the engine reports a missing board by code", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_status", () => {
            throw Object.assign(new Error("no board at this root"), { code: "not_initialized" })
        })

        // Act
        const idle = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(idle, { paused: false, running: false, ticks: 0 })
    } finally {
        h.runCleanup()
    }
})

test("loop rejects an unrelated not-initialized error instead of showing defaults", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_status", () => {
            throw new Error("database not initialized; retry")
        })

        // Act
        const result = h.handlers().loop({ root: ROOT })

        // Assert
        await assert.rejects(result, /database not initialized; retry/)
    } finally {
        h.runCleanup()
    }
})

test("loop returns status defaults when the engine reports a missing board by message", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_status", () => {
            throw new Error(`fleet is not initialized at ${ROOT}`)
        })

        // Act
        const idle = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(idle, { paused: false, running: false, ticks: 0 })
    } finally {
        h.runCleanup()
    }
})

test("loop rejects a non-error engine failure instead of hiding it", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_status", () => {
            throw "engine offline"
        })

        // Act
        const result = h.handlers().loop({ root: ROOT })

        // Assert
        await assert.rejects(result, (error: unknown) => error === "engine offline")
    } finally {
        h.runCleanup()
    }
})

test("loop reports idle defaults when a live session has no status fields", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { title: null })
        h.setEngine("loop_status", () => ({}))

        // Act
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.session, "ses_live")
        assert.equal(result.title, LOOP_TITLE)
        assert.equal(result.phase, "idle")
        assert.equal(result.paused, false)
        assert.equal(result.ticks, 0)
        assert.equal(result.running, false)
    } finally {
        h.runCleanup()
    }
})

test("loop rejects with the actionable engine timeout instead of empty defaults", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_status", () => {
            throw new Error("oc-fleet engine timed out on loop_status after 10s; the engine was restarted, retry")
        })

        // Act
        const result = h.handlers().loop({ root: ROOT })

        // Assert
        await assert.rejects(
            result,
            /oc-fleet engine timed out on loop_status after 10s; the engine was restarted, retry/,
        )
        assert.equal(h.loading.findLast((entry) => entry.event === "loop_end")?.data?.ok, false)
    } finally {
        h.runCleanup()
    }
})

test("loop returns status defaults when no live session is tracked", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_status", () => ({ paused: true, paused_reason: "maintenance", ticks: 3 }))

        // Act
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(result, { paused: true, paused_reason: "maintenance", running: false, ticks: 3 })
    } finally {
        h.runCleanup()
    }
})

test("loop degrades to status defaults when a tracked session vanishes during inspection", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_vanishing")
        h.setEngine("loop_status", () => ({ paused: false, ticks: 1 }))
        let reads = 0
        h.behavior.get = async (sessionID) => {
            reads += 1
            if (reads > 1) throw new Error("session vanished")
            return sessionInfo(sessionID)
        }

        // Act
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.session, undefined)
        assert.equal(result.ticks, 1)
    } finally {
        h.runCleanup()
    }
})

test("loop ignores a tracked session owned by another project", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_other")
        h.setEngine("loop_status", () => ({ paused: false, ticks: 2 }))
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: "/other" } })

        // Act
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.session, undefined)
        assert.deepEqual(result, { paused: false, running: false, ticks: 2 })
    } finally {
        h.runCleanup()
    }
})

test("loop falls back to a paused status when a tracked session vanishes", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_vanishing")
        let reads = 0
        h.behavior.get = async (sessionID) => {
            reads += 1
            if (reads > 1) throw new Error("session vanished")
            return sessionInfo(sessionID)
        }
        h.setEngine("loop_status", () => ({ paused: true, paused_reason: "maintenance", ticks: 4 }))

        // Act
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.session, undefined)
        assert.equal(result.paused, true)
        assert.equal(result.paused_reason, "maintenance")
        assert.equal(result.ticks, 4)
    } finally {
        h.runCleanup()
    }
})

test("loop ignores a session that names itself as its parent", async () => {
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_self")
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { id: sessionID, parentID: sessionID })
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.session, "ses_self")
        assert.equal(result.parent, undefined)
    } finally {
        h.runCleanup()
    }
})

test("loop rejects through the RPC failure path when inspection itself throws", async () => {
    const h = await harness()
    try {
        h.host.storage.get = () => {
            throw new Error("storage unavailable")
        }
        await assert.rejects(h.handlers().loop({ root: ROOT }), /storage unavailable/)
        const end = h.loading.findLast((entry) => entry.event === "loop_end")
        assert.equal(end?.data?.ok, false)
        assert.match(String(end?.data?.error), /storage unavailable/)
    } finally {
        h.runCleanup()
    }
})

const ROUTED_AGENT_MODELS = {
    fleet: "provider-x/fleet-model",
    "fleet-loop": "provider-loop/loop-model#fast",
    worker: "provider-x/worker-model",
    verifier: "provider-x/verifier-model",
    scout: "provider-x/scout-model",
}

// Collaboration test: setupFleetServer applies the configuration through the
// narrow host agent port, which is the only writer of agent model state.
test("applies each configured agent model through the host agent transform", async () => {
    // Arrange
    const config = JSON.stringify({ agent_models: ROUTED_AGENT_MODELS })

    // Act
    const h = await harness({ config })
    try {
        // Assert
        assert.deepEqual(Object.fromEntries(h.agentModels), {
            fleet: { providerID: "provider-x", id: "fleet-model" },
            "fleet-loop": { providerID: "provider-loop", id: "loop-model", variant: "fast" },
            "fleet-worker": { providerID: "provider-x", id: "worker-model" },
            "fleet-verifier": { providerID: "provider-x", id: "verifier-model" },
            "fleet-scout": { providerID: "provider-x", id: "scout-model" },
        })
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: the tick handler is the server boundary that creates the
// loop session through the narrow session host port.
test("tick creates the loop session with the exact configured loop model", async () => {
    // Arrange
    const h = await harness({ config: JSON.stringify({ agent_models: ROUTED_AGENT_MODELS }) })
    try {
        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.deepEqual(h.sessionCalls.create[0]?.model, {
            providerID: "provider-loop",
            id: "loop-model",
            variant: "fast",
        })
    } finally {
        h.runCleanup()
        await h.flush()
    }
})

// Collaboration test: a missing role must fail the tick before any session is
// created, instead of silently falling back to the host default.
test("tick fails with a clear config error when the loop model is missing", async () => {
    // Arrange
    const h = await harness({
        config: JSON.stringify({ agent_models: { fleet: "provider-x/fleet-model" } }),
    })
    try {
        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /agent_models\["fleet-loop"\]/)
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
    }
})

test("reads the project fleet config through the filesystem port", () => {
    // Arrange
    const files = memoryFilesystem().filesystem
    const path = files.join("/repo", ".fleet", "config.json")
    files.mkdir(files.dirname(path))
    files.writeNew(path, '{"schema":1}')

    // Act
    const text = readProjectConfig(files, "/repo")

    // Assert
    assert.equal(text, '{"schema":1}')
})

test("returns undefined when the project fleet config is absent", () => {
    // Arrange
    const files = memoryFilesystem().filesystem

    // Act
    const text = readProjectConfig(files, "/repo")

    // Assert
    assert.equal(text, undefined)
})
