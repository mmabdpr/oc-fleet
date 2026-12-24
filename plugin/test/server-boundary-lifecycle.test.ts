// Composition-root and lifecycle collaboration tests: the default plugin setup
// receives the fake host through the same ctx-as-host cast used by the
// production composition root; the fake implements the narrow FleetServerHost
// contract instead of mocking unowned host types. Every registered surface has
// its own collaboration test. Tick admission is its own test; the unload test
// seeds a live loop session with one tick so its no-archive assertion is not
// vacuous.
import assert from "node:assert/strict"
import { mkdtempSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
import defaultPlugin from "../src/server.ts"
import { ENGINE_PROTOCOL, ENGINE_VERSION, engineBuildId, resolveEngine } from "../src/engine.ts"
import { pluginLogToken } from "../src/plugin-log.ts"
import type { PluginLogOrigin, PluginLogRecord } from "../src/plugin-log.ts"
import { nodeEnvironment, nodeFilesystem } from "../src/ports.ts"
import { loadPluginVersion } from "../src/version.ts"
import { withTimeout } from "./contracts/contract-suite.ts"
import { defineSessionClientContracts } from "./contracts/session-client.ts"
import { ROOT, createHarness, engineMethods, flush, harness } from "./support/server-boundary.ts"

// Contract tests for the session-client and id adapters the composition root
// wires into the server, plus the lifecycle collaboration tests below.
defineSessionClientContracts()

// ---------------------------------------------------------------------------
// Surface registration and collaboration
// ---------------------------------------------------------------------------

test("registers the fleet tool surface", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const namespace = h.registrations.namespace
        const tools = h.registrations.tools

        // Assert
        assert.equal(namespace?.name, "fleet")
        assert.ok(tools.size > 40)
        assert.equal(h.tool("fleet_show").input.required?.[0], "id")
        assert.equal(h.tool("fleet_status").input.required, undefined)
        assert.equal(h.tool("fleet_sync_enable").input.required?.[0], "confirmed")
        assert.equal(h.tool("fleet_sync_plan").input.required, undefined)
    } finally {
        h.runCleanup()
    }
})

// Test kind: collaboration test between the fleet tool handler, engine port, and PluginLog.
test("delegates a registered tool call to the engine with the tool name and session", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const content = await h.tool("fleet_status").execute({}, { sessionID: "ses_work" })

        // Assert
        assert.equal(content.content, "tool output")
        assert.deepEqual(h.sessionCalls.get, ["ses_work"])
        const toolCall = h.engineCalls.find((call) => call.method === "tool")
        assert.equal(toolCall?.params.name, "fleet_status")
        assert.equal(toolCall?.params.session, "ses_work")
        const portCall = h.pluginRecords.find(
            (entry) =>
                (entry.record as { event?: string }).event === "plugin.port.call" &&
                (entry.record as { attrs?: Record<string, unknown> }).attrs?.port === "engine" &&
                (entry.record as { attrs?: Record<string, unknown> }).attrs?.method === "tool",
        )
        assert.ok(portCall)
        assert.equal(portCall.origin, "plugin")
        assert.equal(portCall.root, ROOT)
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: collaboration test between the fleet_doctor tool handler and the engine port.
// The plugin only relays: it adds no logging verdict of its own, so a failing
// engine "logging" check reaches the caller unchanged.
test("fleet_doctor relays the engine logging-not-writing verdict unchanged", async () => {
    // Arrange
    const h = await harness()
    const verdict =
        '{"ok":false,"checks":[{"check":"logging","ok":false,"detail":"logging not writing: the marker event was dropped"}]}'
    h.setEngine("tool", () => ({ content: verdict }))
    try {
        // Act
        const result = await h.tool("fleet_doctor").execute({}, { sessionID: "ses_doctor" })

        // Assert
        assert.equal(result.content, verdict)
        const toolCall = h.engineCalls.find((call) => call.method === "tool")
        assert.equal(toolCall?.params.name, "fleet_doctor")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("registers the fleet RPC command surface", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const methods = Object.keys(h.handlers()).sort()

        // Assert
        assert.deepEqual(methods, [
            "call",
            "ensure",
            "gui_log",
            "loop",
            "pause",
            "ping",
            "restart_loop",
            "resume",
            "tick",
            "tui_log",
        ])
    } finally {
        h.runCleanup()
    }
})

test("installs the tool guard hook", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const hook = h.registrations.hook

        // Assert
        assert.ok(hook)
    } finally {
        h.runCleanup()
    }
})

test("tool guard allows the opencode CLI for other agents", async () => {
    // Arrange
    const h = await harness()
    const hook = h.registrations.hook
    if (!hook) throw new Error("expected the tool guard hook to be installed")
    try {
        // Act
        const guard = () => hook({ agent: "build", tool: "bash", input: { command: "opencode" } })

        // Assert
        assert.doesNotThrow(guard)
    } finally {
        h.runCleanup()
    }
})

