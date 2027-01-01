import assert from "node:assert/strict"
import { setupFleetServer } from "../../src/server.ts"
import type {
    FleetEnginePort,
    FleetPluginLog,
    FleetServerDeps,
    FleetServerHost,
    FleetServerRpcHandlers,
    MaintenanceLease,
} from "../../src/server.ts"
import type { OverrideScan } from "../../src/opencode-overrides.ts"
import { validatePluginLogRecord } from "../../src/plugin-log.ts"
import type { PluginLogOrigin, PluginLogRecord, PluginLogTimer } from "../../src/plugin-log.ts"
import type { SessionModel } from "../../src/ports.ts"
import type { BoardRootLocation, BoardRootQuery, BoardRootResolution } from "../../src/board-root.ts"
import { ENGINE_PROTOCOL, ENGINE_VERSION } from "../../src/engine.ts"
import { LOOP_AGENT, LOOP_TITLE } from "../../src/loop-session.ts"

// Collaboration tests: setupFleetServer receives a fake OpenCode host (session,
// storage, rpc, tool) and injected engine/process/logging ports. The fakes
// implement the narrow FleetServerHost/FleetServerDeps contracts; no unowned
// host types are mocked.

export type HostSessionInfo = Awaited<ReturnType<FleetServerHost["session"]["get"]>>
export type HostSessionListPage = Awaited<ReturnType<FleetServerHost["session"]["list"]>>
export type HostSessionMessage = Awaited<ReturnType<FleetServerHost["session"]["context"]>>[number]
export type HostSessionForm = Awaited<ReturnType<FleetServerHost["session"]["form"]["list"]>>[number]
export type ListInput = Parameters<FleetServerHost["session"]["list"]>[0]
export type ToolRegistration = {
    name: string
    description: string
    input: { type: "object"; properties: Record<string, unknown>; required?: string[]; additionalProperties: false }
    execute: (input: unknown, context: { sessionID?: string }) => Promise<{ content: string }>
}
export type HookHandler = (event: { agent: string; tool: string; input: unknown }) => void
export type EngineHandler = (params: Record<string, unknown>, root: string | undefined) => unknown

export const ROOT = "/repo"
export const PARENT = "ses_parent"
export const AGENT_MODELS = {
    fleet: "provider-x/fleet-model",
    "fleet-loop": "provider-x/loop-model",
    worker: "provider-x/worker-model",
    verifier: "provider-x/verifier-model",
    scout: "provider-x/scout-model",
} as const
export const AGENT_MODEL_CONFIG = JSON.stringify({ agent_models: AGENT_MODELS })

export function sessionInfo(id: string, overrides: Partial<HostSessionInfo> = {}): HostSessionInfo {
    return {
        id,
        parentID: null,
        agent: "fleet",
        title: "Main fleet agent",
        location: { directory: ROOT },
        time: {},
        ...overrides,
    }
}

export function loopInfo(sessionID: string, overrides: Partial<HostSessionInfo> = {}): HostSessionInfo {
    return sessionInfo(sessionID, {
        parentID: PARENT,
        agent: LOOP_AGENT,
        title: LOOP_TITLE,
        ...overrides,
    })
}

export function deferred<T>() {
    let resolve!: (value: T) => void
    let reject!: (error: unknown) => void
    const promise = new Promise<T>((resolvePromise, rejectPromise) => {
        resolve = resolvePromise
        reject = rejectPromise
    })
    return { promise, resolve, reject }
}

export async function flush(turns = 4): Promise<void> {
    for (let index = 0; index < turns; index += 1) {
        await new Promise<void>((resolve) => setImmediate(resolve))
    }
}

export type HookMode = "ok" | "missing" | "reject"

export type SharedHarnessState = {
    lifecycleState: {
        candidate: string | null
        placement: string | null
        generation: number
        pending: string | null
        fenced: string[]
        diagnostic: string | null
    }
    storageValues: Map<string, unknown>
    createdSessions: Map<string, HostSessionInfo>
}

export function createSharedHarnessState(): SharedHarnessState {
    return {
        lifecycleState: {
            candidate: null,
            placement: null,
            generation: 2,
            pending: null,
            fenced: [],
            diagnostic: null,
        },
        storageValues: new Map<string, unknown>(),
        createdSessions: new Map<string, HostSessionInfo>(),
    }
}

