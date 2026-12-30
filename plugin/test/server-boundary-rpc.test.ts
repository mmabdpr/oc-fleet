// RPC handler collaboration/contract tests: each handler is exercised through
// the narrow FleetServerRpcHandlers contract with a fake host and injected
// engine/logging ports.
import assert from "node:assert/strict"
import test from "node:test"
import { ENGINE_PROTOCOL, ENGINE_VERSION } from "../src/engine.ts"
import {
    LOOP_TITLE,
    loopModelMarkerKey,
    loopParentKey,
    loopRoutingMarkerKey,
    loopSessionKey,
    resolveAgentModels,
    routingFingerprint,
    serializeAppliedModel,
} from "../src/loop-session.ts"
import { nodeFilesystem } from "../src/ports.ts"
import { loadPluginVersion } from "../src/version.ts"
import {
    AGENT_MODEL_CONFIG,
    PARENT,
    ROOT,
    createHarness,
    deferred,
    engineMethods,
    flush,
    harness,
    loopInfo,
    memoryMaintenanceLease,
    sessionInfo,
} from "./support/server-boundary.ts"
import { readProjectConfig } from "../src/server.ts"
import type { MaintenanceLease } from "../src/server.ts"
import { memoryFilesystem } from "./contracts/filesystem.ts"

const PLUGIN_VERSION = loadPluginVersion(nodeFilesystem)

// ---------------------------------------------------------------------------
// RPC handlers
// ---------------------------------------------------------------------------

// Test kind: collaboration test between the ping handler, engine port, and PluginLog.
test("ping returns engine metadata and emits catalog events", async () => {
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
        assert.equal(Object.hasOwn(result, "loading_log"), false)
        const records = capturedRecords(h)
        assert.ok(
            records.some(
                (entry) =>
                    entry.record.event === "plugin.rpc.call" &&
                    entry.record.attrs?.method === "ping" &&
                    entry.record.outcome === "ok",
            ),
        )
        assert.ok(
            records.some((entry) => entry.record.event === "plugin.port.call" && entry.record.attrs?.method === "ping"),
        )
    } finally {
        h.runCleanup()
    }
})

// Test kind: collaboration test between the ping RPC handler, engine port,
// and PluginLog when the engine reports a failure.
test("ping reports engine failures and emits a catalog event", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("ping", () => {
            throw "engine offline"
        })

        // Act
        const result = (await h.handlers().ping({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.ok, false)
        assert.equal(result.engine, "engine offline")
        assert.equal(result.initialized, false)
        assert.equal(result.plugin_version, PLUGIN_VERSION)
        assert.equal(Object.hasOwn(result, "loading_log"), false)
        assert.ok(
            capturedRecords(h).some(
                (entry) =>
                    entry.record.event === "plugin.rpc.call" &&
                    entry.record.attrs?.method === "ping" &&
                    entry.record.outcome === "ok",
            ),
        )
    } finally {
        h.runCleanup()
    }
})

for (const [label, input] of [
    ["empty", {}],
    ["blank", { root: "   " }],
    ["numeric", { root: 42 }],
    ["null", null],
] as const) {
    // Test kind: contract test for the ping input root requirement.
    test(`ping rejects ${label} requests without a root`, async () => {
        // Arrange
        const h = await harness()
        try {
            // Act
            const pending = h.handlers().ping(input)

            // Assert
            await assert.rejects(pending, /missing its project root/)
        } finally {
            h.runCleanup()
        }
    })
}

// Test kind: collaboration test between the ensure RPC handler, engine port,
// and PluginLog.
test("ensure returns the engine payload with the plugin version", async () => {
    // Arrange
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

        // Act
        const result = (await h.handlers().ensure({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.plugin_version, PLUGIN_VERSION)
        assert.equal(result.restarted, true)
        assert.equal(Object.hasOwn(result, "loading_log"), false)
    } finally {
        h.runCleanup()
    }
})

// Test kind: collaboration test between RPC status ingress, the injected root
// query, and the engine port. A session running in a managed worktree reads
// status under the main board key.
test("RPC status from a managed worktree resolves to the main board key", async () => {
    // Arrange
    const mainRoot = "/repo"
    const worktreeRoot = "/worktree"
    const h = await harness({
        root: mainRoot,
        boardRoot: {
            async resolve(location) {
                const directory = typeof location.directory === "string" ? location.directory.trim() : ""
                if (directory === worktreeRoot) return { ok: true, root: mainRoot, worktree: true }
                return { ok: true, root: directory, worktree: false }
            },
        },
        configByRoot: { [mainRoot]: AGENT_MODEL_CONFIG },
    })
    try {
        h.setEngine("status", () => ({ initialized: true, root: mainRoot }))

        // Act
        const response = (await h.handlers().call({ root: worktreeRoot, method: "status" })) as {
            result: Record<string, unknown>
        }

        // Assert
        const statusCall = h.engineCalls.findLast((call) => call.method === "status")
        assert.equal(statusCall?.root, mainRoot)
        assert.equal(response.result.initialized, true)
        assert.equal(response.result.plugin_version, PLUGIN_VERSION)
        assert.equal(
            h.engineCalls.some((call) => call.root === worktreeRoot),
            false,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: collaboration test between RPC command ingress, the injected root
// query, and the engine port. A worktree command targets the main board.
test("RPC command from a managed worktree targets the main board key", async () => {
    // Arrange
    const mainRoot = "/repo"
    const worktreeRoot = "/worktree"
    const h = await harness({
        root: mainRoot,
        boardRoot: {
            async resolve(location) {
                const directory = typeof location.directory === "string" ? location.directory.trim() : ""
                if (directory === worktreeRoot) return { ok: true, root: mainRoot, worktree: true }
                return { ok: true, root: directory, worktree: false }
            },
        },
        configByRoot: { [mainRoot]: AGENT_MODEL_CONFIG },
    })
    try {
        h.setEngine("ensure", () => ({
            ok: true,
            root: mainRoot,
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
            restarted: false,
        }))

        // Act
        const result = (await h.handlers().ensure({ root: worktreeRoot })) as Record<string, unknown>

        // Assert
        const ensureCall = h.engineCalls.findLast((call) => call.method === "ensure")
        assert.equal(ensureCall?.root, mainRoot)
        assert.equal(result.plugin_version, PLUGIN_VERSION)
        assert.equal(
            h.engineCalls.some((call) => call.root === worktreeRoot),
            false,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: collaboration test between RPC resolution failure and the engine
// and storage ports. A failed root resolution dispatches no board call and
// reports no location or session identifier.
test("RPC resolution failure dispatches no board call and hides the location", async () => {
    // Arrange
    const mainRoot = "/repo"
    const secretRoot = "/secret/worktree"
    const h = await harness({
        root: mainRoot,
        boardRoot: {
            async resolve(location) {
                const directory = typeof location.directory === "string" ? location.directory.trim() : ""
                if (directory === secretRoot) return { ok: false, reason: "managed_without_linkage" }
                return { ok: true, root: directory, worktree: false }
            },
        },
    })
    try {
        const before = h.engineCalls.length

        // Act
        const pending = h.handlers().call({ root: secretRoot, method: "status" })

        // Assert
        await assert.rejects(pending, (error: unknown) => {
            assert.ok(error instanceof Error)
            assert.match(error.message, /board root is unavailable \(managed_without_linkage\)/)
            assert.equal(error.message.includes(secretRoot), false)
            return true
        })
        assert.equal(h.engineCalls.length, before)
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: collaboration test for ensure failure propagation and logging.
test("ensure rethrows engine failures and records an error event", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("ensure", () => {
            throw "no engine"
        })

        // Act
        const pending = h.handlers().ensure({ root: ROOT })

        // Assert
        await assert.rejects(pending, (error: unknown) => error === "no engine")
        assert.ok(
            capturedRecords(h).some(
                (entry) =>
                    entry.record.event === "plugin.rpc.call" &&
                    entry.record.attrs?.method === "ensure" &&
                    entry.record.outcome === "error",
            ),
        )
    } finally {
        h.runCleanup()
    }
})

function capturedRecords(h: Awaited<ReturnType<typeof harness>>) {
    return h.pluginRecords.map((entry) => ({
        origin: entry.origin,
        root: entry.root,
        record: entry.record as {
            event: string
            attrs?: Record<string, unknown>
            outcome?: string
            dur_us?: number
        },
    }))
}

for (const [method, origin, spoofedOrigin] of [
    ["gui_log", "gui", "tui"],
    ["tui_log", "tui", "gui"],
] as const) {
    // Test kind: contract test for dedicated log ingress origins and closed-record filtering.
    test(`${method} counts only valid closed records at the hardcoded ${origin} origin`, async () => {
        // Arrange
        const h = await harness()
        try {
            const before = h.engineCalls.length
            const setsBefore = h.storage.sets.length
            const removesBefore = h.storage.removes.length
            const retargets: Array<{ sessionID: string; model: unknown }> = []
            h.host.session.setModel = async (input) => {
                retargets.push(input)
            }
            const records = [
                { event: "ui.action.invoke", attrs: { action: "claim" } },
                { event: "free.text", attrs: { message: "not allowed" } },
                { event: "ui.view.open", attrs: { view: "board" } },
            ]

            // Act
            const result = (await h.handlers()[method]({
                root: ROOT,
                origin: spoofedOrigin,
                records,
            })) as { accepted: number }

            // Assert
            assert.deepEqual(result, { accepted: 2 })
            const enqueued = capturedRecords(h).filter((entry) => entry.origin === origin)
            assert.equal(enqueued.length, 2)
            assert.deepEqual(
                enqueued.map((entry) => entry.origin),
                [origin, origin],
            )
            assert.deepEqual(
                enqueued.map((entry) => entry.record.event),
                ["ui.action.invoke", "ui.view.open"],
            )
            assert.equal(
                enqueued.some((entry) => entry.record.attrs?.origin !== undefined),
                false,
            )
            assert.equal(h.engineCalls.length, before)
            assert.equal(h.storage.sets.length, setsBefore)
            assert.equal(h.storage.removes.length, removesBefore)
            assert.deepEqual(h.sessionCalls.create, [])
            assert.deepEqual(h.sessionCalls.update, [])
            assert.deepEqual(h.sessionCalls.switchAgent, [])
            assert.deepEqual(h.sessionCalls.remove, [])
            assert.deepEqual(retargets, [])
        } finally {
            h.runCleanup()
        }
    })
}

// Test kind: collaboration test between the UI log RPCs, root validation, and PluginLog.
test("gui_log and tui_log retain validated target roots across workspaces", async () => {
    // Arrange
    const h = await harness()
    try {
        const otherRoot = "/repo-other"

        // Act
        const results = await Promise.all([
            h.handlers().gui_log({
                root: ` ${ROOT} `,
                records: [{ event: "ui.action.invoke", attrs: { action: "claim" } }],
            }),
            h.handlers().tui_log({
                root: otherRoot,
                records: [{ event: "ui.view.open", attrs: { view: "board" } }],
            }),
        ])

        // Assert
        assert.deepEqual(results, [{ accepted: 1 }, { accepted: 1 }])
        const userLogs = capturedRecords(h).filter(
            (entry) => entry.record.event === "ui.action.invoke" || entry.record.event === "ui.view.open",
        )
        assert.deepEqual(
            userLogs.map((entry) => ({
                origin: entry.origin,
                root: entry.root,
                event: entry.record.event,
            })),
            [
                { origin: "gui", root: ROOT, event: "ui.action.invoke" },
                { origin: "tui", root: otherRoot, event: "ui.view.open" },
            ],
        )
    } finally {
        h.runCleanup()
    }
})

// Test kind: collaboration test between the UI log RPCs, PluginLog transport, and engine ingest port.
test("production PluginLog wiring transports gui_log and tui_log batches with validated roots", async () => {
    // Arrange
    const h = await harness({ realPluginLog: true })
    try {
        const otherRoot = "/repo-other"

        // Act
        const results = await Promise.all([
            h.handlers().gui_log({
                root: ` ${ROOT} `,
                records: [{ event: "ui.action.invoke", attrs: { action: "claim" } }],
            }),
            h.handlers().tui_log({
                root: otherRoot,
                records: [{ event: "ui.view.open", attrs: { view: "board" } }],
            }),
        ])
        await h.drainLogTimers()

        // Assert
        assert.deepEqual(results, [{ accepted: 1 }, { accepted: 1 }])
        assert.equal(h.pluginRecords.length, 0)
        const userBatches = h.engineIngestCalls
            .filter((call) => call.origin !== "plugin")
            .map((call) => ({
                origin: call.origin,
                root: call.root,
                events: call.records.map((record) => record.event),
            }))
        assert.deepEqual(userBatches, [
            { origin: "gui", root: ROOT, events: ["ui.action.invoke"] },
            { origin: "tui", root: otherRoot, events: ["ui.view.open"] },
        ])
        assert.equal(
            h.engineIngestCalls.some(
                (call) =>
                    call.origin === "plugin" &&
                    call.root === ROOT &&
                    call.records.some((record) => record.event === "plugin.rpc.call"),
            ),
            true,
        )
        assert.ok(h.engineRoots.includes(ROOT))
        assert.ok(h.engineRoots.includes(otherRoot))
    } finally {
        h.runCleanup()
    }
})

// Test kind: collaboration test across the server, PluginLog, and engine port boundary.
test("production log transport without an engine ingest port drops as no_capability without failing the request", async () => {
    // Arrange
    const h = await harness({ realPluginLog: true, withoutEngineIngest: true })
    try {
        const engineResolutionsBefore = h.engineRoots.length

        // Act
        const result = await h.handlers().gui_log({
            root: ROOT,
            records: [{ event: "ui.action.invoke", attrs: { action: "claim" } }],
        })
        await h.drainLogTimers()

        // Assert
        assert.deepEqual(result, { accepted: 1 })
        assert.equal(h.pluginRecords.length, 0)
        assert.ok(h.engineRoots.length > engineResolutionsBefore)
        assert.equal(h.engineIngestCalls.length, 0)
        assert.equal(h.logTimerDelays.includes(1000), true)
    } finally {
        h.runCleanup()
    }
})

// Test kind: boundary wiring test for the production node timer adapter.
test("production log timer replaces a pending timer when 64 queued records trigger an immediate flush", async () => {
    // Arrange
    const h = await harness({ realPluginLog: true, realLogTimer: true })
    try {
        const batch = Array.from({ length: 63 }, () => ({
            event: "ui.action.invoke",
            attrs: { action: "claim" },
        }))

        // Act
        const first = await h.handlers().gui_log({
            root: ROOT,
            records: [{ event: "ui.action.invoke", attrs: { action: "claim" } }],
        })
        const second = await h.handlers().gui_log({ root: ROOT, records: batch })

        // Assert
        assert.deepEqual([first, second], [{ accepted: 1 }, { accepted: 63 }])
        assert.equal(h.pluginRecords.length, 0)
        assert.ok(h.engineRoots.includes(ROOT))
    } finally {
        h.runCleanup()
    }
})

for (const method of ["gui_log", "tui_log"] as const) {
    for (const [label, input, error] of [
        ["missing root", { records: [] }, /missing its project root/],
        ["non-array records", { root: ROOT, records: "nope" }, /fleet log batch requires an array/],
        [
            "more than 64 records",
            {
                root: ROOT,
                records: Array.from({ length: 65 }, () => ({ event: "ui.action.invoke", attrs: { action: "claim" } })),
            },
            /fleet log batch requires an array/,
        ],
    ] as const) {
        // Test kind: contract test for dedicated log input validation before engine or PluginLog side effects.
        test(`${method} rejects ${label} before touching the engine`, async () => {
            // Arrange
            const h = await harness()
            try {
                const before = h.engineCalls.length

                // Act
                const pending = h.handlers()[method](input)

                // Assert
                await assert.rejects(pending, error)
                assert.equal(h.engineCalls.length, before)
            } finally {
                h.runCleanup()
            }
        })
    }
}

for (const method of ["log_ingest", "gui_log", "tui_log"] as const) {
    // Test kind: contract test for rejecting write-only methods through the read call bridge before side effects.
    test(`call rejects ${method} before touching the engine or logging writes`, async () => {
        // Arrange
        const h = await harness()
        try {
            const engineCallsBefore = h.engineCalls.length
            const recordsBefore = h.pluginRecords.length

            // Act
            const pending = h.handlers().call({ root: ROOT, method })

            // Assert
            await assert.rejects(pending, (error: unknown) => {
                const failure = error as Error & { code?: string }
                assert.equal(failure.code, "method_not_allowed")
                assert.match(failure.message, new RegExp(method))
                return true
            })
            assert.equal(h.engineCalls.length, engineCallsBefore)
            assert.equal(h.pluginRecords.length, recordsBefore + 1)
            const rejectedCall = capturedRecords(h).find(
                (entry) =>
                    entry.record.event === "plugin.rpc.call" &&
                    entry.record.attrs?.method === "call" &&
                    entry.record.outcome === "error",
            )
            assert.ok(rejectedCall)
        } finally {
            h.runCleanup()
        }
    })
}

// Test kind: contract test for direct ping additive capability stripping.
test("direct ping strips additive capabilities and undeclared fields", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("ping", () => ({
            ok: true,
            root: ROOT,
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
            capabilities: ["log_ingest"],
            extra: "not part of the ping contract",
        }))

        // Act
        const direct = (await h.handlers().ping({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(Object.hasOwn(direct, "capabilities"), false)
        assert.equal(Object.hasOwn(direct, "extra"), false)
        assert.equal(direct.protocol, ENGINE_PROTOCOL)
        assert.equal(direct.version, ENGINE_VERSION)
    } finally {
        h.runCleanup()
    }
})

// Test kind: contract test for ping additive capability stripping through the read call bridge.
test("packed ping through call strips additive capabilities", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("ping", () => ({
            ok: true,
            root: ROOT,
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
            capabilities: ["log_ingest"],
        }))

        // Act
        const packed = (await h.handlers().call({ root: ROOT, method: "ping" })) as {
            result: Record<string, unknown>
        }

        // Assert
        assert.equal(Object.hasOwn(packed.result, "capabilities"), false)
        assert.equal(packed.result.protocol, ENGINE_PROTOCOL)
    } finally {
        h.runCleanup()
    }
})

// Test kind: contract test for additive capability stripping.
test("direct ensure strips additive capabilities while keeping plugin fields", async () => {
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
            capabilities: ["log_ingest"],
        }))

        // Act
        const direct = (await h.handlers().ensure({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(Object.hasOwn(direct, "capabilities"), false)
        assert.equal(direct.plugin_version, PLUGIN_VERSION)
        assert.equal(direct.restarted, false)
        assert.equal(Object.hasOwn(direct, "loading_log"), false)
    } finally {
        h.runCleanup()
    }
})

// Test kind: contract test for ensure additive capability stripping through the read call bridge.
test("packed ensure through call strips additive capabilities while keeping plugin fields", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("ensure", () => ({
            ok: true,
            root: ROOT,
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
            restarted: true,
            capabilities: ["log_ingest"],
        }))

        // Act
        const packed = (await h.handlers().call({ root: ROOT, method: "ensure" })) as {
            result: Record<string, unknown>
        }

        // Assert
        assert.equal(Object.hasOwn(packed.result, "capabilities"), false)
        assert.equal(packed.result.plugin_version, PLUGIN_VERSION)
        assert.equal(packed.result.restarted, true)
    } finally {
        h.runCleanup()
    }
})

// Test kind: collaboration test for server-side catalog event emission.
test("RPC and engine port boundaries emit closed plugin events", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("ping", () => ({
            ok: true,
            root: ROOT,
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
            capabilities: ["log_ingest"],
        }))

        // Act
        await h.handlers().ping({ root: ROOT })

        // Assert
        const records = capturedRecords(h)
        assert.ok(
            records.some(
                (entry) =>
                    entry.origin === "plugin" &&
                    entry.record.event === "plugin.rpc.call" &&
                    entry.record.attrs?.method === "ping" &&
                    entry.record.outcome === "ok" &&
                    typeof entry.record.dur_us === "number",
            ),
        )
        assert.ok(
            records.some(
                (entry) =>
                    entry.record.event === "plugin.port.call" &&
                    entry.record.attrs?.port === "engine" &&
                    entry.record.attrs?.method === "ensure_compatible",
            ),
        )
        assert.ok(
            records.some(
                (entry) =>
                    entry.record.event === "plugin.port.call" &&
                    entry.record.attrs?.port === "engine" &&
                    entry.record.attrs?.method === "ping",
            ),
        )
        assert.ok(
            records.some(
                (entry) => entry.record.event === "plugin.engine.lifecycle" && entry.record.attrs?.action === "ready",
            ),
        )
        assert.ok(records.every((entry) => entry.origin === "plugin"))
    } finally {
        h.runCleanup()
    }
})

for (const [method, expectedToken] of [
    ["  Weird/Method!  ", "weird_method_"],
    ["///", "unknown"],
] as const) {
    // Test kind: contract test for closed method-token instrumentation through the call bridge.
    test(`call instrumentation maps method ${JSON.stringify(method)} to closed token ${expectedToken}`, async () => {
        // Arrange
        const h = await harness()
        try {
            h.setEngine(method, () => ({ ok: true }))

            // Act
            await h.handlers().call({ root: ROOT, method })

            // Assert
            const methods = capturedRecords(h)
                .filter((entry) => entry.record.event === "plugin.port.call" && entry.record.attrs?.port === "engine")
                .map((entry) => entry.record.attrs?.method)
            assert.ok(methods.includes(expectedToken))
        } finally {
            h.runCleanup()
        }
    })
}

// Test kind: contract test for the ensure response wrapped through call.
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

// Test kind: collaboration test between the call handler and engine port.
test("call board returns the rows and emits the engine port event", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("board", () => ["a", "b"])

        // Act
        const rows = (await h.handlers().call({ root: ROOT, method: "board" })) as { result: unknown }

        // Assert
        assert.deepEqual(rows.result, ["a", "b"])
        assert.ok(
            capturedRecords(h).some(
                (entry) => entry.record.event === "plugin.port.call" && entry.record.attrs?.method === "board",
            ),
        )
    } finally {
        h.runCleanup()
    }
})

test("call list returns the payload and emits the engine port event", async () => {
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
        assert.ok(
            capturedRecords(h).some(
                (entry) => entry.record.event === "plugin.port.call" && entry.record.attrs?.method === "list",
            ),
        )
    } finally {
        h.runCleanup()
    }
})

test("call counts returns a non-board payload and emits the engine port event", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("counts", () => ({ tasks: "not-an-array", counts: 5 }))

        // Act
        const counts = (await h.handlers().call({ root: ROOT, method: "counts" })) as { result: unknown }

        // Assert
        assert.deepEqual(counts.result, { tasks: "not-an-array", counts: 5 })
        assert.ok(
            capturedRecords(h).some(
                (entry) => entry.record.event === "plugin.port.call" && entry.record.attrs?.method === "counts",
            ),
        )
    } finally {
        h.runCleanup()
    }
})