test("tool guard allows normal tools for fleet agents", async () => {
    // Arrange
    const h = await harness()
    const hook = h.registrations.hook
    if (!hook) throw new Error("expected the tool guard hook to be installed")
    try {
        // Act
        const guard = () => hook({ agent: "fleet", tool: "bash", input: { command: "ls" } })

        // Assert
        assert.doesNotThrow(guard)
    } finally {
        h.runCleanup()
    }
})

test("tool guard rejects manual session creation for the fleet agent", async () => {
    // Arrange
    const h = await harness()
    const hook = h.registrations.hook
    if (!hook) throw new Error("expected the tool guard hook to be installed")
    try {
        // Act
        const guard = () => hook({ agent: "fleet", tool: "bash", input: { command: "opencode run" } })

        // Assert
        assert.throws(guard, /Manual session creation/)
    } finally {
        h.runCleanup()
    }
})

// Test kind: collaboration test for plugin startup reporting through injected ports.
test("announces plugin readiness without a legacy loading log", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const announced = h.logs.info[0] ?? ""

        // Assert
        assert.match(announced, /ready for \/repo/)
        assert.match(announced, /rpc=ok/)
        assert.doesNotMatch(announced, /loading log/)
        assert.ok(
            h.pluginRecords.some(
                (entry) =>
                    (entry.record as { event?: string }).event === "plugin.engine.lifecycle" &&
                    (entry.record as { attrs?: { action?: string } }).attrs?.action === "ready",
            ),
        )
    } finally {
        h.runCleanup()
    }
})

// ---------------------------------------------------------------------------
// Tick admission
// ---------------------------------------------------------------------------

test("admits a tick for the root", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        h.interval()
        await flush()

        // Assert
        const methods = engineMethods(h)
        assert.ok(methods.includes("loop_preflight"))
        assert.ok(methods.includes("loop_decision"))
        assert.ok(methods.includes("loop_tick"))
        assert.equal(h.sessionCalls.prompt[0]?.delivery, "queue")
        assert.deepEqual(h.sessionCalls.wait, ["ses_created"])
        assert.equal(h.storage.values.get(`fleet-loop-session:${ROOT}`), "ses_created")
        assert.equal(h.logs.error.length, 0)
    } finally {
        h.runCleanup()
        await flush()
    }
})

// ---------------------------------------------------------------------------
// Cleanup and unload
// ---------------------------------------------------------------------------

test("unload stops the ticker without archiving the live loop session", async () => {
    // Arrange: one tick seeds the live loop session unload must leave alone.
    const h = await harness()
    const tick = (await h.handlers().tick({ root: ROOT })) as { started: boolean; session: string }
    assert.equal(tick.started, true, "the arrange tick seeded a live loop session")
    await flush()
    try {
        // Act
        h.runCleanup()

        // Assert
        assert.deepEqual(h.engineRoots.filter((root) => root === ROOT).length > 0, true)
        assert.deepEqual(h.clearIntervalCalls, [1 as unknown as ReturnType<typeof setInterval>])
        assert.equal(h.logs.error.length, 0)
        assert.deepEqual(
            h.sessionCalls.update.filter((entry) => entry.sessionID === tick.session && entry.archived === true),
            [],
        )
    } finally {
        await flush()
    }
})

test("refuses tick admission while unloading", async () => {
    // Arrange
    const h = await harness()
    h.runCleanup()
    await flush()
    try {
        // Act
        const admission = (await h.handlers().tick({ root: ROOT })) as { started: boolean; reason: string }

        // Assert
        assert.deepEqual(admission, { started: false, reason: "plugin is unloading" })
    } finally {
        await flush()
    }
})

// ---------------------------------------------------------------------------
// Composition root
// ---------------------------------------------------------------------------

