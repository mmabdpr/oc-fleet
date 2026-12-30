// Boundary kind (R-0003): collaboration tests for tick decision, compaction,
// rotation, maintenance, and lease orchestration through fake host, storage,
// engine, session, and lease ports; the real filesystem maintenance lease
// adapter cases are thin true external-boundary integration tests.
// Each tick path drives the real handler with a fake host, storage, engine,
// and session ports; decisions are scripted through the narrow engine port.
import { OpenCode, isAgentNotFoundError, type AgentNotFoundError } from "@opencode/client"
import assert from "node:assert/strict"
import {
    chmodSync,
    existsSync,
    lstatSync,
    mkdirSync,
    mkdtempSync,
    readdirSync,
    readFileSync,
    rmSync,
    symlinkSync,
    utimesSync,
    writeFileSync,
} from "node:fs"
import { tmpdir } from "node:os"
import { dirname, join } from "node:path"
import test from "node:test"
import {
    LOOP_TITLE,
    loopModelMarkerKey,
    loopParentKey,
    loopRoutingMarkerKey,
    loopSessionKey,
    sessionRef,
} from "../src/loop-session.ts"
import { nodeFilesystem } from "../src/ports.ts"
import type { PluginFilesystem } from "../src/ports.ts"
import { createFileMaintenanceLease } from "../src/server.ts"
import type { MaintenanceLease } from "../src/server.ts"
import {
    PARENT,
    ROOT,
    decisionSequence,
    deferred,
    engineMethods,
    flush,
    harness,
    loopInfo,
    memoryMaintenanceLease,
    sessionInfo,
} from "./support/server-boundary.ts"

// ---------------------------------------------------------------------------
// Tick decisions and loop session resolution (collaboration tests)
// ---------------------------------------------------------------------------

test("tick fails fast when preflight rejects or the board is not initialized", async () => {
    const h = await harness()
    try {
        h.setEngine("loop_preflight", () => {
            throw new Error("preflight offline")
        })
        const failed = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.deepEqual(failed, { started: false, reason: "preflight offline" })

        h.setEngine("loop_preflight", () => ({ initialized: false }))
        const uninitialized = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.deepEqual(uninitialized, { started: false, reason: "fleet board is not initialized" })

        h.setEngine("loop_preflight", () => ({ initialized: true }))
        h.setEngine("loop_decision", () => {
            throw new Error("decision offline")
        })
        const decisionFailure = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.deepEqual(decisionFailure, { started: false, reason: "decision offline" })

        h.setEngine("loop_decision", () => ({ action: "tick" }))
        h.setEngine("loop_preflight", () => {
            throw "plain failure"
        })
        const plain = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.deepEqual(plain, { started: false, reason: "plain failure" })
    } finally {
        h.runCleanup()
    }
})

test("tick re-reads the pause marker after the decision and does not prompt", async () => {
    // Arrange
    const h = await harness()
    let preflights = 0
    h.setEngine("loop_preflight", () => {
        preflights += 1
        return preflights === 1
            ? { initialized: true }
            : { initialized: true, paused: true, paused_reason: "maintenance" }
    })

    try {
        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(result, { started: false, reason: "fleet auto-ticks are paused: maintenance" })
        assert.equal(h.sessionCalls.prompt.length, 0)
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_decision").length, 1)
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_preflight").length, 2)
    } finally {
        h.runCleanup()
    }
})

test("tick refuses after the decision when the board disappears", async () => {
    // Arrange
    const h = await harness()
    let preflights = 0
    h.setEngine("loop_preflight", () => {
        preflights += 1
        return preflights === 1 ? { initialized: true } : { initialized: false }
    })
    try {
        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(result, { started: false, reason: "fleet board is not initialized" })
        assert.equal(h.sessionCalls.prompt.length, 0)
    } finally {
        h.runCleanup()
    }
})

test("tick fails when the second preflight rejects", async () => {
    // Arrange
    const h = await harness()
    let preflights = 0
    h.setEngine("loop_preflight", () => {
        preflights += 1
        if (preflights === 1) return { initialized: true }
        throw new Error("preflight offline")
    })
    try {
        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(result, { started: false, reason: "preflight offline" })
        assert.equal(h.sessionCalls.prompt.length, 0)
    } finally {
        h.runCleanup()
    }
})

test("tick fails when no loop parent exists", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.list = async () => ({ data: [] })

        // Act
        const parentless = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(parentless.started, false)
        assert.match(String(parentless.reason), /The Fleet loop must be a subagent of a foreground fleet agent session/)
    } finally {
        h.runCleanup()
    }
})

test("tick fails when the loop session cannot be created", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.list = async () => ({ data: [sessionInfo(PARENT)] })
        h.behavior.create = async () => {
            throw new Error("agent missing")
        }

        // Act
        const createFailed = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(createFailed.started, false)
        assert.match(
            String(createFailed.reason),
            /requires agent fleet-loop and a parent foreground fleet agent session: agent missing/,
        )
    } finally {
        h.runCleanup()
    }
})

test("tick archives a created parentless session before failing", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.create = async (input) => sessionInfo("ses_top", { parentID: null, agent: input.agent })

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /refusing to run a top-level loop/)
        // ensureLoopSession archives through ctx.session.update({archived:true}).
        assert.equal(h.sessionCalls.create.length, 1)
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [{ sessionID: "ses_top", archived: true }],
        )
        assert.ok(h.logs.error.some((line) => line.includes("without a parent") && !line.includes("ses_top")))
    } finally {
        h.runCleanup()
    }
})

test("tick compacts successfully before deciding again", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_decision", decisionSequence([{ action: "compact", reason: "full" }, { action: "tick" }]))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.deepEqual(h.sessionCalls.compact, ["ses_created"])
        assert.deepEqual(h.sessionCalls.wait, ["ses_created", "ses_created"])
        const decisions = h.engineCalls.filter((call) => call.method === "loop_decision")
        assert.equal(decisions.length, 2)
        assert.equal(decisions[0]?.params.compaction_failed, false)
        assert.equal(decisions[1]?.params.compaction_failed, false)
        assert.ok(h.logs.info.some((line) => line.includes("full-compacting")))
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick reports compaction failure to the next decision", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.compact = async () => {
            throw new Error("compact denied")
        }
        h.setEngine("loop_decision", decisionSequence([{ action: "compact" }, { action: "tick" }]))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.deepEqual(h.sessionCalls.compact, ["ses_created"])
        const decisions = h.engineCalls.filter((call) => call.method === "loop_decision")
        assert.equal(decisions[0]?.params.compaction_failed, false)
        assert.equal(decisions[1]?.params.compaction_failed, true)
        assert.ok(h.logs.error.some((line) => line.includes("loop compaction failed")))
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick gives up after four failed compaction decisions", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.compact = async () => {
            throw new Error("compact denied")
        }
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "still full" }))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(result, { started: false, reason: "still full" })
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_decision").length, 4)
        assert.equal(h.sessionCalls.compact.length, 4)
    } finally {
        h.runCleanup()
    }
})

test("tick rotates through a new loop session", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_decision", decisionSequence([{ action: "rotate", reason: "overflow" }, { action: "tick" }]))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.ok(engineMethods(h).includes("loop_reset"))
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true).map((entry) => entry.sessionID),
            ["ses_created"],
        )
        assert.deepEqual(h.sessionCalls.remove, [])
        assert.ok(h.logs.info.some((line) => line.includes("loop rotation: overflow")))
        assert.equal(h.sessionCalls.create.length, 2)
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: collaboration test between the tick handler and the session host port.
test("tick creates no replacement when the exhausted loop session cannot be archived", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.update = async () => {
            throw new Error("archive denied")
        }
        h.setEngine("loop_decision", decisionSequence([{ action: "rotate", reason: "overflow" }, { action: "tick" }]))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /cannot be archived.*archive denied/)
        assert.equal(h.sessionCalls.create.length, 1)
        assert.deepEqual(h.sessionCalls.remove, [])
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick surfaces an archive failure while replacing an orphan", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_orphan")
        h.behavior.get = async (sessionID) =>
            sessionInfo(sessionID, { parentID: null, agent: "fleet", title: LOOP_TITLE })
        h.behavior.update = async () => {
            throw new Error("archive denied")
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /cannot be archived; refusing to replace it: archive denied/)
        assert.equal(h.sessionCalls.create.length, 0)
    } finally {
        h.runCleanup()
    }
})

// Test kind: collaboration test between the tick RPC handler and PluginLog.
test("tick surfaces an uncaught decision read failure through the RPC handler", async () => {
    const h = await harness()
    try {
        h.setEngine("loop_decision", () => undefined)
        await assert.rejects(h.handlers().tick({ root: ROOT }), TypeError)
        assert.ok(
            h.pluginRecords.some(
                (entry) =>
                    (entry.record as { event?: string }).event === "plugin.rpc.call" &&
                    (entry.record as { attrs?: Record<string, unknown> }).attrs?.method === "tick" &&
                    (entry.record as { outcome?: string }).outcome === "error",
            ),
        )
    } finally {
        h.runCleanup()
    }
})

test("tick fails when the replacement session cannot be created after rotation", async () => {
    // Arrange
    const h = await harness()
    try {
        let creates = 0
        const created = loopInfo("ses_created", { parentID: PARENT })
        const get = h.behavior.get
        h.behavior.get = async (sessionID) => (sessionID === "ses_created" ? created : await get(sessionID))
        h.behavior.create = async (input) => {
            creates += 1
            if (creates > 1) throw new Error("create denied")
            return loopInfo("ses_created", { parentID: input.parentID })
        }
        h.setEngine("loop_decision", decisionSequence([{ action: "rotate" }, { action: "tick" }]))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /create denied/)
        assert.equal(h.sessionCalls.create.length, 2)
    } finally {
        h.runCleanup()
    }
})

test("tick treats wait decisions as backoff and reports the reason", async () => {
    const h = await harness()
    try {
        h.setEngine("loop_decision", () => ({ action: "wait", reason: "waiting", next_tick_at: "later" }))
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.deepEqual(result, { started: false, reason: "waiting" })
        assert.equal(h.sessionCalls.prompt.length, 0)

        h.setEngine("loop_decision", () => ({ action: "wait" }))
        const noReason = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.deepEqual(noReason, { started: false, reason: "loop decision failed" })
    } finally {
        h.runCleanup()
    }
})

test("tick feeds context usage and session observation into the decision", async () => {
    const h = await harness()
    try {
        h.behavior.context = async () => [
            { type: "user", text: "hello" },
            {
                type: "assistant",
                text: "",
                tokens: { input: 10, cache: { read: 5 }, output: 2, reasoning: 3 },
            },
        ]
        h.behavior.forms = async () => [{ title: "Approve" }, { title: "Second" }]
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { title: "Loop", time: { busy: 7, idle: 1 } })
        h.setEngine("loop_decision", () => ({ action: "wait", reason: "observe" }))
        await h.handlers().tick({ root: ROOT })
        const decision = h.engineCalls.find((call) => call.method === "loop_decision")
        assert.equal(decision?.params.context_tokens, 20)
        assert.deepEqual(decision?.params.session, {
            exists: true,
            busy: 7,
            idle: 1,
            pending_forms: 2,
            form_title: "Approve",
            last_message_type: "assistant",
            last_message_text: null,
        })

        // User messages are truncated to 200 characters.
        h.behavior.context = async () => [{ type: "user", text: "x".repeat(250) }]
        await h.handlers().tick({ root: ROOT })
        const userDecision = h.engineCalls.findLast((call) => call.method === "loop_decision")
        assert.equal((userDecision?.params.session as { last_message_text?: string }).last_message_text?.length, 200)

        // A token record without optional counters contributes zero usage.
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: {} }]
        await h.handlers().tick({ root: ROOT })
        const untrackedDecision = h.engineCalls.findLast((call) => call.method === "loop_decision")
        assert.equal(untrackedDecision?.params.context_tokens, 0)
    } finally {
        h.runCleanup()
    }
})

