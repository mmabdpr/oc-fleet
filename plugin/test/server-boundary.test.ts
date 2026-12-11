import assert from "node:assert/strict"
import { mkdtempSync, rmSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
import defaultPlugin, { setupFleetServer } from "../src/server.ts"
import type { FleetEnginePort, FleetServerDeps, FleetServerHost, FleetServerRpcHandlers } from "../src/server.ts"
import { ENGINE_PROTOCOL, ENGINE_VERSION } from "../src/engine.ts"
import {
    LOOP_AGENT,
    LOOP_PARENT_KEY,
    LOOP_SESSION_KEY,
    LOOP_TITLE,
    loopParentKey,
    loopSessionKey,
} from "../src/loop-session.ts"
import { PLUGIN_VERSION } from "../src/version.ts"

// Collaboration tests: setupFleetServer receives a fake OpenCode host (session,
// storage, rpc, tool) and injected engine/process/logging ports. The fakes
// implement the narrow FleetServerHost/FleetServerDeps contracts; no unowned
// host types are mocked.

type HostSessionInfo = Awaited<ReturnType<FleetServerHost["session"]["get"]>>
type HostSessionMessage = Awaited<ReturnType<FleetServerHost["session"]["context"]>>[number]
type HostSessionForm = Awaited<ReturnType<FleetServerHost["session"]["form"]["list"]>>[number]
type ListInput = Parameters<FleetServerHost["session"]["list"]>[0]
type ToolRegistration = {
    name: string
    description: string
    input: { type: "object"; properties: Record<string, unknown>; required?: string[]; additionalProperties: false }
    execute: (input: unknown, context: { sessionID?: string }) => Promise<{ content: string }>
}
type HookHandler = (event: { agent: string; tool: string; input: unknown }) => void
type EngineHandler = (params: Record<string, unknown>, root: string | undefined) => unknown

const ROOT = "/repo"
const PARENT = "ses_parent"

function sessionInfo(id: string, overrides: Partial<HostSessionInfo> = {}): HostSessionInfo {
    return {
        id,
        parentID: null,
        agent: "fleet",
        title: "Main fleet chat",
        location: { directory: ROOT },
        time: {},
        ...overrides,
    }
}

function loopInfo(sessionID: string, overrides: Partial<HostSessionInfo> = {}): HostSessionInfo {
    return sessionInfo(sessionID, {
        parentID: PARENT,
        agent: LOOP_AGENT,
        title: LOOP_TITLE,
        ...overrides,
    })
}

function deferred<T>() {
    let resolve!: (value: T) => void
    let reject!: (error: unknown) => void
    const promise = new Promise<T>((resolvePromise, rejectPromise) => {
        resolve = resolvePromise
        reject = rejectPromise
    })
    return { promise, resolve, reject }
}

async function flush(turns = 4): Promise<void> {
    for (let index = 0; index < turns; index += 1) {
        await new Promise<void>((resolve) => setImmediate(resolve))
    }
}

type HookMode = "ok" | "missing" | "reject"

type HarnessOptions = {
    root?: string
    canonical?: string | null
    hook?: HookMode
    ensureCompatible?: () => Promise<void>
}

function createHarness(options: HarnessOptions = {}) {
    const root = options.root ?? ROOT
    const canonical = options.canonical === undefined ? root : options.canonical

    const logs = { info: [] as string[], warn: [] as string[], error: [] as string[] }
    const loading: Array<{ root: string; event: string; data: Record<string, unknown> | undefined }> = []
    const storageValues = new Map<string, unknown>()
    const storageSets: Array<[string, string]> = []
    const storageRemoves: string[] = []
    const sessionCalls = {
        get: [] as string[],
        list: [] as ListInput[],
        switchAgent: [] as Array<{ sessionID: string; agent: string }>,
        update: [] as Array<{ sessionID: string; title?: string; archived?: boolean }>,
        remove: [] as string[],
        context: [] as string[],
        forms: [] as string[],
        compact: [] as string[],
        wait: [] as string[],
        create: [] as Array<{ title: string; agent: string; parentID: string }>,
        interrupt: [] as string[],
        prompt: [] as Array<{ sessionID: string; text: string; delivery: "queue" }>,
    }
    const engineCalls: Array<{ method: string; params: Record<string, unknown>; root: string | undefined }> = []
    const engineRoots: string[] = []
    const engineHandlers = new Map<string, EngineHandler>([
        [
            "loop_ticker",
            (params) => {
                if (params.action === "claim") return true
                return undefined
            },
        ],
        ["loop_preflight", () => ({ initialized: true })],
        ["loop_decision", () => ({ action: "tick", reason: "ready" })],
        ["loop_tick", () => ({ ok: true })],
        ["loop_status", () => ({ paused: false, ticks: 1 })],
        ["loop_reset", () => ({})],
        ["loop_pause", () => ({})],
        ["loop_resume", () => ({})],
        ["tool", () => ({ content: "tool output" })],
        [
            "ping",
            () => ({
                ok: true,
                root: ROOT,
                initialized: true,
                version: ENGINE_VERSION,
                protocol: ENGINE_PROTOCOL,
            }),
        ],
        [
            "ensure",
            () => ({
                ok: true,
                root: ROOT,
                initialized: true,
                version: ENGINE_VERSION,
                protocol: ENGINE_PROTOCOL,
                restarted: false,
            }),
        ],
    ])

    const behavior = {
        ensureCompatible: options.ensureCompatible ?? (async (): Promise<void> => undefined),
        get: async (sessionID: string): Promise<HostSessionInfo> => sessionInfo(sessionID),
        list: async (_input: ListInput): Promise<{ data: HostSessionInfo[] }> => ({ data: [sessionInfo(PARENT)] }),
        switchAgent: async (_input: { sessionID: string; agent: string }): Promise<void> => undefined,
        update: async (_input: { sessionID: string; title?: string; archived?: boolean }): Promise<void> => undefined,
        remove: async (_sessionID: string): Promise<void> => undefined,
        context: async (_sessionID: string): Promise<HostSessionMessage[]> => [],
        forms: async (_sessionID: string): Promise<HostSessionForm[]> => [],
        compact: async (_sessionID: string): Promise<void> => undefined,
        wait: async (_sessionID: string): Promise<unknown> => undefined,
        create: async (input: { title: string; agent: string; parentID: string }): Promise<HostSessionInfo> =>
            loopInfo("ses_created", { parentID: input.parentID, agent: input.agent, title: input.title }),
        interrupt: async (_sessionID: string): Promise<void> => undefined,
        prompt: async (_input: { sessionID: string; text: string; delivery: "queue" }): Promise<unknown> => undefined,
        storageGet: async (key: string): Promise<unknown> => storageValues.get(key),
        storageSet: async (key: string, value: string): Promise<void> => {
            storageSets.push([key, value])
            storageValues.set(key, value)
        },
        storageRemove: async (key: string): Promise<void> => {
            storageRemoves.push(key)
            storageValues.delete(key)
        },
        dispose: async (): Promise<void> => undefined,
    }

    async function engineCall<T = unknown>(
        method: string,
        params: Record<string, unknown> = {},
        callRoot?: string,
    ): Promise<T> {
        engineCalls.push({ method, params, root: callRoot })
        const handler = engineHandlers.get(method)
        if (!handler) return undefined as T
        return (await handler(params, callRoot)) as T
    }

    const engine: FleetEnginePort = {
        ensureCompatible: async () => await behavior.ensureCompatible(),
        call: engineCall,
        ping: async (callRoot) => await engineCall("ping", {}, callRoot),
        ensure: async (callRoot) => await engineCall("ensure", {}, callRoot),
    }

    const registrations = {
        handlers: undefined as FleetServerRpcHandlers | undefined,
        tools: new Map<string, ToolRegistration>(),
        hook: undefined as HookHandler | undefined,
        namespace: undefined as { name: string; description: string } | undefined,
    }
    let intervalCallback: (() => void) | undefined
    const intervalHandle = 1 as unknown as ReturnType<typeof setInterval>
    const clearIntervalCalls: Array<ReturnType<typeof setInterval>> = []

    const host: FleetServerHost = {
        location: {
            project: canonical === null ? undefined : { canonical },
            directory: root,
        },
        storage: {
            get: async (key) => await behavior.storageGet(key),
            set: async (key, value) => {
                await behavior.storageSet(key, value)
            },
            remove: async (key) => {
                await behavior.storageRemove(key)
            },
        },
        session: {
            get: async ({ sessionID }) => {
                sessionCalls.get.push(sessionID)
                return await behavior.get(sessionID)
            },
            list: async (input) => {
                sessionCalls.list.push(input)
                return await behavior.list(input)
            },
            switchAgent: async (input) => {
                sessionCalls.switchAgent.push(input)
                await behavior.switchAgent(input)
            },
            update: async (input) => {
                sessionCalls.update.push(input)
                await behavior.update(input)
            },
            remove: async ({ sessionID }) => {
                sessionCalls.remove.push(sessionID)
                await behavior.remove(sessionID)
            },
            context: async ({ sessionID }) => {
                sessionCalls.context.push(sessionID)
                return await behavior.context(sessionID)
            },
            form: {
                list: async ({ sessionID }) => {
                    sessionCalls.forms.push(sessionID)
                    return await behavior.forms(sessionID)
                },
            },
            compact: async ({ sessionID }) => {
                sessionCalls.compact.push(sessionID)
                await behavior.compact(sessionID)
            },
            wait: async ({ sessionID }) => {
                sessionCalls.wait.push(sessionID)
                return await behavior.wait(sessionID)
            },
            create: async (input) => {
                sessionCalls.create.push(input)
                return await behavior.create(input)
            },
            interrupt: async ({ sessionID }) => {
                sessionCalls.interrupt.push(sessionID)
                await behavior.interrupt(sessionID)
            },
            prompt: async (input) => {
                sessionCalls.prompt.push(input)
                return await behavior.prompt(input)
            },
        },
        rpc: {
            register: async (_definition, handlers) => {
                registrations.handlers = handlers
                return { registered: true }
            },
        },
        tool: {
            transform: async (editor) => {
                editor({
                    namespace: (input) => {
                        registrations.namespace = input
                    },
                    add: (input) => {
                        registrations.tools.set(input.name, input)
                    },
                })
            },
        },
    }

    if (options.hook !== "missing") {
        host.tool.hook =
            options.hook === "reject"
                ? async () => {
                      throw new Error("hook denied")
                  }
                : async (_event, handler) => {
                      registrations.hook = handler
                      return {
                          dispose: async () => {
                              await behavior.dispose()
                          },
                      }
                  }
    }

    const deps: FleetServerDeps = {
        engine: (projectRoot) => {
            engineRoots.push(projectRoot)
            return engine
        },
        loading: (projectRoot, event, data) => {
            loading.push({ root: projectRoot, event, data })
        },
        loadingLogPath: (projectRoot) => `${projectRoot}/.fleet/logs/loading.jsonl`,
        uuid: () => "ticker-owner",
        now: () => 1234,
        pid: 4242,
        setInterval: (callback) => {
            intervalCallback = callback
            return intervalHandle
        },
        clearInterval: (handle) => {
            clearIntervalCalls.push(handle)
        },
        console: {
            info: (message) => logs.info.push(String(message)),
            warn: (message) => logs.warn.push(String(message)),
            error: (message) => logs.error.push(String(message)),
        },
    }

    let cleanup: (() => void) | undefined
    const setup = setupFleetServer(host, deps).then((value) => {
        cleanup = value
        return value
    })

    function handlers(): FleetServerRpcHandlers {
        assert.ok(registrations.handlers, "rpc handlers were registered")
        return registrations.handlers
    }

    function tool(name: string): ToolRegistration {
        const registration = registrations.tools.get(name)
        assert.ok(registration, `${name} was registered`)
        return registration
    }

    function setEngine(method: string, handler: EngineHandler): void {
        engineHandlers.set(method, handler)
    }

    return {
        root,
        host,
        deps,
        behavior,
        engineCalls,
        engineRoots,
        setEngine,
        logs,
        loading,
        storage: { values: storageValues, sets: storageSets, removes: storageRemoves },
        sessionCalls,
        registrations,
        handlers,
        tool,
        clearIntervalCalls,
        async ready() {
            await setup
            return this
        },
        interval() {
            assert.ok(intervalCallback, "ticker interval was registered")
            intervalCallback()
        },
        runCleanup() {
            assert.ok(cleanup, "setup returned a cleanup")
            cleanup()
        },
        flush,
    }
}

async function harness(options: HarnessOptions = {}) {
    return await createHarness(options).ready()
}

function engineMethods(h: Awaited<ReturnType<typeof harness>>): string[] {
    return h.engineCalls.map((call) => call.method)
}

function decisionSequence(decisions: Array<Record<string, unknown>>): EngineHandler {
    let index = 0
    return () => {
        const decision = decisions[Math.min(index, decisions.length - 1)]
        index += 1
        return decision
    }
}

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
    const registry = globalThis as { __ocFleetEngine?: unknown }
    const calls: string[] = []
    registry.__ocFleetEngine = {
        clientProtocol: ENGINE_PROTOCOL,
        clientVersion: ENGINE_VERSION,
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
        const cleanup = await defaultPlugin.setup(h.host as unknown as Parameters<typeof defaultPlugin.setup>[0])
        assert.equal(typeof cleanup, "function")
        assert.deepEqual(calls, [`ensure:${root}`])
        if (typeof cleanup === "function") cleanup()
    } finally {
        delete registry.__ocFleetEngine
        h.runCleanup()
        rmSync(root, { recursive: true, force: true })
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

test("call handles logging, ensure, status, dimension summaries, and failures", async () => {
    const h = await harness()
    try {
        const logged = await h.handlers().call({
            root: ROOT,
            method: "log",
            params: { event: "custom", method: "ping", value: 1 },
        })
        assert.deepEqual(logged, { result: { ok: true } })
        assert.ok(h.loading.some((entry) => entry.event === "custom" && entry.data?.method === "ping"))

        await h.handlers().call({ root: ROOT, method: "log" })
        assert.ok(h.loading.some((entry) => entry.event === "plugin_event" && entry.data?.method === "log"))

        h.setEngine("ensure", () => ({
            ok: true,
            root: ROOT,
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
            restarted: false,
        }))
        const ensured = (await h.handlers().call({ root: ROOT, method: "ensure" })) as {
            result: Record<string, unknown>
        }
        assert.equal(ensured.result.plugin_version, PLUGIN_VERSION)

        h.setEngine("board", () => ["a", "b"])
        const rows = (await h.handlers().call({ root: ROOT, method: "board" })) as { result: unknown }
        assert.deepEqual(rows.result, ["a", "b"])
        assert.equal(h.loading.findLast((entry) => entry.event === "rpc_call_end")?.data?.rows, 2)

        h.setEngine("list", () => ({ tasks: [1, 2, 3], counts: { doing: 1 } }))
        const listed = (await h.handlers().call({ root: ROOT, method: "list", params: { ready: true } })) as {
            result: unknown
        }
        assert.deepEqual(listed.result, { tasks: [1, 2, 3], counts: { doing: 1 } })
        const listEnd = h.loading.findLast((entry) => entry.event === "rpc_call_end")
        assert.equal(listEnd?.data?.rows, 3)
        assert.deepEqual(listEnd?.data?.counts, { doing: 1 })

        h.setEngine("counts", () => ({ tasks: "not-an-array", counts: 5 }))
        await h.handlers().call({ root: ROOT, method: "counts" })
        const countEnd = h.loading.findLast((entry) => entry.event === "rpc_call_end")
        assert.equal(countEnd?.data?.rows, undefined)
        assert.equal(countEnd?.data?.counts, undefined)

        h.setEngine("scalar", () => 5)
        await h.handlers().call({ root: ROOT, method: "scalar" })
        h.setEngine("empty", () => null)
        await h.handlers().call({ root: ROOT, method: "empty" })

        h.setEngine("status", () => ({ initialized: true }))
        const status = (await h.handlers().call({ root: ROOT, method: "status" })) as {
            result: Record<string, unknown>
        }
        assert.equal(status.result.plugin_version, PLUGIN_VERSION)
        assert.equal(status.result.loading_log, `${ROOT}/.fleet/logs/loading.jsonl`)

        await h.handlers().call({ root: ROOT, method: "status" })
        await h.handlers().call({ root: ROOT, method: "status", params: { ready: true } })
        const start = h.loading.findLast((entry) => entry.event === "rpc_call_start")
        assert.equal(start?.data?.session, undefined)
        await h.handlers().call({ root: ROOT, method: "status", params: { session: "ses_rpc" } })
        assert.equal(h.loading.findLast((entry) => entry.event === "rpc_call_start")?.data?.session, "ses_rpc")

        h.setEngine("status", () => null)
        const nullStatus = (await h.handlers().call({ root: ROOT, method: "status" })) as { result: unknown }
        assert.equal(nullStatus.result, null)

        h.setEngine("explode", () => {
            throw { message: "board unavailable" }
        })
        await assert.rejects(h.handlers().call({ root: ROOT, method: "explode" }), (error: unknown) => {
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
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_live")
        h.storage.values.set(loopParentKey(ROOT), "ses_remembered")
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_live") {
                return sessionInfo("ses_live", { title: null, parentID: "ses_parent" })
            }
            if (sessionID === "ses_remembered") {
                return sessionInfo("ses_remembered")
            }
            return sessionInfo(sessionID)
        }
        h.setEngine("loop_status", () => ({
            paused: true,
            phase: "working",
            ticks: 5,
            waiting_for: "user",
            next_tick_at: "next",
            last_tick_at: "last",
        }))
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.session, "ses_live")
        assert.equal(result.title, LOOP_TITLE)
        assert.equal(result.running, true)
        assert.equal(result.phase, "working")
        assert.equal(result.ticks, 5)
        assert.equal(result.waiting_for, "user")
        assert.equal(result.next_tick_at, "next")
        assert.equal(result.last_tick_at, "last")
        assert.equal(result.parent, "ses_parent")
        assert.deepEqual(h.sessionCalls.context, [])

        // A status failure falls back to idle defaults.
        h.setEngine("loop_status", () => {
            throw new Error("status offline")
        })
        const degraded = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>
        assert.equal(degraded.phase, "idle")
        assert.equal(degraded.running, false)
        assert.equal(degraded.paused, false)

        // A parent lookup that rejects for every candidate also degrades cleanly.
        h.behavior.storageGet = async (key) => {
            if (key === loopParentKey(ROOT) || key === LOOP_PARENT_KEY) throw new Error("storage offline")
            return h.storage.values.get(key)
        }
        h.behavior.get = async (sessionID) => sessionInfo(sessionID)
        const noParent = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>
        assert.equal(noParent.parent, undefined)
    } finally {
        h.runCleanup()
    }
})

test("loop returns status defaults without a live session and degrades on inspection errors", async () => {
    const h = await harness()
    try {
        h.setEngine("loop_status", () => ({ paused: true, ticks: 3 }))
        const idle = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>
        assert.deepEqual(idle, { paused: true, running: false, ticks: 3 })

        h.setEngine("loop_status", () => {
            throw new Error("status offline")
        })
        const empty = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>
        assert.deepEqual(empty, { paused: false, running: false, ticks: 0 })

        // A tracked session that disappears between the two session reads hits
        // the inspection catch and returns the safe defaults.
        h.storage.values.set(loopSessionKey(ROOT), "ses_vanishing")
        let reads = 0
        h.behavior.get = async (sessionID) => {
            reads += 1
            if (reads > 1) throw new Error("session vanished")
            return sessionInfo(sessionID)
        }
        const vanished = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>
        assert.equal(vanished.session, undefined)
        assert.equal(vanished.ticks, 0)

        // A session owned by another project is ignored and forgotten.
        h.storage.values.set(loopSessionKey(ROOT), "ses_other")
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: "/other" } })
        const other = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>
        assert.equal(other.session, undefined)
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

// ---------------------------------------------------------------------------
// Tick decisions and loop session resolution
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

test("tick fails when no loop parent exists or the session cannot be created", async () => {
    const h = await harness()
    try {
        h.behavior.list = async () => ({ data: [] })
        const parentless = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(parentless.started, false)
        assert.match(String(parentless.reason), /must be a subagent of a fleet session/)

        h.behavior.list = async () => ({ data: [sessionInfo(PARENT)] })
        h.behavior.create = async () => {
            throw new Error("agent missing")
        }
        const createFailed = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(createFailed.started, false)
        assert.match(String(createFailed.reason), /require agent fleet-loop and a parent fleet session: agent missing/)
    } finally {
        h.runCleanup()
    }
})

test("tick archives a created parentless session before failing", async () => {
    const h = await harness()
    try {
        h.behavior.create = async (input) => sessionInfo("ses_top", { parentID: null, agent: input.agent })
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, false)
        assert.match(String(result.reason), /refusing to run a top-level loop/)
        // ensureLoopSession archives through ctx.session.update({archived:true}).
        assert.ok(h.sessionCalls.update.some((entry) => entry.sessionID === "ses_top" && entry.archived === true))
        assert.ok(h.logs.error.some((line) => line.includes("without a parent")))
    } finally {
        h.runCleanup()
    }
})