test("call passes a scalar result through", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("scalar", () => 5)

        // Act
        const scalar = (await h.handlers().call({ root: ROOT, method: "scalar" })) as { result: unknown }

        // Assert
        assert.equal(scalar.result, 5)
        assert.ok(
            capturedRecords(h).some(
                (entry) => entry.record.event === "plugin.port.call" && entry.record.attrs?.method === "scalar",
            ),
        )
    } finally {
        h.runCleanup()
    }
})

test("call passes an empty result through", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("empty", () => null)

        // Act
        const empty = (await h.handlers().call({ root: ROOT, method: "empty" })) as { result: unknown }

        // Assert
        assert.equal(empty.result, null)
        assert.ok(
            capturedRecords(h).some(
                (entry) => entry.record.event === "plugin.port.call" && entry.record.attrs?.method === "empty",
            ),
        )
    } finally {
        h.runCleanup()
    }
})

// Test kind: contract test for the status response output shape.
test("call status attaches the plugin version without a loading log field", async () => {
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
        assert.equal(Object.hasOwn(status.result, "loading_log"), false)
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

// Test kind: collaboration test between the call handler, engine port, and PluginLog.
test("call rethrows engine failures and records an error event", async () => {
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
        assert.ok(
            capturedRecords(h).some(
                (entry) =>
                    entry.record.event === "plugin.rpc.call" &&
                    entry.record.attrs?.method === "call" &&
                    entry.record.outcome === "error",
            ),
        )
    } finally {
        h.runCleanup()
    }
})

test("pause records the pause and interrupts the tracked session", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { title: "Loop" })

        // Act
        const paused = (await h.handlers().pause({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(paused, { paused: true, session: "ses_live" })
        assert.deepEqual(h.sessionCalls.interrupt, ["ses_live"])
        assert.ok(engineMethods(h).includes("loop_pause"))
    } finally {
        h.runCleanup()
    }
})

test("pause stays successful and logs when interrupting the tracked session fails", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { title: "Loop" })
        h.behavior.interrupt = async () => {
            throw new Error("interrupt denied")
        }

        // Act
        const stillPaused = (await h.handlers().pause({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(stillPaused, { paused: true, session: "ses_live" })
        assert.match(h.logs.error.find((line) => line.includes("pause interrupt failed")) ?? "", /interrupt denied/)
    } finally {
        h.runCleanup()
    }
})

test("pause without a tracked session interrupts nothing", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_live") throw new Error("session gone")
            return sessionInfo(sessionID)
        }

        // Act
        const noSession = (await h.handlers().pause({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(noSession, { paused: true })
        assert.deepEqual(h.sessionCalls.interrupt, [])
    } finally {
        h.runCleanup()
    }
})

const resumeCases = [
    { name: "resumes normally", verdict: undefined, expected: { paused: false } },
    {
        name: "reports a scheduled pause reason",
        verdict: { paused: true, paused_reason: "peak hours (01:00-04:00 UTC)" },
        expected: { paused: true, paused_reason: "peak hours (01:00-04:00 UTC)" },
    },
    { name: "reports a paused verdict without a reason", verdict: { paused: true }, expected: { paused: true } },
    { name: "treats a null verdict as resumed", verdict: null, expected: { paused: false } },
]

for (const entry of resumeCases) {
    test(`resume ${entry.name}`, async () => {
        // Arrange
        const h = await harness()
        try {
            if (entry.verdict !== undefined) h.setEngine("loop_resume", () => entry.verdict)

            // Act
            const resumed = await h.handlers().resume({ root: ROOT })

            // Assert
            assert.deepEqual(resumed, entry.expected)
            assert.ok(engineMethods(h).includes("loop_resume"))
        } finally {
            h.runCleanup()
        }
    })
}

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

test("loop prefers an existing host parent over a different remembered parent", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.storage.values.set(loopParentKey(ROOT), "ses_remembered")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live"
                ? sessionInfo("ses_live", { title: null, parentID: "ses_host" })
                : sessionInfo(sessionID)

        // Act
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.parent, "ses_host")
        assert.ok(!h.sessionCalls.get.includes("ses_remembered"))
    } finally {
        h.runCleanup()
    }
})

test("loop falls back to the remembered parent when the host parent is missing", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.storage.values.set(loopParentKey(ROOT), "ses_remembered")
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_live") {
                return sessionInfo("ses_live", { title: null, parentID: "ses_missing" })
            }
            if (sessionID === "ses_missing") throw new Error("session not found")
            return sessionInfo(sessionID)
        }

        // Act
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.parent, "ses_remembered")
        assert.ok(h.sessionCalls.get.includes("ses_missing"))
        assert.ok(h.sessionCalls.get.includes("ses_remembered"))
    } finally {
        h.runCleanup()
    }
})

test("loop falls back to the remembered parent when the host parent names itself", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_self")
        h.storage.values.set(loopParentKey(ROOT), "ses_remembered")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_self"
                ? sessionInfo("ses_self", { title: null, parentID: "ses_self" })
                : sessionInfo(sessionID)

        // Act
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.parent, "ses_remembered")
    } finally {
        h.runCleanup()
    }
})

test("loop status reads and writes only current scoped storage keys", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.storage.values.set(loopParentKey(ROOT), "ses_remembered")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? sessionInfo("ses_live", { title: null, parentID: null }) : sessionInfo(sessionID)
        const reads: string[] = []
        h.behavior.storageGet = async (key) => {
            reads.push(key)
            return h.storage.values.get(key)
        }
        const retargets: Array<{ sessionID: string; model: unknown }> = []
        h.host.session.setModel = async (input) => {
            retargets.push(input)
        }
        const agentsBefore = new Map(h.agentModels)

        // Act
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.session, "ses_live")
        assert.equal(result.parent, "ses_remembered")
        assert.deepEqual([...new Set(reads)], [loopSessionKey(ROOT), loopParentKey(ROOT)])
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.update, [])
        assert.deepEqual(h.sessionCalls.switchAgent, [])
        assert.deepEqual(h.sessionCalls.remove, [])
        assert.deepEqual(h.sessionCalls.interrupt, [])
        assert.deepEqual(h.sessionCalls.compact, [])
        assert.deepEqual(h.sessionCalls.wait, [])
        assert.deepEqual(h.sessionCalls.prompt, [])
        assert.deepEqual(retargets, [])
        assert.deepEqual(h.agentModels, agentsBefore)
        assert.deepEqual(
            h.engineCalls.map((call) => call.method),
            ["loop_candidate_read", "loop_status"],
        )
    } finally {
        h.runCleanup()
    }
})

test("loop status on a tracking miss is read-only", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_created" ? loopInfo("ses_created", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)
        await h.handlers().tick({ root: ROOT })
        await h.flush()
        const visible = h.behavior.get
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_created") throw new Error("temporarily hidden")
            return await visible(sessionID)
        }
        const reads: string[] = []
        const readStorage = h.behavior.storageGet
        h.behavior.storageGet = async (key) => {
            reads.push(key)
            return await readStorage(key)
        }
        const retargets: Array<{ sessionID: string; model: unknown }> = []
        h.host.session.setModel = async (input) => {
            retargets.push(input)
        }
        const setsBefore = h.storage.sets.length
        const removesBefore = h.storage.removes.length
        const mutationsBefore = {
            create: h.sessionCalls.create.length,
            update: h.sessionCalls.update.length,
            remove: h.sessionCalls.remove.length,
            switchAgent: h.sessionCalls.switchAgent.length,
            interrupt: h.sessionCalls.interrupt.length,
            compact: h.sessionCalls.compact.length,
            wait: h.sessionCalls.wait.length,
            prompt: h.sessionCalls.prompt.length,
        }
        const engineBefore = h.engineCalls.length
        const agentsBefore = new Map(h.agentModels)

        // Act
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.session, undefined)
        assert.deepEqual([...new Set(reads)], [loopSessionKey(ROOT)])
        assert.equal(h.storage.sets.length, setsBefore)
        assert.equal(h.storage.removes.length, removesBefore)
        assert.deepEqual(
            {
                create: h.sessionCalls.create.length,
                update: h.sessionCalls.update.length,
                remove: h.sessionCalls.remove.length,
                switchAgent: h.sessionCalls.switchAgent.length,
                interrupt: h.sessionCalls.interrupt.length,
                compact: h.sessionCalls.compact.length,
                wait: h.sessionCalls.wait.length,
                prompt: h.sessionCalls.prompt.length,
            },
            mutationsBefore,
        )
        assert.deepEqual(retargets, [])
        assert.deepEqual(h.agentModels, agentsBefore)
        assert.deepEqual(
            h.engineCalls.slice(engineBefore).map((call) => call.method),
            ["loop_candidate_read", "loop_status"],
        )
    } finally {
        h.runCleanup()
        await h.flush()
    }
})

for (const withStatus of [false, true]) {
    test(`recovery selects scoped B after scoped tracking switches from A ${withStatus ? "after a status query" : "without a status query"}`, async () => {
        // Arrange
        const h = await loopModelHarness()
        try {
            h.storage.values.set(loopSessionKey(ROOT), "ses_a")
            h.behavior.get = async (sessionID) =>
                sessionID === "ses_a" || sessionID === "ses_b"
                    ? loopInfo(sessionID, { model: STALE_LOOP_MODEL })
                    : sessionInfo(sessionID)
            const retargets: Array<{ sessionID: string; model: unknown }> = []
            h.host.session.setModel = async (input) => {
                retargets.push(input)
            }
            let status: Record<string, unknown> | undefined
            if (withStatus) {
                status = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>
            }
            h.storage.values.set(loopSessionKey(ROOT), "ses_b")

            // Act
            const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

            // Assert
            const recovery = JSON.parse(result.content) as Record<string, unknown>
            assert.equal(recovery.action, "retargeted")
            assert.equal(recovery.session, "ses_b")
            assert.deepEqual(retargets, [{ sessionID: "ses_b", model: CONFIGURED_LOOP_MODEL }])
            assert.deepEqual(h.sessionCalls.create, [])
            if (withStatus) assert.equal(status?.session, "ses_a")
        } finally {
            h.runCleanup()
        }
    })
}

for (const withStatus of [false, true]) {
    test(`recovery selects a command-tracked loop after scoped tracking switches to B ${withStatus ? "after a status miss" : "without a status query"}`, async () => {
        // Arrange
        const h = await loopModelHarness()
        try {
            h.behavior.get = async (sessionID) =>
                sessionID === "ses_created" || sessionID === "ses_b"
                    ? loopInfo(sessionID, { model: STALE_LOOP_MODEL })
                    : sessionInfo(sessionID)
            await h.handlers().tick({ root: ROOT })
            await h.flush()
            const retargets: Array<{ sessionID: string; model: unknown }> = []
            h.host.session.setModel = async (input) => {
                retargets.push(input)
            }
            let status: Record<string, unknown> | undefined
            if (withStatus) {
                const visible = h.behavior.get
                h.behavior.get = async (sessionID) => {
                    if (sessionID === "ses_created") throw new Error("temporarily hidden")
                    return await visible(sessionID)
                }
                status = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>
                h.behavior.get = visible
            }
            h.storage.values.set(loopSessionKey(ROOT), "ses_b")

            // Act
            const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

            // Assert
            const recovery = JSON.parse(result.content) as Record<string, unknown>
            assert.equal(recovery.action, "retargeted")
            assert.equal(recovery.session, "ses_created")
            assert.deepEqual(retargets, [{ sessionID: "ses_created", model: CONFIGURED_LOOP_MODEL }])
            assert.equal(h.sessionCalls.create.length, 1)
            if (withStatus) assert.equal(status?.session, undefined)
        } finally {
            h.runCleanup()
        }
    })
}

test("loop reports no parent when the remembered parent cannot be read", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.setEngine("loop_status", () => ({ ticks: 4 }))
        h.behavior.storageGet = async (key) => {
            if (key === loopParentKey(ROOT)) throw new Error("storage offline")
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
        assert.deepEqual(paused, { paused: true, session: "ses_live" })
        assert.match(
            h.logs.warn.find((line) => line.includes("cannot inspect loop state after pause")) ?? "",
            /status offline/,
        )
    } finally {
        h.runCleanup()
    }
})

test("pause without a tracked session stays successful when loop status fails", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_status", () => {
            throw new Error("status offline")
        })

        // Act
        const paused = (await h.handlers().pause({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(paused, { paused: true })
        assert.deepEqual(h.sessionCalls.interrupt, [])
    } finally {
        h.runCleanup()
    }
})

test("pause still interrupts the tracked session when loop status fails", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) => sessionInfo(sessionID)
        h.setEngine("loop_status", () => {
            throw new Error("status offline")
        })

        // Act
        await h.handlers().pause({ root: ROOT })

        // Assert
        assert.deepEqual(h.sessionCalls.interrupt, ["ses_live"])
    } finally {
        h.runCleanup()
    }
})

const pauseDiscoveryFailureCases: Array<{
    name: string
    breakDiscovery: (h: LoopModelHarness) => void
}> = [
    {
        name: "list failure",
        breakDiscovery: (h) => {
            h.behavior.list = async () => {
                throw new Error("list offline")
            }
        },
    },
    {
        name: "corrupt lifecycle",
        breakDiscovery: (h) => {
            h.setEngine("loop_candidate_read", () => ({
                candidate: null,
                placement: null,
                generation: 2,
                quota_stop: null,
                pending_create: null,
                fenced: [],
                diagnostic: "corrupt lifecycle",
            }))
        },
    },
    {
        name: "repeated cursor",
        breakDiscovery: (h) => {
            h.behavior.list = async () => ({ data: [], continuation: "next" })
        },
    },
    {
        name: "candidate read failure",
        breakDiscovery: (h) => {
            h.setEngine("loop_candidate_read", () => {
                throw new Error("candidate read offline")
            })
        },
    },
]

