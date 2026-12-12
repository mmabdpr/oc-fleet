// Composition-root and lifecycle collaboration tests: the default plugin setup
// receives the fake host through the same ctx-as-host cast used by the
// production composition root; the fake implements the narrow FleetServerHost
// contract instead of mocking unowned host types.
import assert from "node:assert/strict"
import { mkdtempSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
import defaultPlugin from "../src/server.ts"
import { ENGINE_PROTOCOL, ENGINE_VERSION, engineBuildId, resolveEngine } from "../src/engine.ts"
import { nodeEnvironment } from "../src/ports.ts"
import { defineSessionClientContracts } from "./contracts/session-client.ts"
import { ROOT, createHarness, engineMethods, flush, harness } from "./support/server-boundary.ts"

// Contract tests for the session-client and id adapters the composition root
// wires into the server, plus the lifecycle collaboration tests below.
defineSessionClientContracts()

// ---------------------------------------------------------------------------
// Lifecycle and composition root
// ---------------------------------------------------------------------------

test("registers the full plugin surface, ticks for the root, and cleans up", async () => {
    const h = await harness()
    try {
        assert.equal(h.registrations.namespace?.name, "fleet")
        assert.ok(h.registrations.tools.size > 40)
        assert.deepEqual(Object.keys(h.handlers()).sort(), [
            "call",
            "ensure",
            "loop",
            "pause",
            "ping",
            "resume",
            "tick",
        ])
        assert.equal(h.tool("fleet_show").input.required?.[0], "id")
        assert.equal(h.tool("fleet_status").input.required, undefined)
        assert.equal(h.tool("fleet_sync_enable").input.required?.[0], "confirmed")
        assert.equal(h.tool("fleet_sync_plan").input.required, undefined)

        const ready = h.loading.find((entry) => entry.event === "plugin_ready")
        assert.ok(ready)
        assert.equal(ready.root, ROOT)
        assert.equal(ready.data?.pid, 4242)
        assert.equal(ready.data?.poll_ms, 15000)
        assert.match(h.logs.info[0] ?? "", /rpc=ok/)

        const content = await h.tool("fleet_status").execute({}, { sessionID: "ses_work" })
        assert.equal(content.content, "tool output")
        const toolCall = h.engineCalls.find((call) => call.method === "tool")
        assert.equal(toolCall?.params.name, "fleet_status")
        assert.equal(toolCall?.params.session, "ses_work")

        assert.ok(h.registrations.hook)
        h.registrations.hook({ agent: "build", tool: "bash", input: { command: "opencode" } })
        assert.throws(
            () => h.registrations.hook?.({ agent: "fleet", tool: "bash", input: { command: "opencode run" } }),
            /Manual session creation/,
        )

        h.interval()
        await flush()
        const methods = engineMethods(h)
        assert.ok(methods.includes("loop_preflight"))
        assert.ok(methods.includes("loop_decision"))
        assert.ok(methods.includes("loop_tick"))
        assert.equal(h.sessionCalls.prompt[0]?.delivery, "queue")

        h.runCleanup()
        assert.deepEqual(h.sessionCalls.wait, ["ses_created"])
        assert.deepEqual(h.engineRoots.filter((root) => root === ROOT).length > 0, true)
        assert.deepEqual(h.clearIntervalCalls, [1 as unknown as ReturnType<typeof setInterval>])
        assert.equal(h.logs.error.length, 0)
        assert.deepEqual(h.sessionCalls.update.filter((entry) => entry.archived).length, 0)
        await flush()

        const unloading = (await h.handlers().tick({ root: ROOT })) as { started: boolean; reason: string }
        assert.deepEqual(unloading, { started: false, reason: "plugin is unloading" })
    } finally {
        h.runCleanup()
    }
})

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
    registry.__ocFleetEngine = {
        clientProtocol: ENGINE_PROTOCOL,
        clientVersion: ENGINE_VERSION,
        buildId: engineBuildId(resolveEngine({ environment: nodeEnvironment }), nodeEnvironment.statMtime),
        ensureCompatible: async (projectRoot: string) => {
            calls.push(`ensure:${projectRoot}`)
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
        assert.deepEqual(calls, [`ensure:${root}`])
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
        const ready = h.loading.find((entry) => entry.event === "plugin_ready")
        assert.equal(ready?.root, ROOT)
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