export type HarnessOptions = {
    root?: string
    canonical?: string | null
    hook?: HookMode
    ensureCompatible?: () => Promise<void>
    lease?: MaintenanceLease
    /** Raw `.fleet/config.json`; defaults to a complete synthetic routing. */
    config?: string
    overrides?: OverrideScan
    /** Models already pinned on the host agents before the fleet transform runs. */
    pinnedAgentModels?: Record<string, SessionModel>
    /** Omit the fake plugin log so setup wires the real PluginLog through the injected timer. */
    realPluginLog?: boolean
    /** Use the production node timer adapter with the real PluginLog instead of the fake log timer. */
    realLogTimer?: boolean
    /** Omit the fake engine ingest port to simulate an engine without log_ingest support. */
    withoutEngineIngest?: boolean
    /** Read-only root resolution port; defaults to a recording identity resolver. */
    boardRoot?: BoardRootQuery
    /** Per-root raw config text; falls back to `config` when the root is absent. */
    configByRoot?: Record<string, string | undefined>
    /** Per-root override scans; falls back to `overrides` when the root is absent. */
    overridesByRoot?: Record<string, OverrideScan>
    /** Share one recording engine port across server instances. */
    engine?: FleetEnginePort
    /** Injectable clock for deterministic pending-release and lease tests. */
    clock?: { now(): number }
    /** Share lifecycle, host storage, and created sessions across fresh server instances. */
    shared?: SharedHarnessState
}

function defaultBoardRootResolution(location: BoardRootLocation): BoardRootResolution {
    const directory = typeof location.directory === "string" ? location.directory.trim() : ""
    if (directory.length === 0) return { ok: false, reason: "missing_location" }
    if (!directory.startsWith("/")) return { ok: false, reason: "ambiguous_location" }
    const root = directory.length > 1 ? directory.replace(/\/+$/, "") : directory
    return { ok: true, root, worktree: false }
}

export function memoryMaintenanceLease(): MaintenanceLease {
    const held = new Set<string>()
    return {
        tryAcquire: (projectRoot) => {
            if (held.has(projectRoot)) {
                return false
            }
            held.add(projectRoot)
            return true
        },
        release: (projectRoot) => {
            held.delete(projectRoot)
        },
    }
}