for (const entry of pauseDiscoveryFailureCases) {
    test(`pause still interrupts the tracked session when discovery fails: ${entry.name}`, async () => {
        // Arrange
        const h = await harness()
        try {
            h.storage.values.set(loopSessionKey(ROOT), "ses_live")
            h.behavior.get = async (sessionID) =>
                sessionID === "ses_live" ? loopInfo("ses_live") : sessionInfo(sessionID)
            entry.breakDiscovery(h)

            // Act
            const paused = (await h.handlers().pause({ root: ROOT })) as Record<string, unknown>

            // Assert
            assert.deepEqual(paused, { paused: true, session: "ses_live" })
            assert.deepEqual(h.sessionCalls.interrupt, ["ses_live"])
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
}

test("pause interrupts the tracked live session when storage becomes unreadable", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        const first = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        if (first.started !== true) throw new Error("setup: the loop did not start")
        await flush()
        const live = h.storage.values.get(loopSessionKey(ROOT))
        if (typeof live !== "string" || live.length === 0) throw new Error("setup: the Fleet loop was not stored")
        const setsBefore = h.storage.sets.length
        h.behavior.storageGet = async () => {
            throw new Error("storage offline")
        }

        // Act
        const paused = (await h.handlers().pause({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(paused, { paused: true, session: live })
        assert.ok(h.sessionCalls.interrupt.includes(live))
        assert.equal(h.storage.sets.length, setsBefore)
    } finally {
        h.runCleanup()
        await flush()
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
        assert.deepEqual(idle, { paused: false, running: false, ticks: 0, state: "none", sessions: [] })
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
        assert.deepEqual(idle, { paused: false, running: false, ticks: 0, state: "none", sessions: [] })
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
        assert.deepEqual(result, {
            paused: true,
            paused_reason: "maintenance",
            running: false,
            ticks: 3,
            state: "none",
            sessions: [],
        })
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
        assert.deepEqual(result, {
            paused: false,
            running: false,
            ticks: 2,
            state: "none",
            sessions: [],
        })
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
        assert.ok(
            capturedRecords(h).some(
                (entry) =>
                    entry.record.event === "plugin.rpc.call" &&
                    entry.record.attrs?.method === "loop" &&
                    entry.record.outcome === "error",
            ),
        )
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
const ROUTED_CONFIG = JSON.stringify({ agent_models: ROUTED_AGENT_MODELS })

// The routed config with some agent roles replaced and any other top-level
// settings added, as an operator edit would leave it.
function editedConfig(roles: Record<string, string>, extra: Record<string, unknown> = {}): string {
    return JSON.stringify({ ...extra, agent_models: { ...ROUTED_AGENT_MODELS, ...roles } })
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

// ---------------------------------------------------------------------------
// Loop model status and recovery tools
// ---------------------------------------------------------------------------

const CONFIGURED_LOOP_MODEL = { providerID: "provider-loop", id: "loop-model", variant: "fast" }
const STALE_LOOP_MODEL = { providerID: "provider-x", id: "old-loop-model" }

function loopModelHarness(options: { lease?: MaintenanceLease } = {}) {
    return harness({ config: ROUTED_CONFIG, ...options })
}

type LoopModelHarness = Awaited<ReturnType<typeof loopModelHarness>>

// Two plugin instances attached to the same project root share one host storage
// backing, so tracking written by one is visible to the other.
function shareProjectStorage(...instances: LoopModelHarness[]): Map<string, unknown> {
    const values = new Map<string, unknown>()
    for (const instance of instances) {
        instance.behavior.storageGet = async (key) => values.get(key)
        instance.behavior.storageSet = async (key, value) => {
            values.set(key, value)
        }
        instance.behavior.storageRemove = async (key) => {
            values.delete(key)
        }
    }
    return values
}

// Collaboration test: the status tool reads the live host session and the
// persisted marker through read-only ports. The negative probe for wrong-port
// access is the recorded set of session commands, storage writes, engine calls,
// and agent transforms staying untouched while a mismatch is reported.
test("fleet_models reports a live mismatch without mutating session or host state", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)
        const agentsBefore = new Map(h.agentModels)
        const setsBefore = h.storage.sets.length
        const removesBefore = h.storage.removes.length

        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        const status = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(status.state, "mismatch")
        assert.equal(status.matches, false)
        assert.equal(status.session, "ses_live")
        assert.deepEqual(status.current_model, STALE_LOOP_MODEL)
        assert.deepEqual(status.configured_model, CONFIGURED_LOOP_MODEL)
        assert.equal(status.retarget_supported, false)
        assert.match(String(status.next_step), /replace the live loop session/)
        assert.deepEqual(h.agentModels, agentsBefore)
        assert.deepEqual(h.sessionCalls.switchAgent, [])
        assert.deepEqual(h.sessionCalls.update, [])
        assert.deepEqual(h.sessionCalls.remove, [])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(h.storage.sets.length, setsBefore)
        assert.equal(h.storage.removes.length, removesBefore)
        assert.deepEqual(
            h.engineCalls.filter((call) => call.method !== "loop_candidate_read"),
            [],
        )
    } finally {
        h.runCleanup()
    }
})

test("fleet_models keeps reporting a mismatch when the marker cannot be read", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)
        h.behavior.storageGet = async (key) => {
            if (key === loopModelMarkerKey(ROOT)) throw new Error("storage unavailable")
            return h.storage.values.get(key)
        }

        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        const status = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(status.state, "mismatch")
        assert.deepEqual(status.current_model, STALE_LOOP_MODEL)
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: status reads the routing fingerprint through the storage
// port; an unreadable fingerprint is treated as unknown while the live session
// model still drives the report.
test("fleet_models keeps reporting the live model when the routing fingerprint cannot be read", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)
        h.behavior.storageGet = async (key) => {
            if (key === loopRoutingMarkerKey(ROOT)) throw new Error("routing storage unavailable")
            return h.storage.values.get(key)
        }

        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        const status = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(status.state, "mismatch")
        assert.equal(status.routing_matches, undefined)
        assert.deepEqual(status.current_model, STALE_LOOP_MODEL)
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: recovery prefers an in-place retarget through the owned
// host session model capability and never creates a replacement.
test("fleet_model_recover retargets the live loop in place when the host supports it", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)
        const retargets: Array<{ sessionID: string; model: unknown }> = []
        h.host.session.setModel = async (input) => {
            retargets.push(input)
        }

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.ok, true)
        assert.equal(recovery.action, "retargeted")
        assert.equal(recovery.session, "ses_live")
        assert.deepEqual(recovery.previous_model, STALE_LOOP_MODEL)
        assert.deepEqual(recovery.current_model, CONFIGURED_LOOP_MODEL)
        assert.equal(recovery.matches, true)
        assert.equal(recovery.agents_applied, true)
        assert.equal(recovery.reload_required, false)
        assert.deepEqual(retargets, [{ sessionID: "ses_live", model: CONFIGURED_LOOP_MODEL }])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.update, [])
        assert.equal(h.storage.values.get(loopModelMarkerKey(ROOT)), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
        assert.equal(
            h.storage.values.get(loopRoutingMarkerKey(ROOT)),
            routingFingerprint(resolveAgentModels(ROUTED_CONFIG)),
        )
        assert.ok(
            capturedRecords(h).some(
                (entry) => entry.record.event === "plugin.port.call" && entry.record.attrs?.port === "engine",
            ),
        )
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: recovery retargets the live loop in place while reading
// and writing only the current scoped tracking and marker keys.
test("fleet_model_recover retargets while reading and writing only current scoped storage keys", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)
        const retargets: Array<{ sessionID: string; model: unknown }> = []
        h.host.session.setModel = async (input) => {
            retargets.push(input)
        }
        const reads: string[] = []
        h.behavior.storageGet = async (key) => {
            reads.push(key)
            return h.storage.values.get(key)
        }

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.ok, true)
        assert.equal(recovery.action, "retargeted")
        assert.equal(recovery.session, "ses_live")
        assert.deepEqual([...new Set(reads)], [loopSessionKey(ROOT), loopModelMarkerKey(ROOT)])
        assert.deepEqual(
            [...new Set(h.storage.sets.map(([key]) => key))],
            [loopRoutingMarkerKey(ROOT), loopModelMarkerKey(ROOT)],
        )
        assert.deepEqual(h.storage.removes, [])
        assert.deepEqual(retargets, [{ sessionID: "ses_live", model: CONFIGURED_LOOP_MODEL }])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.update, [])
        assert.deepEqual(h.sessionCalls.remove, [])
        assert.deepEqual(h.sessionCalls.switchAgent, [])
        assert.equal(h.storage.values.get(loopModelMarkerKey(ROOT)), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
        assert.equal(
            h.storage.values.get(loopRoutingMarkerKey(ROOT)),
            routingFingerprint(resolveAgentModels(ROUTED_CONFIG)),
        )
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: without host model support, recovery creates one
// replacement with the configured model, switches tracking, archives the old
// session, and leaves board state alone.
test("fleet_model_recover recreates a config-changed loop without host model support", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.storage.values.set(loopModelMarkerKey(ROOT), serializeAppliedModel(STALE_LOOP_MODEL))
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { parentID: null, model: null }) : sessionInfo(sessionID)

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.ok, true)
        assert.equal(recovery.action, "recreated")
        assert.equal(recovery.state, "config-changed")
        assert.equal(recovery.session, "ses_created")
        assert.equal(recovery.matches, true)
        assert.deepEqual(recovery.previous_model, STALE_LOOP_MODEL)
        assert.deepEqual(recovery.current_model, CONFIGURED_LOOP_MODEL)
        assert.deepEqual(h.sessionCalls.create, [
            { title: LOOP_TITLE, agent: "fleet-loop", parentID: PARENT, model: CONFIGURED_LOOP_MODEL },
        ])
        assert.ok(h.sessionCalls.update.some((call) => call.sessionID === "ses_live" && call.archived === true))
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
        assert.equal(h.storage.values.get(loopModelMarkerKey(ROOT)), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
        assert.equal(
            h.storage.values.get(loopRoutingMarkerKey(ROOT)),
            routingFingerprint(resolveAgentModels(ROUTED_CONFIG)),
        )
        assert.ok(h.engineCalls.some((call) => call.method === "loop_reset"))
        assert.equal(
            h.engineCalls.some((call) => call.method === "tool"),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: replacing the loop session while workers are in flight
// reconciles them in the same recovery, so a worker orphaned by the replacement
// is released and the report names it.
test("fleet_model_recover reconciles in-flight workers when it replaces the loop session", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.storage.values.set(loopModelMarkerKey(ROOT), serializeAppliedModel(STALE_LOOP_MODEL))
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_live") return loopInfo("ses_live", { parentID: null, model: null })
            if (sessionID === "ses_orphan") throw { _tag: "SessionNotFoundError", sessionID }
            return sessionInfo(sessionID, { time: { busy: 5 } })
        }
        const inFlight = [
            { id: "T-1", owner_session: "ses_orphan", lease_until: "2099-01-01T00:00:00Z", attempts: 1 },
            { id: "T-2", owner_session: "ses_worker", lease_until: "2099-01-01T00:00:00Z", attempts: 1 },
        ]
        h.setEngine("status", () => ({ in_flight: inFlight }))
        h.setEngine("recover", () => [{ id: "T-1", status: "ready", cause: "dead_owner_requeued" }])

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as {
            action: string
            dead_owner_requeued: string[]
            owners: Array<{ id: string; disposition: string }>
        }
        assert.equal(recovery.action, "recreated")
        assert.deepEqual(recovery.dead_owner_requeued, ["T-1"])
        assert.deepEqual(
            recovery.owners.map((owner) => [owner.id, owner.disposition]),
            [
                ["T-1", "requeued"],
                ["T-2", "alive"],
            ],
        )
    } finally {
        h.runCleanup()
    }
})

test("fleet_model_recover fails closed on missing config without touching sessions", async () => {
    // Arrange
    const h = await harness({ config: JSON.stringify({ agent_models: { fleet: "provider-x/fleet-model" } }) })
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) => sessionInfo(sessionID)

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.ok, false)
        assert.equal(recovery.action, "config-error")
        assert.match(String(recovery.error), /agent_models\["fleet-loop"\]/)
        assert.match(String(recovery.next_step), /run fleet_model_recover/)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.update, [])
        assert.deepEqual(h.sessionCalls.remove, [])
        assert.deepEqual(
            h.sessionCalls.get.filter((sessionID) => sessionID === "ses_live"),
            [],
        )
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.agentModels.size, 0)
    } finally {
        h.runCleanup()
    }
})

test("fleet_model_recover reports a retirement failure and creates no replacement", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: null }) : sessionInfo(sessionID)
        h.behavior.update = async (input) => {
            if (input.archived) throw new Error("archive denied")
        }

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.ok, false)
        assert.equal(recovery.action, "failed")
        assert.equal(recovery.retirement_failed, true)
        assert.equal(recovery.session, "ses_live")
        assert.deepEqual(h.sessionCalls.create, [])
        assert.match(String(recovery.error), /archive denied/)
        assert.match(String(recovery.next_step), /ses_live/)
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_live")
    } finally {
        h.runCleanup()
    }
})

test("fleet_model_recover archives a parentless replacement after retiring the old loop", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: null }) : sessionInfo(sessionID)
        h.behavior.create = async (input) => sessionInfo("ses_new", { agent: input.agent, title: input.title })

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.ok, false)
        assert.equal(recovery.action, "failed")
        assert.equal(recovery.session, undefined)
        assert.match(String(recovery.error), /without a parent/)
        assert.ok(h.sessionCalls.update.some((call) => call.sessionID === "ses_new" && call.archived === true))
        assert.ok(h.sessionCalls.create.every((call) => call.parentID === PARENT))
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), undefined)
        assert.ok(h.logs.error.some((line) => line.includes("without a parent") && !line.includes("ses_new")))
    } finally {
        h.runCleanup()
    }
})

test("fleet_model_recover reports reload_required when agent models cannot be applied", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)
        h.host.session.setModel = async () => undefined
        h.host.agent.transform = async () => {
            throw new Error("agent editor unavailable")
        }

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.action, "retargeted")
        assert.equal(recovery.agents_applied, false)
        assert.equal(recovery.reload_required, true)
        assert.equal(recovery.ok, false)
        assert.match(String(recovery.next_step), /Reload the host/)
        assert.ok(h.logs.error.some((line) => line.includes("agent editor unavailable")))
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: a failed agent-model application is never recorded as
// an applied routing fingerprint, so status cannot treat an unapplied
// configuration as current.
test("fleet_model_recover does not record routing when applying agent models fails", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)
        h.host.session.setModel = async () => undefined
        h.host.agent.transform = async () => {
            throw new Error("agent editor unavailable")
        }

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.action, "retargeted")
        assert.equal(recovery.agents_applied, false)
        assert.equal(h.storage.values.get(loopRoutingMarkerKey(ROOT)), undefined)
        assert.deepEqual(
            h.storage.sets.filter(([key]) => key === loopRoutingMarkerKey(ROOT)),
            [],
        )
        assert.equal(h.storage.values.get(loopModelMarkerKey(ROOT)), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: the command shares the read-only status ports and the
// tracking write port; an already-correct loop produces no session mutation.
test("fleet_model_recover is a no-op when the live loop already matches", async () => {
    // Arrange
    const h = await loopModelHarness()
    const appliedFingerprint = routingFingerprint(resolveAgentModels(ROUTED_CONFIG))
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.storage.values.set(loopModelMarkerKey(ROOT), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: CONFIGURED_LOOP_MODEL }) : sessionInfo(sessionID)

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.ok, true)
        assert.equal(recovery.action, "noop")
        assert.equal(recovery.matches, true)
        assert.deepEqual(recovery.current_model, CONFIGURED_LOOP_MODEL)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.update, [])
        assert.deepEqual(h.sessionCalls.remove, [])
        assert.deepEqual(h.storage.removes, [])
        // The only write is the all-role routing fingerprint applied by this
        // recovery; the loop marker and session tracking stay untouched.
        assert.deepEqual(h.storage.sets, [[loopRoutingMarkerKey(ROOT), appliedFingerprint]])
    } finally {
        h.runCleanup()
    }
})

test("concurrent fleet_model_recover calls share one recovery and create one session", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: null }) : sessionInfo(sessionID)
        const gate = deferred<void>()
        const creating = deferred<void>()
        h.behavior.create = async (input) => {
            creating.resolve()
            await gate.promise
            return loopInfo("ses_new", { parentID: input.parentID, agent: input.agent, title: input.title })
        }
        const first = h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })
        await creating.promise
        const second = h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })
        await flush()

        // Act
        gate.resolve()
        const [firstResult, secondResult] = await Promise.all([first, second])

        // Assert
        assert.equal(h.sessionCalls.create.length, 1)
        const firstRecovery = JSON.parse(firstResult.content) as Record<string, unknown>
        const secondRecovery = JSON.parse(secondResult.content) as Record<string, unknown>
        assert.equal(firstRecovery.action, "recreated")
        assert.deepEqual(firstRecovery, secondRecovery)
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_reset").length, 1)
    } finally {
        h.runCleanup()
    }
})

// Guardrail: a tick reuses the live loop even when its reported model does not
// match config. Model recovery is reachable only through the command tool, and
// no tick path retargets, recreates, or writes the applied-model marker.
test("tick never recovers a mismatched live loop on its own", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)
        const retargets: unknown[] = []
        h.host.session.setModel = async (input) => {
            retargets.push(input)
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        await h.flush()

        // Assert
        assert.equal(result.started, true)
        assert.deepEqual(retargets, [])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(
            h.sessionCalls.update.some((call) => call.archived === true),
            false,
        )
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_live")
        assert.equal(h.storage.values.get(loopModelMarkerKey(ROOT)), undefined)
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: status combines the read-only session lookup and the
// persisted routing fingerprint; a role-only change reports config-changed
// without writing project state.
test("fleet_models reports config-changed when only a non-loop role changed", async () => {
    // Arrange
    const h = await loopModelHarness()
    const applied = resolveAgentModels(ROUTED_CONFIG)
    const changed = { ...applied, worker: { providerID: "provider-x", id: "worker-model-v2" } }
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.storage.values.set(loopModelMarkerKey(ROOT), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
        h.storage.values.set(loopRoutingMarkerKey(ROOT), routingFingerprint(changed))
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: CONFIGURED_LOOP_MODEL }) : sessionInfo(sessionID)
        const setsBefore = h.storage.sets.length

        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        const status = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(status.ok, true)
        assert.equal(status.state, "config-changed")
        assert.equal(status.source, "routing")
        assert.equal(status.matches, false)
        assert.equal(status.routing_matches, false)
        assert.equal(status.session, "ses_live")
        assert.deepEqual(status.current_model, CONFIGURED_LOOP_MODEL)
        assert.match(String(status.next_step), /fleet_model_recover/)
        assert.equal(h.storage.sets.length, setsBefore)
        assert.ok(
            capturedRecords(h).some(
                (entry) => entry.record.event === "plugin.port.call" && entry.record.attrs?.port === "engine",
            ),
        )
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: fleet_models reports the real unresolvable status result.
test("fleet_models reports error when the status cannot be resolved", async () => {
    // Arrange
    const h = await harness({ config: JSON.stringify({ agent_models: { fleet: "provider-x/fleet-model" } }) })
    try {
        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        const status = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(status.ok, false)
        assert.match(String(status.error), /agent_models\["fleet-loop"\]/)
        assert.deepEqual(h.storage.sets, [])
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: two plugin instances attached to one project root share a
// single file lease and storage backing. While the first recovery runs, the
// second reports busy and creates no session.
test("fleet_model_recover is single-flight across plugin instances sharing a project root", async () => {
    // Arrange
    const lease = memoryMaintenanceLease()
    const first = await loopModelHarness({ lease })
    const second = await loopModelHarness({ lease })
    const storage = shareProjectStorage(first, second)
    try {
        storage.set(loopSessionKey(ROOT), "ses_live")
        first.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: null }) : sessionInfo(sessionID)
        const gate = deferred<void>()
        const creating = deferred<void>()
        first.behavior.create = async (input) => {
            creating.resolve()
            await gate.promise
            return loopInfo("ses_created", { parentID: input.parentID, agent: input.agent, title: input.title })
        }
        const running = first.tool("fleet_model_recover").execute({}, { sessionID: PARENT })
        await creating.promise

        // Act
        const busyResult = await second.tool("fleet_model_recover").execute({}, { sessionID: PARENT })
        gate.resolve()
        const firstResult = await running

        // Assert
        const busy = JSON.parse(busyResult.content) as Record<string, unknown>
        assert.equal(busy.ok, false)
        assert.equal(busy.action, "busy")
        assert.match(String(busy.next_step), /Fleet loop operation/)
        assert.doesNotMatch(String(busy.next_step), /instance|recovering/)
        assert.doesNotMatch(String(busy.error), /recovery is already in progress/)
        const recovered = JSON.parse(firstResult.content) as Record<string, unknown>
        assert.equal(recovered.action, "recreated")
        assert.equal(first.sessionCalls.create.length, 1)
        assert.deepEqual(second.sessionCalls.create, [])
        assert.equal(storage.get(loopSessionKey(ROOT)), "ses_created")
    } finally {
        first.runCleanup()
        second.runCleanup()
    }
})

// Collaboration test: after the first recovery releases the shared lease, a
// second plugin instance reads the shared tracking, finds the replacement, and
// creates no duplicate.
test("a second plugin instance recovers after the first releases the shared lease", async () => {
    // Arrange
    const lease = memoryMaintenanceLease()
    const first = await loopModelHarness({ lease })
    const second = await loopModelHarness({ lease })
    const storage = shareProjectStorage(first, second)
    try {
        storage.set(loopSessionKey(ROOT), "ses_live")
        first.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: null }) : sessionInfo(sessionID)
        second.behavior.get = async (sessionID) =>
            sessionID === "ses_created"
                ? loopInfo("ses_created", { model: CONFIGURED_LOOP_MODEL })
                : sessionInfo(sessionID)
        await first.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Act
        const result = await second.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.action, "noop")
        assert.equal(recovery.ok, true)
        assert.equal(recovery.session, "ses_created")
        assert.equal(recovery.matches, true)
        assert.equal(first.sessionCalls.create.length, 1)
        assert.deepEqual(second.sessionCalls.create, [])
        assert.equal(storage.get(loopSessionKey(ROOT)), "ses_created")
    } finally {
        first.runCleanup()
        second.runCleanup()
    }
})