// Test kind: collaboration test between the plugin composition root, the
// shared engine instance, and the PluginLog transport.
test("default plugin definition wires the real composition root", async () => {
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-server-"))
    // A dedicated engine target fixes the resolved build identity: the stub and
    // the composition root's engineFor both stat this file, which never changes.
    const engineDir = mkdtempSync(join(tmpdir(), "oc-fleet-engine-"))
    const engineTarget = join(engineDir, "oc-fleet-engine.dll")
    writeFileSync(engineTarget, "")
    const previousEngine = process.env.OC_FLEET_ENGINE
    process.env.OC_FLEET_ENGINE = engineTarget
    const registry = globalThis as { __ocFleetEngine?: unknown }
    const calls: string[] = []
    type IngestBatch = { origin: PluginLogOrigin; records: readonly PluginLogRecord[]; root: string }
    let resolveIngest!: (batch: IngestBatch) => void
    const firstIngest = new Promise<IngestBatch>((resolve) => {
        resolveIngest = resolve
    })
    registry.__ocFleetEngine = {
        clientProtocol: ENGINE_PROTOCOL,
        clientVersion: ENGINE_VERSION,
        buildId: engineBuildId(resolveEngine({ environment: nodeEnvironment }), nodeEnvironment.statMtime),
        ensureCompatible: async (projectRoot: string) => {
            calls.push(`ensure:${projectRoot}`)
        },
        ingest: async (records: readonly PluginLogRecord[], origin: PluginLogOrigin, batchRoot: string) => {
            resolveIngest({ origin, records, root: batchRoot })
            return { stored: true as const, accepted: records.length, filtered: 0, dropped: 0 }
        },
        call: async (method: string) => {
            calls.push(`call:${method}`)
            return method === "loop_ticker" ? true : {}
        },
        ping: async () => ({
            ok: true,
            root,
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
        }),
        ensure: async () => ({
            ok: true,
            root,
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
            restarted: false,
        }),
        stop: () => undefined,
    }
    const h = await harness({ root, canonical: root })
    try {
        // The fake host is cast to the plugin's setup ctx shape here, mirroring
        // the production composition root's ctx-as-host cast. The fake
        // implements only the narrow FleetServerHost contract that setup uses.
        const cleanup = await defaultPlugin.setup(h.host as unknown as Parameters<typeof defaultPlugin.setup>[0])
        assert.equal(typeof cleanup, "function")
        const batch = await withTimeout(firstIngest, "composition root log ingest")
        assert.deepEqual(calls, [`ensure:${root}`])
        assert.equal(batch.origin, "plugin")
        assert.equal(batch.root, root)
        assert.ok(
            batch.records.some(
                (record) => record.event === "plugin.engine.lifecycle" && record.attrs.action === "ready",
            ),
        )
        if (typeof cleanup === "function") cleanup()
    } finally {
        if (previousEngine === undefined) {
            delete process.env.OC_FLEET_ENGINE
        } else {
            process.env.OC_FLEET_ENGINE = previousEngine
        }
        delete registry.__ocFleetEngine
        h.runCleanup()
        rmSync(root, { recursive: true, force: true })
        rmSync(engineDir, { recursive: true, force: true })
    }
})

// Test kind: collaboration test for root fallback and unavailable engine startup.
test("falls back to the directory root and tolerates an unavailable engine", async () => {
    const h = createHarness({
        canonical: null,
        ensureCompatible: async () => {
            throw new Error("engine missing")
        },
    })
    await h.ready()
    try {
        assert.equal(h.engineRoots[0], ROOT)
        assert.match(h.logs.error[0] ?? "", /engine is not compatible: engine missing/)
        assert.ok(
            h.pluginRecords.some(
                (entry) =>
                    (entry.record as { event?: string }).event === "plugin.port.call" &&
                    (entry.record as { attrs?: Record<string, unknown> }).attrs?.method === "ensure_compatible",
            ),
        )
    } finally {
        h.runCleanup()
    }
})

// Test kind: collaboration test for structured non-Error engine startup failures.
test("reports structured engine failures thrown as objects", async () => {
    // Arrange
    const h = createHarness({
        canonical: null,
        ensureCompatible: async () => {
            throw { message: "engine object failure" }
        },
    })

    // Act
    await h.ready()

    // Assert
    try {
        assert.match(h.logs.error[0] ?? "", /engine is not compatible: engine object failure/)
    } finally {
        h.runCleanup()
    }
})

test("skips the tool guard when the host has no hook", async () => {
    const h = await harness({ hook: "missing" })
    h.runCleanup()
    await flush()
    assert.equal(h.registrations.hook, undefined)
})

test("logs a guard installation failure and still starts", async () => {
    const h = await harness({ hook: "reject" })
    try {
        assert.match(h.logs.error[0] ?? "", /cannot install the opencode CLI guard: hook denied/)
        assert.equal(h.registrations.hook, undefined)
    } finally {
        h.runCleanup()
    }
})

test("reports missing RPC registration", async () => {
    const h = createHarness()
    h.host.rpc.register = async () => undefined
    await h.ready()
    try {
        assert.match(h.logs.info[0] ?? "", /rpc=missing/)
    } finally {
        h.runCleanup()
    }
})

// Test kind: collaboration test between setup and the injected PluginLog port.
// Startup records which plugin build is loaded, normalized to the closed token
// grammar so a stamped version such as 1.2.3+abc1234-dirty stays loggable.
test("setup emits one plugin.started event carrying the plugin version token", async () => {
    // Arrange
    const version = loadPluginVersion(nodeFilesystem)
    const expected = pluginLogToken(version, "unknown")

    // Act
    const h = await harness()
    try {
        const started = h.pluginRecords.filter(
            (entry) => (entry.record as { event?: string }).event === "plugin.started",
        )

        // Assert
        assert.equal(started.length, 1)
        assert.equal(started[0].origin, "plugin")
        assert.equal(started[0].root, ROOT)
        assert.deepEqual((started[0].record as { attrs?: unknown }).attrs, { plugin_version: expected })
    } finally {
        h.runCleanup()
    }
})