export function createHarness(options: HarnessOptions = {}) {
    const root = options.root ?? ROOT
    const canonical = options.canonical === undefined ? root : options.canonical
    const shared = options.shared ?? createSharedHarnessState()

    const logs = { info: [] as string[], warn: [] as string[], error: [] as string[] }
    const storageValues = shared.storageValues
    const storageSets: Array<[string, string]> = []
    const storageRemoves: string[] = []
    const sessionCalls = {
        get: [] as string[],
        list: [] as ListInput[],
        switchAgent: [] as Array<{ sessionID: string; agent: string }>,
        update: [] as Array<{ sessionID: string; title?: string; archived?: boolean }>,
        remove: [] as string[],
        move: [] as Array<{ sessionID: string; directory: string }>,
        context: [] as string[],
        forms: [] as string[],
        compact: [] as string[],
        wait: [] as string[],
        create: [] as Array<{ title: string; agent: string; parentID: string; model?: SessionModel }>,
        interrupt: [] as string[],
        prompt: [] as Array<{ sessionID: string; text: string; delivery: "queue" }>,
    }
    const engineCalls: Array<{ method: string; params: Record<string, unknown>; root: string | undefined }> = []
    const engineRoots: string[] = []
    const boardRootCalls: BoardRootLocation[] = []
    const configRoots: string[] = []
    const overrideRoots: string[] = []
    const setIntervalCalls: number[] = []
    const engineIngestCalls: Array<{
        origin: PluginLogOrigin
        records: readonly PluginLogRecord[]
        root: string
    }> = []
    const pluginRecords: Array<{ origin: PluginLogOrigin; record: unknown; root: string }> = []
    const logTimers = new Map<number, () => void>()
    const logTimerDelays: number[] = []
    let nextLogTimer = 0
    const logTimer: PluginLogTimer = {
        setTimeout: (callback, delayMs) => {
            nextLogTimer += 1
            logTimerDelays.push(delayMs)
            logTimers.set(nextLogTimer, callback)
            return nextLogTimer
        },
        clearTimeout: (handle) => {
            logTimers.delete(handle as number)
        },
    }
    async function drainLogTimers(turns = 20): Promise<void> {
        for (let turn = 0; turn < turns; turn += 1) {
            await flush(2)
            if (logTimers.size === 0) return
            const callbacks = [...logTimers.values()]
            logTimers.clear()
            for (const callback of callbacks) callback()
            await flush(4)
        }
    }
    const lifecycleState = shared.lifecycleState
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
        ["loop_stall_observe", () => ({ restart: false, state: "idle" })],
        ["loop_refresh_observe", () => ({ restart: false })],
        ["loop_lease_acquire", () => ({ action: "granted" })],
        ["loop_lease_release", () => ({ action: "released" })],
        ["loop_create_reserve", () => ({ action: "reserved", generation: 1 })],
        ["loop_create_resolve", () => ({ action: "resolved", generation: 2 })],
        ["loop_create_release", () => ({ action: "released", generation: 2 })],
        [
            "loop_candidate_read",
            () => ({
                candidate: lifecycleState.candidate,
                placement: lifecycleState.placement,
                generation: lifecycleState.generation,
                quota_stop: null,
                pending_create: lifecycleState.pending,
                fenced: [...lifecycleState.fenced],
                diagnostic: lifecycleState.diagnostic,
            }),
        ],
        ["loop_candidate_clear", () => ({ action: "none", generation: lifecycleState.generation })],
        [
            "loop_place",
            (params) => {
                const session = typeof params.session === "string" ? params.session : ""
                if (!session || lifecycleState.fenced.includes(session)) {
                    return { action: "refused", generation: lifecycleState.generation }
                }
                lifecycleState.placement = session
                return { action: "placed", generation: lifecycleState.generation }
            },
        ],
        [
            "loop_fence",
            (params) => {
                const session = typeof params.session === "string" ? params.session : ""
                if (session && !lifecycleState.fenced.includes(session)) {
                    lifecycleState.fenced.push(session)
                }
                if (lifecycleState.placement === session) lifecycleState.placement = null
                if (lifecycleState.candidate === session) lifecycleState.candidate = null
                return { action: "fenced", generation: lifecycleState.generation, requeued: [] }
            },
        ],
        ["loop_stall_outcome", () => ({})],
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

    const createdSessions = shared.createdSessions
    const behavior = {
        ensureCompatible: options.ensureCompatible ?? (async (): Promise<void> => undefined),
        get: async (sessionID: string): Promise<HostSessionInfo> =>
            createdSessions.get(sessionID) ?? sessionInfo(sessionID),
        list: async (_input: ListInput): Promise<HostSessionListPage> => ({ data: [sessionInfo(PARENT)] }),
        switchAgent: async (_input: { sessionID: string; agent: string }): Promise<void> => undefined,
        getAgent: async (_input: { agentID: string; location: { directory: string } }): Promise<unknown> => ({}),
        update: async (input: { sessionID: string; title?: string; archived?: boolean }): Promise<void> => {
            const existing = createdSessions.get(input.sessionID)
            if (!existing) return
            createdSessions.set(input.sessionID, {
                ...existing,
                ...(input.title === undefined ? {} : { title: input.title }),
                time: {
                    ...existing.time,
                    ...(input.archived === undefined ? {} : { archived: input.archived ? 1 : undefined }),
                },
            })
        },
        remove: async (_sessionID: string): Promise<void> => undefined,
        move: async (_input: { sessionID: string; directory: string }): Promise<unknown> => undefined,
        context: async (_sessionID: string): Promise<HostSessionMessage[]> => [],
        forms: async (_sessionID: string): Promise<HostSessionForm[]> => [],
        compact: async (_sessionID: string): Promise<void> => undefined,
        wait: async (_sessionID: string): Promise<unknown> => undefined,
        create: async (input: {
            title: string
            agent: string
            parentID: string
            model?: SessionModel
        }): Promise<HostSessionInfo> => {
            let index = 0
            let id = "ses_created"
            while (createdSessions.has(id)) {
                index += 1
                id = `ses_created_${index + 1}`
            }
            const created = loopInfo(id, {
                parentID: input.parentID,
                agent: input.agent,
                title: input.title,
            })
            createdSessions.set(created.id, created)
            return created
        },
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
        ...(options.withoutEngineIngest
            ? {}
            : {
                  ingest: async (records, origin, batchRoot) => {
                      engineIngestCalls.push({ origin, records, root: batchRoot })
                      return { stored: true, accepted: records.length, filtered: 0, dropped: 0 }
                  },
              }),
    }

    const registrations = {
        handlers: undefined as FleetServerRpcHandlers | undefined,
        tools: new Map<string, ToolRegistration>(),
        hook: undefined as HookHandler | undefined,
        namespace: undefined as { name: string; description: string } | undefined,
    }
    const agentModels = new Map<string, SessionModel | null | undefined>()
    let intervalCallback: (() => void) | undefined
    const leaseRenewals: Array<() => void> = []
    const intervalHandle = 1 as unknown as ReturnType<typeof setInterval>
    const leaseHandle = 2 as unknown as ReturnType<typeof setInterval>
    const clearIntervalCalls: Array<ReturnType<typeof setInterval>> = []
    const deferredCallbacks: Array<() => void> = []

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
        agent: {
            get: async (input) => await behavior.getAgent(input),
            transform: async (callback) => {
                callback({
                    update: (id, update) => {
                        const agent: { model?: SessionModel | null } = { model: options.pinnedAgentModels?.[id] }
                        update(agent)
                        agentModels.set(id, agent.model)
                    },
                })
                return undefined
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
            move: async (input) => {
                sessionCalls.move.push(input)
                return await behavior.move(input)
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

    const pluginLog: FleetPluginLog = {
        enqueue: (origin, record, logRoot) => {
            if (validatePluginLogRecord(record) === null) return false
            pluginRecords.push({ origin, record, root: logRoot })
            return true
        },
    }

    let liveConfig: { value: string | Error | undefined } | undefined
    const setConfig = (value: string | Error | undefined): void => {
        liveConfig = { value }
    }
    const readConfig = (projectRoot: string): string | undefined => {
        configRoots.push(projectRoot)
        if (liveConfig) {
            const value = liveConfig.value
            if (value instanceof Error) throw value
            return value
        }
        if (options.configByRoot && Object.hasOwn(options.configByRoot, projectRoot)) {
            return options.configByRoot[projectRoot]
        }
        return options.config ?? AGENT_MODEL_CONFIG
    }

    const readOverrides = (projectRoot: string): OverrideScan => {
        overrideRoots.push(projectRoot)
        if (options.overridesByRoot && Object.hasOwn(options.overridesByRoot, projectRoot)) {
            return options.overridesByRoot[projectRoot]
        }
        return options.overrides ?? { overrides: [], unreadable: [] }
    }

    const boardRoot: BoardRootQuery = {
        async resolve(location) {
            boardRootCalls.push({ ...location })
            if (options.boardRoot) return await options.boardRoot.resolve(location)
            return defaultBoardRootResolution(location)
        },
    }

    const deps: FleetServerDeps = {
        engine: (projectRoot) => {
            engineRoots.push(projectRoot)
            return options.engine ?? engine
        },
        ...(options.realPluginLog ? (options.realLogTimer ? {} : { logTimer }) : { pluginLog }),
        boardRoot,
        config: readConfig,
        overrides: readOverrides,
        maintenanceLease: options.lease ?? memoryMaintenanceLease(),
        ids: { uuid: () => "ticker-owner" },
        clock: options.clock ?? { now: () => 1234 },
        pid: 4242,
        setInterval: (callback, ms) => {
            setIntervalCalls.push(ms)
            // The loop lease renews on its own 30s timer; keep it apart from the ticker.
            if (ms === 30_000) {
                leaseRenewals.push(callback)
                return leaseHandle
            }
            intervalCallback = callback
            return intervalHandle
        },
        clearInterval: (handle) => {
            if (handle !== leaseHandle) clearIntervalCalls.push(handle)
        },
        defer: (callback) => {
            deferredCallbacks.push(callback)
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
        if (!registrations.handlers) {
            throw new Error("rpc handlers were not registered")
        }
        return registrations.handlers
    }

    function tool(name: string): ToolRegistration {
        const registration = registrations.tools.get(name)
        if (!registration) {
            throw new Error(`${name} was not registered`)
        }
        return registration
    }

    function setEngine(method: string, handler: EngineHandler): void {
        engineHandlers.set(method, handler)
    }

    return {
        setConfig,
        root,
        host,
        deps,
        engine,
        behavior,
        engineCalls,
        engineRoots,
        boardRootCalls,
        configRoots,
        overrideRoots,
        setIntervalCalls,
        engineIngestCalls,
        pluginRecords,
        logTimerDelays,
        drainLogTimers,
        setEngine,
        logs,
        storage: { values: storageValues, sets: storageSets, removes: storageRemoves },
        sessionCalls,
        agentModels,
        registrations,
        handlers,
        tool,
        clearIntervalCalls,
        async ready() {
            await setup
            return this
        },
        renewLease() {
            for (const callback of leaseRenewals) callback()
        },
        interval() {
            assert.ok(intervalCallback, "ticker interval was registered")
            intervalCallback()
        },
        runDeferred() {
            for (const callback of deferredCallbacks.splice(0)) {
                callback()
            }
        },
        runCleanup() {
            cleanup?.()
        },
        flush,
    }
}

export async function harness(options: HarnessOptions = {}) {
    return await createHarness(options).ready()
}

export function engineMethods(h: Awaited<ReturnType<typeof harness>>): string[] {
    return h.engineCalls.map((call) => call.method)
}

export function decisionSequence(decisions: Array<Record<string, unknown>>): EngineHandler {
    let index = 0
    return () => {
        const decision = decisions[Math.min(index, decisions.length - 1)]
        index += 1
        return decision
    }
}