// Collaboration test: a compaction in this instance holds the same file lease,
// so recovery waits for it instead of reporting a competing recovery.
test("fleet_model_recover waits for this instance's compaction instead of reporting busy", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setEngine("loop_ticker", (params) => (params.action === "claim" ? false : undefined))
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "context is full" }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: CONFIGURED_LOOP_MODEL }) : sessionInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]
        const compacting = deferred<void>()
        const releaseCompaction = deferred<void>()
        h.behavior.compact = async () => {
            compacting.resolve()
            await releaseCompaction.promise
        }
        h.interval()
        await compacting.promise

        // Act
        const recovering = h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })
        releaseCompaction.resolve()
        const result = await recovering

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.action, "noop")
        assert.notEqual(recovery.action, "busy")
        assert.deepEqual(h.sessionCalls.compact, ["ses_live"])
    } finally {
        h.runCleanup()
        await h.flush()
    }
})

// Collaboration test: a lease held by another operation, such as a remote
// compaction, produces a neutral busy result instead of naming a recovery that
// is not running.
test("fleet_model_recover reports a neutral busy result when another operation holds the lease", async () => {
    // Arrange
    const lease = memoryMaintenanceLease()
    const h = await loopModelHarness({ lease })
    try {
        lease.tryAcquire(ROOT, "other-operation")
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const busy = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(busy.action, "busy")
        assert.match(String(busy.next_step), /Fleet loop operation/)
        assert.doesNotMatch(String(busy.next_step), /instance|recovering/)
        assert.doesNotMatch(String(busy.error), /recovery/)
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: duplicate recovery calls that arrive while this
// instance's compaction holds the lease share the registered in-flight promise
// instead of racing for the lease after the wait. The duplicate starts only
// after the first call has settled into its pre-wait wait, and the lease
// records a single recovery acquisition.
test("fleet_model_recover duplicates during a local compaction share one recovery", async () => {
    // Arrange
    const lease = memoryMaintenanceLease()
    const acquisitions: string[] = []
    const countedLease: MaintenanceLease = {
        tryAcquire: (projectRoot, owner) => {
            acquisitions.push(projectRoot)
            return lease.tryAcquire(projectRoot, owner)
        },
        release: (projectRoot, owner) => lease.release(projectRoot, owner),
    }
    const h = await loopModelHarness({ lease: countedLease })
    try {
        h.setEngine("loop_ticker", (params) => (params.action === "claim" ? false : undefined))
        h.setEngine("loop_status", () => ({ paused: true, context_limit: 350_000 }))
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "context is full" }))
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: CONFIGURED_LOOP_MODEL }) : sessionInfo(sessionID)
        h.behavior.context = async () => [{ type: "assistant", text: "", tokens: { input: 350_000 } }]
        const compacting = deferred<void>()
        const releaseCompaction = deferred<void>()
        h.behavior.compact = async () => {
            compacting.resolve()
            await releaseCompaction.promise
        }
        let agentApplications = 0
        const transform = h.host.agent.transform
        h.host.agent.transform = async (callback) => {
            agentApplications += 1
            return await transform(callback)
        }
        h.interval()
        await compacting.promise

        // Act
        const first = h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })
        await h.flush()
        const second = h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })
        await h.flush()
        releaseCompaction.resolve()
        const [firstResult, secondResult] = await Promise.all([first, second])

        // Assert
        const firstRecovery = JSON.parse(firstResult.content) as Record<string, unknown>
        const secondRecovery = JSON.parse(secondResult.content) as Record<string, unknown>
        assert.equal(firstRecovery.action, "noop")
        assert.deepEqual(firstRecovery, secondRecovery)
        assert.equal(agentApplications, 1)
        assert.deepEqual(acquisitions, [ROOT, ROOT])
        assert.equal(h.sessionCalls.compact.length, 1)
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
        await h.flush()
    }
})

// Collaboration test: startup seeds the persisted routing fingerprint through
// the host storage port when a loop is already tracked.
test("startup records the routing fingerprint for an already tracked loop", async () => {
    // Arrange
    const pending = createHarness({ config: ROUTED_CONFIG })
    pending.storage.values.set(loopSessionKey(ROOT), "ses_live")

    // Act
    const h = await pending.ready()

    // Assert
    try {
        assert.equal(
            h.storage.values.get(loopRoutingMarkerKey(ROOT)),
            routingFingerprint(resolveAgentModels(ROUTED_CONFIG)),
        )
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: an invalid tracked key is skipped instead of recording
// routing for a loop that does not exist.
test("startup skips the routing fingerprint when the tracked loop key is empty", async () => {
    // Arrange
    const pending = createHarness({ config: ROUTED_CONFIG })
    pending.storage.values.set(loopSessionKey(ROOT), "")

    // Act
    const h = await pending.ready()

    // Assert
    try {
        assert.equal(h.storage.values.get(loopRoutingMarkerKey(ROOT)), undefined)
        assert.deepEqual(h.storage.sets, [])
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: a fingerprint storage failure is logged through the
// console port without failing plugin setup.
test("startup logs a routing fingerprint write failure without failing setup", async () => {
    // Arrange
    const pending = createHarness({ config: ROUTED_CONFIG })
    pending.storage.values.set(loopSessionKey(ROOT), "ses_live")
    pending.behavior.storageSet = async (key, value) => {
        if (key === loopRoutingMarkerKey(ROOT)) {
            throw new Error("fingerprint storage unavailable")
        }
        pending.storage.sets.push([key, value])
        pending.storage.values.set(key, value)
    }

    // Act
    const h = await pending.ready()

    // Assert
    try {
        assert.ok(h.logs.warn.some((line) => line.includes("could not record the agent routing fingerprint")))
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: recovery records the all-role fingerprint through the
// storage port and keeps a successful retarget when that write fails.
test("fleet_model_recover logs a fingerprint write failure during tracking and still succeeds", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)
        h.host.session.setModel = async () => undefined
        h.behavior.storageSet = async (key, value) => {
            if (key === loopRoutingMarkerKey(ROOT)) {
                throw new Error("fingerprint storage unavailable")
            }
            h.storage.sets.push([key, value])
            h.storage.values.set(key, value)
        }

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.action, "retargeted")
        assert.equal(recovery.ok, true)
        assert.equal(h.storage.values.get(loopModelMarkerKey(ROOT)), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
        assert.ok(h.logs.warn.some((line) => line.includes("could not record the agent routing fingerprint")))
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: recovery fails closed when scoped tracking cannot be read,
// keeping the live loop and routing untouched instead of guessing it is untracked.
test("fleet_model_recover keeps the live loop unchanged when scoped tracking cannot be read", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_created" ? loopInfo("ses_created", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)
        await h.handlers().tick({ root: ROOT })
        h.storage.sets.length = 0
        h.storage.values.delete(loopRoutingMarkerKey(ROOT))
        const retargets: Array<{ sessionID: string; model: unknown }> = []
        const routingWrites: string[] = []
        h.host.session.setModel = async (input) => {
            retargets.push(input)
        }
        h.behavior.storageSet = async (key, value) => {
            if (key === loopRoutingMarkerKey(ROOT)) routingWrites.push(key)
            h.storage.sets.push([key, value])
            h.storage.values.set(key, value)
        }
        h.behavior.storageGet = async (key) => {
            if (key === loopSessionKey(ROOT)) throw new Error("tracking storage unavailable")
            return h.storage.values.get(key)
        }

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.action, "failed")
        assert.equal(recovery.ok, false)
        assert.match(String(recovery.error), /tracking storage unavailable/)
        assert.deepEqual(retargets, [])
        assert.equal(h.sessionCalls.create.length, 1)
        assert.deepEqual(routingWrites, [])
        assert.deepEqual(h.storage.sets, [])
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
        assert.equal(h.storage.values.get(loopRoutingMarkerKey(ROOT)), undefined)
    } finally {
        h.runCleanup()
        await h.flush()
    }
})

test("fleet_model_recover treats empty scoped tracking as untracked without recording routing", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_created" ? loopInfo("ses_created", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)
        await h.handlers().tick({ root: ROOT })
        h.storage.sets.length = 0
        h.storage.values.delete(loopRoutingMarkerKey(ROOT))
        h.storage.values.set(loopSessionKey(ROOT), "")
        const retargets: Array<{ sessionID: string; model: unknown }> = []
        h.host.session.setModel = async (input) => {
            retargets.push(input)
        }

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.action, "retargeted")
        assert.equal(recovery.ok, true)
        assert.equal(recovery.session, "ses_created")
        assert.deepEqual(retargets, [{ sessionID: "ses_created", model: CONFIGURED_LOOP_MODEL }])
        assert.equal(h.sessionCalls.create.length, 1)
        assert.equal(h.storage.values.get(loopModelMarkerKey(ROOT)), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
        assert.deepEqual(h.storage.sets, [[loopModelMarkerKey(ROOT), serializeAppliedModel(CONFIGURED_LOOP_MODEL)]])
        assert.equal(h.storage.values.get(loopRoutingMarkerKey(ROOT)), undefined)
    } finally {
        h.runCleanup()
        await h.flush()
    }
})

test("fleet_model_recover treats missing scoped tracking as untracked without recording routing", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_created" ? loopInfo("ses_created", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)
        await h.handlers().tick({ root: ROOT })
        h.storage.sets.length = 0
        h.storage.values.delete(loopSessionKey(ROOT))
        h.storage.values.delete(loopRoutingMarkerKey(ROOT))
        const retargets: Array<{ sessionID: string; model: unknown }> = []
        h.host.session.setModel = async (input) => {
            retargets.push(input)
        }

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.action, "retargeted")
        assert.equal(recovery.ok, true)
        assert.equal(recovery.session, "ses_created")
        assert.deepEqual(retargets, [{ sessionID: "ses_created", model: CONFIGURED_LOOP_MODEL }])
        assert.equal(h.sessionCalls.create.length, 1)
        assert.equal(h.storage.values.get(loopModelMarkerKey(ROOT)), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
        assert.deepEqual(h.storage.sets, [[loopModelMarkerKey(ROOT), serializeAppliedModel(CONFIGURED_LOOP_MODEL)]])
        assert.equal(h.storage.values.get(loopRoutingMarkerKey(ROOT)), undefined)
    } finally {
        h.runCleanup()
        await h.flush()
    }
})

// Collaboration test: a lease release failure is reported through the console
// port and never changes a successful recovery result.
test("fleet_model_recover logs a lease release failure without failing the recovery", async () => {
    // Arrange
    const lease = memoryMaintenanceLease()
    const failingLease: MaintenanceLease = {
        tryAcquire: (projectRoot, owner) => lease.tryAcquire(projectRoot, owner),
        release: () => {
            throw new Error("lease release failed")
        },
    }
    const h = await loopModelHarness({ lease: failingLease })
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.storage.values.set(loopModelMarkerKey(ROOT), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: CONFIGURED_LOOP_MODEL }) : sessionInfo(sessionID)

        // Act
        const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })

        // Assert
        const recovery = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(recovery.action, "noop")
        assert.equal(recovery.ok, true)
        assert.ok(h.logs.warn.some((line) => line.includes("cannot release the recovery lease")))
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: the routing fingerprint applied at startup is recorded
// with a loop the tick creates afterwards, so a later role change stays visible
// without restarting the plugin or running a recovery.
test("tick records the startup-applied routing fingerprint for a primary loop", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as { started: boolean }

        // Assert
        assert.equal(result.started, true)
        assert.equal(
            h.storage.values.get(loopRoutingMarkerKey(ROOT)),
            routingFingerprint(resolveAgentModels(ROUTED_CONFIG)),
        )
        assert.equal(h.storage.values.get(loopModelMarkerKey(ROOT)), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
    } finally {
        h.runCleanup()
        await h.flush()
    }
})

// Collaboration test: a session directory can differ from the canonical project
// root, as in a symlinked checkout or a worktree-backed session. The earlier
// startup seed covered only the canonical root, so loop creation found no
// applied fingerprint for the session directory and recorded no routing
// marker; this regression fails while that seed is missing and passes once the
// session-directory key carries the fingerprint this instance applied.
test("tick records the startup-applied routing fingerprint when the session directory differs from the canonical root", async () => {
    // Arrange
    const canonicalRoot = "/canonical-repo"
    const h = await harness({ canonical: canonicalRoot, config: ROUTED_CONFIG })
    try {
        // Act
        const result = (await h.handlers().tick({ root: ROOT, parent: PARENT })) as { started: boolean }

        // Assert
        assert.equal(result.started, true)
        assert.equal(
            h.storage.values.get(loopRoutingMarkerKey(ROOT)),
            routingFingerprint(resolveAgentModels(ROUTED_CONFIG)),
        )
        assert.equal(h.storage.values.get(loopModelMarkerKey(ROOT)), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
    } finally {
        h.runCleanup()
        await h.flush()
    }
})

// Collaboration test: a tick request can spell the project root with a
// trailing separator. The applied-routing lookup normalizes the root, so it
// still finds the fingerprint this instance recorded at startup.
test("tick records the startup-applied routing fingerprint for a trailing-slash root", async () => {
    // Arrange
    const h = await loopModelHarness()
    const spelledRoot = `${ROOT}/`
    try {
        // Act
        const result = (await h.handlers().tick({ root: spelledRoot, parent: PARENT })) as { started: boolean }

        // Assert
        assert.equal(result.started, true)
        assert.equal(
            h.storage.values.get(loopRoutingMarkerKey(ROOT)),
            routingFingerprint(resolveAgentModels(ROUTED_CONFIG)),
        )
        assert.equal(h.storage.values.get(loopModelMarkerKey(ROOT)), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
    } finally {
        h.runCleanup()
        await h.flush()
    }
})

// Collaboration test: a loop created by the tick carries the applied routing
// fingerprint, so changing only a non-loop role is reported as config drift by
// the read-only status query without running a recovery.
test("fleet_models reports a non-loop role change after a tick-created loop", async () => {
    // Arrange
    const options = { config: ROUTED_CONFIG }
    const h = await harness(options)
    try {
        await h.handlers().tick({ root: ROOT })
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_created"
                ? loopInfo("ses_created", { model: CONFIGURED_LOOP_MODEL })
                : sessionInfo(sessionID)
        options.config = JSON.stringify({
            agent_models: { ...ROUTED_AGENT_MODELS, worker: "provider-x/worker-model-v2" },
        })
        const setsBefore = h.storage.sets.length

        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        const status = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(status.ok, true)
        assert.equal(status.state, "config-changed")
        assert.equal(status.source, "routing")
        assert.equal(status.routing_matches, false)
        assert.equal(status.session, "ses_created")
        assert.deepEqual(status.current_model, CONFIGURED_LOOP_MODEL)
        assert.match(String(status.next_step), /fleet_model_recover/)
        assert.equal(h.storage.sets.length, setsBefore)
    } finally {
        h.runCleanup()
        await h.flush()
    }
})

// Collaboration test: a workspace that first gets a loop after startup has no
// applied routing entry, so loop creation records only the applied model and
// never a configuration this instance did not apply.
test("tick does not record routing for an unapplied secondary workspace loop", async () => {
    // Arrange
    const h = await loopModelHarness()
    const secondary = "/secondary-repo"
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: secondary } })

        // Act
        const result = (await h.handlers().tick({ root: secondary, parent: PARENT })) as { started: boolean }

        // Assert
        assert.equal(result.started, true)
        assert.equal(h.storage.values.get(loopRoutingMarkerKey(secondary)), undefined)
        assert.deepEqual(
            h.storage.sets.filter(([key]) => key === loopRoutingMarkerKey(secondary)),
            [],
        )
        assert.equal(h.storage.values.get(loopModelMarkerKey(secondary)), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
    } finally {
        h.runCleanup()
        await h.flush()
    }
})

// Collaboration test: status compares a secondary workspace's persisted
// routing fingerprint with that workspace's configuration and reports drift.
test("fleet_models reports routing drift in a secondary workspace", async () => {
    // Arrange
    const h = await loopModelHarness()
    const secondary = "/secondary-repo"
    const changed = {
        ...resolveAgentModels(ROUTED_CONFIG),
        worker: { providerID: "provider-x", id: "worker-model-v2" },
    }
    try {
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_secondary") {
                return sessionInfo("ses_secondary", { location: { directory: secondary } })
            }
            if (sessionID === "ses_loop") {
                return loopInfo("ses_loop", { location: { directory: secondary }, model: CONFIGURED_LOOP_MODEL })
            }
            return sessionInfo(sessionID)
        }
        h.storage.values.set(loopSessionKey(secondary), "ses_loop")
        h.storage.values.set(loopModelMarkerKey(secondary), serializeAppliedModel(CONFIGURED_LOOP_MODEL))
        h.storage.values.set(loopRoutingMarkerKey(secondary), routingFingerprint(changed))

        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: "ses_secondary" })

        // Assert
        const status = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(status.state, "config-changed")
        assert.equal(status.source, "routing")
        assert.equal(status.routing_matches, false)
        assert.equal(status.session, "ses_loop")
    } finally {
        h.runCleanup()
    }
})

// Collaboration tests for fleet_loop_restart. The engine port is a recording
// double of the compare-and-swap arbiter (its real behavior is covered by the
// engine tests); the host session and storage ports are the shared doubles.
function planByCompareAndSwap(h: LoopModelHarness, paused = false): void {
    h.setEngine("loop_restart_plan", (params) => {
        const current = params.current as string | undefined
        const expected = params.expected as string | undefined
        if (!current) return { action: "no_session", session: null, paused }
        if (expected && expected !== current) return { action: "already_replaced", session: current, paused }
        return { action: "needs_session", session: current, paused }
    })
}

async function restart(h: LoopModelHarness, input: Record<string, unknown> = {}) {
    const result = await h.tool("fleet_loop_restart").execute(input, { sessionID: PARENT })
    return JSON.parse(result.content) as Record<string, unknown>
}

function liveLoop(h: LoopModelHarness, model: unknown = CONFIGURED_LOOP_MODEL): void {
    h.storage.values.set(loopSessionKey(ROOT), "ses_live")
    h.behavior.get = async (sessionID) =>
        sessionID === "ses_live" ? loopInfo("ses_live", { model: model as never }) : sessionInfo(sessionID)
}

test("fleet_loop_restart replaces a loop whose model already matches and keeps the pause marker", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h, true)

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, true)
        assert.equal(result.action, "restarted")
        assert.equal(result.session, "ses_created")
        assert.equal(result.previous_session, "ses_live")
        assert.equal(result.paused, true)
        assert.deepEqual(h.sessionCalls.create, [
            { title: LOOP_TITLE, agent: "fleet-loop", parentID: PARENT, model: CONFIGURED_LOOP_MODEL },
        ])
        assert.ok(h.sessionCalls.update.some((call) => call.sessionID === "ses_live" && call.archived === true))
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_resume" || call.method === "tool"),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

test("the restart_loop RPC replaces the loop with the GUI parent and expected session", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)

        // Act
        const result = (await h.handlers().restart_loop({
            root: ROOT,
            expected_session: "ses_live",
            parent: PARENT,
        })) as Record<string, unknown>

        // Assert
        assert.equal(result.action, "restarted")
        assert.equal(result.session, "ses_created")
        assert.equal(result.previous_session, "ses_live")
    } finally {
        h.runCleanup()
    }
})