test("tick degrades when observation and context reads fail", async () => {
    const h = await harness()
    try {
        let calls = 0
        h.behavior.context = async () => {
            calls += 1
            if (calls % 2 === 1) throw new Error("context offline")
            return []
        }
        h.behavior.forms = async () => {
            throw new Error("forms offline")
        }
        h.behavior.get = async (sessionID) => sessionInfo(sessionID)
        h.setEngine("loop_decision", () => ({ action: "wait", reason: "degraded" }))
        await h.handlers().tick({ root: ROOT })
        const decision = h.engineCalls.find((call) => call.method === "loop_decision")
        assert.equal(decision?.params.context_tokens, null)
        const observed = decision?.params.session as Record<string, unknown>
        assert.equal(observed.pending_forms, 0)
        assert.equal(observed.exists, true)
        assert.ok(h.logs.warn.some((line) => line.includes("could not read loop context usage")))
        assert.ok(h.logs.warn.some((line) => line.includes("could not read loop forms")))
    } finally {
        h.runCleanup()
    }
})

test("tick compacts with unknown usage and tolerates unreadable messages", async () => {
    const h = await harness()
    try {
        h.behavior.context = async () => {
            throw new Error("context offline")
        }
        h.setEngine("loop_decision", decisionSequence([{ action: "compact", reason: "full" }, { action: "tick" }]))
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, true)
        assert.deepEqual(h.sessionCalls.compact, ["ses_created"])
        const first = h.engineCalls.find((call) => call.method === "loop_decision")
        assert.equal(first?.params.context_tokens, null)
        assert.ok(h.logs.warn.some((line) => line.includes("could not read loop messages")))
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick falls back to the orchestrator when an explicit parent is missing", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_missing") throw new Error("not found")
            return sessionInfo(sessionID)
        }
        h.behavior.list = async () => ({ data: [sessionInfo("ses_orchestrator", { title: "Orchestrator" })] })

        // Act
        await h.handlers().tick({ root: ROOT, parent: "ses_missing" })

        // Assert
        assert.equal(h.sessionCalls.create[0]?.parentID, "ses_orchestrator")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick falls back to the orchestrator when an explicit parent is not a root session", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.get = async (sessionID) =>
            sessionInfo(sessionID, { parentID: sessionID === "ses_child" ? "ses_root" : null })
        h.behavior.list = async () => ({ data: [sessionInfo("ses_orchestrator", { title: "Orchestrator" })] })

        // Act
        await h.handlers().tick({ root: "/other", parent: "ses_child" })

        // Assert
        assert.equal(h.sessionCalls.create[0]?.parentID, "ses_orchestrator")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick reports a failed success result without breaking the tick", async () => {
    const h = await harness()
    try {
        h.setEngine("loop_tick", () => {
            throw new Error("record offline")
        })
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, true)
        await flush()
        assert.match(h.logs.error.find((line) => line.includes("cannot record tick result")) ?? "", /record offline/)
    } finally {
        h.runCleanup()
    }
})

test("tick reports a context read failure before observation", async () => {
    const h = await harness()
    try {
        h.behavior.context = async () => {
            throw new Error("context offline")
        }
        h.behavior.get = async () => {
            throw new Error("session offline")
        }
        h.setEngine("loop_decision", () => ({ action: "wait", reason: "degraded" }))
        await h.handlers().tick({ root: ROOT })
        const decision = h.engineCalls.find((call) => call.method === "loop_decision")
        assert.equal(decision?.params.context_tokens, null)
        assert.deepEqual(decision?.params.session, { exists: false })
        assert.ok(h.logs.warn.some((line) => line.includes("could not inspect loop session")))
    } finally {
        h.runCleanup()
    }
})

test("tick logs the loop session inspection failure without the raw session id", async () => {
    const h = await harness()
    try {
        const requested: string[] = []
        h.behavior.get = async (sessionID) => {
            requested.push(sessionID)
            throw new Error(`unknown session: ${sessionID}`)
        }
        h.setEngine("loop_decision", () => ({ action: "wait", reason: "degraded" }))
        await h.handlers().tick({ root: ROOT })
        const logged = [...h.logs.warn, ...h.logs.error].join("\n")
        assert.ok(requested.length > 0)
        assert.match(logged, /could not inspect loop session: unknown session: [0-9a-f]{12}/)
        assert.ok(requested.every((id) => !logged.includes(id)))
    } finally {
        h.runCleanup()
    }
})