test("tick compacts successfully before deciding again", async () => {
    const h = await harness()
    try {
        h.setEngine("loop_decision", decisionSequence([{ action: "compact", reason: "full" }, { action: "tick" }]))
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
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
    const h = await harness()
    try {
        h.behavior.compact = async () => {
            throw new Error("compact denied")
        }
        h.setEngine("loop_decision", decisionSequence([{ action: "compact" }, { action: "tick" }]))
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, true)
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
    const h = await harness()
    try {
        h.behavior.compact = async () => {
            throw new Error("compact denied")
        }
        h.setEngine("loop_decision", () => ({ action: "compact", reason: "still full" }))
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.deepEqual(result, { started: false, reason: "still full" })
        assert.equal(h.engineCalls.filter((call) => call.method === "loop_decision").length, 4)
    } finally {
        h.runCleanup()
    }
})

test("tick rotates through a new loop session", async () => {
    const h = await harness()
    try {
        h.setEngine("loop_decision", decisionSequence([{ action: "rotate", reason: "overflow" }, { action: "tick" }]))
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, true)
        assert.ok(engineMethods(h).includes("loop_reset"))
        assert.deepEqual(h.sessionCalls.remove, ["ses_created"])
        assert.ok(h.logs.info.some((line) => line.includes("loop rotation: overflow")))
        assert.equal(h.sessionCalls.create.length, 2)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick surfaces an archive failure while replacing an orphan", async () => {
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_orphan")
        h.behavior.get = async (sessionID) =>
            sessionInfo(sessionID, { parentID: null, agent: "fleet", title: LOOP_TITLE })
        h.behavior.update = async () => {
            throw new Error("archive denied")
        }
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, false)
        assert.match(String(result.reason), /cannot be archived; refusing to replace it: archive denied/)
    } finally {
        h.runCleanup()
    }
})