test("the restart_loop RPC reports an already replaced loop without creating a session", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)

        // Act
        const result = (await h.handlers().restart_loop({
            root: ROOT,
            expected_session: "ses_stale",
        })) as Record<string, unknown>

        // Assert
        assert.equal(result.action, "already_replaced")
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_lease_acquire"),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart stale preflight never reaches write ports", async () => {
    // Arrange
    const baseLease = memoryMaintenanceLease()
    const maintenanceCalls: string[] = []
    const lease: MaintenanceLease = {
        tryAcquire: (projectRoot, owner) => {
            maintenanceCalls.push(`acquire:${projectRoot}`)
            return baseLease.tryAcquire(projectRoot, owner)
        },
        release: (projectRoot, owner) => {
            maintenanceCalls.push(`release:${projectRoot}`)
            baseLease.release(projectRoot, owner)
        },
    }
    const h = await loopModelHarness({ lease })
    try {
        liveLoop(h)
        planByCompareAndSwap(h)

        // Act
        const result = await restart(h, { expected_session: "ses_old" })

        // Assert
        assert.equal(result.ok, true)
        assert.equal(result.action, "already_replaced")
        assert.equal(result.session, "ses_live")
        assert.deepEqual(maintenanceCalls, [])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.update, [])
        assert.deepEqual(h.sessionCalls.switchAgent, [])
        assert.deepEqual(h.sessionCalls.interrupt, [])
        assert.deepEqual(h.sessionCalls.remove, [])
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
        assert.equal(
            h.engineCalls.some((call) =>
                /^(loop_(lease_|place|fence|create_|candidate_clear|reset|quota_stop_|ticker|pause|resume|stop)|tool$)/.test(
                    call.method,
                ),
            ),
            false,
        )
        const plan = h.engineCalls.find((call) => call.method === "loop_restart_plan")
        assert.deepEqual(plan?.params, { current: "ses_live", expected: "ses_old" })
    } finally {
        h.runCleanup()
    }
})

test("a stale restart RPC for an unenrolled workspace does not enroll it for the next poll", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        const other = "/other"
        h.storage.values.set(loopSessionKey(other), "ses_other")
        const get = h.behavior.get
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_other" ? loopInfo("ses_other", { location: { directory: other } }) : await get(sessionID)
        planByCompareAndSwap(h)

        // Act
        const result = (await h.handlers().restart_loop({
            root: other,
            expected_session: "ses_old",
        })) as Record<string, unknown>
        h.interval()
        await h.flush(8)

        // Assert
        assert.equal(result.action, "already_replaced")
        assert.equal(
            h.engineCalls.some(
                (call) =>
                    call.root === other &&
                    /^(loop_(ticker|lease_|place|fence|create_|candidate_clear|reset)|tool$)/.test(call.method),
            ),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

test("loop RPC reports a tracked Fleet loop when session listing fails", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        h.behavior.list = async () => {
            throw new Error("list offline")
        }

        // Act
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.state, "unknown")
        assert.equal(result.session, "ses_live")
        assert.deepEqual(result.sessions, ["ses_live"])
    } finally {
        h.runCleanup()
    }
})

const staleExpectedTargetCases: Array<{
    name: string
    setup: (h: LoopModelHarness) => void
    target: string
}> = [
    {
        name: "untracked orphan",
        target: "ses_orphan",
        setup: (h) => {
            const get = h.behavior.get
            h.behavior.get = async (sessionID) =>
                sessionID === "ses_orphan" ? loopInfo("ses_orphan") : await get(sessionID)
            h.behavior.list = async () => ({ data: [sessionInfo(PARENT), loopInfo("ses_orphan")] })
        },
    },
    {
        name: "parentless tracked loop",
        target: "ses_parentless",
        setup: (h) => {
            h.storage.values.set(loopSessionKey(ROOT), "ses_parentless")
            h.behavior.get = async (sessionID) =>
                sessionID === "ses_parentless" ? loopInfo("ses_parentless", { parentID: null }) : sessionInfo(sessionID)
        },
    },
]

for (const entry of staleExpectedTargetCases) {
    test(`fleet_loop_restart arbitrates a stale expected session without writes for a ${entry.name}`, async () => {
        // Arrange
        const h = await loopModelHarness()
        try {
            entry.setup(h)
            planByCompareAndSwap(h)

            // Act
            const result = await restart(h, { expected_session: "ses_stale" })

            // Assert
            assert.equal(result.ok, true)
            assert.equal(result.action, "already_replaced")
            assert.equal(result.session, entry.target)
            assert.deepEqual(h.sessionCalls.create, [])
            assert.deepEqual(h.sessionCalls.update, [])
            assert.deepEqual(h.sessionCalls.interrupt, [])
            assert.deepEqual(h.storage.sets, [])
            assert.deepEqual(h.storage.removes, [])
            assert.equal(
                h.engineCalls.some((call) =>
                    /^(loop_(lease_|place|fence|create_|candidate_clear|reset)|tool$)/.test(call.method),
                ),
                false,
            )
            const plan = h.engineCalls.find((call) => call.method === "loop_restart_plan")
            assert.deepEqual(plan?.params, { current: entry.target, expected: "ses_stale" })
        } finally {
            h.runCleanup()
        }
    })
}

test("fleet_loop_restart reports no session when none is tracked", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        planByCompareAndSwap(h)

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, true)
        assert.equal(result.action, "no_session")
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart treats an engine no_session verdict as no session even when one is found", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        h.setEngine("loop_restart_plan", () => ({ action: "no_session" }))

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.action, "no_session")
        assert.equal(result.paused, false)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_lease_acquire"),
            false,
        )
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart leaves the old session live when the engine cannot arbitrate", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        h.setEngine("loop_restart_plan", () => {
            throw new Error("engine down")
        })

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, false)
        assert.equal(result.action, "failed")
        assert.match(String(result.error), /engine down/)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_live")
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart fails closed on missing config without touching sessions", async () => {
    // Arrange
    const h = await harness({ config: JSON.stringify({ agent_models: { fleet: "provider-x/fleet-model" } }) })
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) => sessionInfo(sessionID)
        planByCompareAndSwap(h)

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, false)
        assert.equal(result.action, "config-error")
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.update, [])
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart reports no live loop when creation fails after retirement", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        h.behavior.create = async () => {
            throw new Error("create denied")
        }

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, false)
        assert.equal(result.action, "failed")
        assert.equal(result.session, undefined)
        assert.match(String(result.error), /create denied/)
        assert.ok(h.sessionCalls.update.some((call) => call.sessionID === "ses_live" && call.archived === true))
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), undefined)
    } finally {
        h.runCleanup()
    }
})

// Collaboration test through the real restart path: the create is fenced, so
// the engine reservation is persisted before the host create and resolved with
// the created session afterwards.
test("fleet_loop_restart reserves the create id before the host create and resolves it afterwards", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        const order: string[] = []
        h.setEngine("loop_create_reserve", () => (order.push("reserve"), { action: "reserved", generation: 7 }))
        h.setEngine("loop_create_resolve", () => (order.push("resolve"), { action: "resolved", generation: 8 }))
        const create = h.behavior.create
        h.behavior.create = async (input) => {
            order.push("host-create")
            return await create(input)
        }

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.action, "restarted")
        assert.deepEqual(order, ["reserve", "host-create", "resolve"])
        const reserve = h.engineCalls.find((call) => call.method === "loop_create_reserve")
        assert.deepEqual(reserve?.params, { id: "ticker-owner", owner: "ticker-owner", generation: 2 })
        const resolve = h.engineCalls.find((call) => call.method === "loop_create_resolve")
        assert.deepEqual(resolve?.params, { id: "ticker-owner", generation: 7, session: "ses_created" })
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: an explicit host refusal is the only outcome that
// releases the reservation.
test("fleet_loop_restart releases the reservation when the host refuses the create", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        h.setEngine("loop_create_reserve", () => ({ action: "reserved", generation: 7 }))
        h.behavior.create = async () => {
            throw Object.assign(new Error("create denied"), { _tag: "InvalidRequestError" })
        }

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.action, "failed")
        assert.match(String(result.error), /create denied/)
        const release = h.engineCalls.find((call) => call.method === "loop_create_release")
        assert.deepEqual(release?.params, { id: "ticker-owner", generation: 7 })
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_create_resolve"),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: an unresolved earlier create (for example one whose lease
// was lost) refuses the reservation, so no second host create is admitted.
test("fleet_loop_restart admits no second host create while an earlier create is unresolved", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        h.setEngine("loop_create_reserve", () => ({ action: "pending", generation: 3 }))

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.action, "failed")
        assert.match(String(result.error), /A previous Fleet loop create is still unresolved/)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(
            h.engineCalls.some(
                (call) => call.method === "loop_create_release" || call.method === "loop_create_resolve",
            ),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart admits no second host create when the engine refuses the reservation as stale", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        h.setEngine("loop_create_reserve", () => ({ action: "stale", generation: 3 }))

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.action, "failed")
        assert.match(String(result.error), /lease or lifecycle changed before the create reservation/)
        const reserve = h.engineCalls.find((call) => call.method === "loop_create_reserve")
        assert.deepEqual(reserve?.params, { id: "ticker-owner", owner: "ticker-owner", generation: 2 })
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(
            h.engineCalls.some(
                (call) => call.method === "loop_create_release" || call.method === "loop_create_resolve",
            ),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart archives a parentless replacement after retiring the old loop", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        h.behavior.create = async (input) => sessionInfo("ses_new", { agent: input.agent, title: input.title })

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, false)
        assert.match(String(result.error), /without a parent/)
        assert.ok(h.sessionCalls.update.some((call) => call.sessionID === "ses_new" && call.archived === true))
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), undefined)
        assert.ok(h.logs.error.some((line) => line.includes("without a parent") && !line.includes("ses_new")))
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart archives the replacement when tracking fails", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        let writes = 0
        h.behavior.storageSet = async (key, value) => {
            writes += 1
            if (writes === 1) throw new Error("storage full")
            h.storage.values.set(key, value)
        }

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, false)
        assert.equal(result.action, "failed")
        assert.match(String(result.error), /storage full/)
        assert.ok(h.sessionCalls.update.some((call) => call.sessionID === "ses_created" && call.archived === true))
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), undefined)
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart names the replacement when archiving it after a tracking failure also fails", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        h.behavior.storageSet = async () => {
            throw new Error("storage full")
        }
        h.behavior.update = async (input) => {
            if (input.sessionID === "ses_created") throw new Error("archive denied")
        }

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, false)
        assert.match(String(result.error), /archive ses_created manually/)
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart reports a retirement failure and creates no replacement", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        h.behavior.update = async (input) => {
            if (input.archived) throw new Error("archive denied")
        }

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, false)
        assert.equal(result.action, "failed")
        assert.equal(result.retirement_failed, true)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.match(String(result.error), /archive denied/)
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_live")
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart reports a preparation failure with the replacement tracked", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        h.behavior.switchAgent = async () => {
            throw new Error("agent missing")
        }
        h.behavior.create = async (input) =>
            sessionInfo("ses_created", { agent: "fleet", title: input.title, parentID: input.parentID })

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, false)
        assert.equal(result.action, "restarted")
        assert.equal(result.retirement_failed, undefined)
        assert.match(String(result.error), /agent missing/)
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: a restart waits for an in-flight tick operation of a
// different kind before taking the maintenance lease and replacing the loop.
test("fleet_loop_restart waits for an in-flight tick operation before replacing the loop", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        const entered = deferred<void>()
        const gate = deferred<void>()
        let acquires = 0
        h.setEngine("loop_lease_acquire", async () => {
            acquires += 1
            if (acquires === 1) {
                entered.resolve()
                await gate.promise
            }
            return { action: "granted", generation: 1 }
        })
        const tick = h.tool("fleet_tick").execute({}, { sessionID: PARENT })
        await entered.promise
        const restarting = restart(h)
        await flush()

        // Act
        gate.resolve()
        const [tickResult, restarted] = await Promise.all([tick, restarting])

        // Assert
        const ticked = JSON.parse(tickResult.content) as Record<string, unknown>
        assert.equal(ticked.action, "proceed")
        assert.equal(restarted.action, "restarted")
        assert.equal(h.sessionCalls.create.length, 1)
        assert.equal(acquires, 2)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_loop_restart concurrent calls yield exactly one replacement", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)

        // Act
        const [first, second] = await Promise.all([restart(h), restart(h)])

        // Assert
        assert.equal(h.sessionCalls.create.length, 1)
        assert.deepEqual(first, second)
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart reports busy while another loop operation holds the lease", async () => {
    // Arrange
    const lease = memoryMaintenanceLease()
    lease.tryAcquire(ROOT, "other-operation")
    const h = await loopModelHarness({ lease })
    try {
        liveLoop(h)
        planByCompareAndSwap(h)

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.action, "busy")
        assert.equal(result.ok, false)
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart leaves the old loop when no parent session exists", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { parentID: null }) : sessionInfo(sessionID)
        h.behavior.list = async () => ({ data: [] })
        planByCompareAndSwap(h)

        // Act
        const result = await h.tool("fleet_loop_restart").execute({}, { sessionID: "ses_live" })

        // Assert
        const parsed = JSON.parse(result.content) as Record<string, unknown>
        assert.equal(parsed.action, "failed")
        assert.match(String(parsed.error), /must be a subagent of a foreground fleet agent session/)
        assert.match(String(parsed.next_step), /Archive that Fleet loop or open a foreground fleet agent session/)
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: a live config edit is picked up by the next status read
// without a restart, and the explicit recovery step is reported without any
// session or host write.
test("fleet_status reports loop-model drift after a live agent_models edit", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: CONFIGURED_LOOP_MODEL }) : sessionInfo(sessionID)
        h.setEngine("tool", () => ({ content: JSON.stringify({ ok: true }) }))
        h.setConfig(editedConfig({ "fleet-loop": "provider-loop/edited-loop-model" }))
        const setsBefore = h.storage.sets.length

        // Act
        const result = await h.tool("fleet_status").execute({}, { sessionID: PARENT })

        // Assert
        const status = JSON.parse(result.content) as { ok: boolean; loop_model: { state: string; next_step: string } }
        assert.equal(status.ok, true)
        assert.equal(status.loop_model.state, "mismatch")
        assert.match(status.loop_model.next_step, /fleet_model_recover/)
        assert.equal(h.storage.sets.length, setsBefore)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.remove, [])
    } finally {
        h.runCleanup()
    }
})

// Collaboration tests: a tracked live loop must not be reused once the config
// no longer carries complete routing; the tick fails closed and status says why.
test("tick does not reuse a tracked live loop after agent_models is removed", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: CONFIGURED_LOOP_MODEL }) : sessionInfo(sessionID)
        h.setConfig("{}")

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(
            { started: result.started, reason: /missing the agent_models section/.test(String(result.reason)) },
            { started: false, reason: true },
        )
    } finally {
        h.runCleanup()
    }
})

test("fleet_status surfaces the config error when routing is missing for a tracked loop", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: CONFIGURED_LOOP_MODEL }) : sessionInfo(sessionID)
        h.setEngine("tool", () => ({ content: JSON.stringify({ ok: true }) }))
        h.setConfig("{}")

        // Act
        const result = await h.tool("fleet_status").execute({}, { sessionID: PARENT })

        // Assert
        const status = JSON.parse(result.content) as { loop_model: { state: string; error: string } }
        assert.deepEqual(
            { state: status.loop_model.state, error: /agent_models section/.test(status.loop_model.error) },
            { state: "unknown", error: true },
        )
    } finally {
        h.runCleanup()
    }
})

// Collaboration tests: a status reply that is not a JSON object is returned
// untouched even while the live loop model has drifted from the config.
for (const reply of ["plain text", "[1]", "null"]) {
    test(`fleet_status returns a non-object reply untouched: ${reply}`, async () => {
        // Arrange
        const h = await loopModelHarness()
        try {
            h.storage.values.set(loopSessionKey(ROOT), "ses_live")
            h.behavior.get = async (sessionID) =>
                sessionID === "ses_live" ? loopInfo("ses_live", { model: STALE_LOOP_MODEL }) : sessionInfo(sessionID)
            h.setEngine("tool", () => ({ content: reply }))

            // Act
            const result = await h.tool("fleet_status").execute({}, { sessionID: PARENT })

            // Assert
            assert.equal(result.content, reply)
        } finally {
            h.runCleanup()
        }
    })
}

test("fleet_status adds no notice when the tracked loop already runs the configured model", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: CONFIGURED_LOOP_MODEL }) : sessionInfo(sessionID)
        h.setEngine("tool", () => ({ content: JSON.stringify({ ok: true }) }))

        // Act
        const result = await h.tool("fleet_status").execute({}, { sessionID: PARENT })

        // Assert
        assert.equal(result.content, JSON.stringify({ ok: true }))
    } finally {
        h.runCleanup()
    }
})

test("fleet_status adds no notice when no loop model can be determined", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setEngine("tool", () => ({ content: JSON.stringify({ ok: true }) }))

        // Act
        const result = await h.tool("fleet_status").execute({}, { sessionID: PARENT })

        // Assert
        assert.equal(result.content, JSON.stringify({ ok: true }))
    } finally {
        h.runCleanup()
    }
})

test("fleet_status reports a discovered orphan loop without writes", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        const get = h.behavior.get
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_orphan" ? loopInfo("ses_orphan") : await get(sessionID)
        h.behavior.list = async () => ({ data: [sessionInfo(PARENT), loopInfo("ses_orphan")] })
        h.setEngine("tool", () => ({ content: JSON.stringify({ ok: true }) }))

        // Act
        const result = await h.tool("fleet_status").execute({}, { sessionID: PARENT })

        // Assert
        const status = JSON.parse(result.content) as { ok: boolean; loop_discovery?: Record<string, unknown> }
        assert.equal(status.ok, true)
        assert.deepEqual(status.loop_discovery, {
            state: "found",
            session: "ses_orphan",
            source: "orphan",
            sessions: ["ses_orphan"],
        })
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.update, [])
        assert.deepEqual(h.sessionCalls.switchAgent, [])
        assert.deepEqual(h.sessionCalls.interrupt, [])
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_candidate_read").length, 1)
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

test("fleet_status reports discovery errors alongside the model notice without writes", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.behavior.list = async () => {
            throw new Error("list offline")
        }
        h.setEngine("tool", () => ({ content: JSON.stringify({ ok: true }) }))

        // Act
        const result = await h.tool("fleet_status").execute({}, { sessionID: PARENT })

        // Assert
        const status = JSON.parse(result.content) as {
            ok: boolean
            loop_discovery?: Record<string, unknown>
            loop_model?: { state?: string; error?: string }
        }
        assert.equal(status.ok, true)
        assert.equal(status.loop_discovery?.state, "unknown")
        assert.deepEqual(status.loop_discovery?.sessions, [])
        assert.match(String(status.loop_discovery?.error), /list offline/)
        assert.equal(status.loop_model?.state, "unknown")
        assert.match(String(status.loop_model?.error), /list offline/)
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.update, [])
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

// Collaboration tests for plugin routing across config edits. The plugin keeps
// the last good routing the engine also keeps, and warns with a closed reason
// code only, once per distinct bad observation.
test("an invalid edit right after startup keeps the seeded routing and warns with a reason code only", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live" ? loopInfo("ses_live", { model: CONFIGURED_LOOP_MODEL }) : sessionInfo(sessionID)
        h.setConfig("{ not json")

        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        assert.deepEqual(
            (JSON.parse(result.content) as { configured_model: unknown }).configured_model,
            CONFIGURED_LOOP_MODEL,
        )
        assert.deepEqual(
            h.logs.warn.filter((line) => line.includes("config_reload_rejected")),
            ["[oc-fleet] config_reload_rejected: keeping the last good agent models (reason=invalid_config)"],
        )
    } finally {
        h.runCleanup()
    }
})

test("the same bad config text does not warn again on the next read", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setConfig("{ not json")
        await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Act
        await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        assert.equal(h.logs.warn.filter((line) => line.includes("config_reload_rejected")).length, 1)
    } finally {
        h.runCleanup()
    }
})

test("a different bad config text warns again", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setConfig("{ bad one")
        await h.tool("fleet_models").execute({}, { sessionID: PARENT })
        h.setConfig("{ bad two")

        // Act
        await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        assert.equal(h.logs.warn.filter((line) => line.includes("config_reload_rejected")).length, 2)
    } finally {
        h.runCleanup()
    }
})