test("tick records admission failure and survives a failed failure report", async () => {
    const h = await harness()
    try {
        h.behavior.prompt = async () => {
            throw new Error("queue full")
        }
        h.setEngine("loop_tick", () => {
            throw new Error("tick record offline")
        })
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.deepEqual(result, { started: false, reason: "tick admission failed" })
        assert.match(h.logs.error.find((line) => line.includes("tick admission failed")) ?? "", /queue full/)
        assert.match(
            h.logs.error.find((line) => line.includes("cannot record tick failure")) ?? "",
            /tick record offline/,
        )

        // The tick lock is released, so a subsequent tick can start again.
        h.behavior.prompt = async () => undefined
        h.setEngine("loop_tick", () => ({ ok: true }))
        const retry = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(retry.started, true)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick records wait success and failure asynchronously", async () => {
    const h = await harness()
    try {
        const waited = deferred<void>()
        let first = true
        h.behavior.wait = async () => {
            if (first) {
                first = false
                return await waited.promise
            }
            throw new Error("wait failed")
        }
        const firstTick = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(firstTick.started, true)
        const secondTick = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.deepEqual(secondTick, { started: false, reason: "a fleet tick is already running" })
        waited.resolve()
        await flush()

        h.setEngine("loop_tick", () => {
            throw new Error("record offline")
        })
        const failedTick = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(failedTick.started, true)
        await flush()
        assert.match(h.logs.error.find((line) => line.includes("tick failed")) ?? "", /wait failed/)
        assert.ok(h.logs.error.some((line) => line.includes("cannot record tick failure")))
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("background timer claims per root and logs tick loop failures", async () => {
    const h = await harness()
    try {
        h.setEngine("loop_ticker", (params) => (params.action === "claim" ? true : undefined))
        h.setEngine("loop_decision", () => undefined)
        h.interval()
        await flush()
        assert.match(h.logs.error.find((line) => line.includes("tick loop")) ?? "", /Cannot read properties/)

        h.setEngine("loop_ticker", () => false)
        const before = h.engineCalls.filter((call) => call.method === "loop_preflight").length
        h.interval()
        await flush()
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_preflight").length, before)
    } finally {
        h.runCleanup()
    }
})

test("ticker claim and release failures are logged without breaking ticks", async () => {
    const h = await harness()
    try {
        h.setEngine("loop_ticker", (params) => {
            if (params.action === "claim") throw new Error("claim offline")
            throw new Error("release offline")
        })
        h.interval()
        await flush()
        assert.match(h.logs.warn.find((line) => line.includes("cannot claim ticker lease")) ?? "", /claim offline/)
        h.runCleanup()
        await flush()
        assert.match(h.logs.warn.find((line) => line.includes("cannot release ticker lease")) ?? "", /release offline/)
    } finally {
        h.runCleanup()
    }
})

test("tick forgets invalid live sessions and creates a replacement", async () => {
    // Arrange
    const gone = await harness()
    try {
        gone.storage.values.set(loopSessionKey(ROOT), "ses_live")
        gone.behavior.get = async (sessionID) => {
            if (sessionID === "ses_live") throw { _tag: "SessionNotFoundError", sessionID }
            return sessionInfo(sessionID)
        }

        // Act
        const result = (await gone.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.ok(gone.sessionCalls.create.length > 0)
    } finally {
        gone.runCleanup()
        await flush()
    }
})

test("tick archives an orphan live session and creates a replacement", async () => {
    // Arrange
    const orphan = await harness()
    try {
        orphan.storage.values.set(loopSessionKey(ROOT), "ses_orphan")
        orphan.behavior.get = async (sessionID) =>
            sessionInfo(sessionID, { parentID: null, agent: "fleet", title: LOOP_TITLE })

        // Act
        const result = (await orphan.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.ok(orphan.sessionCalls.update.some((entry) => entry.sessionID === "ses_orphan" && entry.archived))
        assert.ok(orphan.sessionCalls.create.length > 0)
    } finally {
        orphan.runCleanup()
        await flush()
    }
})

const adoptionPlacementFailures: Array<{
    name: string
    place: () => unknown
    reason: RegExp
}> = [
    {
        name: "refused",
        place: () => ({ action: "refused", generation: 2 }),
        reason: /ses_orphan could not be adopted/,
    },
    {
        name: "throwing",
        place: () => {
            throw new Error("engine offline")
        },
        reason: /ses_orphan could not be adopted: .*engine offline/,
    },
    {
        name: "missing reply",
        place: () => undefined,
        reason: /ses_orphan could not be adopted: .*no reply/,
    },
]

for (const entry of adoptionPlacementFailures) {
    test(`tick fails adoption before tracking when placement is ${entry.name}`, async () => {
        // Arrange
        const h = await harness()
        try {
            const get = h.behavior.get
            h.behavior.get = async (sessionID) =>
                sessionID === "ses_orphan" ? loopInfo("ses_orphan") : await get(sessionID)
            h.behavior.list = async () => ({ data: [sessionInfo(PARENT), loopInfo("ses_orphan")] })
            h.setEngine("loop_place", entry.place)

            // Act
            const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

            // Assert
            assert.equal(result.started, false)
            assert.match(String(result.reason), entry.reason)
            assert.equal(h.storage.values.get(loopSessionKey(ROOT)), undefined)
            assert.deepEqual(h.storage.sets, [])
            assert.deepEqual(h.sessionCalls.create, [])
            assert.equal(h.engineCalls.filter((call) => call.method === "loop_place").length, 1)
            assert.equal(
                h.engineCalls.some((call) => call.method === "loop_create_reserve"),
                false,
            )
        } finally {
            h.runCleanup()
            await flush()
        }
    })
}

test("tick retries adoption on the next tick after a refused placement without creating a duplicate", async () => {
    // Arrange
    const h = await harness()
    try {
        const get = h.behavior.get
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_orphan" ? loopInfo("ses_orphan") : await get(sessionID)
        h.behavior.list = async () => ({ data: [sessionInfo(PARENT), loopInfo("ses_orphan")] })
        let placements = 0
        h.setEngine("loop_place", () => {
            placements += 1
            return placements === 1 ? { action: "refused", generation: 2 } : { action: "placed", generation: 2 }
        })
        const first = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        if (first.started !== false) throw new Error("setup: first tick did not fail adoption")

        // Act
        const second = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(second.started, true)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_orphan")
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_place").length, 2)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick keeps a live session that becomes transiently unreadable and creates nothing", async () => {
    const h = await harness()
    try {
        const startLoop = async () => {
            const first = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
            if (first.started !== true) throw new Error("setup: the loop did not start")
            await flush()
        }
        await startLoop()

        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_created") throw new Error("session vanished")
            return sessionInfo(sessionID)
        }

        // Act
        const second = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(second.started, false)
        assert.match(String(second.reason), /cannot verify an existing Fleet loop/)
        assert.equal(h.sessionCalls.create.length, 1)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick reuses a persisted scoped loop session without creating a replacement", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_stored")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.ok(h.sessionCalls.wait.includes("ses_stored"))
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_stored")
        assert.ok(
            h.engineCalls.some(
                (call) =>
                    call.method === "loop_place" && (call.params as { session?: string }).session === "ses_stored",
            ),
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick creates and persists a loop session on a scoped tracking miss using only current storage keys", async () => {
    // Arrange
    const h = await harness()
    try {
        const reads: string[] = []
        h.behavior.storageGet = async (key) => {
            reads.push(key)
            return h.storage.values.get(key)
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.deepEqual([...new Set(reads)], [loopSessionKey(ROOT)])
        assert.deepEqual(
            [...new Set(h.storage.sets.map(([key]) => key))],
            [loopSessionKey(ROOT), loopParentKey(ROOT), loopModelMarkerKey(ROOT), loopRoutingMarkerKey(ROOT)],
        )
        assert.deepEqual(h.storage.removes, [])
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
        assert.equal(h.sessionCalls.create.length, 1)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick ignores a persisted scoped loop session from another project", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_other")
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: "/other" } })

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.ok(h.sessionCalls.create.length > 0)
        assert.ok(!h.storage.sets.some(([, value]) => value === "ses_other"))
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick adopts a live prior placement with no scoped tracking", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_candidate_read", () => ({
            candidate: null,
            placement: "ses_prior",
            generation: 5,
            quota_stop: null,
        }))
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_prior" ? loopInfo("ses_prior") : sessionInfo(sessionID)

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.equal(result.session, "ses_prior")
        assert.deepEqual(h.sessionCalls.create, [])
        assert.ok(h.sessionCalls.wait.includes("ses_prior"))
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [],
        )
        assert.ok(
            h.engineCalls.some(
                (call) => call.method === "loop_place" && (call.params as { session?: string }).session === "ses_prior",
            ),
        )
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_prior")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick adopts an unarchived host-listed loop that uses the loop agent", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.list = async () => ({
            data: [sessionInfo(PARENT), loopInfo("ses_prior", { title: "Old loop" })],
        })

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.equal(result.session, "ses_prior")
        assert.deepEqual(h.sessionCalls.create, [])
        assert.ok(h.sessionCalls.wait.includes("ses_prior"))
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [],
        )
        assert.ok(
            h.engineCalls.some(
                (call) => call.method === "loop_place" && (call.params as { session?: string }).session === "ses_prior",
            ),
        )
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_prior")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick adopts an unarchived host-listed loop that uses the canonical title", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.list = async () => ({
            data: [
                sessionInfo(PARENT),
                sessionInfo("ses_titled", { parentID: PARENT, agent: "fleet", title: LOOP_TITLE }),
            ],
        })

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.equal(result.session, "ses_titled")
        assert.deepEqual(h.sessionCalls.create, [])
        assert.ok(h.sessionCalls.wait.includes("ses_titled"))
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [],
        )
        assert.ok(
            h.engineCalls.some(
                (call) =>
                    call.method === "loop_place" && (call.params as { session?: string }).session === "ses_titled",
            ),
        )
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_titled")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick adopts a live loop found only on a later host session page", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.list = async (input) => {
            if (input.cursor === undefined) {
                return { data: [sessionInfo(PARENT)], cursor: { next: "page-2" } }
            }
            if (input.cursor === "page-2") {
                return { data: [loopInfo("ses_page_two", { title: "Old loop" })], cursor: {} }
            }
            throw new Error(`unexpected cursor ${input.cursor}`)
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT, parent: PARENT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.equal(result.session, "ses_page_two")
        assert.deepEqual(h.sessionCalls.list, [
            { directory: ROOT, archived: false },
            { directory: ROOT, archived: false, cursor: "page-2" },
        ])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.ok(h.sessionCalls.wait.includes("ses_page_two"))
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [],
        )
        assert.ok(
            h.engineCalls.some(
                (call) =>
                    call.method === "loop_place" && (call.params as { session?: string }).session === "ses_page_two",
            ),
        )
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_page_two")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick refuses to create a Fleet loop when a later host session page fails", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.list = async (input) => {
            if (input.cursor === undefined) {
                return { data: [], cursor: { next: "page-2" } }
            }
            throw new Error("page two offline")
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT, parent: PARENT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /cannot list sessions for this project.*page two offline/)
        assert.deepEqual(h.sessionCalls.list, [
            { directory: ROOT, archived: false },
            { directory: ROOT, archived: false, cursor: "page-2" },
        ])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [],
        )
        assert.deepEqual(
            engineMethods(h).filter((method) => /^loop_create_|^loop_place$|^loop_fence$/.test(method)),
            [],
        )
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), undefined)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick refuses to create a Fleet loop when the host session list repeats a continuation cursor", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.list = async () => ({ data: [], cursor: { next: "repeat-cursor" } })

        // Act
        const result = (await h.handlers().tick({ root: ROOT, parent: PARENT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /cannot list sessions for this project.*repeated a continuation cursor/)
        assert.deepEqual(h.sessionCalls.list, [
            { directory: ROOT, archived: false },
            { directory: ROOT, archived: false, cursor: "repeat-cursor" },
        ])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [],
        )
        assert.deepEqual(
            engineMethods(h).filter((method) => /^loop_create_|^loop_place$|^loop_fence$/.test(method)),
            [],
        )
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), undefined)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick creates exactly one Fleet loop after clean host session page exhaustion", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.list = async (input) => {
            if (input.cursor === undefined) {
                return { data: [], cursor: { next: "page-2" } }
            }
            if (input.cursor === "page-2") {
                return { data: [], cursor: {} }
            }
            throw new Error(`unexpected cursor ${input.cursor}`)
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT, parent: PARENT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.deepEqual(h.sessionCalls.list, [
            { directory: ROOT, archived: false },
            { directory: ROOT, archived: false, cursor: "page-2" },
            { directory: ROOT, archived: false },
            { directory: ROOT, archived: false, cursor: "page-2" },
        ])
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_create_reserve").length, 1)
        assert.equal(h.sessionCalls.create.length, 1)
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick refuses to create when a new lease owner places a Fleet loop between host session pages", async () => {
    // Arrange
    const h = await harness()
    try {
        const state = {
            owner: "ticker-owner",
            generation: 2,
            pending: null as string | null,
            placement: null as string | null,
        }
        h.setEngine("loop_candidate_read", () => ({
            candidate: null,
            placement: state.placement,
            generation: state.generation,
            quota_stop: null,
        }))
        h.setEngine("loop_create_reserve", (params) => {
            if (params.owner !== state.owner || params.generation !== state.generation || state.pending !== null) {
                return { action: "stale", generation: state.generation, pending: state.pending }
            }
            return { action: "stale", generation: state.generation, pending: state.pending }
        })
        const get = h.behavior.get
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_successor" ? loopInfo("ses_successor") : await get(sessionID)
        h.behavior.list = async (input) => {
            if (input.cursor === undefined) {
                return { data: [sessionInfo(PARENT)], cursor: { next: "page-2" } }
            }
            if (input.cursor === "page-2") {
                // A successor took over the lease and completed create, resolve, and
                // placement while this stale scan was past the newest host page.
                state.owner = "successor-owner"
                state.generation = 4
                state.pending = null
                state.placement = "ses_successor"
                return { data: [], cursor: {} }
            }
            throw new Error(`unexpected cursor ${input.cursor}`)
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT, parent: PARENT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /live Fleet loop already exists.*ses_successor/)
        assert.deepEqual(h.sessionCalls.list, [
            { directory: ROOT, archived: false },
            { directory: ROOT, archived: false, cursor: "page-2" },
            { directory: ROOT, archived: false },
            { directory: ROOT, archived: false, cursor: "page-2" },
        ])
        assert.deepEqual(
            h.engineCalls.filter((call) => call.method === "loop_create_reserve"),
            [],
        )
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(
            engineMethods(h).filter((method) => /^loop_create_|^loop_place$|^loop_fence$/.test(method)),
            [],
        )
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [],
        )
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), undefined)
        assert.equal(state.placement, "ses_successor")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick creates a Fleet loop when the prior placement is archived", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_candidate_read", () => ({
            candidate: null,
            placement: "ses_prior",
            generation: 5,
            quota_stop: null,
        }))
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_prior" ? loopInfo("ses_prior", { time: { archived: 11 } }) : sessionInfo(sessionID)
        h.behavior.list = async () => ({
            data: [sessionInfo(PARENT), loopInfo("ses_prior", { time: { archived: 11 } })],
        })

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.equal(h.sessionCalls.create.length, 1)
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [],
        )
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick creates a Fleet loop when the prior placement is missing from the host", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_candidate_read", () => ({
            candidate: null,
            placement: "ses_prior",
            generation: 5,
            quota_stop: null,
        }))
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_prior") throw { _tag: "SessionNotFoundError", sessionID }
            return sessionInfo(sessionID)
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.equal(h.sessionCalls.create.length, 1)
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [],
        )
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick creates a Fleet loop when the prior placement belongs to another workspace", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_candidate_read", () => ({
            candidate: null,
            placement: "ses_prior",
            generation: 5,
            quota_stop: null,
        }))
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_prior"
                ? loopInfo("ses_prior", { location: { directory: "/other" } })
                : sessionInfo(sessionID)
        h.behavior.list = async () => ({
            data: [sessionInfo(PARENT), loopInfo("ses_prior", { location: { directory: "/other" } })],
        })

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.equal(h.sessionCalls.create.length, 1)
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [],
        )
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick refuses to create a Fleet loop when the placement probe fails", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_candidate_read", () => {
            throw new Error("engine probe offline")
        })

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /cannot verify that no other Fleet loop is live.*engine probe offline/)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [],
        )
        assert.deepEqual(
            engineMethods(h).filter((method) => /^loop_create_|^loop_place$|^loop_fence$/.test(method)),
            [],
        )
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), undefined)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick refuses to create a Fleet loop when the placement lookup fails", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_candidate_read", () => ({
            candidate: null,
            placement: "ses_prior",
            generation: 5,
            quota_stop: null,
        }))
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_prior") throw new Error("host lookup offline")
            return sessionInfo(sessionID)
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /cannot verify the existing loop placement.*host lookup offline/)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [],
        )
        assert.deepEqual(
            engineMethods(h).filter((method) => /^loop_create_|^loop_place$|^loop_fence$/.test(method)),
            [],
        )
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), undefined)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick refuses to create a Fleet loop when the host session list probe fails", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.list = async () => {
            throw new Error("session list offline")
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT, parent: PARENT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /cannot list sessions for this project.*session list offline/)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [],
        )
        assert.deepEqual(
            engineMethods(h).filter((method) => /^loop_create_|^loop_place$|^loop_fence$/.test(method)),
            [],
        )
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), undefined)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("reload cleanup keeps a placed candidate without archiving it", async () => {
    // Arrange
    const h = await harness()
    try {
        const state: { candidate: string | null; placement: string | null; generation: number } = {
            candidate: "ses_placed",
            placement: "ses_placed",
            generation: 4,
        }
        h.setEngine("loop_candidate_read", () => ({
            candidate: state.candidate,
            placement: state.placement,
            generation: state.generation,
            quota_stop: null,
        }))
        h.setEngine("loop_candidate_clear", (params) => {
            if (params.generation !== state.generation) return { action: "stale", generation: state.generation }
            if (!state.candidate) return { action: "none", generation: state.generation }
            state.candidate = null
            state.generation += 1
            return { action: "cleared", generation: state.generation }
        })
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_placed" ? loopInfo("ses_placed") : sessionInfo(sessionID)

        // Act
        h.interval()
        await flush(20)

        // Assert
        assert.equal(state.candidate, null)
        assert.equal(state.placement, "ses_placed")
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.archived === true),
            [],
        )
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(engineMethods(h).includes("loop_create_reserve"), false)
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_candidate_clear").length, 1)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick tolerates denied host storage", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.storageGet = async () => {
            throw new Error("storage offline")
        }
        h.behavior.storageSet = async () => {
            throw new Error("storage offline")
        }
        h.behavior.storageRemove = async () => {
            throw new Error("storage offline")
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /storage offline/)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick refuses to replace an orphan without a parent", async () => {
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_orphan")
        h.behavior.get = async (sessionID) =>
            sessionInfo(sessionID, { parentID: null, agent: "fleet", title: LOOP_TITLE })
        h.behavior.list = async () => ({ data: [] })
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, false)
        assert.match(String(result.reason), /The Fleet loop must be a subagent of a foreground fleet agent session/)
        assert.deepEqual(h.sessionCalls.update.filter((entry) => entry.archived).length, 0)
    } finally {
        h.runCleanup()
    }
})

async function staleLoopHarness() {
    const h = await harness()
    h.storage.values.set(loopSessionKey(ROOT), "ses_stale")
    h.behavior.get = async (sessionID) => loopInfo(sessionID, { agent: "fleet", title: "old" })
    return h
}

test("tick reports a failed loop agent switch with agent guidance", async () => {
    // Arrange
    const h = await staleLoopHarness()
    h.behavior.switchAgent = async () => {
        throw new Error("agent not installed")
    }
    h.behavior.getAgent = async () => {
        throw missingAgentError
    }
    try {
        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /Loop session cannot use agent fleet-loop: agent not installed/)
        assert.match(String(result.reason), /Install agents\/fleet-loop\.md/)
        assert.doesNotMatch(String(result.reason), /ses_stale/)
    } finally {
        h.runCleanup()
    }
})

test("a failed loop agent switch with the agent installed gives no install step", async () => {
    // Arrange
    const h = await staleLoopHarness()
    h.behavior.switchAgent = async () => {
        throw new Error("host busy")
    }
    try {
        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.reason, "Loop session cannot use agent fleet-loop: host busy.")
    } finally {
        h.runCleanup()
    }
})