test("tick surfaces an uncaught decision read failure through the RPC handler", async () => {
    const h = await harness()
    try {
        h.setEngine("loop_decision", () => undefined)
        await assert.rejects(h.handlers().tick({ root: ROOT }), TypeError)
        const end = h.loading.findLast((entry) => entry.event === "tick_end")
        assert.equal(end?.data?.ok, false)
    } finally {
        h.runCleanup()
    }
})

test("tick fails when the replacement session cannot be created after rotation", async () => {
    const h = await harness()
    try {
        let creates = 0
        h.behavior.create = async (input) => {
            creates += 1
            if (creates > 1) throw new Error("create denied")
            return loopInfo("ses_created", { parentID: input.parentID })
        }
        h.setEngine("loop_decision", decisionSequence([{ action: "rotate" }, { action: "tick" }]))
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, false)
        assert.match(String(result.reason), /create denied/)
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

test("tick validates explicit parents and falls back when they are unusable", async () => {
    const h = await harness()
    try {
        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_missing") throw new Error("not found")
            return sessionInfo(sessionID)
        }
        h.behavior.list = async () => ({ data: [sessionInfo("ses_coordinator", { title: "Coordinator" })] })
        await h.handlers().tick({ root: ROOT, parent: "ses_missing" })
        assert.equal(h.sessionCalls.create[0]?.parentID, "ses_coordinator")

        h.behavior.get = async (sessionID) =>
            sessionInfo(sessionID, { parentID: sessionID === "ses_child" ? "ses_root" : null })
        await h.handlers().tick({ root: "/other", parent: "ses_child" })
        assert.equal(h.sessionCalls.create[1]?.parentID, "ses_coordinator")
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

test("tick forgets invalid live sessions and archives orphan live sessions", async () => {
    const gone = await harness()
    try {
        gone.storage.values.set(loopSessionKey(ROOT), "ses_gone")
        // Track a live session, then make it disappear.
        gone.storage.values.set(loopSessionKey(ROOT), "ses_live")
        let reads = 0
        gone.behavior.get = async (sessionID) => {
            reads += 1
            if (reads === 1) throw new Error("not found")
            return sessionInfo(sessionID)
        }
        const result = (await gone.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, true)
        assert.ok(gone.sessionCalls.create.length > 0)
    } finally {
        gone.runCleanup()
        await flush()
    }

    const orphan = await harness()
    try {
        orphan.storage.values.set(loopSessionKey(ROOT), "ses_orphan")
        orphan.behavior.get = async (sessionID) =>
            sessionInfo(sessionID, { parentID: null, agent: "fleet", title: LOOP_TITLE })
        const result = (await orphan.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, true)
        assert.ok(orphan.sessionCalls.update.some((entry) => entry.sessionID === "ses_orphan" && entry.archived))
        assert.ok(orphan.sessionCalls.create.length > 0)
    } finally {
        orphan.runCleanup()
        await flush()
    }
})

test("tick forgets a live session that becomes unreadable", async () => {
    const h = await harness()
    try {
        const first = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(first.started, true)
        await flush()

        h.behavior.get = async (sessionID) => {
            if (sessionID === "ses_created") throw new Error("session vanished")
            return sessionInfo(sessionID)
        }
        const second = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(second.started, true)
        assert.equal(h.sessionCalls.create.length, 2)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick reuses persisted loop sessions and migrates the legacy key", async () => {
    const stored = await harness()
    try {
        stored.storage.values.set(loopSessionKey(ROOT), "ses_stored")
        stored.behavior.get = async (sessionID) => loopInfo(sessionID)
        const result = (await stored.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, true)
        assert.deepEqual(stored.sessionCalls.create, [])
        assert.ok(stored.sessionCalls.wait.includes("ses_stored"))
        assert.ok(stored.storage.sets.some(([key, value]) => key === loopSessionKey(ROOT) && value === "ses_stored"))
    } finally {
        stored.runCleanup()
        await flush()
    }

    const legacy = await harness()
    try {
        legacy.storage.values.set(LOOP_SESSION_KEY, "ses_legacy")
        legacy.behavior.get = async (sessionID) => loopInfo(sessionID)
        const result = (await legacy.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, true)
        assert.ok(legacy.storage.sets.some(([key, value]) => key === loopSessionKey(ROOT) && value === "ses_legacy"))
    } finally {
        legacy.runCleanup()
        await flush()
    }
})

test("tick ignores persisted sessions from another project and tolerates storage failures", async () => {
    const other = await harness()
    try {
        other.storage.values.set(loopSessionKey(ROOT), "ses_other")
        other.storage.values.set(LOOP_SESSION_KEY, "ses_other")
        other.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: "/other" } })
        const result = (await other.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, true)
        assert.ok(other.sessionCalls.create.length > 0)
        assert.ok(!other.storage.sets.some(([, value]) => value === "ses_other"))
    } finally {
        other.runCleanup()
        await flush()
    }

    const denied = await harness()
    try {
        denied.behavior.storageGet = async () => {
            throw new Error("storage offline")
        }
        denied.behavior.storageSet = async () => {
            throw new Error("storage offline")
        }
        denied.behavior.storageRemove = async () => {
            throw new Error("storage offline")
        }
        const result = (await denied.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, false)
        assert.match(String(result.reason), /storage offline/)
    } finally {
        denied.runCleanup()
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
        assert.match(String(result.reason), /must be a subagent of a fleet session/)
        assert.deepEqual(h.sessionCalls.update.filter((entry) => entry.archived).length, 0)
    } finally {
        h.runCleanup()
    }
})

test("tick reports loop migration failures with agent guidance", async () => {
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_stale")
        h.behavior.get = async (sessionID) => loopInfo(sessionID, { agent: "fleet", title: "old" })
        h.behavior.switchAgent = async () => {
            throw new Error("agent not installed")
        }
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, false)
        assert.match(String(result.reason), /cannot use agent fleet-loop: agent not installed/)
        assert.match(String(result.reason), /Install agents\/fleet-loop\.md/)

        h.behavior.switchAgent = async () => undefined
        h.behavior.update = async () => {
            throw new Error("title denied")
        }
        const titleFailure = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(titleFailure.started, false)
        assert.match(String(titleFailure.reason), /title denied/)

        h.behavior.update = async () => undefined
        const migrated = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(migrated.started, true)
        assert.ok(h.sessionCalls.update.some((entry) => entry.title === LOOP_TITLE))
    } finally {
        h.runCleanup()
    }
})