test("the same bad text warns again after a valid edit repaired the config", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setConfig("{ bad one")
        await h.tool("fleet_models").execute({}, { sessionID: PARENT })
        h.setConfig(ROUTED_CONFIG)
        await h.tool("fleet_models").execute({}, { sessionID: PARENT })
        h.setConfig("{ bad one")

        // Act
        await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        assert.equal(h.logs.warn.filter((line) => line.includes("config_reload_rejected")).length, 2)
    } finally {
        h.runCleanup()
    }
})

test("an unreadable config keeps the last good routing and reports the unreadable reason", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setConfig(new Error("EACCES: permission denied"))

        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        assert.deepEqual(
            (JSON.parse(result.content) as { configured_model: unknown }).configured_model,
            CONFIGURED_LOOP_MODEL,
        )
        assert.deepEqual(
            h.logs.warn.filter((line) => line.includes("config_reload_rejected")),
            ["[oc-fleet] config_reload_rejected: keeping the last good agent models (reason=unreadable)"],
        )
    } finally {
        h.runCleanup()
    }
})

test("an absent config after startup fails closed like the engine's defaults", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setConfig(undefined)

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.match(String(result.reason), /is missing/)
    } finally {
        h.runCleanup()
    }
})

test("an accepted config without agent_models fails closed instead of keeping the previous routing", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setConfig(JSON.stringify({ lease_minutes: 5 }))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.match(String(result.reason), /missing the agent_models section/)
    } finally {
        h.runCleanup()
    }
})

test("a rejected edit after an accepted config without routing does not revive the old routing", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setConfig(JSON.stringify({ lease_minutes: 5 }))
        await h.handlers().tick({ root: ROOT })
        h.setConfig("{oops")

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.match(String(result.reason), /not accepted by the engine/)
    } finally {
        h.runCleanup()
    }
})

test("the models status tool is registered", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        // Act
        const registered = h.registrations.tools.has("fleet_models")

        // Assert
        assert.equal(registered, true)
    } finally {
        h.runCleanup()
    }
})

// Collaboration tests: the plugin adopts a routing revision only when the
// engine also accepts that config, so both halves run on the same revision.
test("an edit the engine rejects keeps the last good routing even though its models parse", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setConfig(editedConfig({ "fleet-loop": "provider-loop/edited-loop-model" }, { owner_idle_grace_minutes: 0 }))

        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        assert.deepEqual(
            (JSON.parse(result.content) as { configured_model: unknown }).configured_model,
            CONFIGURED_LOOP_MODEL,
        )
        assert.deepEqual(
            h.logs.warn.filter((line) => line.includes("config_reload_rejected")),
            ["[oc-fleet] config_reload_rejected: keeping the last good agent models (reason=invalid_config)"],
        )
    } finally {
        h.runCleanup()
    }
})

test("an edit whose model carries an escaped lone surrogate keeps the last good routing", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setConfig(`{"agent_models": {"fleet-loop": "provider-loop/edited\\ud800"}}`)

        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        assert.deepEqual(
            (JSON.parse(result.content) as { configured_model: unknown }).configured_model,
            CONFIGURED_LOOP_MODEL,
        )
        assert.deepEqual(
            h.logs.warn.filter((line) => line.includes("config_reload_rejected")),
            ["[oc-fleet] config_reload_rejected: keeping the last good agent models (reason=invalid_config)"],
        )
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: a loop started after a live config edit is created with
// the edited loop model read from the file, not the model routed at startup.
test("tick started after a live agent_models edit creates the loop with the edited model", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setConfig(editedConfig({ "fleet-loop": "provider-loop/edited-loop-model" }))

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(
            { started: result.started, model: h.sessionCalls.create[0]?.model },
            { started: true, model: { providerID: "provider-loop", id: "edited-loop-model" } },
        )
    } finally {
        h.runCleanup()
        await h.flush()
    }
})

test("an edit with trailing commas that the engine accepts is adopted", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setConfig(
            `{"agent_models": ${JSON.stringify({ ...ROUTED_AGENT_MODELS, "fleet-loop": "provider-loop/edited-loop-model" })},}`,
        )

        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        assert.deepEqual((JSON.parse(result.content) as { configured_model: unknown }).configured_model, {
            providerID: "provider-loop",
            id: "edited-loop-model",
        })
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: the poll reports the live loop session to the engine and,
// on a restart verdict, replaces it through the shared restart path. The engine
// verdict is the shared double; the session and storage ports are the shared
// doubles. The engine's own timing is covered by its unit tests.
function stallVerdict(h: LoopModelHarness, verdict: Record<string, unknown>): void {
    h.setEngine("loop_stall_observe", () => verdict)
}

test("the poll replaces a stalled loop once, interrupts its turn, and records the outcome", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        stallVerdict(h, { restart: true, session: "ses_live" })

        // Act
        h.interval()
        await flush()

        // Assert
        const observed = h.engineCalls.find((call) => call.method === "loop_stall_observe")
        assert.equal(observed?.params.session, "ses_live")
        assert.equal(observed?.params.pending_forms, 0)
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_restart_plan").length, 2)
        // One interrupt from the stall handler and one from retiring the old loop.
        assert.deepEqual(h.sessionCalls.interrupt, ["ses_live", "ses_live"])
        const outcome = h.engineCalls.find((call) => call.method === "loop_stall_outcome")
        assert.deepEqual(outcome?.params, { session: "ses_live", outcome: "restarted" })
    } finally {
        h.runCleanup()
    }
})

test("the poll reports current activity while a spawn waits on a busy child", async () => {
    // Arrange
    const h = await loopModelHarness()
    const waiting = deferred<undefined>()
    const loopID = "ses_spawn_wait_loop"
    const childID = "ses_spawn_wait_child"
    const spawnDirectory = "/repo/.fleet/worktrees/T-1"
    let spawn: Promise<{ content: string }> | undefined
    try {
        h.storage.values.set(loopSessionKey(ROOT), loopID)
        h.behavior.get = async (sessionID) => {
            if (sessionID === loopID) {
                return loopInfo(loopID, {
                    model: CONFIGURED_LOOP_MODEL,
                    time: { busy: 10, updated: 20 },
                })
            }
            if (sessionID === childID) {
                return {
                    id: childID,
                    parentID: loopID,
                    agent: "fleet-worker",
                    title: "Fleet worker slot-1 T-1",
                    location: { directory: spawnDirectory },
                    time: { busy: 30 },
                }
            }
            return sessionInfo(sessionID)
        }
        h.behavior.create = async (input) => ({
            id: childID,
            parentID: input.parentID,
            agent: input.agent,
            title: input.title,
            location: { directory: ROOT },
            time: {},
        })
        h.behavior.move = async () => undefined
        h.behavior.wait = () => waiting.promise
        h.behavior.context = async () => [{ type: "assistant", content: [{ type: "text", text: "done" }] }]
        h.setEngine("spawn_target", () => ({
            task: "T-1",
            role: "worker",
            directory: spawnDirectory,
            branch: "fleet/T-1",
        }))
        h.setEngine("loop_stall_observe", () => ({ restart: false, state: "watching" }))
        spawn = h
            .tool("fleet_spawn")
            .execute({ id: "T-1", role: "worker", slot: "slot-1", brief: "implement" }, { sessionID: loopID })
        for (let turn = 0; turn < 20 && h.sessionCalls.wait.length === 0; turn += 1) await flush()

        // Act
        h.interval()
        await flush()

        // Assert
        const observed = h.engineCalls.find((call) => call.method === "loop_stall_observe")
        assert.equal(observed?.params.session, loopID)
        assert.equal(observed?.params.last_activity_ms, h.deps.clock.now())
    } finally {
        waiting.resolve(undefined)
        await spawn?.catch(() => undefined)
        h.runCleanup()
        await flush()
    }
})

test("the poll falls back to the tracked session when discovery fails and records the failed restart", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        h.behavior.list = async () => {
            throw new Error("list offline")
        }
        stallVerdict(h, { restart: true, session: "ses_live" })

        // Act
        h.interval()
        await flush()

        // Assert
        const observed = h.engineCalls.find((call) => call.method === "loop_stall_observe")
        assert.equal(observed?.params.session, "ses_live")
        const outcome = h.engineCalls.find((call) => call.method === "loop_stall_outcome")
        assert.deepEqual(outcome?.params, { session: "ses_live", outcome: "failed" })
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.update, [])
        assert.deepEqual(h.sessionCalls.interrupt, [])
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("the poll falls back to a tracked parentless loop and fails closed without a parent", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_live"
                ? loopInfo("ses_live", { parentID: null, model: CONFIGURED_LOOP_MODEL })
                : sessionInfo(sessionID)
        h.behavior.list = async () => ({ data: [] })
        planByCompareAndSwap(h)
        stallVerdict(h, { restart: true, session: "ses_live" })

        // Act
        h.interval()
        await flush()

        // Assert
        const observed = h.engineCalls.find((call) => call.method === "loop_stall_observe")
        assert.equal(observed?.params.session, "ses_live")
        const outcome = h.engineCalls.find((call) => call.method === "loop_stall_outcome")
        assert.deepEqual(outcome?.params, { session: "ses_live", outcome: "failed" })
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.update, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("the poll asks the engine about a refresh with the context age from the injected clock", async () => {
    // Arrange: the shared clock reads 1234, so a session created at 1000 is 234 ms old.
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        const base = h.behavior.get
        h.behavior.get = async (sessionID) => {
            const info = await base(sessionID)
            return sessionID === "ses_live" ? { ...info, time: { created: 1000 } as never } : info
        }
        stallVerdict(h, { restart: false, state: "watching" })

        // Act
        h.interval()
        await flush()

        // Assert
        const refresh = h.engineCalls.find((call) => call.method === "loop_refresh_observe")
        assert.equal(refresh?.params.session, "ses_live")
        assert.equal(refresh?.params.context_age_ms, 234)
    } finally {
        h.runCleanup()
    }
})

test("the poll replaces a loop through the shared restart path when the engine asks for a refresh", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        stallVerdict(h, { restart: false, state: "watching" })
        h.setEngine("loop_refresh_observe", () => ({ restart: true, session: "ses_live" }))

        // Act
        h.interval()
        await flush()

        // Assert
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_restart_plan").length, 2)
        // One interrupt from the stall handler and one from retiring the old loop.
        assert.deepEqual(h.sessionCalls.interrupt, ["ses_live", "ses_live"])
    } finally {
        h.runCleanup()
    }
})

test("the poll leaves a healthy loop alone", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        stallVerdict(h, { restart: false, state: "watching" })

        // Act
        h.interval()
        await flush()

        // Assert
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_restart_plan").length, 0)
        assert.deepEqual(h.sessionCalls.interrupt, [])
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_stall_outcome").length, 0)
    } finally {
        h.runCleanup()
    }
})

test("the poll logs an engine failure on the stall observation without breaking the tick", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        h.setEngine("loop_stall_observe", () => {
            throw new Error("observe refused")
        })

        // Act
        h.interval()
        await flush()

        // Assert
        assert.ok(h.logs.warn.some((line) => line.includes("loop stall observation failed")))
        assert.ok(h.engineCalls.some((call) => call.method === "loop_tick"))
    } finally {
        h.runCleanup()
    }
})

test("the poll logs a stall watch that rejects instead of leaving it unhandled", async () => {
    // Arrange: a logger that throws makes the watch itself reject.
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        h.setEngine("loop_stall_observe", () => {
            throw new Error("observe refused")
        })
        h.logs.warn.push = () => {
            throw new Error("log sink closed")
        }

        // Act
        h.interval()
        await flush()

        // Assert
        assert.ok(h.logs.error.some((line) => line.includes("loop stall watch: log sink closed")))
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart reports busy and creates nothing when the engine holds the loop lease elsewhere", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        h.setEngine("loop_lease_acquire", () => ({ action: "held" }))

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.action, "busy")
        assert.deepEqual(h.sessionCalls.create, [])
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_lease_release").length, 0)
    } finally {
        h.runCleanup()
    }
})

test("the watchdog replacement archives the stalled loop before it creates the replacement", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h, true)
        stallVerdict(h, { restart: true, session: "ses_live" })
        const order: string[] = []
        const update = h.behavior.update
        h.behavior.update = async (input) => {
            if (input.archived) order.push(`archive:${input.sessionID}`)
            return await update(input)
        }
        const create = h.behavior.create
        h.behavior.create = async (input) => {
            order.push("create")
            return await create(input)
        }

        // Act
        h.interval()
        await flush()

        // Assert
        assert.deepEqual(order, ["archive:ses_live", "create"])
    } finally {
        h.runCleanup()
    }
})

test("a restart whose old session cannot be archived creates no replacement", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h, true)
        h.behavior.update = async () => {
            throw new Error("archive denied")
        }

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.retirement_failed, true)
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
    }
})

test("a slow restart renews the engine lease with the same owner while it runs", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h, true)
        let open: () => void = () => undefined
        const gate = new Promise<void>((resolve) => {
            open = resolve
        })
        const create = h.behavior.create
        h.behavior.create = async (input) => {
            await gate
            return await create(input)
        }
        const pending = restart(h)
        await flush()

        // Act
        h.renewLease()
        await flush()
        open()
        await pending

        // Assert
        const acquires = h.engineCalls.filter((call) => call.method === "loop_lease_acquire")
        assert.equal(acquires.length, 2)
        assert.equal(acquires[1]?.params.owner, acquires[0]?.params.owner)
    } finally {
        h.runCleanup()
    }
})

// Test kind: collaboration. The loop lease adapter is driven through the recording
// engine port and the injected renewal timer; only the lease RPC sequence is asserted.
function slowRestart(h: LoopModelHarness) {
    liveLoop(h)
    planByCompareAndSwap(h, true)
    let open: () => void = () => undefined
    const gate = new Promise<void>((resolve) => {
        open = resolve
    })
    const create = h.behavior.create
    h.behavior.create = async (input) => {
        await gate
        return await create(input)
    }
    return { open, pending: restart(h) }
}

function leaseMethods(h: LoopModelHarness): string[] {
    return h.engineCalls.map((call) => call.method).filter((method) => method.startsWith("loop_lease_"))
}

test("a renewal the engine does not grant is logged as a warning without the owner token", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        const run = slowRestart(h)
        await flush()
        h.setEngine("loop_lease_acquire", () => ({ action: "held" }))

        // Act
        h.renewLease()
        await flush()

        // Assert
        run.open()
        await run.pending
        assert.ok(h.logs.warn.some((line) => line.includes("renewal was not granted: held")))
        assert.ok(!h.logs.warn.some((line) => line.includes("ticker-owner")))
    } finally {
        h.runCleanup()
    }
})

test("a renewal whose engine call is rejected is logged as a warning", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        const run = slowRestart(h)
        await flush()
        h.setEngine("loop_lease_acquire", () => {
            throw new Error("engine unreachable")
        })

        // Act
        h.renewLease()
        await flush()

        // Assert
        run.open()
        await run.pending
        assert.ok(h.logs.warn.some((line) => line.includes("renewal failed: engine unreachable")))
    } finally {
        h.runCleanup()
    }
})

test("a granted renewal logs no warning", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        const run = slowRestart(h)
        await flush()

        // Act
        h.renewLease()
        await flush()

        // Assert
        run.open()
        await run.pending
        assert.deepEqual(
            h.logs.warn.filter((line) => line.includes("loop lease")),
            [],
        )
    } finally {
        h.runCleanup()
    }
})

test("an overlapping renewal tick is skipped while one is still pending", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        const run = slowRestart(h)
        await flush()
        let settle: () => void = () => undefined
        h.setEngine(
            "loop_lease_acquire",
            () => new Promise((resolve) => (settle = () => resolve({ action: "granted" }))),
        )
        h.renewLease()
        await flush()

        // Act
        h.renewLease()
        await flush()

        // Assert
        settle()
        run.open()
        await run.pending
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_lease_acquire").length, 2)
    } finally {
        h.runCleanup()
    }
})

test("the lease release waits for a pending renewal so the renewal cannot re-grant it", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        const run = slowRestart(h)
        await flush()
        let settle: () => void = () => undefined
        h.setEngine(
            "loop_lease_acquire",
            () => new Promise((resolve) => (settle = () => resolve({ action: "granted" }))),
        )
        h.renewLease()
        await flush()
        run.open()
        await flush()
        const releasedBeforeSettle = leaseMethods(h).includes("loop_lease_release")

        // Act
        settle()
        await run.pending

        // Assert
        assert.equal(releasedBeforeSettle, false)
        assert.deepEqual(leaseMethods(h), ["loop_lease_acquire", "loop_lease_acquire", "loop_lease_release"])
    } finally {
        h.runCleanup()
    }
})

test("a renewal callback that fires after the lease is released sends nothing", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h, true)
        await restart(h)
        const before = leaseMethods(h)

        // Act
        h.renewLease()
        await flush()

        // Assert
        assert.deepEqual(leaseMethods(h), before)
    } finally {
        h.runCleanup()
    }
})

test("a rejected lease release keeps a successful restart result", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h, true)
        h.setEngine("loop_lease_release", () => {
            throw new Error("release refused")
        })

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.retirement_failed, undefined)
        assert.equal(h.sessionCalls.create.length, 1)
        assert.ok(h.logs.warn.some((line) => line.includes("cannot release the loop lease: release refused")))
    } finally {
        h.runCleanup()
    }
})

test("a rejected lease release keeps the original operation error", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h, true)
        h.behavior.create = async () => {
            throw new Error("create exploded")
        }
        h.setEngine("loop_lease_release", () => {
            throw new Error("release refused")
        })

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.error, "create exploded")
    } finally {
        h.runCleanup()
    }
})

// Collaboration tests for replacement-candidate retention. The engine lifecycle
// is a stateful recording double of the persisted candidate record (its real
// behavior is covered by the engine tests); the host session and storage ports
// are the shared doubles.
function candidateEngine(h: LoopModelHarness, initial: { candidate?: string | null; generation?: number } = {}) {
    const state = {
        candidate: initial.candidate ?? null,
        placement: null as string | null,
        generation: initial.generation ?? 1,
    }
    h.setEngine("loop_create_resolve", (params) => {
        state.candidate = params.session as string
        state.generation += 1
        return { action: "resolved", generation: state.generation }
    })
    h.setEngine("loop_candidate_read", () => ({
        candidate: state.candidate,
        placement: state.placement,
        generation: state.generation,
        pending_create: null,
        fenced: [],
        diagnostic: null,
    }))
    h.setEngine("loop_place", (params) => {
        state.placement = params.session as string
        return { action: "placed", generation: state.generation }
    })
    h.setEngine("loop_fence", (params) => {
        if (state.placement === params.session) state.placement = null
        if (state.candidate === params.session) state.candidate = null
        return { action: "fenced", generation: state.generation, requeued: [] }
    })
    h.setEngine("loop_candidate_clear", (params) => {
        if (params.generation !== state.generation) return { action: "stale", generation: state.generation }
        if (!state.candidate) return { action: "none", generation: state.generation }
        state.candidate = null
        state.generation += 1
        return { action: "cleared", generation: state.generation }
    })
    return state
}

const candidateClears = (h: LoopModelHarness) => h.engineCalls.filter((call) => call.method === "loop_candidate_clear")