test("tick reports a failed loop title update", async () => {
    // Arrange
    const h = await staleLoopHarness()
    h.behavior.switchAgent = async () => undefined
    h.behavior.update = async () => {
        throw new Error("title denied")
    }
    try {
        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /title denied/)
    } finally {
        h.runCleanup()
    }
})

test("tick starts after migrating a stale loop session", async () => {
    // Arrange
    const h = await staleLoopHarness()
    h.behavior.switchAgent = async () => undefined
    h.behavior.update = async () => undefined
    try {
        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.ok(h.sessionCalls.update.some((entry) => entry.title === LOOP_TITLE))
    } finally {
        h.runCleanup()
    }
})

test("tick resolves a validated explicit parent", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID)
        h.behavior.list = async () => ({ data: [sessionInfo("ses_orchestrator", { title: "Orchestrator" })] })

        // Act
        const explicit = (await h.handlers().tick({ root: ROOT, parent: "ses_explicit" })) as Record<string, unknown>

        // Assert
        assert.equal(explicit.started, true)
        assert.equal(h.sessionCalls.create[0]?.parentID, "ses_explicit")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick falls back to the orchestrator when no explicit parent is given", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID)
        h.behavior.list = async () => ({ data: [sessionInfo("ses_orchestrator", { title: "Orchestrator" })] })

        // Act
        const indifferent = (await h.handlers().tick({ root: "/other" })) as Record<string, unknown>

        // Assert
        assert.equal(indifferent.started, true)
        assert.equal(h.sessionCalls.create[0]?.parentID, "ses_orchestrator")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick retries the orchestrator list without a parent filter", async () => {
    const h = await harness()
    try {
        let calls = 0
        h.behavior.list = async () => {
            calls += 1
            if (calls === 1) return { data: [] }
            return { data: [sessionInfo("ses_root", { agent: "fleet", title: "Root" })] }
        }
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, true)
        assert.equal(h.sessionCalls.list.length, 3)
        assert.deepEqual(h.sessionCalls.list[0], { directory: ROOT, archived: false })
        assert.deepEqual(h.sessionCalls.list[1], {
            directory: ROOT,
            parentID: null,
            archived: false,
        })
        assert.deepEqual(h.sessionCalls.list[2], { directory: ROOT, archived: false })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick reports session list failures as a blocked create without creating a loop", async () => {
    const h = await harness()
    try {
        h.behavior.list = async () => {
            throw new Error("list offline")
        }
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, false)
        assert.match(String(result.reason), /list offline/)
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
    }
})

test("tick rotation removes the retired session's scoped tracking key even when reset fails", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.setEngine("loop_reset", () => {
            throw new Error("reset offline")
        })
        h.setEngine("loop_decision", decisionSequence([{ action: "rotate" }, { action: "tick" }]))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.deepEqual(h.storage.removes, [loopSessionKey(ROOT)])
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick tolerates session removal failure during rotation", async () => {
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.remove = async () => {
            throw new Error("remove denied")
        }
        h.setEngine("loop_decision", decisionSequence([{ action: "rotate" }, { action: "tick" }]))
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, true)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick refuses admission while paused and reports the pause reason", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_preflight", () => ({
            initialized: true,
            paused: true,
            paused_reason: "maintenance",
        }))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(result, { started: false, reason: "fleet auto-ticks are paused: maintenance" })
        assert.deepEqual(h.sessionCalls.prompt, [])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_decision"),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

test("tick refuses admission while paused without a reason", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_preflight", () => ({ initialized: true, paused: true }))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(result, { started: false, reason: "fleet auto-ticks are paused" })
        assert.deepEqual(h.sessionCalls.prompt, [])
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
    }
})

test("forced tick bypasses the paused admission guard", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_preflight", () => ({
            initialized: true,
            paused: true,
            paused_reason: "maintenance",
        }))

        // Act
        const result = (await h.handlers().tick({ root: ROOT, force: true })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.deepEqual(h.sessionCalls.prompt, [
            { sessionID: "ses_created", text: "fleet tick (forced)", delivery: "queue" },
        ])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("background timer does not prompt while the engine is paused", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_preflight", () => ({
            initialized: true,
            paused: true,
            paused_reason: "maintenance",
        }))

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.prompt, [])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_decision"),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

test("resume admits exactly one normal tick after the pause is cleared", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_preflight", () => ({ initialized: true, paused: false }))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.deepEqual(h.sessionCalls.prompt, [{ sessionID: "ses_created", text: "fleet tick", delivery: "queue" }])
    } finally {
        h.runCleanup()
        await flush()
    }
})

// ---------------------------------------------------------------------------
// Paused context maintenance: compaction is maintenance, not a tick. The
// plugin evaluates an existing loop session on every ticker poll even while
// the engine denies the ticker claim, so any workspace keeps a bounded loop
// context without project-local configuration.
// ---------------------------------------------------------------------------

const GENERIC_ROOT = "/workspace/generic-app"

