import { randomUUID } from "node:crypto"
import { Plugin } from "@opencode/plugin"
import { assertFleetToolAllowed } from "./fleet-guard.js"
import { engineFor } from "./engine.js"
import { appendLoadingLog, loadingLogPath } from "./loading-log.js"
import {
    LOOP_AGENT,
    LOOP_PARENT_KEY,
    LOOP_SESSION_KEY,
    LOOP_TITLE,
    isLoopParentEligible,
    loopParentKey,
    loopSessionArchiveFailure,
    loopSessionKey,
    migrateLoopSession,
    pickLoopParent,
    refuseParentlessLoopSession,
    selectLoopParent,
} from "./loop-session.js"
import { FleetRpc } from "./rpc.js"
import { PLUGIN_VERSION, withPluginVersion } from "./version.js"

type JsonObject = Record<string, unknown>
type LoopDecision = {
    action: "tick" | "wait" | "compact" | "rotate"
    reason: string
    phase?: string
    next_tick_at?: string | null
    context_limit?: number
}
type LoopStatus = {
    ticks?: number
    phase?: string
    paused?: boolean
    waiting_for?: string | null
    next_tick_at?: string | null
    last_tick_at?: string | null
    last_reason?: string | null
    consecutive_failures?: number
    context_limit?: number
    no_progress_backoff_seconds?: number
}
type ToolSchema = {
    type: "object"
    properties: Record<string, unknown>
    required?: string[]
    additionalProperties: false
}

const POLL_MS = 15_000