test("tick resolves a validated explicit parent and falls back to the coordinator", async () => {
    const h = await harness()
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID)
        h.behavior.list = async () => ({ data: [sessionInfo("ses_coordinator", { title: "Coordinator" })] })
        const explicit = (await h.handlers().tick({ root: ROOT, parent: "ses_explicit" })) as Record<string, unknown>
        assert.equal(explicit.started, true)
        const created = h.sessionCalls.create[0]
        assert.equal(created?.parentID, "ses_explicit")

        const indifferent = (await h.handlers().tick({ root: "/other" })) as Record<string, unknown>
        assert.equal(indifferent.started, true)
        assert.equal(h.sessionCalls.create[1]?.parentID, "ses_coordinator")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick retries the coordinator list without a parent filter", async () => {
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
        assert.equal(h.sessionCalls.list.length, 2)
        assert.deepEqual(h.sessionCalls.list[0], {
            directory: ROOT,
            parentID: null,
            archived: false,
        })
        assert.deepEqual(h.sessionCalls.list[1], { directory: ROOT, archived: false })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tick reports coordinator lookup failures as no parent", async () => {
    const h = await harness()
    try {
        h.behavior.list = async () => {
            throw new Error("list offline")
        }
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, false)
        assert.match(String(result.reason), /must be a subagent of a fleet session/)
        assert.ok(h.logs.warn.some((line) => line.includes("cannot find a parent session")))
    } finally {
        h.runCleanup()
    }
})