test("paused ticker poll compacts a generic workspace loop at the context limit", async () => {
    // Arrange
    const h = await harness({ root: GENERIC_ROOT, canonical: GENERIC_ROOT })
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "context is full" }))
        h.storage.values.set(loopSessionKey(GENERIC_ROOT), "ses_generic")
        h.behavior.get = async (sessionID) => loopInfo(sessionID, { location: { directory: GENERIC_ROOT } })
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.compact, ["ses_generic"])
        assert.deepEqual(h.sessionCalls.prompt, [])
        assert.deepEqual(h.sessionCalls.create, [])
        const decision = h.engineCalls.find((call) => call.method === "loop_decision")
        assert.equal(decision?.params.context_tokens, 350_000)
        assert.equal(decision?.root, GENERIC_ROOT)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("unpaused ticker poll compacts a generic workspace loop before tick admission", async () => {
    // Arrange
    const h = await harness({ root: GENERIC_ROOT, canonical: GENERIC_ROOT })
    try {
        h.setEngine("loop_ticker", (params) => params.action === "claim")
        h.setEngine(
            "loop_decision",
            decisionSequence([
                { action: "compact", reason: "context is full" },
                { action: "tick", reason: "ready" },
            ]),
        )
        h.storage.values.set(loopSessionKey(GENERIC_ROOT), "ses_generic")
        h.behavior.get = async (sessionID) => loopInfo(sessionID, { location: { directory: GENERIC_ROOT } })
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.compact, ["ses_generic"])
        assert.deepEqual(h.sessionCalls.prompt, [{ sessionID: "ses_generic", text: "fleet tick", delivery: "queue" }])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance does nothing without a live loop session", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.compact, [])
        assert.deepEqual(h.sessionCalls.context, [])
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_decision"),
            false,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance ignores a loop session owned by another project", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_other")
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: "/other" } })

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.compact, [])
        assert.deepEqual(h.sessionCalls.context, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance ignores a stale loop session", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_stale")
        h.behavior.get = async () => {
            throw new Error("session vanished")
        }

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.compact, [])
        assert.deepEqual(h.sessionCalls.context, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance does nothing while the engine reports running", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: false, context_limit: 350_000 }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.context, [])
        assert.deepEqual(h.sessionCalls.compact, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance requires a numeric context limit", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.context, [])
        assert.deepEqual(h.sessionCalls.compact, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance skips a non-positive context limit", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 0 }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.context, [])
        assert.deepEqual(h.sessionCalls.compact, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance skips a loop below the context limit", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 349_999 } }]

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.compact, [])
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_decision"),
            false,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance warns when the loop status read fails", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => {
            throw new Error("status offline")
        })

        // Act
        h.interval()
        await flush()

        // Assert
        assert.match(h.logs.warn.find((line) => line.includes("context maintenance")) ?? "", /status offline/)
        assert.deepEqual(h.sessionCalls.compact, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance warns when the context read fails", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => {
            throw new Error("context offline")
        }

        // Act
        h.interval()
        await flush()

        // Assert
        assert.match(
            h.logs.warn.find((line) => line.includes("could not read loop context usage")) ?? "",
            /context offline/,
        )
        assert.deepEqual(h.sessionCalls.compact, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance warns when the decision read fails", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => {
            throw new Error("decision offline")
        })
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]

        // Act
        h.interval()
        await flush()

        // Assert
        assert.match(
            h.logs.warn.find((line) => line.includes("could not evaluate paused loop context")) ?? "",
            /decision offline/,
        )
        assert.deepEqual(h.sessionCalls.compact, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance skips a non-compact decision", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => ({ action: "wait", reason: "paused" }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.compact, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance skips a missing decision", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => undefined)
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.compact, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused tick admission compacts before acknowledging the pause", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_preflight", () => ({ initialized: true, paused: true, paused_reason: "maintenance" }))
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "context is full" }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(result, { started: false, reason: "fleet auto-ticks are paused: maintenance" })
        assert.deepEqual(h.sessionCalls.compact, ["ses_loop"])
        assert.deepEqual(h.sessionCalls.prompt, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("ticker poll does not maintain context after the plugin is disposed", async () => {
    // Arrange
    const h = await harness()
    const claim = deferred<boolean>()
    h.setEngine("loop_ticker", (params) => (params.action === "claim" ? claim.promise : undefined))
    h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
    h.storage.values.set(loopSessionKey(ROOT), "ses_loop")

    // Act
    h.interval()
    h.runCleanup()
    claim.resolve(false)
    await flush()

    // Assert
    assert.equal(
        h.engineCalls.some((call) => call.method === "loop_status"),
        false,
    )
})

test("paused maintenance logs unexpected failures instead of rejecting the poll", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.host.storage.get = () => {
            throw new Error("storage offline")
        }

        // Act
        h.interval()
        await flush()

        // Assert
        assert.match(h.logs.error.find((line) => line.includes("paused context maintenance")) ?? "", /storage offline/)
        assert.deepEqual(h.sessionCalls.compact, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

// ---------------------------------------------------------------------------
// Maintenance serialization (collaboration) and lease boundary tests
// Boundary kind (R-0003): the timer, manual paused tick, and injected-lease
// scenarios drive the handler through fake host, engine, and lease ports. The
// real filesystem lease adapter cases below are thin true external-boundary
// integration tests over a temporary directory, limited to lease exclusion
// and persistence semantics.
// ---------------------------------------------------------------------------

test("concurrent paused maintenance triggers compact once per root", async () => {
    // Arrange
    const h = await harness()
    const status = deferred<{ paused: boolean; context_limit: number }>()
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_preflight", () => ({ initialized: true, paused: true, paused_reason: "maintenance" }))
        h.setEngine("loop_status", () => status.promise)
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "context is full" }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]

        // Act
        h.interval()
        await flush()
        const tick = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        status.resolve({ paused: true, context_limit: 350_000 })
        await flush()

        // Assert
        assert.deepEqual(tick, { started: false, reason: "fleet auto-ticks are paused: maintenance" })
        assert.deepEqual(h.sessionCalls.compact, ["ses_loop"])
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_decision").length, 1)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance holds the maintenance lease across compaction and releases it", async () => {
    // Arrange
    const events: string[] = []
    const lease: MaintenanceLease = {
        tryAcquire: (projectRoot, owner) => {
            events.push(`acquire:${projectRoot}:${owner}`)
            return true
        },
        release: (projectRoot, owner) => {
            events.push(`release:${projectRoot}:${owner}`)
        },
    }
    const h = await harness({ lease })
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "context is full" }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_shared")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]
        h.behavior.compact = async () => {
            events.push("compact")
        }

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.compact, ["ses_shared"])
        assert.deepEqual(events, [`acquire:${ROOT}:ticker-owner`, "compact", `release:${ROOT}:ticker-owner`])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick fails compaction while another plugin instance holds the maintenance lease", async () => {
    // Arrange
    let releases = 0
    const lease: MaintenanceLease = {
        tryAcquire: () => false,
        release: () => {
            releases += 1
        },
    }
    const h = await harness({ lease })
    try {
        h.setEngine("loop_preflight", () => ({ initialized: true }))
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "context is full" }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_shared")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(result, {
            started: false,
            reason: "the loop context is being compacted by another plugin instance",
        })
        assert.deepEqual(h.sessionCalls.compact, [])
        assert.equal(releases, 0)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick holds the maintenance lease across admission compaction and releases it", async () => {
    // Arrange
    const events: string[] = []
    const lease: MaintenanceLease = {
        tryAcquire: (projectRoot) => {
            events.push(`acquire:${projectRoot}`)
            return true
        },
        release: (projectRoot) => {
            events.push(`release:${projectRoot}`)
        },
    }
    const h = await harness({ lease })
    try {
        h.setEngine("loop_preflight", () => ({ initialized: true }))
        h.setEngine(
            "loop_decision",
            decisionSequence([
                { action: "compact", reason: "context is full" },
                { action: "tick", reason: "ready" },
            ]),
        )
        h.storage.values.set(loopSessionKey(ROOT), "ses_shared")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]
        h.behavior.compact = async () => {
            events.push("compact")
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.deepEqual(h.sessionCalls.compact, ["ses_shared"])
        assert.deepEqual(events, [`acquire:${ROOT}`, "compact", `release:${ROOT}`])
        assert.equal(h.sessionCalls.prompt.length, 1)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick admission continues when the lease release throws", async () => {
    // Arrange
    const lease: MaintenanceLease = {
        tryAcquire: () => true,
        release: () => {
            throw new Error("release offline")
        },
    }
    const h = await harness({ lease })
    try {
        h.setEngine("loop_preflight", () => ({ initialized: true }))
        h.setEngine(
            "loop_decision",
            decisionSequence([
                { action: "compact", reason: "context is full" },
                { action: "tick", reason: "ready" },
            ]),
        )
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 100 } }]

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.equal(h.sessionCalls.prompt.length, 1)
        assert.match(h.logs.warn.find((line) => line.includes("loop maintenance lease")) ?? "", /release offline/)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("a paused tick contains a failing maintenance lease release", async () => {
    // Arrange
    const lease: MaintenanceLease = {
        tryAcquire: () => true,
        release: () => {
            throw new Error("release offline")
        },
    }
    const h = await harness({ lease })
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_preflight", () => ({ initialized: true, paused: true, paused_reason: "maintenance" }))
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "context is full" }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(result, { started: false, reason: "fleet auto-ticks are paused: maintenance" })
        assert.deepEqual(h.sessionCalls.compact, ["ses_loop"])
        assert.match(
            h.logs.warn.find((line) => line.includes("paused context maintenance failed")) ?? "",
            /release offline/,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance skips compaction while another instance holds the lease", async () => {
    // Arrange
    const lease: MaintenanceLease = {
        tryAcquire: () => false,
        release: () => undefined,
    }
    const h = await harness({ lease })
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "context is full" }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.compact, [])
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_decision").length, 1)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance takes the lease only when it compacts", async () => {
    // Arrange
    let acquisitions = 0
    const lease: MaintenanceLease = {
        tryAcquire: () => {
            acquisitions += 1
            return true
        },
        release: () => undefined,
    }
    const h = await harness({ lease })
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 100 } }]

        // Act
        h.interval()
        await flush()

        // Assert
        assert.equal(acquisitions, 0)
        assert.deepEqual(h.sessionCalls.compact, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance reports a failed lease release", async () => {
    // Arrange
    const lease: MaintenanceLease = {
        tryAcquire: () => true,
        release: () => {
            throw new Error("release offline")
        },
    }
    const h = await harness({ lease })
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "context is full" }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.compact, ["ses_loop"])
        assert.match(h.logs.error.find((line) => line.includes("paused context maintenance")) ?? "", /release offline/)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance retries after a failed lease release", async () => {
    // Arrange
    let attempts = 0
    const lease: MaintenanceLease = {
        tryAcquire: () => {
            attempts += 1
            return true
        },
        release: () => {
            throw new Error("release offline")
        },
    }
    const h = await harness({ lease })
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "context is full" }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]
        // Pre-seed the failed state: one poll whose release throws must not
        // strand the root in the in-flight set.
        h.interval()
        await flush()

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.compact, ["ses_loop", "ses_loop"])
        assert.equal(attempts, 2)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("file maintenance lease admits only one holder at a time", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lock = join(root, ".fleet", "loop", "maintenance.lock")
    const warnings: string[] = []
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => 1_000 }, (line) => warnings.push(line))
    try {
        // Act
        const first = lease.tryAcquire(root, "owner-a")
        const second = lease.tryAcquire(root, "owner-b")

        // Assert
        assert.equal(first, true)
        assert.equal(second, false)
        assert.equal((JSON.parse(readFileSync(lock, "utf8")) as { owner: string }).owner, "owner-a")
        assert.deepEqual(warnings, [])
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("two real file leases admit exactly one holder", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lock = join(root, ".fleet", "loop", "maintenance.lock")
    const first = createFileMaintenanceLease(nodeFilesystem, { now: () => Date.now() }, () => undefined)
    const second = createFileMaintenanceLease(nodeFilesystem, { now: () => Date.now() }, () => undefined)
    try {
        // Act
        const firstAcquired = first.tryAcquire(root, "owner-a")
        const secondAcquired = second.tryAcquire(root, "owner-b")

        // Assert
        assert.equal(firstAcquired, true)
        assert.equal(secondAcquired, false)
        assert.equal((JSON.parse(readFileSync(lock, "utf8")) as { owner: string }).owner, "owner-a")
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("two real file leases hand off only after the holder releases", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const first = createFileMaintenanceLease(nodeFilesystem, { now: () => Date.now() }, () => undefined)
    const second = createFileMaintenanceLease(nodeFilesystem, { now: () => Date.now() }, () => undefined)
    first.tryAcquire(root, "owner-a")
    first.release(root, "owner-a")
    try {
        // Act
        const acquired = second.tryAcquire(root, "owner-b")

        // Assert
        assert.equal(acquired, true)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("a second real lease cannot release the holder's lease", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lock = join(root, ".fleet", "loop", "maintenance.lock")
    const first = createFileMaintenanceLease(nodeFilesystem, { now: () => Date.now() }, () => undefined)
    const second = createFileMaintenanceLease(nodeFilesystem, { now: () => Date.now() }, () => undefined)
    first.tryAcquire(root, "owner-a")
    try {
        // Act
        second.release(root, "owner-b")

        // Assert
        assert.equal((JSON.parse(readFileSync(lock, "utf8")) as { owner: string }).owner, "owner-a")
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease reopens after release", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => 1_000 }, () => undefined)
    try {
        lease.tryAcquire(root, "owner-a")

        // Act
        lease.release(root, "owner-a")
        const acquired = lease.tryAcquire(root, "owner-b")

        // Assert
        assert.equal(acquired, true)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease keeps a lease owned by someone else", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lock = join(root, ".fleet", "loop", "maintenance.lock")
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => 1_000 }, () => undefined)
    try {
        lease.tryAcquire(root, "owner-a")

        // Act
        lease.release(root, "owner-b")

        // Assert
        assert.equal((JSON.parse(readFileSync(lock, "utf8")) as { owner: string }).owner, "owner-a")
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease clears a stale lease", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lock = join(root, ".fleet", "loop", "maintenance.lock")
    const base = Date.now()
    mkdirSync(dirname(lock), { recursive: true })
    writeFileSync(lock, JSON.stringify({ owner: "owner-a" }))
    const stale = new Date(base - 600_001)
    utimesSync(lock, stale, stale)
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => base }, () => undefined)
    try {
        // Act
        const acquired = lease.tryAcquire(root, "owner-b")

        // Assert
        assert.equal(acquired, false)
        assert.equal(existsSync(lock), false)
        assert.equal(existsSync(`${lock}.claim.owner-b`), false)
        assert.equal(existsSync(`${lock}.claim`), false)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease does not clear an unreadable lease within the timeout", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lock = join(root, ".fleet", "loop", "maintenance.lock")
    const base = Date.now()
    mkdirSync(dirname(lock), { recursive: true })
    writeFileSync(lock, "")
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => base }, () => undefined)
    try {
        // Act
        const acquired = lease.tryAcquire(root, "owner-a")

        // Assert
        assert.equal(acquired, false)
        assert.equal(existsSync(lock), true)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease clears an unreadable lease after the timeout", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lock = join(root, ".fleet", "loop", "maintenance.lock")
    const base = Date.now()
    mkdirSync(dirname(lock), { recursive: true })
    writeFileSync(lock, "")
    const stale = new Date(base - 600_001)
    utimesSync(lock, stale, stale)
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => base }, () => undefined)
    try {
        // Act
        const acquired = lease.tryAcquire(root, "owner-a")

        // Assert
        assert.equal(acquired, false)
        assert.equal(existsSync(lock), false)
        assert.equal(existsSync(`${lock}.claim.owner-a`), false)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease warns once and skips when the root cannot hold it", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    writeFileSync(join(root, ".fleet"), "not a directory")
    const warnings: string[] = []
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => 1_000 }, (line) => warnings.push(line))
    try {
        // Act
        const first = lease.tryAcquire(root, "owner-a")
        const second = lease.tryAcquire(root, "owner-b")

        // Assert
        assert.equal(first, false)
        assert.equal(second, false)
        assert.equal(warnings.length, 1)
        assert.match(warnings[0] ?? "", /cannot use the loop maintenance lease/)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease never moves a fresh lease aside", () => {
    // Arrange: the fixed `.claim` name is a sentinel. The pre-fix order moved
    // the fresh lease there before checking its mtime, destroying the sentinel.
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lock = join(root, ".fleet", "loop", "maintenance.lock")
    mkdirSync(dirname(lock), { recursive: true })
    writeFileSync(lock, JSON.stringify({ owner: "owner-a" }))
    writeFileSync(`${lock}.claim`, "sentinel")
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => 1_000 }, () => undefined)
    try {
        // Act
        const acquired = lease.tryAcquire(root, "owner-b")

        // Assert
        assert.equal(acquired, false)
        assert.equal(readFileSync(`${lock}.claim`, "utf8"), "sentinel")
        assert.equal((JSON.parse(readFileSync(lock, "utf8")) as { owner: string }).owner, "owner-a")
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease restores a lease replaced while it was captured", () => {
    // Arrange: a stale lease is inspected, then a live holder replaces it
    // before the capture, so the capture must put the live record back.
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lock = join(root, ".fleet", "loop", "maintenance.lock")
    const base = Date.now()
    mkdirSync(dirname(lock), { recursive: true })
    writeFileSync(lock, JSON.stringify({ owner: "holder" }))
    const stale = new Date(base - 600_001)
    utimesSync(lock, stale, stale)
    let calls = 0
    const now = () => {
        calls += 1
        if (calls === 1) {
            writeFileSync(lock, JSON.stringify({ owner: "live" }))
            utimesSync(lock, new Date(base), new Date(base))
        }
        return base
    }
    const lease = createFileMaintenanceLease(nodeFilesystem, { now }, () => undefined)
    try {
        // Act
        const acquired = lease.tryAcquire(root, "owner-b")

        // Assert
        assert.equal(acquired, false)
        assert.equal((JSON.parse(readFileSync(lock, "utf8")) as { owner: string }).owner, "live")
        assert.equal(existsSync(`${lock}.claim.owner-b`), false)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease keeps a holder that reappears during restore", () => {
    // Arrange: a live record is captured and a third holder claims the path
    // before the restore, which must leave the third holder intact.
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lock = join(root, ".fleet", "loop", "maintenance.lock")
    const base = Date.now()
    mkdirSync(dirname(lock), { recursive: true })
    writeFileSync(lock, JSON.stringify({ owner: "holder" }))
    const stale = new Date(base - 600_001)
    utimesSync(lock, stale, stale)
    let calls = 0
    const now = () => {
        calls += 1
        if (calls === 1) {
            writeFileSync(lock, JSON.stringify({ owner: "live" }))
            utimesSync(lock, new Date(base), new Date(base))
        }
        if (calls === 2) {
            writeFileSync(lock, JSON.stringify({ owner: "third" }))
        }
        return base
    }
    const lease = createFileMaintenanceLease(nodeFilesystem, { now }, () => undefined)
    try {
        // Act
        const acquired = lease.tryAcquire(root, "owner-b")

        // Assert
        assert.equal(acquired, false)
        assert.equal((JSON.parse(readFileSync(lock, "utf8")) as { owner: string }).owner, "third")
        assert.equal(existsSync(`${lock}.claim.owner-b`), false)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease leaves a lease it cannot stat in place", () => {
    // Arrange: the exclusive create fails with EEXIST on the symlink while
    // stat follows it to ENOENT, so the lease must stay where it is.
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lock = join(root, ".fleet", "loop", "maintenance.lock")
    mkdirSync(dirname(lock), { recursive: true })
    symlinkSync(join(root, "missing-target"), lock)
    const warnings: string[] = []
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => 1_000 }, (line) => warnings.push(line))
    try {
        // Act
        const acquired = lease.tryAcquire(root, "owner-a")

        // Assert
        assert.equal(acquired, false)
        assert.equal(lstatSync(lock).isSymbolicLink(), true)
        assert.deepEqual(warnings, [])
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease reports a lease path it cannot create", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const loopDir = join(root, ".fleet", "loop")
    mkdirSync(loopDir, { recursive: true })
    chmodSync(loopDir, 0o500)
    const warnings: string[] = []
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => 1_000 }, (line) => warnings.push(line))
    try {
        // Act
        const acquired = lease.tryAcquire(root, "owner-a")

        // Assert
        assert.equal(acquired, false)
        assert.equal(warnings.length, 1)
        assert.match(warnings[0] ?? "", /cannot use the loop maintenance lease/)
    } finally {
        chmodSync(loopDir, 0o700)
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease reports a claim it cannot capture", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lock = join(root, ".fleet", "loop", "maintenance.lock")
    const base = Date.now()
    mkdirSync(dirname(lock), { recursive: true })
    writeFileSync(lock, JSON.stringify({ owner: "owner-a" }))
    const stale = new Date(base - 600_001)
    utimesSync(lock, stale, stale)
    mkdirSync(`${lock}.claim.owner-b`, { recursive: true })
    const warnings: string[] = []
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => base }, (line) => warnings.push(line))
    try {
        // Act
        const acquired = lease.tryAcquire(root, "owner-b")

        // Assert
        assert.equal(acquired, false)
        assert.equal(existsSync(lock), true)
        assert.equal(warnings.length, 1)
        assert.match(warnings[0] ?? "", /cannot use the loop maintenance lease/)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease reports a release failure", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lock = join(root, ".fleet", "loop", "maintenance.lock")
    mkdirSync(lock, { recursive: true })
    const warnings: string[] = []
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => 1_000 }, (line) => warnings.push(line))
    try {
        // Act
        lease.release(root, "owner-a")

        // Assert
        assert.equal(warnings.length, 2)
        assert.match(warnings[0] ?? "", /cannot release the loop maintenance lease/)
        assert.match(warnings[1] ?? "", /cannot release the loop maintenance lease/)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease release ignores an already released lease", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const warnings: string[] = []
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => 1_000 }, (line) => warnings.push(line))
    lease.tryAcquire(root, "owner-a")
    lease.release(root, "owner-a")
    try {
        // Act
        lease.release(root, "owner-a")

        // Assert
        assert.deepEqual(warnings, [])
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease release reports an unreachable lease path", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    writeFileSync(join(root, ".fleet"), "not a directory")
    const warnings: string[] = []
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => 1_000 }, (line) => warnings.push(line))
    try {
        // Act
        lease.release(root, "owner-a")

        // Assert
        assert.equal(warnings.length, 1)
        assert.match(warnings[0] ?? "", /cannot release the loop maintenance lease/)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("file maintenance lease release restores an unreadable lease", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-lease-"))
    const lock = join(root, ".fleet", "loop", "maintenance.lock")
    mkdirSync(dirname(lock), { recursive: true })
    writeFileSync(lock, "")
    const warnings: string[] = []
    const lease = createFileMaintenanceLease(nodeFilesystem, { now: () => 1_000 }, (line) => warnings.push(line))
    try {
        // Act
        lease.release(root, "owner-a")

        // Assert
        assert.equal(existsSync(lock), true)
        assert.equal(warnings.length, 1)
        assert.match(warnings[0] ?? "", /cannot release the loop maintenance lease/)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

// ---------------------------------------------------------------------------
// Failed paused compactions (collaboration): repeated failures back off and
// log only when the failure message changes.
// ---------------------------------------------------------------------------

test("paused maintenance backs off repeated failed compactions", async () => {
    // Arrange
    const h = await harness()
    let clock = 1_000_000
    h.deps.clock = { now: () => clock }
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "context is full" }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]
        h.behavior.compact = async () => {
            throw new Error("compact denied")
        }

        // Act
        h.interval()
        await flush()
        clock += 1
        h.interval()
        await flush()
        clock = 1_015_000
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.compact, ["ses_loop", "ses_loop"])
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_status").length, 2)
        assert.equal(h.logs.error.filter((line) => line.includes("loop compaction failed")).length, 1)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance logs a changed compaction failure", async () => {
    // Arrange
    const h = await harness()
    let clock = 1_000_000
    h.deps.clock = { now: () => clock }
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "context is full" }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]
        h.behavior.compact = async () => {
            throw new Error("compact denied")
        }
        h.interval()
        await flush()
        clock = 1_015_000
        h.behavior.compact = async () => {
            throw new Error("compact offline")
        }

        // Act
        h.interval()
        await flush()

        // Assert
        const failures = h.logs.error.filter((line) => line.includes("loop compaction failed"))
        assert.equal(failures.length, 2)
        assert.match(failures[0] ?? "", /compact denied/)
        assert.match(failures[1] ?? "", /compact offline/)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("paused maintenance clears the failure backoff after a successful compaction", async () => {
    // Arrange
    const h = await harness()
    let clock = 1_000_000
    h.deps.clock = { now: () => clock }
    try {
        h.setEngine("loop_ticker", () => false)
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "context is full" }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]
        h.behavior.compact = async () => {
            throw new Error("compact denied")
        }
        h.interval()
        await flush()
        clock = 1_015_000
        h.behavior.compact = async () => undefined
        h.interval()
        await flush()
        h.behavior.compact = async () => {
            throw new Error("compact denied again")
        }

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.compact, ["ses_loop", "ses_loop", "ses_loop"])
        const failures = h.logs.error.filter((line) => line.includes("loop compaction failed"))
        assert.equal(failures.length, 2)
        assert.match(failures[1] ?? "", /compact denied again/)
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Collaboration test: a loop placement failure that echoes a session id is
// logged through the console wrapper with only its reference.
test("tick warning scrubs a session id echoed by a rejected loop placement", async () => {
    // Arrange
    const h = await harness()
    h.setEngine("loop_place", () => {
        throw new Error("place offline for ses_created")
    })
    try {
        // Act
        await h.handlers().tick({ root: ROOT })

        // Assert
        const expected = sessionRef("ses_created")
        const warning = h.logs.warn.find((line) => line.includes("cannot record the loop placement")) ?? ""
        assert.ok(warning.includes(expected))
        const lines = [...h.logs.info, ...h.logs.warn, ...h.logs.error]
        assert.ok(lines.every((line) => !line.includes("ses_created")))
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Collaboration test: a failed fence wraps the engine error and reaches the
// rotation warning with only session references.
test("tick rotation logs a failed fence without the raw id nested in the engine error", async () => {
    // Arrange
    const h = await harness()
    h.setEngine("loop_fence", () => {
        throw new Error("fence offline for ses_created")
    })
    h.setEngine("loop_decision", () => ({ action: "rotate", reason: "exhausted" }))
    try {
        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /Fleet loop \S+ cannot be fenced/)
        const expected = sessionRef("ses_created")
        const warning = h.logs.warn.find((line) => line.includes("loop rotation failed")) ?? ""
        assert.ok(warning.includes(expected))
        const lines = [...h.logs.info, ...h.logs.warn, ...h.logs.error]
        assert.ok(lines.every((line) => !line.includes("ses_created")))
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Collaboration test: the recovery log path that interpolates error text
// unredacted still reaches the console with only the session reference.
test("model recovery error log scrubs a session id echoed by a routing marker failure", async () => {
    // Arrange
    const h = await harness()
    h.storage.values.set(loopSessionKey(ROOT), "ses_live")
    h.behavior.get = async (sessionID) =>
        sessionID === "ses_live"
            ? loopInfo("ses_live", { model: { providerID: "provider-x", id: "old-loop-model" } })
            : sessionInfo(sessionID)
    h.behavior.storageSet = async (key, value) => {
        if (key === loopRoutingMarkerKey(ROOT)) {
            throw new Error("routing marker denied for ses_live")
        }
        h.storage.sets.push([key, value])
        h.storage.values.set(key, value)
    }
    try {
        // Act
        await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const expected = sessionRef("ses_live")
        const logged =
            h.logs.error.find((line) => line.includes("could not record the agent routing fingerprint")) ?? ""
        assert.ok(logged.includes(expected))
        const lines = [...h.logs.info, ...h.logs.warn, ...h.logs.error]
        assert.ok(lines.every((line) => !line.includes("ses_live")))
    } finally {
        h.runCleanup()
        await flush()
    }
})

function failingFilesystem(error: Error): PluginFilesystem {
    const fail = (): never => {
        throw error
    }
    return {
        ...nodeFilesystem,
        stat: fail,
        read: fail,
        readBytes: fail,
        append: fail,
        writeNew: fail,
        mkdir: fail,
        rename: fail,
        link: fail,
        unlink: fail,
        remove: fail,
    }
}

// Collaboration test: maintenance lease acquisition warnings scrub echoed
// session ids before reaching the injected warn port.
test("loop maintenance lease scrubs a session id echoed by an acquire failure", () => {
    // Arrange
    const warnings: string[] = []
    const lease = createFileMaintenanceLease(
        failingFilesystem(new Error("cannot create lease for ses_lease_acquire")),
        { now: () => 1_000 },
        (line) => warnings.push(line),
    )

    // Act
    const acquired = lease.tryAcquire(ROOT, "owner-a")

    // Assert
    assert.equal(acquired, false)
    assert.equal(warnings.length, 1)
    const warning = warnings[0] ?? ""
    assert.ok(warning.includes("cannot use the loop maintenance lease"))
    assert.ok(warning.includes(sessionRef("ses_lease_acquire")))
    assert.ok(!warning.includes("ses_lease_acquire"))
})

// Collaboration test: maintenance lease release warnings scrub echoed session
// ids before reaching the injected warn port.
test("loop maintenance lease scrubs a session id echoed by a release failure", () => {
    // Arrange
    const warnings: string[] = []
    const lease = createFileMaintenanceLease(
        failingFilesystem(new Error("cannot release lease for ses_lease_release")),
        { now: () => 1_000 },
        (line) => warnings.push(line),
    )

    // Act
    lease.release(ROOT, "owner-a")

    // Assert
    assert.equal(warnings.length, 1)
    const warning = warnings[0] ?? ""
    assert.ok(warning.includes("cannot release the loop maintenance lease"))
    assert.ok(warning.includes(sessionRef("ses_lease_release")))
    assert.ok(!warning.includes("ses_lease_release"))
})

const LOG_CALL = /(?:console\.(?:error|warn|info|log|debug)|logError)\(\s*/.source
const RAW_ID_TEMPLATE =
    /`[^`]*\$\{(?!\s*(?:sessionRef|logText|logMessage|redactSessionIds)\()[^}]*\b(?:id|\w*[sS]ession(?:ID|Id)?)\b[^}]*\}/
        .source
const RAW_ID_ARGUMENT = /(?:[^`;()]*,\s*)?(?:\w+\.)*(?:id|\w*[sS]ession(?:ID|Id)?)\s*[,)]/.source
const RAW_ID_IN_LOG_TEXT = new RegExp(`${LOG_CALL}(?:${RAW_ID_TEMPLATE}|${RAW_ID_ARGUMENT})`, "g")

test("console and logError text under src never interpolates raw session ids", () => {
    // Arrange
    const srcDir = new URL("../src/", import.meta.url)
    const files = readdirSync(srcDir, { recursive: true, encoding: "utf8" }).filter((name) => /\.tsx?$/.test(name))

    // Act
    const offenders = files.flatMap((name) => {
        const source = readFileSync(new URL(name, srcDir), "utf8")
        return [...source.matchAll(RAW_ID_IN_LOG_TEXT)].map((match) => `${name}: ${match[0]}`)
    })

    // Assert
    assert.ok(files.some((name) => name.endsWith(".tsx")))
    assert.deepEqual(offenders, [])
})

test("the raw session id scan flags multi-line log calls and accepts hashed references", () => {
    // Arrange
    const unsafe = "deps.logError(\n    `[oc-fleet] failed ${found.id}: ${reason}`,\n)"
    const safe = "deps.logError(`[oc-fleet] failed ${sessionRef(found.id)}`)"

    // Act
    const flagged = [unsafe.match(RAW_ID_IN_LOG_TEXT), safe.match(RAW_ID_IN_LOG_TEXT)]

    // Assert
    assert.equal(flagged[0]?.length, 1)
    assert.equal(flagged[1], null)
})

test("the raw session id scan flags a bare id and accepts redacted exception text", () => {
    // Arrange
    const bare = "console.error(`[oc-fleet] failed ${id}`)"
    const redacted = "deps.logError(`[oc-fleet] failed ${logText(error, found.id)}`)"

    // Act
    const flagged = [bare.match(RAW_ID_IN_LOG_TEXT), redacted.match(RAW_ID_IN_LOG_TEXT)]

    // Assert
    assert.equal(flagged[0]?.length, 1)
    assert.equal(flagged[1], null)
})

test("the raw session id scan flags ids passed directly as arguments", () => {
    // Arrange
    const samples = [
        "console.error('failed', sessionID)",
        "ports.logError(sessionID)",
        "deps.logError(\n    result.session,\n)",
        "console.warn(error, found.id)",
    ]
    const safe = "console.error('failed', sessionRef(sessionID))"

    // Act
    const flagged = [...samples, safe].map((sample) => sample.match(RAW_ID_IN_LOG_TEXT)?.length ?? 0)

    // Assert
    assert.deepEqual(flagged, [1, 1, 1, 1, 0])
})

test("tick rotation retires the exhausted loop inside the lease before the next one is created", async () => {
    // Arrange
    const h = await harness()
    try {
        const order: string[] = []
        h.setEngine("loop_lease_acquire", () => (order.push("acquire"), { action: "granted" }))
        h.setEngine("loop_lease_release", () => (order.push("release"), { action: "released" }))
        const update = h.behavior.update
        h.behavior.update = async (input) => {
            if (input.archived === true) order.push(`archive:${input.sessionID}`)
            return await update(input)
        }
        const create = h.behavior.create
        h.behavior.create = async (input) => {
            order.push("create")
            return await create(input)
        }
        h.setEngine("loop_decision", decisionSequence([{ action: "rotate" }, { action: "tick" }]))

        // Act
        await h.handlers().tick({ root: ROOT })

        // Assert
        const rotation = order.slice(order.indexOf("archive:ses_created") - 1)
        assert.deepEqual(rotation, ["acquire", "archive:ses_created", "create", "release"])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick rotation reads and writes only current scoped storage keys", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.setEngine("loop_decision", decisionSequence([{ action: "rotate" }, { action: "tick" }]))
        const reads: string[] = []
        h.behavior.storageGet = async (key) => {
            reads.push(key)
            return h.storage.values.get(key)
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.deepEqual([...new Set(reads)], [loopSessionKey(ROOT)])
        assert.deepEqual(
            [...new Set(h.storage.sets.map(([key]) => key))],
            [loopParentKey(ROOT), loopSessionKey(ROOT), loopModelMarkerKey(ROOT), loopRoutingMarkerKey(ROOT)],
        )
        assert.deepEqual(h.storage.removes, [loopSessionKey(ROOT)])
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick rotation keeps a scoped replacement tracking key when the exhausted archive updates it", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        const update = h.behavior.update
        h.behavior.update = async (input) => {
            if (input.sessionID === "ses_loop" && input.archived === true) {
                h.storage.values.set(loopSessionKey(ROOT), "ses_replacement")
            }
            return await update(input)
        }
        h.setEngine("loop_decision", decisionSequence([{ action: "rotate" }, { action: "tick" }]))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /live Fleet loop already exists.*ses_replacement/)
        assert.doesNotMatch(String(result.reason), /Install agents|\.\./)
        assert.deepEqual(h.storage.removes, [])
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_replacement")
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

const orphanAdoptionCases: Array<{
    name: string
    prepare?: (h: Awaited<ReturnType<typeof harness>>) => void
    act: (h: Awaited<ReturnType<typeof harness>>) => Promise<Record<string, unknown>>
    assert: (result: Record<string, unknown>, h: Awaited<ReturnType<typeof harness>>) => void
}> = [
    {
        name: "tick RPC",
        act: async (h) => (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>,
        assert: (result, h) => {
            assert.equal(result.started, true)
            assert.equal(result.session, "ses_orphan")
            assert.ok(h.sessionCalls.wait.includes("ses_orphan"))
        },
    },
    {
        name: "fleet_tick tool",
        act: async (h) =>
            JSON.parse((await h.tool("fleet_tick").execute({}, { sessionID: PARENT })).content) as Record<
                string,
                unknown
            >,
        assert: (result) => {
            assert.equal(result.action, "proceed")
            assert.equal(result.session, "ses_orphan")
        },
    },
    {
        name: "forced fleet_tick tool",
        prepare: (h) => {
            h.setEngine("loop_preflight", () => ({ paused: true, paused_reason: "maintenance" }))
        },
        act: async (h) =>
            JSON.parse((await h.tool("fleet_tick").execute({ force: true }, { sessionID: PARENT })).content) as Record<
                string,
                unknown
            >,
        assert: (result) => {
            assert.equal(result.action, "proceed")
            assert.equal(result.forced, true)
            assert.equal(result.session, "ses_orphan")
        },
    },
]

for (const entry of orphanAdoptionCases) {
    test(`run tick and fleet_tick adopt an untracked parented loop without creating: ${entry.name}`, async () => {
        // Arrange
        const h = await harness()
        try {
            const get = h.behavior.get
            h.behavior.get = async (sessionID) =>
                sessionID === "ses_orphan" ? loopInfo("ses_orphan") : await get(sessionID)
            h.behavior.list = async () => ({ data: [sessionInfo(PARENT), loopInfo("ses_orphan")] })
            entry.prepare?.(h)

            // Act
            const result = await entry.act(h)

            // Assert
            entry.assert(result, h)
            assert.deepEqual(h.sessionCalls.create, [])
            assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_orphan")
        } finally {
            h.runCleanup()
            await flush()
        }
    })
}

test("paused fleet_tick writes nothing", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_preflight", () => ({ paused: true, paused_reason: "maintenance" }))
        const engineBefore = h.engineCalls.length
        const mutationsBefore = {
            create: h.sessionCalls.create.length,
            update: h.sessionCalls.update.length,
            switchAgent: h.sessionCalls.switchAgent.length,
            interrupt: h.sessionCalls.interrupt.length,
            prompt: h.sessionCalls.prompt.length,
            wait: h.sessionCalls.wait.length,
        }

        // Act
        const result = JSON.parse((await h.tool("fleet_tick").execute({}, { sessionID: PARENT })).content) as Record<
            string,
            unknown
        >

        // Assert
        assert.deepEqual(result, { action: "paused", paused: true, reason: "maintenance" })
        assert.deepEqual(
            h.engineCalls.slice(engineBefore).map((call) => call.method),
            ["loop_preflight"],
        )
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
        assert.deepEqual(
            {
                create: h.sessionCalls.create.length,
                update: h.sessionCalls.update.length,
                switchAgent: h.sessionCalls.switchAgent.length,
                interrupt: h.sessionCalls.interrupt.length,
                prompt: h.sessionCalls.prompt.length,
                wait: h.sessionCalls.wait.length,
            },
            mutationsBefore,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

const orphanQueryCases: Array<{
    name: string
    observe: (h: Awaited<ReturnType<typeof harness>>) => Promise<unknown>
    assert: (observed: unknown) => void
}> = [
    {
        name: "loop RPC",
        observe: async (h) => await h.handlers().loop({ root: ROOT }),
        assert: (observed) => {
            const result = observed as Record<string, unknown>
            assert.equal(result.state, "found")
            assert.equal(result.session, "ses_orphan")
            assert.deepEqual(result.sessions, ["ses_orphan"])
        },
    },
    {
        name: "fleet_models tool",
        observe: async (h) =>
            JSON.parse((await h.tool("fleet_models").execute({}, { sessionID: PARENT })).content) as Record<
                string,
                unknown
            >,
        assert: (observed) => {
            const models = observed as Record<string, unknown>
            assert.equal(models.session, "ses_orphan")
        },
    },
    {
        name: "fleet_status tool",
        observe: async (h) => {
            h.setEngine("tool", () => ({ content: JSON.stringify({ ok: true }) }))
            const result = await h.tool("fleet_status").execute({}, { sessionID: PARENT })
            return JSON.parse(result.content) as { loop_discovery?: Record<string, unknown> }
        },
        assert: (observed) => {
            const status = observed as { loop_discovery?: Record<string, unknown> }
            assert.deepEqual(status.loop_discovery, {
                state: "found",
                session: "ses_orphan",
                source: "orphan",
                sessions: ["ses_orphan"],
            })
        },
    },
]

for (const entry of orphanQueryCases) {
    test(`queries report an orphan loop without writes: ${entry.name}`, async () => {
        // Arrange
        const h = await harness()
        try {
            const get = h.behavior.get
            h.behavior.get = async (sessionID) =>
                sessionID === "ses_orphan" ? loopInfo("ses_orphan") : await get(sessionID)
            h.behavior.list = async () => ({ data: [sessionInfo(PARENT), loopInfo("ses_orphan")] })

            // Act
            const observed = await entry.observe(h)

            // Assert
            entry.assert(observed)
            assert.deepEqual(h.storage.sets, [])
            assert.deepEqual(h.storage.removes, [])
            assert.deepEqual(h.sessionCalls.create, [])
            assert.deepEqual(h.sessionCalls.update, [])
            assert.deepEqual(h.sessionCalls.switchAgent, [])
            assert.deepEqual(h.sessionCalls.interrupt, [])
            assert.equal(
                h.engineCalls.some(
                    (call) =>
                        call.method === "loop_ticker" ||
                        /^(loop_place|loop_fence|loop_create_|loop_lease_|loop_pause|loop_resume|loop_candidate_clear)/.test(
                            call.method,
                        ),
                ),
                false,
            )
        } finally {
            h.runCleanup()
            await flush()
        }
    })
}

test("pause runs only its existing commands", async () => {
    // Arrange
    const h = await harness()
    try {
        const get = h.behavior.get
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_orphan" ? loopInfo("ses_orphan") : await get(sessionID)
        h.behavior.list = async () => ({ data: [sessionInfo(PARENT), loopInfo("ses_orphan")] })

        // Act
        const paused = (await h.handlers().pause({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(paused, { paused: true, session: "ses_orphan" })
        assert.deepEqual(h.sessionCalls.interrupt, ["ses_orphan"])
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.update, [])
        assert.deepEqual(h.sessionCalls.switchAgent, [])
        assert.equal(
            h.engineCalls.some(
                (call) =>
                    call.method === "loop_ticker" ||
                    /^(loop_place|loop_fence|loop_create_|loop_lease_|loop_candidate_clear)/.test(call.method),
            ),
            false,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

const ambiguousCommandCases: Array<{
    name: string
    observe: (h: Awaited<ReturnType<typeof harness>>) => Promise<Record<string, unknown>>
    assert: (result: Record<string, unknown>) => void
}> = [
    {
        name: "tick handler",
        observe: async (h) => (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>,
        assert: (tick) => {
            assert.equal(tick.started, false)
            assert.match(String(tick.reason), /ses_a.*ses_b/)
        },
    },
    {
        name: "fleet_tick tool",
        observe: async (h) =>
            JSON.parse((await h.tool("fleet_tick").execute({}, { sessionID: PARENT })).content) as Record<
                string,
                unknown
            >,
        assert: (tool) => {
            assert.equal(tool.action, "error")
            assert.match(String(tool.reason), /ses_a.*ses_b/)
        },
    },
]

for (const entry of ambiguousCommandCases) {
    test(`ambiguous loops report ids and create nothing: ${entry.name}`, async () => {
        // Arrange
        const h = await harness()
        try {
            const get = h.behavior.get
            h.behavior.get = async (sessionID) =>
                sessionID === "ses_a" || sessionID === "ses_b" ? loopInfo(sessionID) : await get(sessionID)
            h.behavior.list = async () => ({
                data: [sessionInfo(PARENT), loopInfo("ses_a"), loopInfo("ses_b")],
            })

            // Act
            const result = await entry.observe(h)

            // Assert
            entry.assert(result)
            assert.deepEqual(h.sessionCalls.create, [])
            assert.deepEqual(h.storage.sets, [])
            assert.equal(
                h.engineCalls.some((call) => /^(loop_place|loop_fence|loop_create_)/.test(call.method)),
                false,
            )
        } finally {
            h.runCleanup()
            await flush()
        }
    })
}

test("tick admission with a held loop lease refuses a cached Fleet loop that discovery finds fenced", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) => (sessionID === "ses_live" ? loopInfo("ses_live") : sessionInfo(sessionID))
        h.setEngine("loop_lease_acquire", () => ({ action: "held" }))
        h.setEngine("loop_candidate_read", () => ({
            candidate: null,
            placement: null,
            generation: 2,
            quota_stop: null,
            pending_create: null,
            fenced: ["ses_live"],
            diagnostic: null,
        }))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /holds the loop lease/i)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.prompt, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick skips reconciliation while the loop lease is busy", async () => {
    // Arrange
    const h = await harness()
    try {
        const get = h.behavior.get
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_orphan" ? loopInfo("ses_orphan") : await get(sessionID)
        h.behavior.list = async () => ({ data: [sessionInfo(PARENT), loopInfo("ses_orphan")] })
        h.setEngine("loop_lease_acquire", () => ({ action: "held" }))

        // Act
        const result = JSON.parse((await h.tool("fleet_tick").execute({}, { sessionID: PARENT })).content) as Record<
            string,
            unknown
        >

        // Assert
        assert.equal(result.action, "proceed")
        assert.equal(result.session, undefined)
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_candidate_read"),
            false,
        )
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.storage.sets, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick reports a pending create reconciliation error", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_candidate_read", () => ({
            candidate: null,
            placement: null,
            generation: 4,
            quota_stop: null,
            pending_create: "pending-1",
            fenced: [],
            diagnostic: null,
        }))

        // Act
        const result = JSON.parse((await h.tool("fleet_tick").execute({}, { sessionID: PARENT })).content) as Record<
            string,
            unknown
        >

        // Assert
        assert.equal(result.action, "error")
        assert.match(String(result.reason), /pending-1/)
        assert.match(String(result.reason), /release_pending_create/)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.storage.sets, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick create guard blocks a pending create that appears after reconciliation", async () => {
    // Arrange
    const h = await harness()
    try {
        let reads = 0
        h.setEngine("loop_candidate_read", () => {
            reads += 1
            return reads <= 2
                ? {
                      candidate: null,
                      placement: null,
                      generation: 2,
                      quota_stop: null,
                      pending_create: null,
                      fenced: [],
                      diagnostic: null,
                  }
                : {
                      candidate: null,
                      placement: null,
                      generation: 5,
                      quota_stop: null,
                      pending_create: "pending-9",
                      fenced: [],
                      diagnostic: null,
                  }
        })

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /still unresolved \(pending-9\)/)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_create_reserve"),
            false,
        )
        assert.deepEqual(h.storage.sets, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick keeps an unknown create failure pending and releases nothing", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.create = async () => {
            throw Object.assign(new Error("create timeout"), { _tag: "UnknownError" })
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /create timeout/)
        assert.equal(h.sessionCalls.create.length, 1)
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_create_release"),
            false,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick retries a stale create resolve once and tracks the created session", async () => {
    // Arrange
    const h = await harness()
    try {
        let candidateReads = 0
        let resolves = 0
        h.setEngine("loop_candidate_read", () => {
            candidateReads += 1
            if (candidateReads <= 3) {
                return {
                    candidate: null,
                    placement: null,
                    generation: 2,
                    quota_stop: null,
                    pending_create: null,
                    fenced: [],
                    diagnostic: null,
                }
            }
            return {
                candidate: null,
                placement: null,
                generation: 3,
                quota_stop: null,
                pending_create: "ticker-owner",
                fenced: [],
                diagnostic: null,
            }
        })
        h.setEngine("loop_create_reserve", () => ({ action: "reserved", generation: 1 }))
        h.setEngine("loop_create_resolve", () => {
            resolves += 1
            return resolves === 1 ? { action: "stale", generation: 3 } : { action: "resolved", generation: 4 }
        })

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, true)
        assert.equal(h.sessionCalls.create.length, 1)
        const calls = h.engineCalls.filter((call) => call.method === "loop_create_resolve")
        assert.deepEqual(
            calls.map((call) => call.params),
            [
                { id: "ticker-owner", generation: 1, session: "ses_created" },
                { id: "ticker-owner", generation: 3, session: "ses_created" },
            ],
        )
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick fails closed when a create resolve remains stale after one retry", async () => {
    // Arrange
    const h = await harness()
    try {
        let candidateReads = 0
        h.setEngine("loop_candidate_read", () => {
            candidateReads += 1
            return candidateReads <= 3
                ? {
                      candidate: null,
                      placement: null,
                      generation: 2,
                      quota_stop: null,
                      pending_create: null,
                      fenced: [],
                      diagnostic: null,
                  }
                : {
                      candidate: null,
                      placement: null,
                      generation: 3,
                      quota_stop: null,
                      pending_create: "ticker-owner",
                      fenced: [],
                      diagnostic: null,
                  }
        })
        h.setEngine("loop_create_reserve", () => ({ action: "reserved", generation: 1 }))
        h.setEngine("loop_create_resolve", () => ({ action: "stale", generation: 3 }))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /remained stale after a retry/)
        assert.equal(h.sessionCalls.create.length, 1)
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_create_resolve").length, 2)
        assert.deepEqual(h.storage.sets, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick forgets in-memory tracking after a typed not-found and creates one replacement", async () => {
    // Arrange
    const h = await harness()
    try {
        const startLoop = async () => {
            const first = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
            if (first.started !== true) throw new Error("setup: the loop did not start")
            await flush()
        }
        await startLoop()
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_created") throw { _tag: "SessionNotFoundError", sessionID }
            return sessionInfo(sessionID)
        }

        // Act
        const second = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(second.started, true)
        assert.equal(h.sessionCalls.create.length, 2)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick reports an orchestrator lookup failure as no parent and logs it", async () => {
    // Arrange
    const h = await harness()
    try {
        let calls = 0
        h.behavior.list = async () => {
            calls += 1
            if (calls === 1) return { data: [] }
            throw new Error("orchestrator list offline")
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /must be a subagent of a foreground fleet agent session/)
        assert.ok(
            h.logs.warn.some(
                (line) => line.includes("cannot find a parent session") && line.includes("orchestrator list offline"),
            ),
        )
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick rotation keeps the old loop when a duplicate Fleet loop exists", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        const get = h.behavior.get
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" || sessionID === "ses_extra" ? loopInfo(sessionID) : await get(sessionID)
        h.behavior.list = async () => ({
            data: [sessionInfo(PARENT), loopInfo("ses_live"), loopInfo("ses_extra")],
        })
        h.setEngine("loop_decision", decisionSequence([{ action: "rotate" }, { action: "tick" }]))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /other Fleet loops.*ses_extra/)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(
            h.sessionCalls.update.filter((call) => call.archived === true),
            [],
        )
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_live")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick rotation keeps the old loop when discovery cannot list sessions", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.list = async () => {
            throw new Error("list offline")
        }
        h.setEngine("loop_decision", decisionSequence([{ action: "rotate" }, { action: "tick" }]))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /list offline/)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(
            h.sessionCalls.update.filter((call) => call.archived === true),
            [],
        )
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_live")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick create guard blocks a parentless placement that appears after reconciliation", async () => {
    // Arrange
    const h = await harness()
    try {
        let reads = 0
        h.setEngine("loop_candidate_read", () => {
            reads += 1
            return reads <= 2
                ? {
                      candidate: null,
                      placement: null,
                      generation: 2,
                      quota_stop: null,
                      pending_create: null,
                      fenced: [],
                      diagnostic: null,
                  }
                : {
                      candidate: null,
                      placement: "ses_ghost",
                      generation: 5,
                      quota_stop: null,
                      pending_create: null,
                      fenced: [],
                      diagnostic: null,
                  }
        })
        const get = h.behavior.get
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_ghost" ? loopInfo("ses_ghost", { parentID: null }) : await get(sessionID)

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /must be a subagent of a foreground fleet agent session \(ses_ghost\)/)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_create_reserve"),
            false,
        )
        assert.deepEqual(h.storage.sets, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick keeps an unresolved pending create blocked after two complete empty listings 120 seconds apart", async () => {
    // Arrange
    let now = 0
    let pending: string | null = "pending-1"
    const releases: Array<{ id?: string; generation?: number }> = []
    const h = await harness({ clock: { now: () => now } })
    try {
        h.setEngine("loop_candidate_read", () => ({
            candidate: null,
            placement: null,
            generation: 4,
            quota_stop: null,
            pending_create: pending,
            fenced: [],
            diagnostic: null,
        }))
        h.setEngine("loop_create_release", (params) => {
            releases.push(params)
            pending = null
            return { action: "released", generation: 5 }
        })

        const first = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        if (first.started !== false || !/pending-1/.test(String(first.reason))) {
            throw new Error(`setup: expected a pending tick refusal naming pending-1, got ${JSON.stringify(first)}`)
        }
        now = 119_000
        const second = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        if (second.started !== false || releases.length !== 0) {
            throw new Error(`setup: pending create released before 120 seconds: ${JSON.stringify(second)}`)
        }
        now = 120_000

        // Act
        const third = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(third.started, false)
        assert.match(String(third.reason), /pending-1/)
        assert.match(String(third.reason), /restart the OpenCode host.*release_pending_create/)
        assert.deepEqual(releases, [])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), undefined)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick proceeds without reconciling while the maintenance lease is held", async () => {
    // Arrange
    const lease = memoryMaintenanceLease()
    lease.tryAcquire(ROOT, "other-operation")
    const h = await harness({ lease })
    try {
        const get = h.behavior.get
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_orphan" ? loopInfo("ses_orphan") : await get(sessionID)
        h.behavior.list = async () => ({ data: [sessionInfo(PARENT), loopInfo("ses_orphan")] })

        // Act
        const result = JSON.parse((await h.tool("fleet_tick").execute({}, { sessionID: PARENT })).content) as Record<
            string,
            unknown
        >

        // Assert
        assert.equal(result.action, "proceed")
        assert.equal(result.session, undefined)
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_lease_acquire" || call.method === "loop_candidate_read"),
            false,
        )
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.storage.sets, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Contract case for the agent registry stubs below, run against the installed
// host client: `agent.get` raises AgentNotFoundError for a missing agent. The
// host declares no such error for session create or agent switch.
const missingAgentError: AgentNotFoundError = {
    _tag: "AgentNotFoundError",
    agentID: "fleet-loop",
    message: "Agent not found: fleet-loop",
}

test("the installed host client raises AgentNotFoundError for a missing agent lookup", async () => {
    // Arrange
    const client = OpenCode.make({
        baseUrl: "http://host.invalid",
        fetch: (async () => Response.json(missingAgentError, { status: 404 })) as unknown as typeof fetch,
    })

    // Act
    const [lookup] = await Promise.allSettled([client.agent.get({ agentID: "fleet-loop" })])

    // Assert
    assert.equal(lookup.status === "rejected" && isAgentNotFoundError(lookup.reason), true)
})

// Unit cases for typed create refusals through the public tick handler.
const createRefusalCases = [
    {
        name: "a confirmed missing agent names the install step",
        failure: new Error("session refused"),
        lookup: async (): Promise<unknown> => {
            throw missingAgentError
        },
        reason:
            "The Fleet loop requires agent fleet-loop and a parent foreground fleet agent session: " +
            "session refused. Install agents/fleet-loop.md and reload OpenCode.",
    },
    {
        name: "an unrelated refusal gives no install step",
        failure: new Error("transport closed."),
        lookup: async (): Promise<unknown> => ({}),
        reason: "The Fleet loop requires agent fleet-loop and a parent foreground fleet agent session: transport closed.",
    },
    {
        name: "an unanswered agent lookup gives no install step",
        failure: new Error("transport closed"),
        lookup: async (): Promise<unknown> => {
            throw new Error("registry offline")
        },
        reason: "The Fleet loop requires agent fleet-loop and a parent foreground fleet agent session: transport closed.",
    },
]

for (const refusal of createRefusalCases) {
    test(`tick create refusal: ${refusal.name}`, async () => {
        // Arrange
        const h = await harness()
        h.behavior.create = async () => {
            throw refusal.failure
        }
        h.behavior.getAgent = refusal.lookup
        try {
            // Act
            const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

            // Assert
            assert.deepEqual(result, { started: false, reason: refusal.reason })
        } finally {
            h.runCleanup()
        }
    })
}