export default Plugin.define({
    id: "oc-fleet",
    async setup(ctx) {
        const root = ctx.location.project.canonical || ctx.location.directory
        const loading = (projectRoot: string, event: string, data: JsonObject = {}) => {
            appendLoadingLog(projectRoot, event, data)
        }
        const sessionKeyFor = loopSessionKey
        const ownsSession = (projectRoot: string, info: { location?: { directory?: string } }) =>
            info.location?.directory === projectRoot
        const tickerOwner = randomUUID()
        const engine = engineFor(root)
        try {
            await engine.ensureCompatible(root)
        } catch (error) {
            console.error(`[oc-fleet] engine is not compatible: ${message(error)}`)
        }
        const loopSessions = new Map<string, string>()
        const tickRunningByRoot = new Map<string, boolean>()
        const tickRoots = new Set<string>([root])
        const rememberRoot = (projectRoot: string): string => {
            tickRoots.add(projectRoot)
            return projectRoot
        }
        let disposed = false

        // The engine child is shared by every project root in this server. Each
        // request carries its own root so one process can serve all workspaces.
        const claimTicker = async (projectRoot: string): Promise<boolean> => {
            try {
                return await engineFor(projectRoot).call<boolean>(
                    "loop_ticker",
                    {
                        action: "claim",
                        owner: tickerOwner,
                        pid: process.pid,
                    },
                    projectRoot,
                )
            } catch (error) {
                console.warn(`[oc-fleet] cannot claim ticker lease: ${message(error)}`)
                return false
            }
        }

        const releaseTicker = async (projectRoot: string) => {
            await engineFor(projectRoot)
                .call(
                    "loop_ticker",
                    {
                        action: "release",
                        owner: tickerOwner,
                    },
                    projectRoot,
                )
                .catch((error: unknown) => {
                    console.warn(`[oc-fleet] cannot release ticker lease: ${message(error)}`)
                })
        }

        const rememberSession = async (projectRoot: string, sessionID: string) => {
            loopSessions.set(projectRoot, sessionID)
            await ctx.storage.set(sessionKeyFor(projectRoot), sessionID)
        }

        const rememberParent = async (projectRoot: string, sessionID: string) => {
            await ctx.storage.set(loopParentKey(projectRoot), sessionID)
        }

        const getSessionInfo = async (sessionID: string) => {
            try {
                return await ctx.session.get({ sessionID: sessionID })
            } catch {
                return undefined
            }
        }

        const loopIDsFor = async (projectRoot: string): Promise<string[]> => {
            const stored = await ctx.storage.get(sessionKeyFor(projectRoot)).catch(() => undefined)
            const legacy = await ctx.storage.get(LOOP_SESSION_KEY).catch(() => undefined)
            return [
                ...new Set(
                    [loopSessions.get(projectRoot), stored, legacy].filter(
                        (value): value is string => typeof value === "string" && value.length > 0,
                    ),
                ),
            ]
        }

        const validParent = async (
            projectRoot: string,
            parentSessionID: string | undefined,
            loopIDs: ReadonlyArray<string>,
        ): Promise<string | undefined> => {
            if (!parentSessionID) {
                return undefined
            }
            const info = await getSessionInfo(parentSessionID)
            if (!info) {
                return undefined
            }
            return isLoopParentEligible(info, { projectRoot, loopIDs }) ? parentSessionID : undefined
        }

        const coordinatorSession = async (
            projectRoot: string,
            loopIDs: ReadonlyArray<string>,
        ): Promise<string | undefined> => {
            try {
                let response = await ctx.session.list({
                    directory: projectRoot,
                    parentID: null,
                    archived: false,
                })
                if (response.data.length === 0) {
                    response = await ctx.session.list({ directory: projectRoot, archived: false })
                }
                return selectLoopParent(response.data, loopIDs)
            } catch (error) {
                console.warn(`[oc-fleet] cannot find a parent session for the loop: ${message(error)}`)
                return undefined
            }
        }

        const resolveLoopParent = async (
            projectRoot: string,
            parentSessionID?: string,
        ): Promise<string | undefined> => {
            const loopIDs = await loopIDsFor(projectRoot)
            const explicit = await validParent(projectRoot, parentSessionID, loopIDs)
            const coordinator = explicit ? undefined : await coordinatorSession(projectRoot, loopIDs)
            return pickLoopParent(explicit, coordinator)
        }

        const prepareLoopSession = async (
            projectRoot: string,
            session: { id: string; agent?: string | null; title?: string | null },
            parentSessionID?: string,
        ) => {
            try {
                await migrateLoopSession(session, parentSessionID, {
                    switchAgent: async ({ sessionID, agent }) => {
                        await ctx.session.switchAgent({ sessionID: sessionID, agent })
                    },
                    update: async ({ sessionID, title }) => {
                        await ctx.session.update({ sessionID: sessionID, title })
                    },
                })
            } catch (error) {
                throw new Error(
                    `Fleet loop session ${session.id} cannot use agent ${LOOP_AGENT}: ${message(error)}. ` +
                        "Install agents/fleet-loop.md and reload OpenCode.",
                    { cause: error },
                )
            }
            if (parentSessionID) {
                await rememberParent(projectRoot, parentSessionID)
            }
        }

        const retireSession = async (projectRoot: string, sessionID: string, archive = false) => {
            // Archive before clearing tracking so a failed archive aborts the caller
            // instead of leaving a live loop behind while a replacement is created.
            if (archive) {
                try {
                    await ctx.session.update({ sessionID: sessionID, archived: true })
                } catch (error) {
                    throw loopSessionArchiveFailure(sessionID, error)
                }
            } else {
                await ctx.session.remove({ sessionID: sessionID }).catch(() => undefined)
            }
            loopSessions.delete(projectRoot)
            await ctx.storage.remove(sessionKeyFor(projectRoot)).catch(() => undefined)
            const legacy = await ctx.storage.get(LOOP_SESSION_KEY).catch(() => undefined)
            if (legacy === sessionID) {
                await ctx.storage.remove(LOOP_SESSION_KEY).catch(() => undefined)
            }
            await engineFor(projectRoot)
                .call("loop_reset", {}, projectRoot)
                .catch(() => undefined)
        }

        const contextTokens = async (sessionID: string): Promise<number | null> => {
            try {
                const messages = await ctx.session.context({ sessionID: sessionID })
                const last = [...messages]
                    .reverse()
                    .find((entry) => entry.type === "assistant" && entry.tokens !== undefined)
                if (!last || last.type !== "assistant" || !last.tokens) return 0
                const tokens = last.tokens
                return (tokens.input ?? 0) + (tokens.cache?.read ?? 0) + (tokens.output ?? 0) + (tokens.reasoning ?? 0)
            } catch (error) {
                console.warn(`[oc-fleet] could not read loop context usage: ${message(error)}`)
                return null
            }
        }

        const observeSession = async (sessionID: string, includeMessages = true): Promise<JsonObject> => {
            try {
                const info = await ctx.session.get({ sessionID: sessionID })
                let forms: Awaited<ReturnType<typeof ctx.session.form.list>> = []
                try {
                    forms = await ctx.session.form.list({ sessionID: sessionID })
                } catch (error) {
                    console.warn(`[oc-fleet] could not read loop forms: ${message(error)}`)
                }
                let lastType: string | null = null
                let lastText: string | null = null
                if (includeMessages) {
                    try {
                        const messages = await ctx.session.context({ sessionID: sessionID })
                        const last = messages[messages.length - 1]
                        if (last) {
                            lastType = last.type
                            if (last.type === "user") {
                                lastText = last.text.slice(0, 200)
                            }
                        }
                    } catch (error) {
                        console.warn(`[oc-fleet] could not read loop messages: ${message(error)}`)
                    }
                }
                return {
                    exists: true,
                    busy: info.time.busy ?? null,
                    idle: info.time.idle ?? null,
                    pending_forms: forms.length,
                    form_title: forms[0]?.title ?? null,
                    last_message_type: lastType,
                    last_message_text: lastText,
                }
            } catch (error) {
                console.warn(`[oc-fleet] could not inspect loop session: ${message(error)}`)
                return { exists: false }
            }
        }

        const compactLoopSession = async (sessionID: string, usage: number): Promise<boolean> => {
            try {
                console.info(
                    `[oc-fleet] full-compacting loop session at ${usage} context tokens; keeping the same session`,
                )
                await ctx.session.compact({ sessionID: sessionID })
                await ctx.session.wait({ sessionID: sessionID })
                console.info("[oc-fleet] loop compaction requested; continuing in the same session")
                return true
            } catch (error) {
                console.error(`[oc-fleet] loop compaction failed: ${message(error)}`)
                return false
            }
        }

        const ensureLoopSession = async (projectRoot: string, parentSessionID?: string): Promise<string> => {
            const parent = await resolveLoopParent(projectRoot, parentSessionID)
            const requireParent = (): never => {
                throw new Error(
                    "Fleet loop sessions must be a subagent of a fleet session. Open a Fleet session and run a tick.",
                )
            }

            const live = loopSessions.get(projectRoot)
            if (live) {
                const info = await getSessionInfo(live)
                if (info && ownsSession(projectRoot, info)) {
                    if (info.parentID) {
                        await prepareLoopSession(projectRoot, info, parent)
                        return live
                    }
                    if (!parent) requireParent()
                    await retireSession(projectRoot, live, true)
                } else {
                    loopSessions.delete(projectRoot)
                }
            }

            const stored = await ctx.storage.get(sessionKeyFor(projectRoot)).catch(() => undefined)
            if (typeof stored === "string" && stored.length > 0) {
                const info = await getSessionInfo(stored)
                if (info && ownsSession(projectRoot, info)) {
                    if (info.parentID) {
                        await rememberSession(projectRoot, stored)
                        await prepareLoopSession(projectRoot, info, parent)
                        return stored
                    }
                    if (!parent) requireParent()
                    await retireSession(projectRoot, stored, true)
                }
            }

            // Migrate the old shared key only when its session belongs to this root.
            const legacy = await ctx.storage.get(LOOP_SESSION_KEY).catch(() => undefined)
            if (typeof legacy === "string" && legacy.length > 0 && legacy !== stored) {
                const info = await getSessionInfo(legacy)
                if (info && ownsSession(projectRoot, info)) {
                    if (info.parentID) {
                        await rememberSession(projectRoot, legacy)
                        await prepareLoopSession(projectRoot, info, parent)
                        return legacy
                    }
                    if (!parent) requireParent()
                    await retireSession(projectRoot, legacy, true)
                }
            }

            if (!parent) requireParent()
            let created: Awaited<ReturnType<typeof ctx.session.create>>
            try {
                created = await ctx.session.create({
                    title: LOOP_TITLE,
                    agent: LOOP_AGENT,
                    parentID: parent,
                })
            } catch (error) {
                throw new Error(
                    `Fleet loop sessions require agent ${LOOP_AGENT} and a parent fleet session: ${message(error)}. ` +
                        "Install agents/fleet-loop.md and reload OpenCode.",
                    { cause: error },
                )
            }
            if (!created.parentID) {
                const error = await refuseParentlessLoopSession(created.id, {
                    archive: async ({ sessionID }) => {
                        await ctx.session.update({ sessionID: sessionID, archived: true })
                    },
                })
                console.error(`[oc-fleet] ${error.message}`)
                throw error
            }
            await rememberSession(projectRoot, created.id)
            await prepareLoopSession(projectRoot, created, parent)
            return created.id
        }

        const runTick = async (projectRoot: string, force = false, parentSessionID?: string) => {
            if (disposed) {
                return { started: false, reason: "plugin is unloading" }
            }
            if (tickRunningByRoot.get(projectRoot)) {
                return { started: false, reason: "a fleet tick is already running" }
            }

            tickRunningByRoot.set(projectRoot, true)
            const tickEngine = engineFor(projectRoot)
            const fail = (reason: string) => {
                tickRunningByRoot.set(projectRoot, false)
                return { started: false, reason }
            }

            let preflight: { initialized?: boolean } | undefined
            try {
                preflight = await tickEngine.call<{ initialized?: boolean }>("loop_preflight", {}, projectRoot)
            } catch (error) {
                return fail(message(error))
            }
            if (!preflight?.initialized) {
                return fail("fleet board is not initialized")
            }

            let sessionID: string
            try {
                sessionID = await ensureLoopSession(projectRoot, parentSessionID)
            } catch (error) {
                return fail(message(error))
            }

            let decision: LoopDecision | undefined
            let compactionFailed = false
            for (let attempt = 0; attempt < 4; attempt += 1) {
                const usage = await contextTokens(sessionID)
                const session = await observeSession(sessionID)
                try {
                    decision = await tickEngine.call<LoopDecision>(
                        "loop_decision",
                        {
                            force,
                            context_tokens: usage,
                            session,
                            compaction_failed: compactionFailed,
                        },
                        projectRoot,
                    )
                } catch (error) {
                    return fail(message(error))
                }

                if (decision.action === "compact") {
                    if (await compactLoopSession(sessionID, usage ?? 0)) {
                        compactionFailed = false
                        continue
                    }
                    compactionFailed = true
                    continue
                }

                if (decision.action === "rotate") {
                    console.info(`[oc-fleet] engine requested loop rotation: ${decision.reason}`)
                    await retireSession(projectRoot, sessionID)
                    try {
                        sessionID = await ensureLoopSession(projectRoot, parentSessionID)
                    } catch (error) {
                        return fail(message(error))
                    }
                    compactionFailed = false
                    continue
                }

                break
            }

            if (!decision || decision.action !== "tick") {
                return fail(decision?.reason ?? "loop decision failed")
            }

            const started = await ctx.session
                .prompt({ sessionID: sessionID, text: "fleet tick", delivery: "queue" })
                .then(() => true)
                .catch(async (error: unknown) => {
                    tickRunningByRoot.set(projectRoot, false)
                    console.error(`[oc-fleet] tick admission failed: ${message(error)}`)
                    await tickEngine
                        .call(
                            "loop_tick",
                            {
                                success: false,
                                error: message(error),
                            },
                            projectRoot,
                        )
                        .catch((failure: unknown) => {
                            console.error(`[oc-fleet] cannot record tick failure: ${message(failure)}`)
                        })
                    return false
                })

            if (!started) {
                return { started: false, reason: "tick admission failed" }
            }

            void ctx.session
                .wait({ sessionID: sessionID })
                .then(async () => {
                    const session = await observeSession(sessionID)
                    await tickEngine
                        .call(
                            "loop_tick",
                            {
                                success: true,
                                session,
                            },
                            projectRoot,
                        )
                        .catch((error: unknown) => {
                            console.error(`[oc-fleet] cannot record tick result: ${message(error)}`)
                        })
                })
                .catch(async (error: unknown) => {
                    console.error(`[oc-fleet] tick failed: ${message(error)}`)
                    await tickEngine
                        .call(
                            "loop_tick",
                            {
                                success: false,
                                error: message(error),
                            },
                            projectRoot,
                        )
                        .catch((failure: unknown) => {
                            console.error(`[oc-fleet] cannot record tick failure: ${message(failure)}`)
                        })
                })
                .finally(() => {
                    tickRunningByRoot.set(projectRoot, false)
                })

            return { started: true, session: sessionID }
        }

        const loopParentFor = async (
            projectRoot: string,
            info: { id: string; parentID?: string | null },
        ): Promise<string | undefined> => {
            const remembered = await ctx.storage.get(loopParentKey(projectRoot)).catch(() => undefined)
            const legacy = await ctx.storage.get(LOOP_PARENT_KEY).catch(() => undefined)
            const candidates = [info.parentID, remembered, legacy].filter(
                (value): value is string => typeof value === "string" && value.length > 0,
            )
            for (const candidate of new Set(candidates)) {
                if (candidate === info.id) {
                    continue
                }
                if (await getSessionInfo(candidate)) {
                    return candidate
                }
            }
            return undefined
        }

        const loopInfo = async (projectRoot: string) => {
            const stored = await ctx.storage.get(sessionKeyFor(projectRoot)).catch(() => undefined)
            const legacy = await ctx.storage.get(LOOP_SESSION_KEY).catch(() => undefined)
            const candidates = [loopSessions.get(projectRoot), stored, legacy].filter(
                (value): value is string => typeof value === "string" && value.length > 0,
            )
            let sessionID: string | null = null
            for (const candidate of candidates) {
                try {
                    const info = await ctx.session.get({ sessionID: candidate })
                    if (!ownsSession(projectRoot, info)) {
                        continue
                    }
                    sessionID = candidate
                    loopSessions.set(projectRoot, candidate)
                    break
                } catch {
                    // Try the next candidate.
                }
            }
            if (!sessionID) {
                loopSessions.delete(projectRoot)
                const status = (await engineFor(projectRoot)
                    .call("loop_status", {}, projectRoot)
                    .catch(() => undefined)) as LoopStatus | undefined
                return {
                    paused: status?.paused ?? false,
                    running: tickRunningByRoot.get(projectRoot) === true,
                    ticks: status?.ticks ?? 0,
                }
            }

            try {
                const info = await ctx.session.get({ sessionID: sessionID })
                const observation = await observeSession(sessionID, false)
                const status = (await engineFor(projectRoot)
                    .call(
                        "loop_status",
                        {
                            session: observation,
                        },
                        projectRoot,
                    )
                    .catch(() => undefined)) as LoopStatus | undefined
                const phase = status?.phase ?? "idle"
                const result: Record<string, unknown> = {
                    paused: status?.paused ?? false,
                    session: sessionID,
                    title: info.title ?? LOOP_TITLE,
                    running: tickRunningByRoot.get(projectRoot) === true || phase === "working",
                    phase,
                    ticks: status?.ticks ?? 0,
                }
                if (status?.waiting_for) {
                    result.waiting_for = status.waiting_for
                }
                if (status?.next_tick_at) {
                    result.next_tick_at = status.next_tick_at
                }
                if (status?.last_tick_at) {
                    result.last_tick_at = status.last_tick_at
                }
                const parent = await loopParentFor(projectRoot, info)
                if (parent) {
                    result.parent = parent
                }
                return result
            } catch {
                return {
                    paused: false,
                    running: tickRunningByRoot.get(projectRoot) === true,
                    ticks: 0,
                }
            }
        }

        const rpcRoot = (input: unknown): string => {
            if (typeof input === "object" && input !== null && "root" in input) {
                const value = (input as { root?: unknown }).root
                if (typeof value === "string" && value.trim().length > 0) {
                    return rememberRoot(value.trim())
                }
            }
            throw new Error("fleet RPC request is missing its project root")
        }

        const registration = await ctx.rpc.register(FleetRpc, {
            ping: async (input) => {
                const projectRoot = rpcRoot(input)
                const started = Date.now()
                loading(projectRoot, "rpc_ping_start", { method: "ping" })
                try {
                    const ping = await engineFor(projectRoot).ping(projectRoot)
                    loading(projectRoot, "rpc_ping_end", {
                        method: "ping",
                        ok: true,
                        duration_ms: Date.now() - started,
                        version: ping.version,
                        protocol: ping.protocol,
                    })
                    return {
                        ...ping,
                        root: ping.root || projectRoot,
                        engine: "running",
                        plugin_version: PLUGIN_VERSION,
                        loading_log: loadingLogPath(projectRoot),
                    }
                } catch (error) {
                    loading(projectRoot, "rpc_ping_end", {
                        method: "ping",
                        ok: false,
                        duration_ms: Date.now() - started,
                        error: message(error),
                    })
                    return {
                        ok: false,
                        root: projectRoot,
                        initialized: false,
                        engine: message(error),
                        plugin_version: PLUGIN_VERSION,
                        loading_log: loadingLogPath(projectRoot),
                    }
                }
            },
            ensure: async (input) => {
                const projectRoot = rpcRoot(input)
                const started = Date.now()
                loading(projectRoot, "ensure_start", { method: "ensure" })
                try {
                    const result = withPluginVersion(await engineFor(projectRoot).ensure(projectRoot))
                    loading(projectRoot, "ensure_end", {
                        method: "ensure",
                        ok: true,
                        duration_ms: Date.now() - started,
                        version: result.version,
                        protocol: result.protocol,
                        restarted: result.restarted,
                    })
                    return { ...result, loading_log: loadingLogPath(projectRoot) }
                } catch (error) {
                    loading(projectRoot, "ensure_end", {
                        method: "ensure",
                        ok: false,
                        duration_ms: Date.now() - started,
                        error: message(error),
                    })
                    throw error
                }
            },
            call: async (input) => {
                const { method, params } = input as { method: string; params?: JsonObject }
                const projectRoot = rpcRoot(input)
                if (method === "log") {
                    const event = typeof params?.event === "string" ? params.event : "plugin_event"
                    // The log transport writes directly and never re-enters this handler.
                    loading(projectRoot, event, {
                        ...(params ?? {}),
                        method: typeof params?.method === "string" ? params.method : "log",
                    })
                    return { result: { ok: true } }
                }
                const started = Date.now()
                loading(projectRoot, "rpc_call_start", {
                    method,
                    session: typeof params?.session === "string" ? params.session : undefined,
                })
                try {
                    const result =
                        method === "ensure"
                            ? withPluginVersion(await engineFor(projectRoot).ensure(projectRoot))
                            : await engineFor(projectRoot).call(method, params ?? {}, projectRoot)
                    const dimensions = resultDimensions(result)
                    loading(projectRoot, "rpc_call_end", {
                        method,
                        ok: true,
                        duration_ms: Date.now() - started,
                        rows: dimensions.rows,
                        counts: dimensions.counts,
                    })
                    if (method === "status" && typeof result === "object" && result !== null) {
                        return {
                            result: {
                                ...withPluginVersion(result as Record<string, unknown>),
                                loading_log: loadingLogPath(projectRoot),
                            },
                        }
                    }
                    return { result }
                } catch (error) {
                    loading(projectRoot, "rpc_call_end", {
                        method,
                        ok: false,
                        duration_ms: Date.now() - started,
                        error: message(error),
                    })
                    throw error
                }
            },
            tick: async (input) => {
                const { force, parent } = input as { force?: boolean; parent?: string }
                const projectRoot = rpcRoot(input)
                const started = Date.now()
                loading(projectRoot, "tick_start", { method: "tick" })
                try {
                    const result = await runTick(projectRoot, force ?? false, parent)
                    loading(projectRoot, "tick_end", {
                        method: "tick",
                        ok: true,
                        duration_ms: Date.now() - started,
                        started: result.started,
                        reason: result.reason,
                    })
                    return result
                } catch (error) {
                    loading(projectRoot, "tick_end", {
                        method: "tick",
                        ok: false,
                        duration_ms: Date.now() - started,
                        error: message(error),
                    })
                    throw error
                }
            },
            pause: async (input) => {
                const projectRoot = rpcRoot(input)
                const started = Date.now()
                loading(projectRoot, "pause_start", { method: "pause" })
                await engineFor(projectRoot).call("loop_pause", {}, projectRoot)
                const info = await loopInfo(projectRoot)
                const session = typeof info.session === "string" ? info.session : undefined
                if (session) {
                    await ctx.session.interrupt({ sessionID: session }).catch((error: unknown) => {
                        console.error(`[oc-fleet] pause interrupt failed: ${message(error)}`)
                    })
                }
                loading(projectRoot, "pause_end", {
                    method: "pause",
                    ok: true,
                    duration_ms: Date.now() - started,
                    session,
                })
                return session ? { paused: true, session } : { paused: true }
            },
            resume: async (input) => {
                const projectRoot = rpcRoot(input)
                const started = Date.now()
                loading(projectRoot, "resume_start", { method: "resume" })
                await engineFor(projectRoot).call("loop_resume", {}, projectRoot)
                loading(projectRoot, "resume_end", {
                    method: "resume",
                    ok: true,
                    duration_ms: Date.now() - started,
                })
                return { paused: false }
            },
            loop: async (input) => {
                const projectRoot = rpcRoot(input)
                const started = Date.now()
                loading(projectRoot, "loop_start", { method: "loop" })
                try {
                    const result = await loopInfo(projectRoot)
                    loading(projectRoot, "loop_end", {
                        method: "loop",
                        ok: true,
                        duration_ms: Date.now() - started,
                        paused: result.paused,
                        running: result.running,
                        ticks: result.ticks,
                    })
                    return result
                } catch (error) {
                    loading(projectRoot, "loop_end", {
                        method: "loop",
                        ok: false,
                        duration_ms: Date.now() - started,
                        error: message(error),
                    })
                    throw error
                }
            },
        })

        const guardRegistration =
            typeof ctx.tool.hook === "function"
                ? await ctx.tool
                      .hook("execute.before", (event) => {
                          assertFleetToolAllowed({
                              agent: event.agent,
                              tool: event.tool,
                              input: event.input,
                          })
                      })
                      .catch((error: unknown) => {
                          console.error(`[oc-fleet] cannot install the opencode CLI guard: ${message(error)}`)
                          return undefined
                      })
                : undefined

        const sessionRoot = async (session?: string): Promise<string> => {
            if (!session) {
                throw new Error("fleet tool request is missing its session")
            }
            try {
                const info = await ctx.session.get({ sessionID: session })
                const directory = info.location?.directory
                if (typeof directory === "string" && directory.trim().length > 0) {
                    return rememberRoot(directory.trim())
                }
            } catch {
                // Fall through to the explicit error below.
            }
            throw new Error(`fleet tool session ${session} has no project root`)
        }

        const toolResult = async (
            method: string,
            params: JsonObject,
            session?: string,
        ): Promise<{ content: string }> => {
            const started = Date.now()
            let projectRoot: string = root
            const name = method.startsWith("fleet_") ? method : `fleet_${method}`
            try {
                projectRoot = await sessionRoot(session)
                loading(projectRoot, "tool_start", { method: name, session })
                const result = await engineFor(projectRoot).call<{ content?: string }>(
                    "tool",
                    {
                        name,
                        input: params,
                        session,
                    },
                    projectRoot,
                )
                const content = result.content ?? ""
                loading(projectRoot, "tool_end", {
                    method: name,
                    session,
                    ok: true,
                    duration_ms: Date.now() - started,
                    content_chars: content.length,
                })
                return { content }
            } catch (error) {
                loading(projectRoot, "tool_end", {
                    method: name,
                    session,
                    ok: false,
                    duration_ms: Date.now() - started,
                    error: message(error),
                })
                return { content: `fleet error: ${message(error)}` }
            }
        }

        const runTool =
            (name: string) =>
            async (input: unknown, context: { sessionID?: string }): Promise<{ content: string }> =>
                await toolResult(name, (input ?? {}) as JsonObject, context.sessionID)

        await ctx.tool.transform((editor) => {
            editor.namespace({
                name: "fleet",
                description: "Durable kanban board for the OpenCode fleet",
            })

            editor.add({
                name: "fleet_init",
                description: "Initialize the fleet board in the current git repository.",
                input: schema({
                    base_branch: { type: "string" },
                    wip: { type: "integer" },
                    force: { type: "boolean" },
                }),
                execute: runTool("fleet_init"),
            })

            editor.add({
                name: "fleet_board",
                description: "Render the fleet board as text, Markdown, or HTML.",
                input: schema({
                    format: { type: "string", enum: ["text", "markdown", "html"] },
                }),
                execute: runTool("fleet_board"),
            })

            editor.add({
                name: "fleet_status",
                description: "Read fleet counts, capacity, in-flight work, reviews, and whether a tick is needed.",
                input: schema({}),
                execute: runTool("fleet_status"),
            })

            editor.add({
                name: "fleet_context",
                description:
                    "Read-only situational snapshot: board, branch/HEAD, git status, last commit author, diff stat, recent commits, tracked files, and goal. Use this for status questions, foreign WIP, and empty boards.",
                input: schema({}),
                execute: runTool("fleet_context"),
            })

            editor.add({
                name: "fleet_add",
                description:
                    "Add a task. Use a thin vertical slice, acceptance criteria, a size, and conservative touches.",
                input: schema(
                    {
                        title: { type: "string" },
                        acceptance: { type: "string" },
                        body: { type: "string" },
                        touches: { type: "array", items: { type: "string" } },
                        size: { type: "string", enum: ["XS", "S", "M", "L"] },
                        risk: { type: "string", enum: ["trivial", "standard", "risky"] },
                        priority: { type: "integer" },
                        parent_id: { type: "string" },
                        depends_on: { type: "array", items: { type: "string" } },
                        ready: { type: "boolean" },
                    },
                    ["title"],
                ),
                execute: runTool("fleet_add"),
            })

            editor.add({
                name: "fleet_list",
                description: "List tasks, optionally filtered by status or readiness.",
                input: schema({
                    status: { type: "string" },
                    ready: { type: "boolean" },
                    limit: { type: "integer" },
                    offset: { type: "integer" },
                    include_archived: { type: "boolean" },
                }),
                execute: runTool("fleet_list"),
            })

            editor.add({
                name: "fleet_show",
                description: "Show a task, including dependencies, reviews, and checkpoint when available.",
                input: schema({ id: { type: "string" }, reviews: { type: "boolean" } }, ["id"]),
                execute: runTool("fleet_show"),
            })

            editor.add({
                name: "fleet_claim_next",
                description: "Claim the highest-priority eligible ready task and create its worktree.",
                input: schema({ owner: { type: "string" } }),
                execute: runTool("fleet_claim_next"),
            })

            editor.add({
                name: "fleet_claim",
                description: "Claim a specific ready task and create its worktree.",
                input: schema({ id: { type: "string" }, owner: { type: "string" } }, ["id"]),
                execute: runTool("fleet_claim"),
            })

            editor.add({
                name: "fleet_checkpoint",
                description: "Save progress and the next step for a task, extending its lease.",
                input: schema(
                    {
                        id: { type: "string" },
                        note: { type: "string" },
                        next: { type: "string" },
                        extend_lease: { type: "boolean" },
                    },
                    ["id", "note"],
                ),
                execute: runTool("fleet_checkpoint"),
            })

            editor.add({
                name: "fleet_handoff",
                description: "Return a task to ready with a checkpoint so another worker can continue it.",
                input: schema({ id: { type: "string" }, note: { type: "string" }, next: { type: "string" } }, [
                    "id",
                    "note",
                    "next",
                ]),
                execute: runTool("fleet_handoff"),
            })

            editor.add({
                name: "fleet_submit",
                description:
                    "Submit a committed task for review. The worktree must be clean and HEAD must be committed.",
                input: schema(
                    {
                        id: { type: "string" },
                        summary: { type: "string" },
                        evidence: { type: "string" },
                        tests: { type: "array", items: { type: "string" } },
                        head: { type: "string" },
                    },
                    ["id"],
                ),
                execute: runTool("fleet_submit"),
            })

            editor.add({
                name: "fleet_review",
                description:
                    "Record an independent review. APPROVE_WITH_NOTES counts as approval; BLOCK reopens the task.",
                input: schema(
                    {
                        id: { type: "string" },
                        family: { type: "string", enum: ["primary", "secondary", "fallback"] },
                        verdict: {
                            type: "string",
                            enum: ["APPROVE", "APPROVE_WITH_NOTES", "BLOCK"],
                        },
                        model: { type: "string" },
                        summary: { type: "string" },
                        findings: { type: "string" },
                    },
                    ["id", "family", "verdict"],
                ),
                execute: runTool("fleet_review"),
            })

            editor.add({
                name: "fleet_verify",
                description: "Record an independent verification result for a task at its submitted HEAD.",
                input: schema(
                    {
                        id: { type: "string" },
                        status: { type: "string", enum: ["PASS", "FAIL"] },
                        evidence: { type: "string" },
                    },
                    ["id", "status"],
                ),
                execute: runTool("fleet_verify"),
            })

            editor.add({
                name: "fleet_finish",
                description:
                    "Finish a reviewed task. Use degraded_review only when reviewers are genuinely unavailable.",
                input: schema(
                    {
                        id: { type: "string" },
                        summary: { type: "string" },
                        degraded_review: { type: "string" },
                        force: { type: "boolean" },
                    },
                    ["id"],
                ),
                execute: runTool("fleet_finish"),
            })

            editor.add({
                name: "fleet_deliver",
                description: "Push a reviewed task branch and open or reuse its GitHub/GitLab pull request.",
                input: schema({ id: { type: "string" } }, ["id"]),
                execute: runTool("fleet_deliver"),
            })

            editor.add({
                name: "fleet_delivery",
                description: "Refresh the task's PR/MR CI, review, and mergeability state from the remote.",
                input: schema({ id: { type: "string" } }, ["id"]),
                execute: runTool("fleet_delivery"),
            })

            editor.add({
                name: "fleet_delivery_review",
                description: "Record an independent reviewer model's verdict after reviewing the pushed PR/MR diff.",
                input: schema(
                    {
                        id: { type: "string" },
                        verdict: {
                            type: "string",
                            enum: ["APPROVE", "APPROVE_WITH_NOTES", "BLOCK", "INSUFFICIENT"],
                        },
                        reviewer: { type: "string" },
                        summary: { type: "string" },
                    },
                    ["id", "verdict", "reviewer"],
                ),
                execute: runTool("fleet_delivery_review"),
            })

            editor.add({
                name: "fleet_merge_pr",
                description: "Merge a green, fleet-reviewed, mergeable PR/MR, then mark the task done.",
                input: schema({ id: { type: "string" } }, ["id"]),
                execute: runTool("fleet_merge_pr"),
            })

            editor.add({
                name: "fleet_integrate",
                description:
                    "Merge done task branches into the local integration branch for repositories without a remote.",
                input: schema({
                    tasks: { type: "array", items: { type: "string" } },
                    auto: { type: "boolean" },
                    test: { type: "string" },
                    promote: { type: "boolean" },
                    create_conflict_tasks: { type: "boolean" },
                }),
                execute: runTool("fleet_integrate"),
            })

            editor.add({
                name: "fleet_block",
                description: "Block a task with a concrete reason.",
                input: schema({ id: { type: "string" }, reason: { type: "string" } }, ["id", "reason"]),
                execute: runTool("fleet_block"),
            })

            editor.add({
                name: "fleet_cancel",
                description:
                    "Cancel an obsolete or superseded task with a reason. Cancelled tasks are terminal and do not need attention.",
                input: schema({ id: { type: "string" }, reason: { type: "string" } }, ["id", "reason"]),
                execute: runTool("fleet_cancel"),
            })

            editor.add({
                name: "fleet_archive",
                description:
                    "Hide an integrated done or cancelled task from the active board. Reversible with fleet_restore.",
                input: schema(
                    {
                        id: { type: "string" },
                        reason: { type: "string" },
                        actor: { type: "string" },
                    },
                    ["id", "reason"],
                ),
                execute: runTool("fleet_archive"),
            })

            editor.add({
                name: "fleet_restore",
                description: "Restore an archived task to the active board.",
                input: schema({ id: { type: "string" }, actor: { type: "string" } }, ["id"]),
                execute: runTool("fleet_restore"),
            })

            editor.add({
                name: "fleet_assume",
                description:
                    "Record a reversible assumption instead of asking the user. Set list=true to read assumptions.",
                input: schema({
                    text: { type: "string" },
                    why: { type: "string" },
                    task_id: { type: "string" },
                    reversible: { type: "boolean" },
                    list: { type: "boolean" },
                }),
                execute: runTool("fleet_assume"),
            })

            editor.add({
                name: "fleet_rules",
                description:
                    "List durable project rules and constraints for this repository. Use this before planning or reviewing work; empty scope means repo-wide.",
                input: schema({
                    include_inactive: { type: "boolean" },
                    touches: { type: "array", items: { type: "string" } },
                }),
                execute: runTool("fleet_rules"),
            })

            editor.add({
                name: "fleet_rule_show",
                description: "Read one durable project rule by ID.",
                input: schema({ id: { type: "string" } }, ["id"]),
                execute: runTool("fleet_rule_show"),
            })

            editor.add({
                name: "fleet_rule_add",
                description:
                    "Persist a durable project rule or constraint. Use this when the user says remember/never/always, or when a bug fix needs lasting prevention. A rule applies to future work, unlike a one-off task.",
                input: schema(
                    {
                        title: { type: "string" },
                        text: { type: "string" },
                        kind: {
                            type: "string",
                            enum: ["policy", "requirement", "convention", "prevention"],
                        },
                        severity: { type: "string", enum: ["must", "should"] },
                        enforcement: { type: "string", enum: ["review", "command", "manual"] },
                        check: { type: "string" },
                        scope: { type: "array", items: { type: "string" } },
                        source: { type: "string", enum: ["user", "agent", "bug"] },
                        source_task: { type: "string" },
                        prevention_task: { type: "string" },
                    },
                    ["title", "text"],
                ),
                execute: runTool("fleet_rule_add"),
            })

            editor.add({
                name: "fleet_rule_update",
                description:
                    "Update a durable project rule. Use prevention_task to link the task that will automate enforcement.",
                input: schema(
                    {
                        id: { type: "string" },
                        title: { type: "string" },
                        text: { type: "string" },
                        kind: {
                            type: "string",
                            enum: ["policy", "requirement", "convention", "prevention"],
                        },
                        severity: { type: "string", enum: ["must", "should"] },
                        enforcement: { type: "string", enum: ["review", "command", "manual"] },
                        check: { type: "string" },
                        scope: { type: "array", items: { type: "string" } },
                        prevention_task: { type: "string" },
                        active: { type: "boolean" },
                    },
                    ["id"],
                ),
                execute: runTool("fleet_rule_update"),
            })

            editor.add({
                name: "fleet_rule_archive",
                description: "Archive a project rule that no longer applies. Prefer this over deleting history.",
                input: schema({ id: { type: "string" } }, ["id"]),
                execute: runTool("fleet_rule_archive"),
            })

            editor.add({
                name: "fleet_postmortems",
                description:
                    "List bug post-mortems for this repository. Post-mortems turn major bugs into lasting rules, gates, or linked prevention tasks.",
                input: schema({ include_closed: { type: "boolean" } }),
                execute: runTool("fleet_postmortems"),
            })

            editor.add({
                name: "fleet_postmortem_show",
                description: "Read one bug post-mortem by ID.",
                input: schema({ id: { type: "string" } }, ["id"]),
                execute: runTool("fleet_postmortem_show"),
            })

            editor.add({
                name: "fleet_postmortem_add",
                description:
                    "Record a post-mortem for a major bug. Capture root cause, detection, resolution, and prevention. Link the rules and gate/checker tasks that prevent recurrence.",
                input: schema(
                    {
                        title: { type: "string" },
                        root_cause: { type: "string" },
                        resolution: { type: "string" },
                        summary: { type: "string" },
                        impact: { type: "string" },
                        detection: { type: "string" },
                        prevention: { type: "string" },
                        severity: { type: "string", enum: ["major", "critical"] },
                        status: { type: "string", enum: ["open", "closed"] },
                        source_task: { type: "string" },
                        rule_ids: { type: "array", items: { type: "string" } },
                        gate_task_ids: { type: "array", items: { type: "string" } },
                    },
                    ["title", "root_cause", "resolution"],
                ),
                execute: runTool("fleet_postmortem_add"),
            })

            editor.add({
                name: "fleet_postmortem_update",
                description:
                    "Update a bug post-mortem, including its prevention, linked rules, gate tasks, and status.",
                input: schema(
                    {
                        id: { type: "string" },
                        title: { type: "string" },
                        summary: { type: "string" },
                        impact: { type: "string" },
                        root_cause: { type: "string" },
                        detection: { type: "string" },
                        resolution: { type: "string" },
                        prevention: { type: "string" },
                        severity: { type: "string", enum: ["major", "critical"] },
                        status: { type: "string", enum: ["open", "closed"] },
                        source_task: { type: "string" },
                        rule_ids: { type: "array", items: { type: "string" } },
                        gate_task_ids: { type: "array", items: { type: "string" } },
                    },
                    ["id"],
                ),
                execute: runTool("fleet_postmortem_update"),
            })

            editor.add({
                name: "fleet_postmortem_close",
                description: "Close a bug post-mortem after its rules and prevention tasks are recorded.",
                input: schema({ id: { type: "string" } }, ["id"]),
                execute: runTool("fleet_postmortem_close"),
            })

            editor.add({
                name: "fleet_rules_review",
                description:
                    "Create or reuse the periodic project-rules review task. Use when rules are due for cleanup and contradiction checks.",
                input: schema({
                    interval_days: { type: "integer" },
                }),
                execute: runTool("fleet_rules_review"),
            })

            editor.add({
                name: "fleet_rules_review_status",
                description:
                    "Read whether the project rule book is due for periodic review and which board task owns the review.",
                input: schema({}),
                execute: runTool("fleet_rules_review_status"),
            })

            editor.add({
                name: "fleet_rules_review_complete",
                description:
                    "Mark the periodic rules review complete and schedule the next one. Call only after duplicates, stale rules, and contradictions are resolved.",
                input: schema({
                    interval_days: { type: "integer" },
                }),
                execute: runTool("fleet_rules_review_complete"),
            })

            editor.add({
                name: "fleet_board_review",
                description: "Create or reuse the periodic board hygiene task. Use when a board review is due.",
                input: schema({
                    interval_days: { type: "integer" },
                }),
                execute: runTool("fleet_board_review"),
            })

            editor.add({
                name: "fleet_board_review_status",
                description: "Read whether the fleet board is due for periodic hygiene review and which task owns it.",
                input: schema({}),
                execute: runTool("fleet_board_review_status"),
            })

            editor.add({
                name: "fleet_board_review_complete",
                description:
                    "Mark the periodic board review complete and schedule the next one. Call only after task columns and metadata are clean.",
                input: schema({
                    interval_days: { type: "integer" },
                }),
                execute: runTool("fleet_board_review_complete"),
            })

            editor.add({
                name: "fleet_sync_plan",
                description:
                    "Dry-run GitHub/GitLab board sync. Discovers the board, snapshots it, and reports import/export/conflict actions without writing anything.",
                input: syncSchema(),
                execute: runTool("fleet_sync_plan"),
            })

            editor.add({
                name: "fleet_sync_enable",
                description:
                    "Enable opt-in board sync after the user explicitly confirms the dry-run plan. Never call without user confirmation.",
                input: syncSchema(["confirmed"]),
                execute: runTool("fleet_sync_enable"),
            })

            editor.add({
                name: "fleet_sync_status",
                description: "Read opt-in board sync configuration, links, last run, and conflict count.",
                input: schema({}),
                execute: runTool("fleet_sync_status"),
            })

            editor.add({
                name: "fleet_sync_now",
                description: "Run one safe board sync reconciliation using the saved opt-in configuration.",
                input: schema({ dry_run: { type: "boolean" } }),
                execute: runTool("fleet_sync_now"),
            })

            editor.add({
                name: "fleet_sync_disable",
                description: "Disable board sync without deleting links or remote data.",
                input: schema({}),
                execute: runTool("fleet_sync_disable"),
            })

            editor.add({
                name: "fleet_refine",
                description:
                    "Refine a task's title, acceptance, touches, size, risk, priority, or body, and optionally promote it to ready.",
                input: schema(
                    {
                        id: { type: "string" },
                        title: { type: "string" },
                        acceptance: { type: "string" },
                        touches: { type: "array", items: { type: "string" } },
                        size: { type: "string", enum: ["XS", "S", "M", "L"] },
                        risk: { type: "string", enum: ["trivial", "standard", "risky"] },
                        priority: { type: "integer" },
                        body: { type: "string" },
                        ready: { type: "boolean" },
                    },
                    ["id"],
                ),
                execute: runTool("fleet_refine"),
            })

            editor.add({
                name: "fleet_dep",
                description: "Add a dependency edge between two tasks.",
                input: schema({ id: { type: "string" }, depends_on: { type: "string" } }, ["id", "depends_on"]),
                execute: runTool("fleet_dep"),
            })

            editor.add({
                name: "fleet_attach",
                description: "Attach the OpenCode session ID that is executing a claimed task.",
                input: schema({ id: { type: "string" }, session: { type: "string" } }, ["id", "session"]),
                execute: runTool("fleet_attach"),
            })

            editor.add({
                name: "fleet_heartbeat",
                description: "Extend a task lease while a worker is still active.",
                input: schema({ id: { type: "string" }, minutes: { type: "integer" } }, ["id"]),
                execute: runTool("fleet_heartbeat"),
            })

            editor.add({
                name: "fleet_unblock",
                description: "Return a blocked task to ready.",
                input: schema({ id: { type: "string" } }, ["id"]),
                execute: runTool("fleet_unblock"),
            })

            editor.add({
                name: "fleet_retry",
                description: "Schedule another attempt for a blocked or failed task.",
                input: schema({ id: { type: "string" } }, ["id"]),
                execute: runTool("fleet_retry"),
            })

            editor.add({
                name: "fleet_gc",
                description: "Remove integrated task worktrees and branches.",
                input: schema({ force: { type: "boolean" }, dry_run: { type: "boolean" } }),
                execute: runTool("fleet_gc"),
            })

            editor.add({
                name: "fleet_doctor",
                description: "Check git, board, engine, and capacity health.",
                input: schema({}),
                execute: runTool("fleet_doctor"),
            })

            editor.add({
                name: "fleet_quota",
                description:
                    "Probe reviewer quota and select fallback reviewers. Never blocks when smart models are exhausted.",
                input: schema({
                    for_review: { type: "integer" },
                    refresh: { type: "boolean" },
                    max_age: { type: "integer" },
                }),
                execute: runTool("fleet_quota"),
            })

            editor.add({
                name: "fleet_stats",
                description: "Read throughput, cycle time, review block rate, blocked reasons, and assumptions.",
                input: schema({}),
                execute: runTool("fleet_stats"),
            })

            editor.add({
                name: "fleet_recover",
                description: "Recover expired leases and return them to ready or block after the retry limit.",
                input: schema({}),
                execute: runTool("fleet_recover"),
            })
        })

        const timer = setInterval(() => {
            for (const projectRoot of tickRoots) {
                void claimTicker(projectRoot).then((claimed) => {
                    if (!claimed) {
                        return
                    }
                    void runTick(projectRoot).catch((error: unknown) => {
                        console.error(`[oc-fleet] tick loop: ${message(error)}`)
                    })
                })
            }
        }, POLL_MS)

        loading(root, "plugin_ready", {
            pid: process.pid,
            poll_ms: POLL_MS,
            log: loadingLogPath(root),
        })
        console.info(
            `[oc-fleet] ready for ${root}; board loop every ${POLL_MS / 1000}s; ` +
                `rpc=${registration ? "ok" : "missing"}; loading log ${loadingLogPath(root)}`,
        )

        return () => {
            disposed = true
            clearInterval(timer)
            void guardRegistration?.dispose()
            for (const projectRoot of tickRoots) {
                void releaseTicker(projectRoot)
            }
            // The shared engine is owned by the process and stops after its idle timeout.
        }
    },
})