test("fleet_loop_restart commits the replacement and clears the persisted candidate", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        const state = candidateEngine(h)

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.action, "restarted")
        assert.equal(state.candidate, null)
        assert.equal(candidateClears(h).length, 1)
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart clears the candidate after a confirmed rollback archive", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        const state = candidateEngine(h)
        h.behavior.storageSet = async () => {
            throw new Error("storage full")
        }

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.action, "failed")
        assert.ok(h.sessionCalls.update.some((call) => call.sessionID === "ses_created" && call.archived === true))
        assert.equal(state.candidate, null)
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart keeps the candidate persisted when staging and rollback both fail, and a reload retries the archive", async () => {
    // Arrange
    const first = await loopModelHarness()
    const second = await loopModelHarness()
    try {
        liveLoop(first)
        planByCompareAndSwap(first)
        const state = candidateEngine(first)
        first.behavior.storageSet = async () => {
            throw new Error("storage full")
        }
        first.behavior.update = async (input) => {
            if (input.sessionID === "ses_created") throw new Error("archive denied")
        }
        await restart(first)
        const retainedAfterFailure = state.candidate
        const clearsAfterFailure = candidateClears(first).length
        const reloaded = candidateEngine(second, state)
        liveLoop(second)
        second.behavior.get = async (sessionID) => loopInfo(sessionID)

        // Act
        second.interval()
        await second.flush(8)

        // Assert
        assert.equal(retainedAfterFailure, "ses_created")
        assert.equal(clearsAfterFailure, 0)
        assert.ok(second.sessionCalls.update.some((call) => call.sessionID === "ses_created" && call.archived === true))
        assert.equal(reloaded.candidate, null)
    } finally {
        first.runCleanup()
        second.runCleanup()
    }
})

test("a reload keeps the candidate when the retried archive fails again", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        const state = candidateEngine(h, { candidate: "ses_stuck" })
        liveLoop(h)
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.behavior.update = async () => {
            throw new Error("archive denied")
        }

        // Act
        h.interval()
        await h.flush(8)

        // Assert
        assert.equal(state.candidate, "ses_stuck")
        assert.deepEqual(candidateClears(h), [])
    } finally {
        h.runCleanup()
    }
})

test("a reload warns instead of failing when the loop lease cannot be taken for candidate cleanup", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setEngine("loop_lease_acquire", () => {
            throw new Error("engine unavailable")
        })

        // Act
        h.interval()
        await h.flush(8)

        // Assert
        assert.ok(h.logs.warn.some((line) => line.includes("replacement candidate cleanup failed")))
    } finally {
        h.runCleanup()
    }
})

test("a reload retries candidate cleanup only once however many polls follow", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        candidateEngine(h, { candidate: "ses_stuck" })
        liveLoop(h)
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        let archiveAttempts = 0
        h.behavior.update = async () => {
            archiveAttempts += 1
            throw new Error("archive denied")
        }
        h.interval()
        await h.flush(8)

        // Act
        h.interval()
        await h.flush(8)

        // Assert
        assert.equal(archiveAttempts, 1)
    } finally {
        h.runCleanup()
    }
})

test("a restart issued during reload cleanup waits for the cleanup instead of sharing its result", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        const state = candidateEngine(h, { candidate: "ses_stuck" })
        let release: () => void = () => {}
        const gate = new Promise<void>((resolve) => {
            release = resolve
        })
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_stuck") await gate
            return loopInfo(sessionID)
        }
        h.interval()
        await h.flush(2)
        const pending = restart(h)
        release()

        // Act
        const result = await pending

        // Assert
        assert.equal(result.action, "restarted")
        assert.equal(state.candidate, null)
    } finally {
        h.runCleanup()
    }
})

test("a reload skips candidate cleanup while another operation holds the maintenance lease", async () => {
    // Arrange
    const lease = memoryMaintenanceLease()
    lease.tryAcquire(ROOT, "other-operation")
    const h = await loopModelHarness({ lease })
    try {
        candidateEngine(h, { candidate: "ses_stuck" })

        // Act
        h.interval()
        await h.flush(8)

        // Assert
        assert.deepEqual(candidateClears(h), [])
    } finally {
        h.runCleanup()
    }
})

// Collaboration tests: restarting the loop fences the retired session in the
// engine before it is archived, stops its in-flight tick, and never lets it
// report or clear a replacement tick.

test("restart fences the old loop before archiving it, interrupts it, and places the replacement", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)

        // Act
        const result = await restart(h)

        // Assert
        const methods = engineMethods(h)
        assert.equal(result.action, "restarted")
        assert.ok(methods.indexOf("loop_fence") >= 0)
        assert.ok(methods.indexOf("loop_fence") < methods.indexOf("loop_create_reserve"))
        const fence = h.engineCalls.find((call) => call.method === "loop_fence")
        assert.deepEqual(fence?.params, { session: "ses_live" })
        assert.deepEqual(h.sessionCalls.interrupt, ["ses_live"])
        const places = h.engineCalls.filter((call) => call.method === "loop_place")
        const place = places[places.length - 1]
        assert.deepEqual(place?.params, { session: "ses_created" })
    } finally {
        h.runCleanup()
    }
})

test("restart refuses to replace a loop the engine could not fence", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        h.setEngine("loop_fence", () => {
            throw new Error("fence offline")
        })

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, false)
        assert.equal(result.retirement_failed, true)
        assert.match(String(result.error), /Fleet loop \S+ cannot be fenced.*fence offline/)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.interrupt, [])
    } finally {
        h.runCleanup()
    }
})

test("restart still replaces the loop when the host interrupt fails and logs the failure", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        h.behavior.interrupt = async () => {
            throw new Error("interrupt offline")
        }

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.action, "restarted")
        assert.match(h.logs.error.find((line) => line.includes("retire interrupt failed")) ?? "", /interrupt offline/)
    } finally {
        h.runCleanup()
    }
})

test("restart fails and archives the replacement when the engine placement record is lost", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        let placements = 0
        h.setEngine("loop_place", () => {
            placements += 1
            if (placements === 1) return { action: "placed", generation: 2 }
            throw new Error("place offline")
        })

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, false)
        assert.equal(result.action, "failed")
        assert.match(String(result.error), /placement|place offline/)
        assert.ok(archivedSessions(h).includes("ses_created"))
        assert.notEqual(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_candidate_clear"),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

test("a restart during an in-flight tick leaves the old turn unable to report and the new tick admitted", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        const waited = deferred<void>()
        h.behavior.wait = async (sessionID) => {
            if (sessionID === "ses_live") return await waited.promise
        }
        const first = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        await restart(h)
        const reportsBefore = h.engineCalls.filter((call) => call.method === "loop_tick").length

        // Act
        waited.resolve()
        await flush()
        const next = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(first.session, "ses_live")
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_tick").length, reportsBefore)
        assert.equal(next.started, true)
        assert.equal(next.session, "ses_created_2")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("a retired loop whose in-flight wait fails posts no tick failure", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        const waited = deferred<void>()
        h.behavior.wait = async (sessionID) => {
            if (sessionID === "ses_live") return await waited.promise
        }
        await h.handlers().tick({ root: ROOT })
        await restart(h)
        const reportsBefore = h.engineCalls.filter((call) => call.method === "loop_tick").length

        // Act
        waited.reject(new Error("turn aborted"))
        await flush()

        // Assert
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_tick").length, reportsBefore)
        assert.equal(
            h.logs.error.some((line) => line.includes("tick failed")),
            false,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("a tick whose loop is retired before admission does not prompt it", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        let preflights = 0
        h.setEngine("loop_preflight", async () => {
            preflights += 1
            if (preflights === 2) await restart(h)
            return { initialized: true }
        })

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(result, { started: false, reason: "the Fleet loop was retired during admission" })
        assert.deepEqual(h.sessionCalls.prompt ?? [], [])
    } finally {
        h.runCleanup()
    }
})

test("a placement the engine refuses fails the restart and archives the replacement", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        let placements = 0
        h.setEngine("loop_place", () => {
            placements += 1
            return placements === 1 ? { action: "placed", generation: 2 } : { action: "refused" }
        })

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, false)
        assert.equal(result.action, "failed")
        assert.match(String(result.error), /placement/)
        assert.ok(archivedSessions(h).includes("ses_created"))
        assert.notEqual(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_candidate_clear"),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

// Test kind: contract (shipped server engine placement reply).
test("a lost placement reply fails the restart and archives the replacement", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        let placements = 0
        h.setEngine("loop_place", () => {
            placements += 1
            return placements === 1 ? { action: "placed", generation: 2 } : undefined
        })

        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, false)
        assert.equal(result.action, "failed")
        assert.match(String(result.error), /placement/)
        assert.ok(archivedSessions(h).includes("ses_created"))
        assert.notEqual(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_candidate_clear"),
            false,
        )
    } finally {
        h.runCleanup()
    }
})
// ---- quota stop replay at loop start --------------------------------------

const QUOTA_STOP = { id: "stop_1", session: "ses_stale" }

function archivedSessions(h: LoopModelHarness): string[] {
    return h.sessionCalls.update.filter((call) => call.archived === true).map((call) => call.sessionID)
}

// Fake engine with the journal and placement semantics the C# engine serves:
// the generation advances on record, ack, fence, and place; a fence is
// idempotent and clears only a matching placement; a fenced session is refused
// placement. The host session is tracked and placed when the tick creates one.
type QuotaStopHarnessOptions = {
    tracked: string
    placement?: string
    intent?: { id: string; session: string }
    generation?: number
}

async function quotaStopHarness(options: QuotaStopHarnessOptions) {
    const h = await loopModelHarness()
    const state = {
        tracked: options.tracked,
        placement: options.placement,
        generation: options.generation ?? 2,
        quotaStop: options.intent,
        fenced: new Set<string>(),
        order: [] as string[],
    }
    h.storage.values.set(loopSessionKey(ROOT), state.tracked)
    h.behavior.get = async (sessionID) =>
        sessionID === PARENT ? sessionInfo(sessionID) : loopInfo(sessionID, { model: CONFIGURED_LOOP_MODEL })
    h.behavior.update = async (input) => {
        if (input.archived) state.order.push(`archive:${input.sessionID}`)
    }
    h.setEngine("loop_candidate_read", () => ({
        candidate: null,
        placement: state.placement ?? null,
        generation: state.generation,
        quota_stop: state.quotaStop ?? null,
    }))
    h.setEngine("loop_place", (params) => {
        const sessionID = String(params.session)
        if (state.fenced.has(sessionID)) {
            return { action: "refused", generation: state.generation, placement: state.placement ?? null }
        }
        state.placement = sessionID
        state.generation += 1
        return { action: "placed", generation: state.generation, placement: state.placement }
    })
    h.setEngine("loop_fence", (params) => {
        const sessionID = String(params.session)
        const fencedNow = !state.fenced.has(sessionID)
        if (fencedNow) {
            state.fenced.add(sessionID)
            if (state.placement === sessionID) state.placement = undefined
            state.generation += 1
        }
        return {
            action: fencedNow ? "fenced" : "already_fenced",
            generation: state.generation,
            requeued: [],
        }
    })
    h.setEngine("loop_quota_stop_record", (params) => {
        const generation = Number(params.generation)
        if (state.generation !== generation) {
            return { action: "stale", generation: state.generation, quota_stop: state.quotaStop ?? null }
        }
        if (state.quotaStop) {
            return { action: "pending", generation: state.generation, quota_stop: state.quotaStop }
        }
        state.quotaStop = { id: String(params.id), session: String(params.session) }
        state.generation += 1
        return { action: "recorded", generation: state.generation, quota_stop: state.quotaStop }
    })
    h.setEngine("loop_quota_stop_ack", (params) => {
        state.order.push(`ack:${String(params.id)}`)
        const generation = Number(params.generation)
        let action: "acked" | "stale" | "none"
        if (state.generation !== generation) {
            action = "stale"
        } else if (state.quotaStop?.id !== params.id) {
            action = "none"
        } else {
            state.quotaStop = undefined
            state.generation += 1
            action = "acked"
        }
        return { action, generation: state.generation, quota_stop: state.quotaStop ?? null }
    })
    return { h, state }
}

function quotaStopAcks(h: LoopModelHarness) {
    return h.engineCalls.filter((call) => call.method === "loop_quota_stop_ack").map((call) => call.params)
}

// Collaboration test: the tick handler replays a pending quota stop through the
// session host and engine ports, keeping the replacement loop it creates out of
// the retirement.
test("a tick archives the stale loop session once and then acknowledges its quota stop", async () => {
    // Arrange
    const { h, state } = await quotaStopHarness({
        tracked: "ses_stale",
        placement: "ses_stale",
        intent: QUOTA_STOP,
        generation: 2,
    })
    try {
        // Act
        await h.handlers().tick({ root: ROOT })
        await h.flush()

        // Assert
        assert.deepEqual(
            {
                order: state.order,
                archived: archivedSessions(h),
                quotaStop: state.quotaStop ?? null,
                acks: quotaStopAcks(h),
            },
            {
                order: ["archive:ses_stale", "ack:stop_1"],
                archived: ["ses_stale"],
                quotaStop: null,
                acks: [{ generation: 3, id: "stop_1" }],
            },
        )
    } finally {
        h.runCleanup()
    }
})

// Collaboration test: a host lookup outage leaves the intent pending and
// refuses to create a replacement while the placed loop cannot be verified.
test("a tick keeps the quota stop pending when the session lookup fails", async () => {
    // Arrange
    const { h, state } = await quotaStopHarness({
        tracked: "ses_stale",
        placement: "ses_stale",
        intent: QUOTA_STOP,
        generation: 2,
    })
    try {
        const get = h.behavior.get
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_stale") throw new Error("host down")
            return get(sessionID)
        }

        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        await h.flush()

        // Assert
        assert.equal(result.started, false)
        assert.match(String(result.reason), /cannot verify an existing Fleet loop.*host down/)
        assert.deepEqual(
            {
                acks: quotaStopAcks(h),
                archived: archivedSessions(h),
                tracked: h.storage.values.get(loopSessionKey(ROOT)),
                placement: state.placement ?? null,
                quotaStop: state.quotaStop ?? null,
                creates: h.sessionCalls.create,
                reserved: engineMethods(h).includes("loop_create_reserve"),
                placed: engineMethods(h).includes("loop_place"),
            },
            {
                acks: [],
                archived: [],
                tracked: "ses_stale",
                placement: "ses_stale",
                quotaStop: QUOTA_STOP,
                creates: [],
                reserved: false,
                placed: false,
            },
        )
    } finally {
        h.runCleanup()
    }
})

// Contract test with a fake host and stateful engine: recovery after the lookup
// outage retires only the named stale session once, acknowledges at the
// generation the fence advanced, and keeps the tracked, placed replacement.
test("a tick after a lookup outage archives only the stale session and keeps the placed replacement", async () => {
    // Arrange
    const { h, state } = await quotaStopHarness({
        tracked: "ses_created",
        placement: "ses_created",
        intent: QUOTA_STOP,
        generation: 3,
    })
    try {
        // Act
        await h.handlers().tick({ root: ROOT })
        await h.flush()

        // Assert
        assert.deepEqual(
            {
                order: state.order,
                archived: archivedSessions(h),
                tracked: h.storage.values.get(loopSessionKey(ROOT)),
                placement: state.placement ?? null,
                quotaStop: state.quotaStop ?? null,
                acks: quotaStopAcks(h),
            },
            {
                order: ["archive:ses_stale", "ack:stop_1"],
                archived: ["ses_stale"],
                tracked: "ses_created",
                placement: "ses_created",
                quotaStop: null,
                acks: [{ generation: 4, id: "stop_1" }],
            },
        )
        assert.deepEqual(state.fenced.has("ses_created"), false)
    } finally {
        h.runCleanup()
    }
})

// Test kind: contract test with a fake host and stateful engine. An archived
// stale session is settled without archiving it again, at the generation the
// read reported while the placement still named it.
test("a tick acknowledges a quota stop for an archived session without archiving it again", async () => {
    // Arrange
    const { h } = await quotaStopHarness({
        tracked: "ses_stale",
        placement: "ses_stale",
        intent: QUOTA_STOP,
        generation: 2,
    })
    try {
        const get = h.behavior.get
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_stale" ? loopInfo("ses_stale", { time: { archived: 7 } }) : get(sessionID)

        // Act
        await h.handlers().tick({ root: ROOT })
        await h.flush()

        // Assert
        assert.deepEqual(
            { acks: quotaStopAcks(h), archived: archivedSessions(h) },
            { acks: [{ generation: 2, id: "stop_1" }], archived: [] },
        )
    } finally {
        h.runCleanup()
    }
})

// Test kind: contract test with a fake host and stateful engine. A stale
// session the host no longer has is settled without touching the host session.
test("a tick acknowledges a quota stop for a session the host no longer has", async () => {
    // Arrange
    const { h } = await quotaStopHarness({
        tracked: "ses_stale",
        placement: "ses_stale",
        intent: QUOTA_STOP,
        generation: 2,
    })
    try {
        const get = h.behavior.get
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_stale") throw { _tag: "SessionNotFoundError", sessionID }
            return get(sessionID)
        }

        // Act
        await h.handlers().tick({ root: ROOT })
        await h.flush()

        // Assert
        assert.deepEqual(
            { acks: quotaStopAcks(h), archived: archivedSessions(h) },
            { acks: [{ generation: 2, id: "stop_1" }], archived: [] },
        )
    } finally {
        h.runCleanup()
    }
})

// Collaboration test (read/write split guardrail): fleet_models is a query, so a
// tracked session with a pending quota stop causes no journal or lease command,
// no session change and no storage write.
test("fleet_models with a pending quota stop issues no command", async () => {
    // Arrange
    const { h } = await quotaStopHarness({
        tracked: "ses_stale",
        placement: "ses_stale",
        intent: QUOTA_STOP,
        generation: 2,
    })
    try {
        const setsBefore = h.storage.sets.length
        const removesBefore = h.storage.removes.length

        // Act
        await h.tool("fleet_models").execute({}, { sessionID: PARENT })

        // Assert
        assert.deepEqual(
            {
                engine: engineMethods(h).filter((method) => /^loop_(quota_stop|lease)_/.test(method)),
                created: h.sessionCalls.create,
                updated: h.sessionCalls.update,
                stored: h.storage.sets.length - setsBefore,
                removed: h.storage.removes.length - removesBefore,
            },
            { engine: [], created: [], updated: [], stored: 0, removed: 0 },
        )
    } finally {
        h.runCleanup()
    }
})

const oldLoopRetentionCases: Array<{
    name: string
    command: "restart" | "recovery"
    breakHost: (h: LoopModelHarness) => void
    errorPattern: RegExp
}> = [
    {
        name: "restart keeps the old loop when another Fleet loop is live",
        command: "restart",
        breakHost: (h) => {
            const get = h.behavior.get
            h.behavior.get = async (sessionID) =>
                sessionID === "ses_extra" ? loopInfo("ses_extra") : await get(sessionID)
            h.behavior.list = async () => ({
                data: [sessionInfo(PARENT), loopInfo("ses_live", { model: STALE_LOOP_MODEL }), loopInfo("ses_extra")],
            })
        },
        errorPattern: /ses_extra/,
    },
    {
        name: "recovery keeps the old loop when another Fleet loop is live",
        command: "recovery",
        breakHost: (h) => {
            const get = h.behavior.get
            h.behavior.get = async (sessionID) =>
                sessionID === "ses_extra" ? loopInfo("ses_extra") : await get(sessionID)
            h.behavior.list = async () => ({
                data: [sessionInfo(PARENT), loopInfo("ses_live", { model: STALE_LOOP_MODEL }), loopInfo("ses_extra")],
            })
        },
        errorPattern: /ses_extra/,
    },
    {
        name: "restart keeps the old loop when host listing fails",
        command: "restart",
        breakHost: (h) => {
            h.behavior.list = async () => {
                throw new Error("list offline")
            }
        },
        errorPattern: /list offline/,
    },
    {
        name: "recovery keeps the old loop when host listing fails",
        command: "recovery",
        breakHost: (h) => {
            h.behavior.list = async () => {
                throw new Error("list offline")
            }
        },
        errorPattern: /list offline/,
    },
]