test("tick retires sessions through every storage branch", async () => {
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.storage.values.set(LOOP_SESSION_KEY, "ses_loop")
        h.behavior.get = async (sessionID) => loopInfo(sessionID)
        h.setEngine("loop_reset", () => {
            throw new Error("reset offline")
        })
        h.setEngine("loop_decision", decisionSequence([{ action: "rotate" }, { action: "tick" }]))
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        assert.equal(result.started, true)
        assert.ok(h.storage.removes.includes(loopSessionKey(ROOT)))
        assert.ok(h.storage.removes.includes(LOOP_SESSION_KEY))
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

// ---------------------------------------------------------------------------
// Tool execution and session root resolution
// ---------------------------------------------------------------------------

test("tool execution resolves the session root and reports engine failures", async () => {
    const h = await harness()
    try {
        const missing = await h.tool("fleet_show").execute({ id: "T-1" }, {})
        assert.equal(missing.content, "fleet error: fleet tool request is missing its session")

        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: "  " } })
        const noRoot = await h.tool("fleet_show").execute({ id: "T-1" }, { sessionID: "ses_blank" })
        assert.equal(noRoot.content, "fleet error: fleet tool session ses_blank has no project root")

        h.behavior.get = async () => {
            throw new Error("session offline")
        }
        const unreadable = await h.tool("fleet_show").execute({ id: "T-1" }, { sessionID: "ses_error" })
        assert.equal(unreadable.content, "fleet error: fleet tool session ses_error has no project root")

        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: " /other " } })
        h.setEngine("tool", () => ({ content: undefined }))
        const empty = await h.tool("fleet_list").execute(undefined, { sessionID: "ses_other" })
        assert.equal(empty.content, "")
        const call = h.engineCalls.findLast((entry) => entry.method === "tool")
        assert.equal(call?.root, "/other")
        assert.deepEqual(call?.params.input, {})

        h.setEngine("tool", () => {
            throw new Error("tool offline")
        })
        const failed = await h.tool("fleet_list").execute({ ready: true }, { sessionID: "ses_other" })
        assert.equal(failed.content, "fleet error: tool offline")
        const end = h.loading.findLast((entry) => entry.event === "tool_end")
        assert.equal(end?.data?.ok, false)
        assert.equal(end?.data?.error, "tool offline")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tool execution remembers a second project root for ticker release", async () => {
    const h = await harness()
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: "/second" } })
        await h.tool("fleet_board").execute({}, { sessionID: "ses_second" })
        h.runCleanup()
        await flush()
        const releaseRoots = h.engineCalls
            .filter((call) => call.method === "loop_ticker" && call.params.action === "release")
            .map((call) => call.root)
        assert.deepEqual(releaseRoots.sort(), ["/repo", "/second"])
    } finally {
        h.runCleanup()
    }
})

test("rpc roots are remembered for the ticker loop", async () => {
    const h = await harness()
    try {
        h.setEngine("ping", () => ({
            ok: true,
            root: "",
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
        }))
        await h.handlers().ping({ root: " /other " })
        h.interval()
        await flush()
        const claims = h.engineCalls
            .filter((call) => call.method === "loop_ticker" && call.params.action === "claim")
            .map((call) => call.root)
        assert.deepEqual(claims.sort(), ["/other", "/repo"])
    } finally {
        h.runCleanup()
        await flush()
    }
})