function schema(properties: Record<string, unknown>, required?: string[]): ToolSchema {
    return {
        type: "object",
        properties,
        ...(required ? { required } : {}),
        additionalProperties: false,
    }
}

function syncSchema(required?: string[]): ToolSchema {
    return schema(
        {
            provider: { type: "string", enum: ["github", "gitlab"] },
            mode: { type: "string", enum: ["plan", "pull", "push", "bidirectional"] },
            board: {
                type: "object",
                properties: {
                    owner: { type: "string" },
                    repo: { type: "string" },
                    number: { type: "integer" },
                },
                additionalProperties: false,
            },
            mapping: { type: "object", additionalProperties: { type: "string" } },
            import_new: { type: "boolean" },
            export_new: { type: "boolean" },
            close_remote_on_done: { type: "boolean" },
            conflict_policy: { type: "string", enum: ["skip", "block"] },
            confirmed: { type: "boolean" },
        },
        required,
    )
}

function resultDimensions(result: unknown): { rows?: number; counts?: unknown } {
    if (Array.isArray(result)) return { rows: result.length }
    if (typeof result !== "object" || result === null) return {}
    const record = result as Record<string, unknown>
    const rows = Array.isArray(record.tasks) ? record.tasks.length : undefined
    const counts = typeof record.counts === "object" && record.counts !== null ? record.counts : undefined
    return { rows, counts }
}

function message(error: unknown): string {
    if (error instanceof Error) {
        return error.message
    }

    if (typeof error === "object" && error !== null && "message" in error) {
        return String(error.message)
    }

    return String(error)
}