for (const entry of oldLoopRetentionCases) {
    test(entry.name, async () => {
        // Arrange
        const h = await loopModelHarness()
        try {
            liveLoop(h, STALE_LOOP_MODEL)
            planByCompareAndSwap(h)
            entry.breakHost(h)

            // Act
            const result =
                entry.command === "restart"
                    ? await restart(h)
                    : (JSON.parse(
                          (await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })).content,
                      ) as Record<string, unknown>)

            // Assert
            assert.equal(result.action, "failed")
            assert.match(String(result.error), entry.errorPattern)
            assert.deepEqual(h.sessionCalls.create, [])
            assert.deepEqual(
                h.sessionCalls.update.filter((call) => call.archived === true),
                [],
            )
            assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_live")
        } finally {
            h.runCleanup()
        }
    })
}

test("a fenced loop whose archive fails reports retirement_failed and creates nothing", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        let archiveAttempts = 0
        h.behavior.update = async (input) => {
            if (input.sessionID === "ses_live" && input.archived === true) {
                archiveAttempts += 1
                if (archiveAttempts === 1) throw new Error("archive denied")
            }
        }

        // Act
        const failed = await restart(h)

        // Assert
        assert.equal(failed.retirement_failed, true)
        assert.equal(archiveAttempts, 1)
        assert.deepEqual(h.sessionCalls.create, [])
        assert.doesNotMatch(String(failed.error), /left unchanged/i)
        assert.match(String(failed.next_step), /fenced/i)
        assert.match(String(failed.next_step), /archive/i)
    } finally {
        h.runCleanup()
    }
})

test("a reload finishes archiving a fenced loop and starts one replacement", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        let archiveAttempts = 0
        const archived = new Set<string>()
        h.behavior.update = async (input) => {
            if (input.sessionID === "ses_live" && input.archived === true) {
                archiveAttempts += 1
                if (archiveAttempts === 1) throw new Error("archive denied")
                archived.add(input.sessionID)
            }
        }
        const visibleGet = h.behavior.get
        h.behavior.get = async (sessionID) =>
            archived.has(sessionID) ? loopInfo(sessionID, { time: { archived: 1 } }) : await visibleGet(sessionID)
        const failed = await restart(h)
        if (failed.retirement_failed !== true) throw new Error("setup: restart did not fail retirement")

        // Act
        h.interval()
        await h.flush(8)

        // Assert
        assert.equal(archiveAttempts, 2)
        assert.ok(h.sessionCalls.update.some((call) => call.sessionID === "ses_live" && call.archived === true))
        assert.equal(h.sessionCalls.create.length, 1)
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
        assert.equal(
            h.engineCalls.filter((call) => call.method === "loop_fence" && call.params.session === "ses_live").length,
            2,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("recovery adopts one orphan and leaves one live owner without touching pause", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        const get = h.behavior.get
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_orphan") return loopInfo("ses_orphan", { model: STALE_LOOP_MODEL })
            if (sessionID === "ses_created") return loopInfo("ses_created", { model: CONFIGURED_LOOP_MODEL })
            return await get(sessionID)
        }
        h.behavior.list = async () => ({
            data: [sessionInfo(PARENT), loopInfo("ses_orphan", { model: STALE_LOOP_MODEL })],
        })

        // Act
        const first = JSON.parse(
            (await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })).content,
        ) as Record<string, unknown>

        // Assert
        assert.equal(first.action, "recreated")
        assert.equal(first.session, "ses_created")
        assert.equal(h.sessionCalls.create.length, 1)
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
        assert.equal(
            engineMethods(h).some((method) => method === "loop_pause" || method === "loop_resume"),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

test("a second recovery keeps the single live owner without creating another loop", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        const get = h.behavior.get
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_orphan") return loopInfo("ses_orphan", { model: STALE_LOOP_MODEL })
            if (sessionID === "ses_created") return loopInfo("ses_created", { model: CONFIGURED_LOOP_MODEL })
            return await get(sessionID)
        }
        h.behavior.list = async () => ({
            data: [sessionInfo(PARENT), loopInfo("ses_orphan", { model: STALE_LOOP_MODEL })],
        })
        const first = JSON.parse(
            (await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })).content,
        ) as Record<string, unknown>
        if (first.action !== "recreated") throw new Error("setup: first recovery did not recreate the loop")

        // Act
        const second = JSON.parse(
            (await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })).content,
        ) as Record<string, unknown>

        // Assert
        assert.equal(second.action, "noop")
        assert.equal(second.session, "ses_created")
        assert.equal(h.sessionCalls.create.length, 1)
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), "ses_created")
        assert.equal(
            engineMethods(h).some((method) => method === "loop_pause" || method === "loop_resume"),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

// Test kind: collaboration (fake host, storage, and engine ports).
test("fleet_tick records no tracking when strict loop placement is refused", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        const get = h.behavior.get
        h.behavior.get = async (sessionID) =>
            sessionID === "ses_orphan" ? loopInfo("ses_orphan") : await get(sessionID)
        h.behavior.list = async () => ({ data: [sessionInfo(PARENT), loopInfo("ses_orphan")] })
        h.setEngine("loop_place", () => ({ action: "refused", generation: 2 }))

        // Act
        const result = JSON.parse((await h.tool("fleet_tick").execute({}, { sessionID: PARENT })).content) as Record<
            string,
            unknown
        >

        // Assert
        assert.equal(result.action, "error")
        assert.match(String(result.reason), /could not be adopted/)
        assert.equal(h.storage.values.get(loopSessionKey(ROOT)), undefined)
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.update, [])
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_place").length, 1)
        assert.equal(
            h.engineCalls.some((call) => call.method === "loop_create_reserve"),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

// Collaboration tests: a crash between the create reservation and the host
// create leaves a pending create that only an explicit restart may release.
async function pendingCreateHarness() {
    const h = await loopModelHarness()
    const state: { pending: string | null } = { pending: "pending-1" }
    planByCompareAndSwap(h)
    h.setEngine("loop_candidate_read", () => ({
        candidate: null,
        placement: null,
        generation: 4,
        quota_stop: null,
        pending_create: state.pending,
        fenced: [],
        diagnostic: null,
    }))
    h.setEngine("loop_create_release", () => {
        state.pending = null
        return { action: "released", generation: 5 }
    })
    return { h, state }
}

function releaseCalls(h: LoopModelHarness) {
    return h.engineCalls.filter((call) => call.method === "loop_create_release")
}

const releaseRequest = { release_pending_create: "pending-1", confirm_host_restarted: true }

test("fleet_loop_restart releases a confirmed pending create without creating a Fleet loop", async () => {
    // Arrange
    const { h, state } = await pendingCreateHarness()
    try {
        // Act
        const result = await restart(h, releaseRequest)

        // Assert
        assert.equal(result.ok, true)
        assert.equal(result.action, "no_session")
        assert.match(String(result.next_step), /pending-1 was released.*next eligible automatic tick.*\/fleet run/)
        assert.equal(state.pending, null)
        assert.deepEqual(releaseCalls(h)[0]?.params, { id: "pending-1", generation: 4 })
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
    }
})

test("the restart RPC releases a confirmed pending create", async () => {
    // Arrange
    const { h, state } = await pendingCreateHarness()
    try {
        // Act
        const result = (await h.handlers().restart_loop({ root: ROOT, ...releaseRequest })) as Record<string, unknown>

        // Assert
        assert.equal(result.action, "no_session")
        assert.equal(state.pending, null)
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart refuses a release without host restart confirmation and writes nothing", async () => {
    // Arrange
    const { h, state } = await pendingCreateHarness()
    try {
        // Act
        const result = await restart(h, { release_pending_create: "pending-1" })

        // Assert
        assert.equal(result.ok, false)
        assert.match(String(result.error), /confirm_host_restarted/)
        assert.equal(state.pending, "pending-1")
        assert.equal(
            h.engineCalls.some((call) => /^loop_(lease_|create_)/.test(call.method)),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart refuses to release a pending create it does not name", async () => {
    // Arrange
    const { h } = await pendingCreateHarness()
    try {
        // Act
        const result = await restart(h, { ...releaseRequest, release_pending_create: "pending-9" })

        // Assert
        assert.equal(result.ok, false)
        assert.match(String(result.error), /pending-1.*not pending-9/)
        assert.equal(
            h.engineCalls.some((call) => /^loop_(lease_|create_)/.test(call.method)),
            false,
        )
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart without a release request keeps the pending create", async () => {
    // Arrange
    const { h, state } = await pendingCreateHarness()
    try {
        // Act
        const result = await restart(h)

        // Assert
        assert.equal(result.ok, false)
        assert.match(String(result.error), /release_pending_create/)
        assert.equal(state.pending, "pending-1")
        assert.deepEqual(releaseCalls(h), [])
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart reports nothing to release once no create is pending", async () => {
    // Arrange
    const { h, state } = await pendingCreateHarness()
    try {
        state.pending = null

        // Act
        const result = await restart(h, releaseRequest)

        // Assert
        assert.equal(result.action, "no_session")
        assert.match(String(result.next_step), /nothing was released/)
        assert.deepEqual(releaseCalls(h), [])
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart reports a release the engine rejects as stale", async () => {
    // Arrange
    const { h } = await pendingCreateHarness()
    try {
        h.setEngine("loop_create_release", () => ({ action: "stale", generation: 8 }))

        // Act
        const result = await restart(h, releaseRequest)

        // Assert
        assert.equal(result.ok, false)
        assert.equal(result.action, "failed")
        assert.match(String(result.error), /not released \(stale\)/)
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
    }
})

test("fleet_loop_restart reports busy for a release while another operation holds the loop lease", async () => {
    // Arrange
    const { h, state } = await pendingCreateHarness()
    try {
        h.setEngine("loop_lease_acquire", () => ({ action: "held" }))

        // Act
        const result = await restart(h, releaseRequest)

        // Assert
        assert.equal(result.action, "busy")
        assert.equal(state.pending, "pending-1")
    } finally {
        h.runCleanup()
    }
})

// ---------------------------------------------------------------------------
// Overlapping loop operations (collaboration tests with gated doubles)
// ---------------------------------------------------------------------------

// The replacement is itself a readable Fleet loop, so a later operation that
// revalidates its target can see it.
function gateCreate(h: LoopModelHarness) {
    const get = h.behavior.get
    h.behavior.get = async (sessionID) =>
        sessionID === "ses_created" ? loopInfo(sessionID, { model: CONFIGURED_LOOP_MODEL }) : await get(sessionID)
    const gate = deferred<undefined>()
    const create = h.behavior.create
    h.behavior.create = async (input) => {
        await gate.promise
        return await create(input)
    }
    return gate
}

async function recover(h: LoopModelHarness) {
    const result = await h.tool("fleet_model_recover").execute({}, { sessionID: PARENT })
    return JSON.parse(result.content) as Record<string, unknown>
}

test("a model recovery that overlaps a restart returns its own reply", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        const gate = gateCreate(h)
        const restarting = restart(h)
        await flush()

        // Act
        const recovering = recover(h)
        await flush()
        gate.resolve(undefined)
        const [restarted, recovered] = await Promise.all([restarting, recovering])

        // Assert
        assert.equal(restarted.action, "restarted")
        assert.equal(typeof recovered.agents_applied, "boolean")
    } finally {
        h.runCleanup()
    }
})

test("a queued restart with a different expectation revalidates its target", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        const gate = gateCreate(h)
        const first = restart(h)
        await flush()

        // Act
        const second = restart(h, { expected_session: "ses_live" })
        await flush()
        gate.resolve(undefined)
        const results = await Promise.all([first, second])

        // Assert
        assert.equal(results[0].action, "restarted")
        assert.notEqual(results[1].action, "restarted")
        assert.equal(h.sessionCalls.create.length, 1)
    } finally {
        h.runCleanup()
    }
})

test("restarts with the same expectation share one replacement", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        const gate = gateCreate(h)
        const first = restart(h, { expected_session: "ses_live" })
        await flush()

        // Act
        const second = restart(h, { expected_session: "ses_live" })
        await flush()
        gate.resolve(undefined)
        const results = await Promise.all([first, second])

        // Assert
        assert.deepEqual(results[1], results[0])
        assert.equal(h.sessionCalls.create.length, 1)
    } finally {
        h.runCleanup()
    }
})

test("a watchdog replacement that overlaps a restart does not take over its outcome", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        planByCompareAndSwap(h)
        stallVerdict(h, { restart: true, session: "ses_live" })
        const gate = gateCreate(h)
        const restarting = restart(h)
        await flush()

        // Act
        h.interval()
        await flush()
        gate.resolve(undefined)
        await restarting
        await flush()

        // Assert
        const outcome = h.engineCalls.find((call) => call.method === "loop_stall_outcome")
        assert.notEqual(outcome, undefined)
        assert.notEqual(outcome?.params.outcome, "restarted")
        assert.equal(h.sessionCalls.create.length, 1)
    } finally {
        h.runCleanup()
    }
})

// ---------------------------------------------------------------------------
// Routing drift without a tracked loop (collaboration tests)
// ---------------------------------------------------------------------------

test("fleet_model_recover refreshes an existing routing fingerprint without creating a loop", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.storage.values.set(loopRoutingMarkerKey(ROOT), "stale-fingerprint")

        // Act
        await recover(h)

        // Assert
        assert.equal(
            h.storage.values.get(loopRoutingMarkerKey(ROOT)),
            routingFingerprint(resolveAgentModels(ROUTED_CONFIG)),
        )
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
    }
})

test("fleet_model_recover writes no routing fingerprint for an untracked workspace", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        // Act
        await recover(h)

        // Assert
        assert.equal(h.storage.values.get(loopRoutingMarkerKey(ROOT)), undefined)
    } finally {
        h.runCleanup()
    }
})

// ---------------------------------------------------------------------------
// Timer tick failures (contract tests of the loop, status, and models reads)
// ---------------------------------------------------------------------------

async function poll(h: LoopModelHarness): Promise<void> {
    h.interval()
    await flush()
}

async function loopView(h: LoopModelHarness) {
    return (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>
}

function tickFailureLines(h: LoopModelHarness): string[] {
    return h.logs.error.filter((line) => line.includes("tick loop:"))
}

function failingDecision(h: LoopModelHarness, reason: string): void {
    h.setEngine("loop_decision", () => {
        throw new Error(reason)
    })
}

test("a repeated timer failure logs once and appears in every read with a tracked loop", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        failingDecision(h, "decision offline")
        h.setEngine("tool", () => ({ content: "{}" }))

        // Act
        await poll(h)
        await poll(h)
        await poll(h)

        // Assert
        assert.deepEqual(tickFailureLines(h), ["[oc-fleet] tick loop: decision offline"])
        const writes = h.storage.sets.length
        assert.equal((await loopView(h)).last_tick_error, "decision offline")
        const models = await h.tool("fleet_models").execute({}, { sessionID: PARENT })
        assert.equal((JSON.parse(models.content) as Record<string, unknown>).last_tick_error, "decision offline")
        const status = await h.tool("fleet_status").execute({}, { sessionID: PARENT })
        assert.equal((JSON.parse(status.content) as Record<string, unknown>).last_tick_error, "decision offline")
        assert.equal(h.storage.sets.length, writes)
    } finally {
        h.runCleanup()
    }
})

test("a timer failure without a loop session appears in the loop view", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.behavior.create = async () => {
            throw new Error("create offline")
        }

        // Act
        await poll(h)

        // Assert
        const view = await loopView(h)
        assert.equal(view.session, undefined)
        assert.match(String(view.last_tick_error), /create offline\.$/)
    } finally {
        h.runCleanup()
    }
})

function waitingDecision(h: LoopModelHarness): void {
    h.setEngine("loop_decision", () => ({ action: "wait", reason: "backoff" }))
}

test("a changed timer failure logs again", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        failingDecision(h, "first failure")
        await poll(h)
        failingDecision(h, "second failure")

        // Act
        await poll(h)

        // Assert
        assert.deepEqual(tickFailureLines(h), [
            "[oc-fleet] tick loop: first failure",
            "[oc-fleet] tick loop: second failure",
        ])
    } finally {
        h.runCleanup()
    }
})

test("a successful timer tick clears the failure", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        failingDecision(h, "decision offline")
        await poll(h)
        h.setEngine("loop_decision", () => ({ action: "tick" }))

        // Act
        await poll(h)

        // Assert
        assert.equal((await loopView(h)).last_tick_error, undefined)
    } finally {
        h.runCleanup()
    }
})

test("an ordinary timer skip records no failure", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        waitingDecision(h)

        // Act
        await poll(h)

        // Assert
        assert.equal((await loopView(h)).last_tick_error, undefined)
        assert.deepEqual(tickFailureLines(h), [])
    } finally {
        h.runCleanup()
    }
})

test("an ordinary timer skip does not clear a failure", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        failingDecision(h, "decision offline")
        await poll(h)
        waitingDecision(h)

        // Act
        await poll(h)

        // Assert
        assert.equal((await loopView(h)).last_tick_error, "decision offline")
    } finally {
        h.runCleanup()
    }
})

test("an unrecognized engine decision is recorded as a timer failure", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        liveLoop(h)
        h.setEngine("loop_decision", () => ({ action: "halt", reason: "engine stopped the loop" }))

        // Act
        await poll(h)

        // Assert
        assert.equal((await loopView(h)).last_tick_error, "engine stopped the loop")
    } finally {
        h.runCleanup()
    }
})

test("a timer tick that finds the loop lease held is an ordinary skip", async () => {
    // Arrange
    const h = await loopModelHarness()
    try {
        h.setEngine("loop_lease_acquire", () => ({ action: "held" }))

        // Act
        await poll(h)

        // Assert
        assert.equal((await loopView(h)).last_tick_error, undefined)
        assert.deepEqual(tickFailureLines(h), [])
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
    }
})

// ---------------------------------------------------------------------------
// Poll failures outside the tick: claim, stall watch, paused maintenance
// ---------------------------------------------------------------------------

const pollFailures = [
    {
        name: "ticker claim",
        level: "warn",
        error: "cannot claim ticker lease: claim offline",
        arrange: (h: LoopModelHarness) => {
            h.setEngine("loop_ticker", () => {
                throw new Error("claim offline")
            })
        },
        recover: (h: LoopModelHarness) => {
            h.setEngine("loop_ticker", () => true)
        },
    },
    {
        name: "stall watch",
        level: "warn",
        error: "loop stall observation failed: observe offline",
        arrange: (h: LoopModelHarness) => {
            h.setEngine("loop_stall_observe", () => {
                throw new Error("observe offline")
            })
        },
        recover: (h: LoopModelHarness) => {
            h.setEngine("loop_stall_observe", () => ({ restart: false }))
        },
    },
    {
        name: "paused maintenance",
        level: "warn",
        error: "could not read loop status for context maintenance: status offline",
        arrange: (h: LoopModelHarness) => {
            h.setEngine("loop_ticker", () => false)
            h.setEngine("loop_status", () => {
                throw new Error("status offline")
            })
        },
        recover: (h: LoopModelHarness) => {
            h.setEngine("loop_status", () => ({ paused: false }))
        },
    },
] as const

for (const failure of pollFailures) {
    test(`a repeated ${failure.name} failure logs once and is reported as last_tick_error`, async () => {
        // Arrange
        const h = await loopModelHarness()
        try {
            liveLoop(h)
            failure.arrange(h)

            // Act
            await poll(h)
            await poll(h)

            // Assert
            assert.deepEqual(
                h.logs[failure.level].filter((line) => line.includes(failure.error)),
                [`[oc-fleet] ${failure.error}`],
            )
            // The loop view reads engine status itself; no poll runs after this.
            failure.recover(h)
            assert.equal((await loopView(h)).last_tick_error, failure.error)
        } finally {
            h.runCleanup()
        }
    })

    test(`a recovered ${failure.name} clears last_tick_error`, async () => {
        // Arrange
        const h = await loopModelHarness()
        try {
            liveLoop(h)
            failure.arrange(h)
            await poll(h)
            failure.recover(h)

            // Act
            await poll(h)

            // Assert
            assert.equal((await loopView(h)).last_tick_error, undefined)
        } finally {
            h.runCleanup()
        }
    })
}
