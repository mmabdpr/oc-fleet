import { homedir } from "node:os"
import { resolve } from "node:path"
import { Plugin } from "@opencode/plugin"
import { captureAttachment } from "./attachment-capture.ts"
import type { BoardAttachmentCommand } from "./attachment-capture.ts"
import { assertFleetToolAllowed } from "./fleet-guard.ts"
import { boardRootErrorMessage } from "./board-root.ts"
import type { BoardRootQuery } from "./board-root.ts"
import { nodeBoardRootQuery } from "./board-root-node.ts"
import { engineFor, isReadMethod } from "./engine.ts"
import { PluginLog, pluginLogToken, tracedPort } from "./plugin-log.ts"
import type { PluginLogOrigin, PluginLogRecord, PluginLogTimer, PluginLogTransportResult } from "./plugin-log.ts"
import {
    classifyTickDecision,
    initialTickDecisionState,
    recordCompactionResult,
    requestTickDecision,
    requestsLoopCompaction,
} from "./loop-policy.ts"
import type { LoopDecision, TickDecisionState } from "./loop-policy.ts"
import { readLoopActivity, watchLoopStall, type LoopStallDeps, type LoopStallVerdict } from "./loop-stall.ts"
import {
    createLoopCreate,
    createLoopDiscovery,
    createLoopReattach,
    placeThenTrackLoopSession,
    type LoopDiscoveryPort,
    type LoopDiscoveryResult,
    type LoopReattachPort,
} from "./loop-reattach.ts"
import { createSessionAttachmentSource, createSessionClient, nodeClock, nodeEnginePorts, nodeIds } from "./ports.ts"
import type {
    EngineClock,
    PluginFilesystem,
    PluginIds,
    SessionClient,
    SessionForm,
    SessionHost,
    SessionModel,
} from "./ports.ts"
import {
    LOOP_AGENT,
    LOOP_TITLE,
    LoopLeaseHeldError,
    asSentence,
    createTickFailureRecord,
    isLoopAgentMissing,
    loopAgentInstallHint,
    FORCE_TICK_PROMPT,
    TICK_PROMPT,
    FLEET_CONFIG_PATH,
    applyAgentModels,
    describeLoopModel,
    ensureLoopSession,
    findLoopSession,
    rotateLoopSession,
    isLoopParentEligible,
    loopModelMarkerKey,
    loopParentKey,
    loopRoutingMarkerKey,
    loopSessionArchiveFailure,
    LoopRetirementError,
    redactSessionIds,
    scrubSessionIds,
    type LoopCandidateClearReply,
    type LoopCandidateOutcome,
    type LoopCandidatePort,
    type LoopCandidateSnapshot,
    type LoopModelStatus,
    type LoopRestartPlan,
    type LoopRestartResult,
    loopSessionKey,
    migrateLoopSession,
    parseAppliedModel,
    pickLoopParent,
    recoverLoopModel,
    executeLoopRestart,
    preflightLoopRestart,
    type LoopReleaseRequest,
    reattachLoopForTick,
    settleLoopCandidateOnStartup,
    createQuotaStopPort,
    rejectedConfigError,
    resolveAgentModels,
    routingFromBinding,
    routingFingerprint,
    selectLoopParent,
    serializeAppliedModel,
} from "./loop-session.ts"
import {
    confirmReading,
    type ConfirmableReading,
    needsConfirmation,
    readOwners,
    reportOwners,
    type OwnedTask,
    type OwnerLivenessMap,
    type OwnerReport,
    type RecoveredOwner,
    isSessionNotFound,
} from "./session-liveness.ts"
import { decodeConfigBytes, evaluateConfig } from "./config-acceptance.ts"
import { detectOverrides, readOpenCodeOverrides } from "./opencode-overrides.ts"
import type { OverrideScan } from "./opencode-overrides.ts"
import { FleetRpc } from "./rpc.ts"
import type {
    AgentModelEditor,
    AgentModelRouting,
    LoopModelRecoveryDeps,
    LoopModelRecoveryResult,
    LoopModelStatusDeps,
    LoopLeasePort,
    LoopRestartDeps,
    LoopSessionCreateInput,
    LoopSessionCreated,
    LoopSessionDeps,
} from "./loop-session.ts"
import { loadPluginVersion, withPluginVersion } from "./version.ts"
import { createSpawnActivity, type SpawnActivity } from "./spawn-activity.ts"
import { SPAWN_ROLES, spawnTask, type SpawnTargetResult, type SpawnTaskInput } from "./task-spawn.ts"

type SpawnActivityRegistry = typeof globalThis & { __ocFleetSpawnActivity?: SpawnActivity }

const spawnActivityRegistry = globalThis as SpawnActivityRegistry

type JsonObject = Record<string, unknown>
interface LoopStatus {
    ticks?: number
    phase?: string
    paused?: boolean
    paused_reason?: string | null
    waiting_for?: string | null
    next_tick_at?: string | null
    last_tick_at?: string | null
    last_reason?: string | null
    consecutive_failures?: number
    context_limit?: number
    no_progress_backoff_seconds?: number
}
interface TickPreflight {
    initialized?: boolean
    paused?: boolean
    paused_reason?: string | null
}

interface TickFailure {
    started: false
    reason: string
}

/** The session adapter always supplies model retargeting; the port keeps it optional for hosts without it. */
interface RetargetingSession extends SessionClient {
    retargetModel(sessionID: string, model: SessionModel): Promise<boolean>
}

function retargetingSession(session: SessionClient): RetargetingSession {
    return session as RetargetingSession
}

interface ToolSchema {
    type: "object"
    properties: Record<string, unknown>
    required?: string[]
    additionalProperties: false
}

interface ToolEditor {
    namespace(input: { name: string; description: string }): void
    add(input: {
        name: string
        description: string
        input: ToolSchema
        execute(input: unknown, context: { sessionID?: string }): Promise<{ content: string }>
    }): void
}

type ToolHandler = (input: unknown, context: { sessionID?: string }) => Promise<{ content: string }>

interface FleetToolHandlers {
    readonly runTool: (name: string, enroll?: boolean) => ToolHandler
    readonly runSyncTool: (name: string, enroll?: boolean) => ToolHandler
}

/**
 * Public tool names that replace overloaded older names. Each key is the new
 * name and each value the canonical engine tool it shares a handler with. The
 * old name stays registered as a deprecated alias for at least one release.
 */
export const DEPRECATED_TOOL_ALIASES = {
    fleet_delivery_refresh: "fleet_delivery",
    fleet_bind_session: "fleet_attach",
    fleet_recover_leases: "fleet_recover",
    fleet_hygiene_pass: "fleet_board_review",
    fleet_hygiene_pass_status: "fleet_board_review_status",
    fleet_hygiene_pass_complete: "fleet_board_review_complete",
} as const satisfies Record<string, string>

/**
 * Provider-neutral public tool names whose older provider-specific name is a
 * permanent compatibility alias. Each key is the new name and each value the
 * engine tool both names share a handler with. Unlike deprecated aliases, the
 * older name is never scheduled for removal.
 */
export const PERMANENT_TOOL_ALIASES = {
    fleet_merge_change_request: "fleet_merge_pr",
} as const satisfies Record<string, string>

type AliasedTool = Omit<Parameters<ToolEditor["add"]>[0], "name" | "execute">

/** Registers a renamed tool and its deprecated canonical name with the same schema and executor. */
function registerRenamedTool(
    editor: ToolEditor,
    renamed: keyof typeof DEPRECATED_TOOL_ALIASES,
    definition: AliasedTool,
    execute: Parameters<ToolEditor["add"]>[0]["execute"],
): void {
    editor.add({
        name: DEPRECATED_TOOL_ALIASES[renamed],
        ...definition,
        description: `Deprecated alias of ${renamed}, kept for at least one release. ${definition.description}`,
        execute,
    })
    editor.add({ name: renamed, ...definition, execute })
}

/** Registers a neutral tool name and its permanent alias with the same schema and executor. */
function registerPermanentTool(
    editor: ToolEditor,
    neutral: keyof typeof PERMANENT_TOOL_ALIASES,
    definition: AliasedTool,
    execute: Parameters<ToolEditor["add"]>[0]["execute"],
): void {
    editor.add({
        name: PERMANENT_TOOL_ALIASES[neutral],
        ...definition,
        description: `Compatibility alias of ${neutral}. ${definition.description}`,
        execute,
    })
    editor.add({ name: neutral, ...definition, execute })
}

/** Thrown when a sync call names a remote board through both board and remote_board with different values. */
export const REMOTE_BOARD_CONFLICT = "board and remote_board both given with different values; pass only remote_board"

/**
 * Maps the remote_board sync parameter onto the engine's board parameter. The
 * older board name stays accepted. Both given with equal values is fine; both
 * given with different values is rejected rather than silently picking one.
 */
export function normalizeRemoteBoard(input: JsonObject): JsonObject {
    const { remote_board: remote, ...rest } = input
    if (remote === undefined) return input
    if (rest.board !== undefined && JSON.stringify(remote) !== JSON.stringify(rest.board)) {
        throw new Error(REMOTE_BOARD_CONFLICT)
    }
    return { ...rest, board: remote }
}

/** Narrow session/storage/RPC/tool ports the server depends on at the OpenCode boundary. */
export interface FleetServerHost {
    location: {
        project?: { canonical?: string | null } | null
        directory: string
    }
    storage: {
        get(key: string): Promise<unknown>
        set(key: string, value: string): Promise<void>
        remove(key: string): Promise<void>
    }
    session: SessionHost
    agent: {
        get(input: { agentID: string; location: { directory: string } }): Promise<unknown>
        transform(editor: (editor: AgentModelEditor) => void): Promise<unknown>
    }
    rpc: {
        register(definition: unknown, handlers: FleetServerRpcHandlers): Promise<unknown>
    }
    tool: {
        hook?(
            event: "execute.before",
            handler: (event: { agent: string; tool: string; input: unknown }) => void,
        ): Promise<{ dispose(): void | Promise<void> }>
        transform(editor: (editor: ToolEditor) => void): Promise<unknown>
    }
}

export type FleetServerRpcHandler = (input: unknown) => Promise<unknown>
export interface FleetServerRpcHandlers {
    ping: FleetServerRpcHandler
    ensure: FleetServerRpcHandler
    call: FleetServerRpcHandler
    gui_log: FleetServerRpcHandler
    tui_log: FleetServerRpcHandler
    tick: FleetServerRpcHandler
    pause: FleetServerRpcHandler
    resume: FleetServerRpcHandler
    loop: FleetServerRpcHandler
    restart_loop: FleetServerRpcHandler
}

export interface FleetEnginePing {
    ok: boolean
    root: string
    initialized: boolean
    version: string
    protocol: number
    capabilities?: string[]
}

export type FleetEngineEnsure = FleetEnginePing & {
    restarted: boolean
}

/** Narrow engine port used at the process boundary. */
export interface FleetEnginePort {
    ensureCompatible(root?: string): Promise<void>
    call<T = unknown>(method: string, params?: Record<string, unknown>, root?: string): Promise<T>
    ping(root?: string): Promise<FleetEnginePing>
    ensure(root?: string): Promise<FleetEngineEnsure>
    ingest?(
        records: readonly PluginLogRecord[],
        origin: PluginLogOrigin,
        root: string,
    ): PluginLogTransportResult | Promise<PluginLogTransportResult>
}

export interface FleetPluginLog {
    enqueue(origin: PluginLogOrigin, record: unknown, root: string): boolean
}

/** How often a loop lease holder renews while it runs; well under the engine lease lifetime. */
const LOOP_LEASE_RENEW_MS = 30_000

type FleetInterval = ReturnType<typeof setInterval>

/** Narrow cross-instance lease that serializes loop compaction per root. */
export interface MaintenanceLease {
    /** Take the lease for `owner`; false when another owner holds a live lease. */
    tryAcquire(projectRoot: string, owner: string): boolean
    /** Remove the lease only when it still belongs to `owner`. */
    release(projectRoot: string, owner: string): void
}

/** Injected collaborators and process ports for the plugin server. */
export interface FleetServerDeps {
    boardRoot: BoardRootQuery
    engine(projectRoot: string): FleetEnginePort
    /** Raw `.fleet/config.json` text, or undefined when the file does not exist. */
    config(projectRoot: string): string | undefined
    /** OpenCode user and project agent model pins that could compete with the fleet config. */
    overrides(projectRoot: string): OverrideScan
    maintenanceLease: MaintenanceLease
    ids: PluginIds
    clock: EngineClock
    pid: number
    setInterval(callback: () => void, ms: number): FleetInterval
    clearInterval(handle: FleetInterval): void
    defer(callback: () => void): void
    console: Pick<Console, "info" | "warn" | "error">
    pluginLog?: FleetPluginLog
    logTimer?: PluginLogTimer
}

const POLL_MS = 15_000
const MAINTENANCE_LEASE_MS = 10 * 60_000
const MAINTENANCE_BACKOFF_MAX_MS = 5 * 60_000

/**
 * Key the in-memory applied-routing map by a resolved root spelling so a
 * trailing separator or dot segment still matches the root this instance
 * applied routing for. Persisted storage keys keep the host's spelling; only
 * this map is normalized.
 */
const routingRootKey = (projectRoot: string): string => resolve(projectRoot.trim())

const nodeLogTimer: PluginLogTimer = {
    setTimeout(callback, delayMs) {
        const handle = setTimeout(callback, delayMs)
        handle.unref()
        return handle
    },
    clearTimeout(handle) {
        clearTimeout(handle as ReturnType<typeof setTimeout>)
    },
}

function stripCapabilities(value: object): Record<string, unknown> {
    const copy: Record<string, unknown> = { ...value }
    delete copy.capabilities
    return copy
}

const TASK_TAGS_CAPABILITY = "task_tags"
const TASK_TAGS_UPGRADE_MESSAGE =
    "the running oc-fleet engine does not support task tags; engine upgrade needed (rebuild and reinstall the engine and plugin together)"

// Long-running read methods that are not in the engine's short-read retry set
// still never enroll a ticker when reached through the call bridge.
const EXTRA_READ_CALL_METHODS = new Set(["doctor", "export", "open_attachment", "ping", "sync_plan"])

function isQueryCallMethod(method: string): boolean {
    return isReadMethod(method) || EXTRA_READ_CALL_METHODS.has(method)
}

/** True when the call carries tag inputs that an older engine would silently ignore. */
function usesTaskTags(name: string, params: JsonObject): boolean {
    if (name === "fleet_add" || name === "fleet_refine") return params.tags !== undefined
    if (name === "fleet_list") return params.tag !== undefined
    return false
}

function methodNotCallable(method: string): Error & { code: string } {
    const error = new Error(`fleet RPC method ${method} is not callable through call`) as Error & { code: string }
    error.code = "method_not_allowed"
    return error
}

function createConsoleOutput(target: FleetServerDeps["console"]): FleetServerDeps["console"] {
    return {
        info: (line: string) => {
            target.info(scrubSessionIds(line))
        },
        warn: (line: string) => {
            target.warn(scrubSessionIds(line))
        },
        error: (line: string) => {
            target.error(scrubSessionIds(line))
        },
    }
}

function queryRpcHandlers(
    handlers: Pick<FleetServerRpcHandlers, "ping" | "loop">,
): Pick<FleetServerRpcHandlers, "ping" | "loop"> {
    return {
        ping: handlers.ping,
        loop: handlers.loop,
    }
}

function commandRpcHandlers(
    handlers: Pick<
        FleetServerRpcHandlers,
        "ensure" | "call" | "gui_log" | "tui_log" | "tick" | "pause" | "resume" | "restart_loop"
    >,
): Pick<
    FleetServerRpcHandlers,
    "ensure" | "call" | "gui_log" | "tui_log" | "tick" | "pause" | "resume" | "restart_loop"
> {
    return {
        ensure: handlers.ensure,
        call: handlers.call,
        gui_log: handlers.gui_log,
        tui_log: handlers.tui_log,
        tick: handlers.tick,
        pause: handlers.pause,
        resume: handlers.resume,
        restart_loop: handlers.restart_loop,
    }
}

function rpcHandlers(handlers: FleetServerRpcHandlers): FleetServerRpcHandlers {
    const queries = queryRpcHandlers(handlers)
    const commands = commandRpcHandlers(handlers)
    return {
        ping: queries.ping,
        ensure: commands.ensure,
        call: commands.call,
        gui_log: commands.gui_log,
        tui_log: commands.tui_log,
        tick: commands.tick,
        pause: commands.pause,
        resume: commands.resume,
        loop: queries.loop,
        restart_loop: commands.restart_loop,
    }
}

export async function setupFleetServer(ctx: FleetServerHost, deps: FleetServerDeps): Promise<() => void> {
    const consoleOutput: FleetServerDeps["console"] = createConsoleOutput(deps.console)
    const resolution = await deps.boardRoot.resolve({
        directory: ctx.location.directory,
        canonical: ctx.location.project?.canonical,
    })
    if (!resolution.ok) {
        consoleOutput.error(`[oc-fleet] cannot resolve the board root: ${boardRootErrorMessage(resolution.reason)}`)
        return () => undefined
    }
    const root = resolution.root
    const ownsTicker = !resolution.worktree
    const session = createSessionClient(ctx.session)
    const spawnActivity = spawnActivityRegistry.__ocFleetSpawnActivity ?? createSpawnActivity(deps.clock)
    spawnActivityRegistry.__ocFleetSpawnActivity = spawnActivity
    const pluginLog: FleetPluginLog =
        deps.pluginLog ??
        new PluginLog({
            clock: { now: () => deps.clock.now() },
            timer: deps.logTimer ?? nodeLogTimer,
            transport: {
                ingest: async (records, origin, batchRoot) => {
                    const port = deps.engine(batchRoot)
                    if (!port.ingest) return { stored: false, reason: "no_capability" }
                    return await port.ingest(records, origin, batchRoot)
                },
            },
        })
    const emit = (
        logRoot: string,
        event: string,
        attrs: Record<string, string | number | boolean>,
        extra: Partial<Omit<PluginLogRecord, "event" | "attrs">> = {},
        origin: PluginLogOrigin = "plugin",
    ): void => {
        pluginLog.enqueue(origin, { event, attrs, ...extra }, logRoot)
    }
    const enginePort = (projectRoot: string): FleetEnginePort => {
        const target = deps.engine(projectRoot)
        const traced = tracedPort(
            target,
            {
                ensureCompatible: "ensure_compatible",
                call: (args) => String(args[0]),
                ping: "ping",
                ensure: "ensure",
            },
            {
                port: "engine",
                trace: (record) => {
                    emit(projectRoot, record.event, record.attrs, { level: "trace" })
                },
            },
        )
        return {
            ensureCompatible: async (callRoot) => {
                await traced.ensureCompatible(callRoot)
                emit(projectRoot, "plugin.engine.lifecycle", { action: "ready" })
            },
            call: <T = unknown>(method: string, params?: Record<string, unknown>, callRoot?: string) =>
                traced.call<T>(method, params, callRoot),
            ping: (callRoot?: string) => traced.ping(callRoot),
            ensure: async (callRoot) => {
                const result = await traced.ensure(callRoot)
                emit(projectRoot, "plugin.engine.lifecycle", { action: result.restarted ? "restart" : "ready" })
                return result
            },
        }
    }
    const sessionKeyFor = loopSessionKey
    const tickerOwner = deps.ids.uuid()
    const engine = enginePort(root)
    // Record which build is loaded; "+" is outside the catalog token grammar, so
    // the stamped version is normalized (for example 1.2.3+abc1234 -> 1.2.3_abc1234).
    emit(root, "plugin.started", { plugin_version: pluginLogToken(pluginVersion, "unknown") })
    try {
        await engine.ensureCompatible(root)
    } catch (error) {
        consoleOutput.error(`[oc-fleet] engine is not compatible: ${message(error)}`)
    }
    const loopSessions = new Map<string, string>()
    // The all-role routing fingerprint this instance applied for each root. A
    // loop created after startup records this instead of resolving config, so
    // an unapplied configuration is never reported as the applied routing.
    // Only the resolved board root is seeded; a worktree session reads the main
    // board's routing through the same resolved key.
    const appliedRoutingByRoot = new Map<string, string>()
    const tickRunningByRoot = new Map<string, boolean>()
    // The loop session whose tick turn is in flight for each root, and every
    // session this instance retired. A retired session never posts a tick report
    // and never clears the slot a replacement tick owns.
    const tickSessionByRoot = new Map<string, string>()
    const retiredSessions = new Set<string>()
    const maintainingByRoot = new Set<string>()
    const maintenanceFailures = new Map<string, { failures: number; retryAt: number; lastError: string }>()
    // A worktree instance serves the main board without owning its poll timer
    // or enrolling any path in the ticker set.
    const tickRoots = new Set<string>(ownsTicker ? [root] : [])
    const rememberRoot = (projectRoot: string): string => {
        if (ownsTicker) {
            tickRoots.add(projectRoot)
        }
        return projectRoot
    }
    let disposed = false

    // Config edits apply on the next read. The plugin and the engine observe
    // the file independently; this reader applies the same accept/reject rule.
    // A rejected edit (unreadable, or one the engine would refuse) keeps the
    // last good routing for that root and warns once per distinct bad
    // observation with a closed reason code only (never the parser text). A
    // config the engine accepts but that carries no usable routing (file
    // removed, agent_models absent or incomplete) fails closed like the engine,
    // which publishes defaults for it. A root that never had a good config
    // fails loudly. Startup seeds the last good routing through the same path.
    const lastGoodRouting = new Map<string, AgentModelRouting>()
    const rejectedObservation = new Map<string, string>()
    const resolveRouting = (projectRoot: string): AgentModelRouting => {
        const keepLastGood = (reason: string, observation: string, failure: Error): AgentModelRouting => {
            const good = lastGoodRouting.get(projectRoot)
            if (!good) {
                throw failure
            }
            if (rejectedObservation.get(projectRoot) !== observation) {
                rejectedObservation.set(projectRoot, observation)
                consoleOutput.warn(
                    `[oc-fleet] config_reload_rejected: keeping the last good agent models (reason=${reason})`,
                )
            }
            return good
        }
        let text: string | undefined
        try {
            text = deps.config(projectRoot)
        } catch (error) {
            return keepLastGood("unreadable", "unreadable", error as Error)
        }
        let decision: ReturnType<typeof evaluateConfig> | undefined = undefined
        if (text !== undefined) {
            decision = evaluateConfig(text)
            if (!decision.accepted) {
                return keepLastGood("invalid_config", text, rejectedConfigError())
            }
        }
        try {
            const routing =
                decision === undefined ? resolveAgentModels(undefined) : routingFromBinding(decision.agentModels)
            lastGoodRouting.set(projectRoot, routing)
            rejectedObservation.delete(projectRoot)
            return routing
        } catch (error) {
            lastGoodRouting.delete(projectRoot)
            rejectedObservation.delete(projectRoot)
            throw error
        }
    }

    // A workspace has a tracked Fleet loop only when its current scoped
    // tracking key holds a nonempty session id. Missing, empty, or unreadable
    // storage counts as untracked so routing-marker writes never invent tracking.
    const hasTrackedLoop = async (projectRoot: string): Promise<boolean> => {
        const tracked = await ctx.storage.get(sessionKeyFor(projectRoot)).catch(() => undefined)
        return typeof tracked === "string" && tracked.length > 0
    }

    // Model routing comes from the project's local configuration, never from
    // public agent frontmatter. A missing or invalid section is reported here
    // and fails each loop session creation with the same clear config error.
    const seedStartupRouting = async (): Promise<void> => {
        try {
            const routing = resolveRouting(root)
            await ctx.agent.transform((editor) => {
                applyAgentModels(editor, routing)
            })
            for (const conflict of detectOverrides(routing, deps.overrides(root)).conflicts) {
                consoleOutput.warn(
                    `[oc-fleet] ${conflict.source_path} conflicts with ${FLEET_CONFIG_PATH} agent_models` +
                        `${conflict.role ? ` for ${conflict.role}` : ""}: ` +
                        `${String(conflict.error ?? conflict.model)}; the fleet configuration wins, remove the override.`,
                )
            }
            const fingerprint = routingFingerprint(routing)
            appliedRoutingByRoot.set(routingRootKey(root), fingerprint)
            // Seed the status fingerprint only when this root already has a tracked
            // loop; a fresh root records it when the tick creates the loop. A
            // worktree instance reads main routing but does not write the marker.
            if (ownsTicker && (await hasTrackedLoop(root))) {
                try {
                    await ctx.storage.set(loopRoutingMarkerKey(root), fingerprint)
                } catch (error) {
                    consoleOutput.warn(`[oc-fleet] could not record the agent routing fingerprint: ${message(error)}`)
                }
            }
        } catch (error) {
            consoleOutput.warn(`[oc-fleet] agent models are not configured: ${message(error)}`)
        }
    }
    await seedStartupRouting()

    // The engine child is shared by every project root in this server. Each
    // request carries its own root so one process can serve all workspaces.
    const tickFailures = createTickFailureRecord()
    const reportError = (line: string): void => {
        consoleOutput.error(line)
    }
    const reportWarning = (line: string): void => {
        consoleOutput.warn(line)
    }

    const claimTicker = async (projectRoot: string): Promise<boolean> => {
        try {
            const claimed = await enginePort(projectRoot).call<boolean>(
                "loop_ticker",
                {
                    action: "claim",
                    owner: tickerOwner,
                    pid: deps.pid,
                },
                projectRoot,
            )
            emit(projectRoot, "plugin.tick", { action: claimed ? "claim" : "skip" })
            tickFailures.clear(projectRoot, "claim")
            return claimed
        } catch (error) {
            emit(projectRoot, "plugin.tick", { action: "skip" })
            tickFailures.record(projectRoot, "claim", `cannot claim ticker lease: ${message(error)}`, reportWarning)
            return false
        }
    }

    const releaseTicker = async (projectRoot: string) => {
        emit(projectRoot, "plugin.tick", { action: "release" })
        await enginePort(projectRoot)
            .call(
                "loop_ticker",
                {
                    action: "release",
                    owner: tickerOwner,
                },
                projectRoot,
            )
            .catch((error: unknown) => {
                consoleOutput.warn(`[oc-fleet] cannot release ticker lease: ${message(error)}`)
            })
    }

    const recordLoopSession = async (projectRoot: string, sessionID: string) => {
        loopSessions.set(projectRoot, sessionID)
        const existing = await getStorageString(sessionKeyFor(projectRoot)).catch(() => undefined)
        if (existing === sessionID) return
        await ctx.storage.set(sessionKeyFor(projectRoot), sessionID)
    }

    const placeLoopSession = async (projectRoot: string, sessionID: string) => {
        let placed: { action?: string } | undefined
        try {
            placed = await enginePort(projectRoot).call<{ action?: string } | undefined>(
                "loop_place",
                { session: sessionID },
                projectRoot,
            )
        } catch (error) {
            consoleOutput.warn(`[oc-fleet] cannot record the loop placement: ${logMessage(error, sessionID)}`)
            throw error
        }
        // A session the engine accepts as the loop is live again; one it refuses
        // stays retired locally too.
        if (placed?.action === "placed") {
            retiredSessions.delete(sessionID)
        }
        return placed
    }

    const rememberSession = async (projectRoot: string, sessionID: string) => {
        await placeThenTrackLoopSession(projectRoot, sessionID, {
            place: placeLoopSession,
            track: recordLoopSession,
        })
    }

    const rememberParent = async (projectRoot: string, sessionID: string) => {
        await ctx.storage.set(loopParentKey(projectRoot), sessionID)
    }

    const getSessionInfo = async (sessionID: string) => {
        try {
            return await session.get(sessionID)
        } catch {
            return undefined
        }
    }

    // Unlike getSessionInfo, only a missing or archived session reads as absent:
    // a quota stop must stay pending while the host cannot answer.
    const targetSession = async (sessionID: string) => {
        try {
            const info = await session.get(sessionID)
            return info.time.archived ? undefined : info
        } catch (error) {
            if (isSessionNotFound(error, sessionID)) return undefined
            throw error
        }
    }

    const getStorageString = async (key: string): Promise<string | undefined> => {
        const value = await ctx.storage.get(key)
        return typeof value === "string" ? value : undefined
    }

    const liveLoopSession = (projectRoot: string): string | undefined => loopSessions.get(projectRoot)
    const readLoopSessionKey = (projectRoot: string): Promise<string | undefined> =>
        getStorageString(sessionKeyFor(projectRoot))

    const loopIDsFor = async (projectRoot: string): Promise<string[]> => {
        const stored = await ctx.storage.get(sessionKeyFor(projectRoot)).catch(() => undefined)
        return [
            ...new Set(
                [loopSessions.get(projectRoot), stored].filter(
                    (value): value is string => typeof value === "string" && value.length > 0,
                ),
            ),
        ]
    }

    const validParent = async (
        projectRoot: string,
        parentSessionID: string | undefined,
        loopIDs: readonly string[],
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

    const orchestratorSession = async (
        projectRoot: string,
        loopIDs: readonly string[],
    ): Promise<string | undefined> => {
        try {
            let response = await session.list({
                directory: projectRoot,
                parentID: null,
                archived: false,
            })
            if (response.length === 0) {
                response = await session.list({ directory: projectRoot, archived: false })
            }
            return selectLoopParent(response, loopIDs)
        } catch (error) {
            consoleOutput.warn(`[oc-fleet] cannot find a parent session for the loop: ${message(error)}`)
            return undefined
        }
    }

    const resolveLoopParent = async (projectRoot: string, parentSessionID?: string): Promise<string | undefined> => {
        const loopIDs = await loopIDsFor(projectRoot)
        const explicit = await validParent(projectRoot, parentSessionID, loopIDs)
        const orchestrator = explicit ? undefined : await orchestratorSession(projectRoot, loopIDs)
        return pickLoopParent(explicit, orchestrator)
    }

    const loopAgentMissing = (projectRoot: string): Promise<boolean> =>
        isLoopAgentMissing(() => ctx.agent.get({ agentID: LOOP_AGENT, location: { directory: projectRoot } }))

    const prepareLoopSession = async (
        projectRoot: string,
        loopSession: { id: string; agent?: string | null; title?: string | null },
        parentSessionID?: string,
    ) => {
        try {
            await migrateLoopSession(loopSession, parentSessionID, {
                switchAgent: async ({ sessionID, agent }) => {
                    await session.switchAgent(sessionID, agent)
                },
                update: async ({ sessionID, title }) => {
                    await session.update(sessionID, { title })
                },
            })
        } catch (error) {
            throw new Error(
                `Loop session cannot use agent ${LOOP_AGENT}: ${asSentence(message(error))}` +
                    loopAgentInstallHint(await loopAgentMissing(projectRoot)),
                { cause: error },
            )
        }
        if (parentSessionID) {
            await rememberParent(projectRoot, parentSessionID)
        }
    }

    const retireSession = async (projectRoot: string, sessionID: string) => {
        // Fence in the engine first: from this point the old session cannot claim
        // tasks, run tools, or report ticks, and the tasks it owns are released,
        // even if the host turn keeps running. A failed fence aborts the caller
        // before anything is archived or replaced.
        try {
            await enginePort(projectRoot).call("loop_fence", { session: sessionID }, projectRoot)
        } catch (error) {
            throw new LoopRetirementError(
                `Fleet loop ${sessionID} cannot be fenced; refusing to replace it: ${message(error)}.`,
                { fenced: false, interrupted: false, archiveUncertain: false },
                error,
            )
        }
        retiredSessions.add(sessionID)
        // Abort only the slot this session owns; a replacement tick keeps its own.
        if (tickSessionByRoot.get(projectRoot) === sessionID) {
            tickSessionByRoot.delete(projectRoot)
            tickRunningByRoot.set(projectRoot, false)
        }
        // Stop the in-flight host turn so no architect or worker is dispatched.
        let interrupted = true
        await session.interrupt(sessionID).catch((error: unknown) => {
            interrupted = false
            consoleOutput.error(`[oc-fleet] retire interrupt failed: ${logMessage(error, sessionID)}`)
        })
        // Archive before clearing tracking so a failed archive aborts the caller
        // instead of leaving a live loop behind while a replacement is created.
        try {
            await session.update(sessionID, { archived: true })
        } catch (error) {
            const failure = loopSessionArchiveFailure(sessionID, error)
            throw new LoopRetirementError(failure.message, { fenced: true, interrupted, archiveUncertain: true }, error)
        }
        // Only disconnect tracking that still points at the retired session, so
        // an entry that already names another session is never forgotten here.
        if (loopSessions.get(projectRoot) === sessionID) {
            loopSessions.delete(projectRoot)
        }
        const stored = await getStorageString(sessionKeyFor(projectRoot)).catch(() => undefined)
        if (stored === sessionID) {
            await ctx.storage.remove(sessionKeyFor(projectRoot)).catch(() => undefined)
        }
        await deps
            .engine(projectRoot)
            .call("loop_reset", {}, projectRoot)
            .catch(() => undefined)
    }

    // The persisted marker records the model the loop was last placed on when
    // the host does not report a live session model. It never replaces config.
    const readAppliedModel = async (projectRoot: string): Promise<SessionModel | undefined> =>
        parseAppliedModel(await getStorageString(loopModelMarkerKey(projectRoot)).catch(() => undefined))

    // Callers pass the all-role fingerprint only when they actually applied it,
    // so an unapplied configuration is never recorded as current.
    const rememberAppliedModel = async (
        projectRoot: string,
        model: SessionModel,
        appliedRouting?: string,
    ): Promise<void> => {
        await ctx.storage.set(loopModelMarkerKey(projectRoot), serializeAppliedModel(model))
        if (!appliedRouting) {
            return
        }
        try {
            await ctx.storage.set(loopRoutingMarkerKey(projectRoot), appliedRouting)
        } catch (error) {
            consoleOutput.warn(`[oc-fleet] could not record the agent routing fingerprint: ${message(error)}`)
        }
    }

    // The routing fingerprint covers every configured role, so a worker,
    // verifier, or scout change is visible even when the loop model matches.
    const readRoutingFingerprint = async (projectRoot: string): Promise<string | undefined> => {
        const stored = await ctx.storage.get(loopRoutingMarkerKey(projectRoot)).catch(() => undefined)
        return typeof stored === "string" ? stored : undefined
    }

    const rememberRoutingFingerprint = async (projectRoot: string, fingerprint: string): Promise<void> => {
        // The recovery applied this fingerprint, so a loop created later for
        // this root records it with the loop placement.
        appliedRoutingByRoot.set(routingRootKey(projectRoot), fingerprint)
        // An existing marker is refreshed even without a loop, or its drift could
        // never be cleared. A root with neither records the fingerprint with the
        // loop placement instead.
        if (!(await hasTrackedLoop(projectRoot)) && (await readRoutingFingerprint(projectRoot)) === undefined) {
            return
        }
        await ctx.storage.set(loopRoutingMarkerKey(projectRoot), fingerprint)
    }

    const applyRouting = async (routing: AgentModelRouting): Promise<void> => {
        await ctx.agent.transform((editor) => {
            applyAgentModels(editor, routing)
        })
    }

    const contextTokens = async (sessionID: string): Promise<number | null> => {
        try {
            const messages = await session.context(sessionID)
            const last = [...messages]
                .reverse()
                .find((entry) => entry.type === "assistant" && entry.tokens !== undefined)
            if (last?.type !== "assistant" || !last.tokens) return 0
            const tokens = last.tokens
            return (tokens.input ?? 0) + (tokens.cache?.read ?? 0) + (tokens.output ?? 0) + (tokens.reasoning ?? 0)
        } catch (error) {
            consoleOutput.warn(`[oc-fleet] could not read loop context usage: ${logMessage(error, sessionID)}`)
            return null
        }
    }

    const observeLastMessage = async (sessionID: string): Promise<{ type: string | null; text: string | null }> => {
        try {
            const messages = await session.context(sessionID)
            const last = messages.at(-1)
            if (last === undefined) {
                return { type: null, text: null }
            }
            return {
                type: last.type,
                text: last.type === "user" ? (last.text?.slice(0, 200) ?? null) : null,
            }
        } catch (error) {
            consoleOutput.warn(`[oc-fleet] could not read loop messages: ${logMessage(error, sessionID)}`)
            return { type: null, text: null }
        }
    }

    const observeSession = async (sessionID: string, includeMessages = true): Promise<JsonObject> => {
        try {
            const info = await session.get(sessionID)
            let forms: readonly SessionForm[] = []
            try {
                forms = await session.forms(sessionID)
            } catch (error) {
                consoleOutput.warn(`[oc-fleet] could not read loop forms: ${logMessage(error, sessionID)}`)
            }
            const last: { type: string | null; text: string | null } = includeMessages
                ? await observeLastMessage(sessionID)
                : { type: null, text: null }
            return {
                exists: true,
                busy: info.time.busy ?? null,
                idle: info.time.idle ?? null,
                pending_forms: forms.length,
                form_title: forms[0]?.title ?? null,
                last_message_type: last.type,
                last_message_text: last.text,
            }
        } catch (error) {
            consoleOutput.warn(`[oc-fleet] could not inspect loop session: ${logMessage(error, sessionID)}`)
            return { exists: false }
        }
    }

    /**
     * Read every in-flight owner session, bound to the claim observed, into the
     * engine's `owner_liveness` parameter. Returns undefined when nothing is in
     * flight or the board cannot be read, in which case the engine sees no
     * readings and preempts nothing.
     */
    const ownerLivenessFor = async (projectRoot: string): Promise<OwnerLivenessMap | undefined> => {
        try {
            const status = await enginePort(projectRoot).call<{ in_flight?: OwnedTask[] }>("status", {}, projectRoot)
            const readings = await readOwners(session, status.in_flight ?? [])
            return Object.keys(readings).length > 0 ? readings : undefined
        } catch (error) {
            consoleOutput.warn(`[oc-fleet] could not read owner sessions: ${message(error)}`)
            return undefined
        }
    }

    /**
     * Emit one task-correlated event per task the engine released because its
     * owner session ended. Blocked tasks are reported as blocked, never requeued.
     * Every recovery path (tick, model recovery, explicit recover) shares this.
     */
    const reportReleased = (projectRoot: string, recovered: readonly RecoveredOwner[]): string[] => {
        const released = recovered.filter((task) => task.cause === "dead_owner_requeued")
        released.forEach((task) => {
            emit(
                projectRoot,
                "plugin.tick",
                { action: task.status === "blocked" ? "dead_owner_blocked" : "dead_owner_requeued" },
                { task: task.id },
            )
        })
        return released.filter((task) => task.status !== "blocked").map((task) => task.id)
    }

    /**
     * Release in-progress tasks whose owner session is gone or idle past the
     * grace, through the engine's recover command, and report each in-flight
     * owner from the readings taken before recovery plus what recovery did, so
     * released tasks stay in the report and the loop agent only relays it.
     */
    const reconcileOwners = async (projectRoot: string): Promise<JsonObject> => {
        const readings = await ownerLivenessFor(projectRoot)
        if (!readings) {
            return { owners: [], dead_owner_requeued: [] }
        }
        const settled = Object.fromEntries(
            Object.entries(readings).filter(([, reading]) => !needsConfirmation(reading)),
        )
        const recovered = await recoverWith(projectRoot, settled)
        const idle = await releaseConfirmableOwners(projectRoot, readings)
        const all = [...recovered, ...idle.recovered]
        const requeued = reportReleased(projectRoot, all)
        return { owners: reportOwners({ ...readings, ...idle.readings }, all), dead_owner_requeued: requeued }
    }

    const recoverWith = async (projectRoot: string, owner_liveness: OwnerLivenessMap): Promise<RecoveredOwner[]> =>
        await enginePort(projectRoot).call<RecoveredOwner[]>(
            "recover",
            { actor: "fleet-plugin", owner_liveness },
            projectRoot,
        )

    /**
     * Release idle or archived owners one at a time: each is re-read and its
     * confirmed reading goes to the engine on its own, so a slow lookup for
     * another owner can never leave this reading stale before the engine acts.
     */
    const releaseConfirmableOwners = async (
        projectRoot: string,
        readings: OwnerLivenessMap,
    ): Promise<{ readings: OwnerLivenessMap; recovered: RecoveredOwner[] }> => {
        const settled = await Promise.allSettled(
            Object.entries(readings)
                .filter((entry): entry is [string, ConfirmableReading] => needsConfirmation(entry[1]))
                .map(async ([id, reading]) => {
                    const confirmed = await confirmReading(session, reading)
                    return { id, confirmed, recovered: await recoverWith(projectRoot, { [id]: confirmed }) }
                }),
        )
        // One owner's failed lookup or recover must not hide the releases that succeeded.
        const results = settled.flatMap((outcome) => (outcome.status === "fulfilled" ? [outcome.value] : []))
        settled.forEach((outcome) => {
            if (outcome.status === "rejected") {
                consoleOutput.warn(`[oc-fleet] owner release failed: ${message(outcome.reason)}`)
            }
        })
        return {
            readings: Object.fromEntries(results.map((result) => [result.id, result.confirmed])),
            recovered: results.flatMap((result) => result.recovered),
        }
    }

    /** Reconcile owners, warning instead of failing the caller when it cannot. */
    const reconcileOwnersSafely = async (projectRoot: string): Promise<JsonObject> =>
        await reconcileOwners(projectRoot).catch((error: unknown) => {
            consoleOutput.warn(`[oc-fleet] owner reconciliation failed: ${message(error)}`)
            return {}
        })

    /** Reconciliation results taken at tick admission, handed to the next fleet_tick report. */
    const admissionOwnersByRoot = new Map<string, JsonObject>()

    /**
     * Merge the admission-time reconciliation into the fresh one so tasks the
     * engine released at admission stay in the tick report.
     */
    const mergeAdmissionOwners = (projectRoot: string, fresh: JsonObject): JsonObject => {
        const earlier = admissionOwnersByRoot.get(projectRoot)
        admissionOwnersByRoot.delete(projectRoot)
        if (!earlier) {
            return fresh
        }
        const owners = [...((fresh.owners as JsonObject[] | undefined) ?? [])]
        const known = new Set(owners.map((owner) => owner.id))
        owners.push(...(earlier.owners as JsonObject[]).filter((owner) => !known.has(owner.id)))
        const requeued = new Set([
            ...(earlier.dead_owner_requeued as string[]),
            ...((fresh.dead_owner_requeued as string[] | undefined) ?? []),
        ])
        return { ...fresh, owners, dead_owner_requeued: [...requeued] }
    }

    const compactLoopSession = async (
        sessionID: string,
        usage: number,
        onFailure?: (error: unknown) => void,
    ): Promise<boolean> => {
        try {
            consoleOutput.info(
                `[oc-fleet] full-compacting loop session at ${String(usage)} context tokens; keeping the same session`,
            )
            await session.compact(sessionID)
            await session.wait(sessionID)
            consoleOutput.info("[oc-fleet] loop compaction requested; continuing in the same session")
            return true
        } catch (error) {
            if (onFailure) {
                onFailure(error)
            } else {
                consoleOutput.error(`[oc-fleet] loop compaction failed: ${logMessage(error, sessionID)}`)
            }
            return false
        }
    }

    // Cross-instance lease for loop compaction. The owner token travels with
    // the acquisition so a release can never remove another instance's lease.
    // Local holds are also published: recovery uses the same file lease, so it
    // waits for this instance's compaction instead of reporting a competing
    // recovery that does not exist.
    const localMaintenanceDone = new Map<string, Promise<void>>()
    const acquireMaintenanceLease = (projectRoot: string): (() => void) | undefined => {
        const owner = deps.ids.uuid()
        if (!deps.maintenanceLease.tryAcquire(projectRoot, owner)) {
            return undefined
        }
        let settle: (() => void) | undefined
        const done = new Promise<void>((resolve) => {
            settle = resolve
        })
        localMaintenanceDone.set(projectRoot, done)
        return () => {
            try {
                deps.maintenanceLease.release(projectRoot, owner)
            } finally {
                localMaintenanceDone.delete(projectRoot)
                settle?.()
            }
        }
    }

    const pausedCompactionPlan = async (
        projectRoot: string,
    ): Promise<{ sessionID: string; usage: number } | "failed" | undefined> => {
        let status: LoopStatus | undefined
        try {
            status = await enginePort(projectRoot).call<LoopStatus | undefined>("loop_status", {}, projectRoot)
        } catch (error) {
            const reason = `could not read loop status for context maintenance: ${message(error)}`
            tickFailures.record(projectRoot, "maintenance", reason, reportWarning)
            return "failed"
        }
        if (status?.paused !== true || typeof status.context_limit !== "number" || status.context_limit <= 0) {
            return undefined
        }
        const discovery = await loopDiscovery.discover(projectRoot)
        if (discovery.state === "unknown") {
            throw new Error(String(discovery.error))
        }
        const sessionID =
            discovery.state === "found" || discovery.state === "parentless" ? discovery.session : undefined
        if (!sessionID) {
            return undefined
        }
        const usage = await contextTokens(sessionID)
        if (usage === null || usage < status.context_limit) {
            return undefined
        }
        const observation = await observeSession(sessionID)
        let decision: LoopDecision | undefined
        try {
            decision = await enginePort(projectRoot).call<LoopDecision>(
                "loop_decision",
                {
                    force: false,
                    context_tokens: usage,
                    session: observation,
                    compaction_failed: false,
                },
                projectRoot,
            )
        } catch (error) {
            const reason = `could not evaluate paused loop context: ${logMessage(error, sessionID)}`
            tickFailures.record(projectRoot, "maintenance", reason, reportWarning)
            return "failed"
        }
        if (!requestsLoopCompaction(decision)) {
            return undefined
        }
        return { sessionID, usage }
    }

    // Context maintenance is not tick admission. While paused the engine denies
    // the ticker claim, so every poll still bounds an existing loop session
    // without creating one, prompting the loop, or touching board work.
    // One trigger per root runs at a time: the in-flight set serializes the
    // timer and a manual paused tick inside this instance, and the injected
    // lease serializes separate plugin instances for the same root.
    const maintainPausedLoopContext = async (projectRoot: string): Promise<void> => {
        if (disposed || maintainingByRoot.has(projectRoot)) {
            return
        }
        const previousFailure = maintenanceFailures.get(projectRoot)
        if (previousFailure && deps.clock.now() < previousFailure.retryAt) {
            return
        }
        maintainingByRoot.add(projectRoot)
        try {
            const plan = await pausedCompactionPlan(projectRoot)
            // A failed plan is already recorded and stays reported.
            if (plan === "failed") return
            if (!plan) {
                tickFailures.clear(projectRoot, "maintenance")
                return
            }
            // Take the lease only when there is a compaction to run, so polls
            // that only read status never claim it.
            const releaseLease = acquireMaintenanceLease(projectRoot)
            if (!releaseLease) {
                return
            }
            let compactionError: unknown
            let compacted: boolean
            try {
                compacted = await compactLoopSession(plan.sessionID, plan.usage, (error) => {
                    compactionError = error
                })
            } finally {
                releaseLease()
            }
            if (compacted) {
                maintenanceFailures.delete(projectRoot)
                tickFailures.clear(projectRoot, "maintenance")
                return
            }
            const text = logMessage(compactionError, plan.sessionID)
            const failures = (previousFailure?.failures ?? 0) + 1
            maintenanceFailures.set(projectRoot, {
                failures,
                retryAt: deps.clock.now() + maintenanceBackoffMs(failures),
                lastError: text,
            })
            tickFailures.record(projectRoot, "maintenance", `loop compaction failed: ${text}`, reportError)
        } finally {
            // The outer finally still runs when releaseLease throws, so a
            // failed release cannot strand this root in the in-flight set.
            maintainingByRoot.delete(projectRoot)
        }
    }

    // The engine owns the single loop lease. Each acquisition uses a fresh owner
    // token, so a holder that crashes lapses on its own and a stale release is a no-op.
    const loopLease: LoopLeasePort = {
        acquire: async (projectRoot) => {
            const owner = deps.ids.uuid()
            const port = enginePort(projectRoot)
            const reply = await port.call<{ action: string }>("loop_lease_acquire", { owner }, projectRoot)
            if (reply.action !== "granted") return undefined
            // Renew while the holder runs so a slow host call never lets the lease
            // lapse under a live holder; re-acquiring with the same owner token
            // extends the engine lease. Only a holder that stops renewing lapses.
            // At most one renewal is in flight; a tick that finds one pending is skipped.
            // A renewal never rejects: a held reply or a failed call only warns, because
            // a denied renewal is diagnostic and must not cancel the running operation.
            let closed = false
            let renewal: Promise<void> | undefined
            const renew = async (): Promise<void> => {
                try {
                    const renewed = await port.call<{ action: string }>("loop_lease_acquire", { owner }, projectRoot)
                    if (renewed.action !== "granted") {
                        consoleOutput.warn(`[oc-fleet] loop lease renewal was not granted: ${renewed.action}`)
                    }
                } catch (error) {
                    consoleOutput.warn(`[oc-fleet] loop lease renewal failed: ${message(error)}`)
                }
            }
            const timer = deps.setInterval(() => {
                if (closed || renewal) return
                renewal = renew().finally(() => {
                    renewal = undefined
                })
            }, LOOP_LEASE_RENEW_MS)
            return {
                owner,
                release: async () => {
                    // Stop renewing first, then let a pending renewal settle so it cannot
                    // re-grant the lease after the release.
                    closed = true
                    deps.clearInterval(timer)
                    await renewal
                    try {
                        await port.call("loop_lease_release", { owner }, projectRoot)
                    } catch (error) {
                        // A failed release lapses with the lease lifetime and must not
                        // replace the operation's own result or error.
                        consoleOutput.warn(`[oc-fleet] cannot release the loop lease: ${message(error)}`)
                    }
                },
            }
        },
    }

    // Engine-backed lifecycle port: the read is a query, the clear is a
    // generation-fenced command.
    const loopCandidates: LoopCandidatePort = {
        readCandidate: (projectRoot) =>
            enginePort(projectRoot).call<LoopCandidateSnapshot>("loop_candidate_read", {}, projectRoot),
        clearCandidate: (projectRoot, generation) =>
            enginePort(projectRoot).call<LoopCandidateClearReply>("loop_candidate_clear", { generation }, projectRoot),
    }
    const callLoopCreateResolve = (projectRoot: string, input: { id: string; generation: number; session: string }) =>
        enginePort(projectRoot).call<{ action: string; generation: number }>("loop_create_resolve", input, projectRoot)
    const callLoopCreateRelease = (projectRoot: string, input: { id: string; generation: number }) =>
        enginePort(projectRoot).call<{ action: string; generation: number }>("loop_create_release", input, projectRoot)

    const loopDiscovery: LoopDiscoveryPort = createLoopDiscovery({
        liveSession: liveLoopSession,
        readSessionKey: readLoopSessionKey,
        targetSession: targetSession,
        listPage: (input) => session.listPage(input),
        candidates: loopCandidates,
    })

    const loopReattach: LoopReattachPort = createLoopReattach({
        liveSession: liveLoopSession,
        readSessionKey: readLoopSessionKey,
        targetSession: targetSession,
        listPage: (input) => session.listPage(input),
        candidates: loopCandidates,
        place: placeLoopSession,
        remember: async (projectRoot, sessionID) => {
            await recordLoopSession(projectRoot, sessionID)
        },
        retireSession: async (projectRoot, sessionID) => {
            await retireSession(projectRoot, sessionID)
        },
        archiveSession: async (sessionID) => {
            await session.update(sessionID, { archived: true })
        },
        resolveParent: resolveLoopParent,
        resolveCreate: callLoopCreateResolve,
        releaseCreate: callLoopCreateRelease,
        logError: (message) => {
            consoleOutput.error(message)
        },
    })

    // Create admission and fenced reservation are loop-reattach policy; this
    // composition root only wires the engine and host adapters.
    const loopCreate = createLoopCreate({
        discovery: loopDiscovery,
        candidates: loopCandidates,
        newID: () => deps.ids.uuid(),
        createSession: (input) => session.create(input),
        reserveCreate: (projectRoot, input) =>
            enginePort(projectRoot).call<{ action: string; generation: number }>(
                "loop_create_reserve",
                input,
                projectRoot,
            ),
        releaseCreate: callLoopCreateRelease,
        resolveCreate: callLoopCreateResolve,
    })
    const fencedCreateSession = async (
        input: LoopSessionCreateInput,
        projectRoot: string,
        owner: string,
    ): Promise<LoopSessionCreated> => await loopCreate.create(input, projectRoot, owner)

    // Engine-owned quota stop journal: the plugin only relays these calls.
    const quotaStopPort = createQuotaStopPort(
        (method, params, projectRoot) => enginePort(projectRoot).call(method, params, projectRoot),
        () => deps.ids.uuid(),
    )

    const loopSessionDeps: LoopSessionDeps = {
        agentMissing: loopAgentMissing,
        quotaStop: quotaStopPort,
        targetSession: targetSession,
        reattach: loopReattach,
        candidates: loopCandidates,
        lease: loopLease,
        resolveParent: resolveLoopParent,
        liveSession: liveLoopSession,
        forgetSession: (projectRoot) => {
            loopSessions.delete(projectRoot)
        },
        sessionInfo: getSessionInfo,
        readSessionKey: readLoopSessionKey,
        rememberSession: rememberSession,
        prepareSession: prepareLoopSession,
        retireSession: async (projectRoot, sessionID) => {
            await retireSession(projectRoot, sessionID)
        },
        archiveSession: async (sessionID) => {
            await session.update(sessionID, { archived: true })
        },
        resolveModel: (projectRoot) => resolveRouting(projectRoot)["fleet-loop"],
        createSession: fencedCreateSession,
        // Loop creation never resolves or applies routing itself; it records
        // only the fingerprint this instance actually applied for the root.
        rememberAppliedModel: (projectRoot, model) =>
            rememberAppliedModel(projectRoot, model, appliedRoutingByRoot.get(routingRootKey(projectRoot))),
        logError: (message) => {
            consoleOutput.error(message)
        },
    }

    // Status reads only these ports. Recovery adds the write ports below, so a
    // status query has no way to retarget, create, archive, or rewrite tracking.
    const loopModelStatusDeps: LoopModelStatusDeps = {
        reattach: loopDiscovery,
        resolveRouting: resolveRouting,
        liveSession: liveLoopSession,
        readSessionKey: readLoopSessionKey,
        sessionInfo: getSessionInfo,
        readAppliedModel: readAppliedModel,
        readRoutingFingerprint: readRoutingFingerprint,
        retargetSupported: () => typeof ctx.session.setModel === "function",
    }

    const loopModelRecoveryDeps: LoopModelRecoveryDeps = {
        ...loopModelStatusDeps,
        reattach: loopReattach,
        candidates: loopCandidates,
        lease: loopLease,
        targetSession: targetSession,
        retargetModel: (sessionID, model) => retargetingSession(session).retargetModel(sessionID, model),
        applyAgentModels: applyRouting,
        resolveParent: resolveLoopParent,
        rememberSession: rememberSession,
        prepareSession: prepareLoopSession,
        retireSession: async (projectRoot, sessionID) => {
            await retireSession(projectRoot, sessionID)
        },
        archiveSession: async (sessionID) => {
            await session.update(sessionID, { archived: true })
        },
        // Recovery always records the applied model, but it records the routing
        // fingerprint only while the root still has nonempty scoped tracking;
        // missing, empty, or unreadable tracking counts as untracked.
        rememberAppliedModel: async (projectRoot, model, appliedRouting) => {
            const tracked = appliedRouting !== undefined && (await hasTrackedLoop(projectRoot))
            await rememberAppliedModel(projectRoot, model, tracked ? appliedRouting : undefined)
        },
        rememberRoutingFingerprint: rememberRoutingFingerprint,
        createSession: fencedCreateSession,
        logError: (message) => {
            consoleOutput.error(message)
        },
    }

    // One recovery per project root at a time. Within this instance concurrent
    // tool calls share the in-flight promise; the file-backed maintenance lease
    // serializes separate plugin instances that serve the same project root, so
    // they cannot both create a replacement when the host lacks model retarget.
    const loopOperationByRoot = new Map<string, { readonly kind: string; readonly promise: Promise<unknown> }>()
    const modelRecoveryBusy = (): LoopModelRecoveryResult => ({
        ok: false,
        action: "busy",
        state: "unknown",
        matches: false,
        agents_applied: false,
        reload_required: false,
        next_step:
            "Another Fleet loop operation is already using this project; run fleet_models to check the result or retry fleet_model_recover.",
        error: "a Fleet loop operation is already in progress for this project",
    })
    const loopRestartBusy = (): LoopRestartResult => ({
        ok: false,
        action: "busy",
        error: "a Fleet loop operation is already in progress for this project",
        next_step:
            "Another Fleet loop operation is already using this project; run fleet_models to check the result or retry fleet_loop_restart.",
    })
    const withLoopOperation = <T>(
        projectRoot: string,
        busy: () => T,
        run: () => Promise<T>,
        kind: string,
    ): Promise<T> => {
        const running = loopOperationByRoot.get(projectRoot)
        if (running) {
            // Callers of the same kind share the result; a different kind (such as
            // the reload cleanup) waits its turn so it never returns another result.
            if (running.kind === kind) return running.promise as Promise<T>
            const again = () => withLoopOperation(projectRoot, busy, run, kind)
            return running.promise.then(again, again)
        }
        // Register the in-flight promise before any wait so duplicate calls
        // share it instead of racing for the shared lease. A compaction in this
        // instance holds that same lease, so wait for it rather than reporting a
        // competing operation that does not exist.
        const operation = (async () => {
            const localMaintenance = localMaintenanceDone.get(projectRoot)
            if (localMaintenance) {
                await localMaintenance
            }
            const owner = deps.ids.uuid()
            if (!deps.maintenanceLease.tryAcquire(projectRoot, owner)) {
                return busy()
            }
            const release = () => {
                try {
                    deps.maintenanceLease.release(projectRoot, owner)
                } catch (error) {
                    consoleOutput.warn(`[oc-fleet] cannot release the recovery lease: ${message(error)}`)
                }
            }
            try {
                return await run()
            } finally {
                release()
            }
        })().finally(() => {
            loopOperationByRoot.delete(projectRoot)
        })
        loopOperationByRoot.set(projectRoot, { kind, promise: operation })
        return operation
    }
    // One loop operation per project root at a time. Within this instance
    // concurrent tool calls share the in-flight promise; the file-backed
    // maintenance lease serializes separate plugin instances that serve the
    // same project root, so they cannot both create a replacement.
    const recoverModelsFor = (projectRoot: string, parentSessionID?: string): Promise<LoopModelRecoveryResult> =>
        withLoopOperation(
            projectRoot,
            modelRecoveryBusy,
            () => recoverLoopModel(projectRoot, parentSessionID, loopModelRecoveryDeps),
            "recover",
        )
    const loopRestartDeps = (projectRoot: string): LoopRestartDeps => ({
        ...loopModelRecoveryDeps,
        candidates: loopCandidates,
        quotaStop: quotaStopPort,
        planRestart: (input) => enginePort(projectRoot).call<LoopRestartPlan>("loop_restart_plan", input, projectRoot),
    })
    const restartLoopFor = async (
        projectRoot: string,
        parentSessionID?: string,
        expectedSession?: string,
        release: LoopReleaseRequest = {},
        operation: "restart" | "watchdog" = "restart",
    ): Promise<LoopRestartResult> => {
        const depsForRoot = loopRestartDeps(projectRoot)
        const preflight = await preflightLoopRestart(projectRoot, expectedSession, depsForRoot, release)
        if (preflight.kind === "result") return preflight.result
        rememberRoot(projectRoot)
        // A release never joins an in-flight restart: that result would drop the request.
        return await withLoopOperation(
            projectRoot,
            loopRestartBusy,
            () => executeLoopRestart(projectRoot, parentSessionID, expectedSession, depsForRoot, preflight),
            preflight.kind === "release"
                ? `release:${preflight.pendingCreate}`
                : `${operation}:${expectedSession ?? ""}`,
        )
    }

    const loopStallDeps: Omit<LoopStallDeps, "warn"> = {
        findLoop: async (projectRoot) => {
            const discovery = await loopDiscovery.discover(projectRoot)
            if (discovery.state === "found") return discovery.session
            const owned = await findLoopSession(projectRoot, {
                liveSession: liveLoopSession,
                readSessionKey: readLoopSessionKey,
                sessionInfo: getSessionInfo,
            })
            return owned?.id
        },
        activity: (sessionID) => readLoopActivity(session, sessionID, deps.clock.now(), spawnActivity),
        observe: (projectRoot, input) =>
            enginePort(projectRoot).call<LoopStallVerdict>("loop_stall_observe", input, projectRoot),
        observeRefresh: (projectRoot, input) =>
            enginePort(projectRoot).call<LoopStallVerdict>("loop_refresh_observe", input, projectRoot),
        restart: (projectRoot, expectedSession) =>
            restartLoopFor(projectRoot, undefined, expectedSession, {}, "watchdog"),
        interrupt: (sessionID) => interruptLoop(sessionID),
        recordOutcome: async (projectRoot, sessionID, outcome) => {
            await enginePort(projectRoot).call("loop_stall_outcome", { session: sessionID, outcome }, projectRoot)
        },
    }

    const loopModelStatusFor = async (projectRoot: string) => ({
        ...(await describeLoopModel(projectRoot, loopModelStatusDeps)),
        ...tickFailures.read(projectRoot),
    })

    // Query only: attach the effective model per role and every competing
    // OpenCode pin (with its source file) to the status. Fleet config always
    // wins; a conflict makes the status not ok so it is never hidden.
    const withOverrideReport = (projectRoot: string, status: JsonObject | object): object => {
        let routing: AgentModelRouting
        try {
            routing = resolveRouting(projectRoot)
        } catch {
            return status
        }
        const report = detectOverrides(routing, deps.overrides(projectRoot))
        return report.clean
            ? { ...status, roles: report.roles, conflicts: [] }
            : {
                  ...status,
                  ok: false,
                  roles: report.roles,
                  conflicts: report.conflicts,
                  next_step:
                      `Remove the conflicting agent model override from ${report.conflicts[0].source_path}; ` +
                      ".fleet/config.json agent_models is the only model source for fleet agents.",
              }
    }

    // Query only: a status read reports loop-model drift and the explicit
    // recovery step, and never retargets or replaces a session itself.
    const withLoopModelNotice = async (projectRoot: string, content: string): Promise<string> => {
        let parsed: unknown
        try {
            parsed = JSON.parse(content)
        } catch {
            return content
        }
        if (typeof parsed !== "object" || parsed === null || Array.isArray(parsed)) {
            return content
        }
        const discovery = await loopDiscovery.discover(projectRoot)
        const loopModel = await describeLoopModel(projectRoot, loopModelStatusDeps, discovery)
        // An unknown state with no config error is "nothing to compare";
        // a config error is surfaced so missing routing is never hidden.
        const includeModel = !(loopModel.matches || (loopModel.state === "unknown" && loopModel.error === undefined))
        const notice = {
            ...(includeModel ? modelNotice(loopModel) : {}),
            ...discoveryNotice(discovery),
            ...tickFailures.read(projectRoot),
        }
        return Object.keys(notice).length === 0 ? content : JSON.stringify({ ...parsed, ...notice })
    }

    // Routing is validated before any live loop is reused, so a missing or
    // incomplete agent_models section fails closed even for a tracked session.
    const ensureLoopSessionFor = async (projectRoot: string, parentSessionID?: string): Promise<string> => {
        resolveRouting(projectRoot)
        return ensureLoopSession(projectRoot, parentSessionID, loopSessionDeps)
    }

    const admitOwners = async (projectRoot: string): Promise<void> => {
        // Reconcile owners before admission so a dead owner is released even
        // when it is the only task in flight and nothing else is actionable.
        // A result is kept until a tick report consumes it, even when this tick
        // never starts the loop, so a release is never lost between polls.
        const admissionOwners = await reconcileOwnersSafely(projectRoot)
        const released = ((admissionOwners.owners as OwnerReport[] | undefined) ?? []).some(
            (owner) => owner.disposition === "requeued" || owner.disposition === "blocked",
        )
        if (released) {
            admissionOwnersByRoot.set(projectRoot, mergeAdmissionOwners(projectRoot, admissionOwners))
        }
    }

    // Refusals that are expected scheduling outcomes, not timer failures.
    const ordinarySkips = new WeakSet<TickFailure>()
    const skipped = (outcome: TickFailure): TickFailure => {
        ordinarySkips.add(outcome)
        return outcome
    }
    const contended = (outcome: TickFailure, error: unknown): TickFailure =>
        error instanceof LoopLeaseHeldError ? skipped(outcome) : outcome

    const admitTickPreflight = async (
        projectRoot: string,
        tickEngine: FleetEnginePort,
        force: boolean,
        fail: (reason: string) => TickFailure,
    ): Promise<TickFailure | undefined> => {
        let preflight: TickPreflight | undefined
        try {
            preflight = await tickEngine.call<TickPreflight | undefined>("loop_preflight", {}, projectRoot)
        } catch (error) {
            return fail(message(error))
        }
        if (!preflight?.initialized) {
            return skipped(fail("fleet board is not initialized"))
        }
        if (preflight.paused && !force) {
            try {
                await maintainPausedLoopContext(projectRoot)
            } catch (error) {
                // A maintenance failure must never escape the tick: the
                // in-flight flag is cleared by fail() so later ticks still run.
                const reason = `paused context maintenance failed: ${message(error)}`
                tickFailures.record(projectRoot, "maintenance", reason, reportWarning)
            }
            return skipped(fail(pausedMessage(preflight.paused_reason)))
        }
        // A running or forced Fleet has no paused context left to maintain.
        if (!preflight.paused) tickFailures.clear(projectRoot, "maintenance")
        return undefined
    }

    const requestLoopDecision = async (
        projectRoot: string,
        tickEngine: FleetEnginePort,
        force: boolean,
        sessionID: string,
        request: { readonly compactionFailed: boolean },
        fail: (reason: string) => TickFailure,
    ): Promise<{ ok: true; decision: LoopDecision; usage: number | null } | { ok: false; failure: TickFailure }> => {
        const usage = await contextTokens(sessionID)
        const session = await observeSession(sessionID)
        try {
            const decision = await tickEngine.call<LoopDecision>(
                "loop_decision",
                {
                    force,
                    context_tokens: usage,
                    session,
                    compaction_failed: request.compactionFailed,
                },
                projectRoot,
            )
            return { ok: true, decision, usage }
        } catch (error) {
            return { ok: false, failure: fail(message(error)) }
        }
    }

    const compactTickSession = async (
        projectRoot: string,
        sessionID: string,
        usage: number | null,
        fail: (reason: string) => TickFailure,
    ): Promise<{ ok: true; compacted: boolean } | { ok: false; failure: TickFailure }> => {
        // The same lease serializes this admission compaction against
        // paused maintenance and other plugin instances.
        const releaseLease = acquireMaintenanceLease(projectRoot)
        if (!releaseLease) {
            const failure = fail("the loop context is being compacted by another plugin instance")
            return { ok: false, failure: skipped(failure) }
        }
        let compacted: boolean
        try {
            compacted = await compactLoopSession(sessionID, usage ?? 0)
        } finally {
            try {
                releaseLease()
            } catch (error) {
                consoleOutput.warn(`[oc-fleet] cannot release the loop maintenance lease: ${message(error)}`)
            }
        }
        return { ok: true, compacted }
    }

    const rotateTickSession = async (
        projectRoot: string,
        parentSessionID: string | undefined,
        exhaustedSessionID: string,
        reason: string,
        fail: (reason: string) => TickFailure,
    ): Promise<{ ok: true; sessionID: string } | { ok: false; failure: TickFailure }> => {
        consoleOutput.info(`[oc-fleet] engine requested loop rotation: ${reason}`)
        try {
            // Retire and recreate under one lease hold so no other caller
            // can create a loop between the two steps.
            resolveRouting(projectRoot)
            const sessionID = await rotateLoopSession(projectRoot, parentSessionID, exhaustedSessionID, loopSessionDeps)
            return { ok: true, sessionID }
        } catch (error) {
            consoleOutput.warn(`[oc-fleet] loop rotation failed: ${message(error)}`)
            return { ok: false, failure: contended(fail(message(error)), error) }
        }
    }

    const admitLoopSession = async (
        projectRoot: string,
        tickEngine: FleetEnginePort,
        force: boolean,
        parentSessionID: string | undefined,
        initialSessionID: string,
        fail: (reason: string) => TickFailure,
    ): Promise<{ ok: true; sessionID: string } | { ok: false; failure: TickFailure }> => {
        let sessionID = initialSessionID
        let state: TickDecisionState = initialTickDecisionState
        let lastReason: string | undefined
        for (;;) {
            const request = requestTickDecision(state, lastReason)
            if (request.kind === "fail") {
                return { ok: false, failure: fail(request.reason) }
            }
            const evaluated = await requestLoopDecision(projectRoot, tickEngine, force, sessionID, request, fail)
            if (!evaluated.ok) return evaluated
            const step = classifyTickDecision(state, evaluated.decision)
            lastReason = evaluated.decision.reason
            if (step.kind === "compact") {
                const compacted = await compactTickSession(projectRoot, sessionID, evaluated.usage, fail)
                if (!compacted.ok) return compacted
                state = recordCompactionResult(step.state, compacted.compacted)
                continue
            }
            if (step.kind === "rotate") {
                const rotated = await rotateTickSession(projectRoot, parentSessionID, sessionID, step.reason, fail)
                if (!rotated.ok) return rotated
                sessionID = rotated.sessionID
                state = step.state
                continue
            }
            if (step.kind === "fail") {
                const failure = fail(step.reason)
                return { ok: false, failure: evaluated.decision.action === "wait" ? skipped(failure) : failure }
            }
            break
        }
        return { ok: true, sessionID }
    }

    const verifyTickAdmission = async (
        projectRoot: string,
        tickEngine: FleetEnginePort,
        force: boolean,
        fail: (reason: string) => TickFailure,
    ): Promise<TickFailure | undefined> => {
        let latest: TickPreflight | undefined
        try {
            latest = await tickEngine.call<TickPreflight | undefined>("loop_preflight", {}, projectRoot)
        } catch (error) {
            return fail(message(error))
        }
        if (latest?.initialized === false) {
            return skipped(fail("fleet board is not initialized"))
        }
        if (latest?.paused && !force) {
            return skipped(fail(pausedMessage(latest.paused_reason)))
        }
        return undefined
    }

    const runTick = async (
        projectRoot: string,
        force = false,
        parentSessionID?: string,
    ): Promise<TickFailure | { started: true; session: string }> => {
        if (disposed) {
            emit(projectRoot, "plugin.tick", { action: "skip" })
            return skipped({ started: false, reason: "plugin is unloading" })
        }
        if (tickRunningByRoot.get(projectRoot)) {
            emit(projectRoot, "plugin.tick", { action: "skip" })
            return skipped({ started: false, reason: "a fleet tick is already running" })
        }

        tickRunningByRoot.set(projectRoot, true)
        emit(projectRoot, "plugin.tick", { action: "tick" })
        const tickEngine = enginePort(projectRoot)
        const fail = (reason: string): TickFailure => {
            tickRunningByRoot.set(projectRoot, false)
            return { started: false, reason }
        }

        const preflightFailure = await admitTickPreflight(projectRoot, tickEngine, force, fail)
        if (preflightFailure) {
            return preflightFailure
        }
        await admitOwners(projectRoot)

        let sessionID: string
        try {
            sessionID = await ensureLoopSessionFor(projectRoot, parentSessionID)
        } catch (error) {
            return contended(fail(message(error)), error)
        }

        const admitted = await admitLoopSession(projectRoot, tickEngine, force, parentSessionID, sessionID, fail)
        if (!admitted.ok) {
            return admitted.failure
        }
        sessionID = admitted.sessionID

        const latestFailure = await verifyTickAdmission(projectRoot, tickEngine, force, fail)
        if (latestFailure) {
            return latestFailure
        }

        if (retiredSessions.has(sessionID)) {
            return skipped(fail("the Fleet loop was retired during admission"))
        }
        tickSessionByRoot.set(projectRoot, sessionID)
        const started = await session
            .prompt({
                sessionID: sessionID,
                text: force ? FORCE_TICK_PROMPT : TICK_PROMPT,
                delivery: "queue",
            })
            .then(() => true)
            .catch(async (error: unknown) => {
                tickSessionByRoot.delete(projectRoot)
                tickRunningByRoot.set(projectRoot, false)
                consoleOutput.error(`[oc-fleet] tick admission failed: ${logMessage(error, sessionID)}`)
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
                        consoleOutput.error(`[oc-fleet] cannot record tick failure: ${logMessage(failure, sessionID)}`)
                    })
                return false
            })

        if (!started) {
            return { started: false, reason: "tick admission failed" }
        }

        void session
            .wait(sessionID)
            .then(async () => {
                if (retiredSessions.has(sessionID)) return
                const observation = await observeSession(sessionID)
                await tickEngine
                    .call(
                        "loop_tick",
                        {
                            success: true,
                            session: observation,
                        },
                        projectRoot,
                    )
                    .catch((error: unknown) => {
                        consoleOutput.error(`[oc-fleet] cannot record tick result: ${logMessage(error, sessionID)}`)
                    })
            })
            .catch(async (error: unknown) => {
                if (retiredSessions.has(sessionID)) return
                consoleOutput.error(`[oc-fleet] tick failed: ${logMessage(error, sessionID)}`)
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
                        consoleOutput.error(`[oc-fleet] cannot record tick failure: ${logMessage(failure, sessionID)}`)
                    })
            })
            .finally(() => {
                if (tickSessionByRoot.get(projectRoot) === sessionID) {
                    tickSessionByRoot.delete(projectRoot)
                    tickRunningByRoot.set(projectRoot, false)
                }
            })

        tickFailures.clear(projectRoot, "tick")
        return { started: true, session: sessionID }
    }

    const loopParentFor = async (
        projectRoot: string,
        info: { id: string; parentID?: string | null },
    ): Promise<string | undefined> => {
        const remembered = await ctx.storage.get(loopParentKey(projectRoot)).catch(() => undefined)
        const candidates = [info.parentID, remembered].filter(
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

    // A project without a fleet board answers loop_status with a fast
    // not_initialized error. That is an expected empty state, not an outage;
    // every other engine failure must reach the panel so the user sees a real
    // error instead of silent loop defaults.
    const notInitialized = (error: unknown): boolean => {
        if (typeof error !== "object" || error === null) {
            return false
        }
        const value = error as { code?: unknown; message?: unknown }
        if (value.code === "not_initialized") {
            return true
        }
        // Older engine builds send no code; accept only their exact message
        // prefix instead of treating every "not initialized" error as empty.
        return typeof value.message === "string" && /^fleet is not initialized at /i.test(value.message)
    }

    const engineLoopStatus = async (
        projectRoot: string,
        params: Record<string, unknown> = {},
    ): Promise<LoopStatus | undefined> => {
        try {
            return await enginePort(projectRoot).call<LoopStatus>("loop_status", params, projectRoot)
        } catch (error) {
            if (notInitialized(error)) {
                return undefined
            }
            throw error
        }
    }

    const loopDefaults = (
        projectRoot: string,
        status: LoopStatus | undefined,
        discovery: Pick<LoopDiscoveryResult, "state" | "sessions">,
    ): Record<string, unknown> => {
        const result: Record<string, unknown> = {
            paused: status?.paused ?? false,
            running: tickRunningByRoot.get(projectRoot) === true,
            ticks: status?.ticks ?? 0,
            state: discovery.state,
            sessions: discovery.sessions,
            ...tickFailures.read(projectRoot),
        }
        if (typeof status?.paused_reason === "string") {
            result.paused_reason = status.paused_reason
        }
        return result
    }

    // A session can disappear between the two reads; that is a normal empty
    // case for the loop view, while engine failures stay visible.
    const inspectLoopSession = async (sessionID: string) => {
        try {
            const info = await session.get(sessionID)
            const observation = await observeSession(sessionID, false)
            return { info, observation }
        } catch {
            return undefined
        }
    }

    const loopStatusFields = (status: LoopStatus | undefined): Record<string, unknown> => {
        const fields: Record<string, unknown> = {}
        if (status?.waiting_for) {
            fields.waiting_for = status.waiting_for
        }
        if (typeof status?.paused_reason === "string") {
            fields.paused_reason = status.paused_reason
        }
        if (status?.next_tick_at) {
            fields.next_tick_at = status.next_tick_at
        }
        if (status?.last_tick_at) {
            fields.last_tick_at = status.last_tick_at
        }
        return fields
    }

    // An unknown discovery (for example a failed listing) still reports the
    // tracked Fleet loop through a read-only lookup.
    const loopInfoTarget = async (projectRoot: string, discovery: LoopDiscoveryResult) => {
        const found = discovery.state === "found" || discovery.state === "parentless" ? discovery.session : undefined
        if (found || discovery.state !== "unknown") return { sessionID: found, sessions: discovery.sessions }
        const owned = await findLoopSession(projectRoot, {
            liveSession: liveLoopSession,
            readSessionKey: readLoopSessionKey,
            sessionInfo: getSessionInfo,
        }).catch(() => undefined)
        if (!owned) return { sessionID: undefined, sessions: discovery.sessions }
        return { sessionID: owned.id, sessions: [owned.id] }
    }

    const loopInfo = async (projectRoot: string) => {
        const discovery = await loopDiscovery.discover(projectRoot)
        if (discovery.state === "unknown" && discovery.failure?.kind === "tracking") {
            throw new Error(String(discovery.error))
        }
        const { sessionID, sessions } = await loopInfoTarget(projectRoot, discovery)
        if (!sessionID) {
            return loopDefaults(projectRoot, await engineLoopStatus(projectRoot), {
                state: discovery.state,
                sessions,
            })
        }

        const inspected = await inspectLoopSession(sessionID)
        if (!inspected) {
            return loopDefaults(projectRoot, await engineLoopStatus(projectRoot), {
                state: discovery.state,
                sessions,
            })
        }

        const { info, observation } = inspected
        const status = await engineLoopStatus(projectRoot, { session: observation })
        const phase = status?.phase ?? "idle"
        const result: Record<string, unknown> = {
            paused: status?.paused ?? false,
            session: sessionID,
            title: info.title ?? LOOP_TITLE,
            running: tickRunningByRoot.get(projectRoot) === true || phase === "working",
            phase,
            ticks: status?.ticks ?? 0,
            state: discovery.state,
            sessions,
            ...loopStatusFields(status),
            ...tickFailures.read(projectRoot),
        }
        const parent = await loopParentFor(projectRoot, info)
        if (parent) {
            result.parent = parent
        }
        return result
    }

    const interruptLoop = async (sessionID: string) => {
        await session.interrupt(sessionID).catch((error: unknown) => {
            consoleOutput.error(`[oc-fleet] pause interrupt failed: ${logMessage(error, sessionID)}`)
        })
    }

    const pauseFleet = async (
        projectRoot: string,
        reason?: string,
        requesterSession?: string,
        exposeReason = false,
    ) => {
        const paused = await deps
            .engine(projectRoot)
            .call<{ paused_reason?: string | null } | undefined>("loop_pause", reason ? { reason } : {}, projectRoot)
        const pausedReason = typeof paused?.paused_reason === "string" ? paused.paused_reason : undefined
        // The pause is already recorded. A failed loop inspection must not turn
        // a successful pause into an error response, or the user may retry a
        // command that has already taken effect.
        // The owned session is resolved independently so a status failure
        // still interrupts the loop turn.
        const info: Record<string, unknown> = await loopInfo(projectRoot).catch(async (error: unknown) => {
            consoleOutput.warn(`[oc-fleet] cannot inspect loop state after pause: ${message(error)}`)
            const discovery = await loopDiscovery.discover(projectRoot).catch(() => undefined)
            return discovery?.session ? { session: discovery.session } : {}
        })
        let session = typeof info.session === "string" ? info.session : undefined
        if (!session) {
            const owned = await findLoopSession(projectRoot, {
                liveSession: liveLoopSession,
                readSessionKey: readLoopSessionKey,
                sessionInfo: getSessionInfo,
            }).catch(() => undefined)
            session = owned?.id
        }
        if (session) {
            // The server plugin has no inbox access: OpenCode exposes queue
            // cancellation only to the TUI/GUI clients, which clear fleet tick
            // prompts themselves. End the current loop turn instead; any tick
            // that was already queued resolves through the fleet_tick protocol.
            if (session === requesterSession) {
                deps.defer(() => {
                    void interruptLoop(session)
                })
            } else {
                await interruptLoop(session)
            }
        }
        return {
            paused: true,
            ...(session ? { session } : {}),
            ...(exposeReason && pausedReason ? { paused_reason: pausedReason } : {}),
        }
    }

    const resumeFleet = async (projectRoot: string) => {
        const resumed = await enginePort(projectRoot).call<
            { paused?: boolean; paused_reason?: string | null } | undefined
        >("loop_resume", {}, projectRoot)
        // Resume only clears the manual marker; report the effective state so a
        // scheduled peak-hour pause is not announced as resumed.
        const reason = typeof resumed?.paused_reason === "string" ? resumed.paused_reason : undefined
        return resumed?.paused === true
            ? { paused: true, ...(reason ? { paused_reason: reason } : {}) }
            : { paused: false }
    }

    const rpcDirectory = (input: unknown): string => {
        if (typeof input === "object" && input !== null && "root" in input) {
            const value = (input as { root?: unknown }).root
            if (typeof value === "string" && value.trim().length > 0) {
                return value.trim()
            }
        }
        throw new Error("fleet RPC request is missing its project root")
    }

    const resolveRoot = async (directory: string): Promise<string> => {
        const resolution = await deps.boardRoot.resolve({ directory })
        if (!resolution.ok) {
            throw new Error(boardRootErrorMessage(resolution.reason))
        }
        return resolution.root
    }

    const rpcRoot = async (input: unknown, enroll: boolean): Promise<string> => {
        const projectRoot = await resolveRoot(rpcDirectory(input))
        return enroll ? rememberRoot(projectRoot) : projectRoot
    }

    const traceRpc = <T>(
        method: string,
        enroll: boolean,
        handler: (input: unknown, projectRoot: string) => T | Promise<T>,
    ) => {
        return async (input: unknown): Promise<T> => {
            const started = deps.clock.now()
            let logRoot = root
            try {
                const projectRoot = await rpcRoot(input, enroll)
                logRoot = projectRoot
                const result = await handler(input, projectRoot)
                emit(
                    logRoot,
                    "plugin.rpc.call",
                    { method: pluginLogToken(method, "unknown") },
                    {
                        outcome: "ok",
                        dur_us: Math.max(0, Math.round((deps.clock.now() - started) * 1000)),
                    },
                )
                return result
            } catch (error) {
                emit(
                    logRoot,
                    "plugin.rpc.call",
                    { method: pluginLogToken(method, "unknown") },
                    {
                        outcome: "error",
                        dur_us: Math.max(0, Math.round((deps.clock.now() - started) * 1000)),
                    },
                )
                throw error
            }
        }
    }

    const acceptLogBatch = (origin: "gui" | "tui", projectRoot: string, input: unknown): { accepted: number } => {
        const records = (input as { records?: unknown }).records
        if (!Array.isArray(records) || records.length > 64) {
            throw new Error("fleet log batch requires an array of at most 64 records")
        }
        let accepted = 0
        for (const record of records) {
            if (pluginLog.enqueue(origin, record, projectRoot)) accepted += 1
        }
        return { accepted }
    }

    const registration = await ctx.rpc.register(
        FleetRpc,
        rpcHandlers({
            ping: traceRpc("ping", false, async (_input, projectRoot) => {
                try {
                    const ping = await enginePort(projectRoot).ping(projectRoot)
                    return {
                        ok: ping.ok,
                        root: ping.root || projectRoot,
                        initialized: ping.initialized,
                        version: ping.version,
                        protocol: ping.protocol,
                        engine: "running",
                        plugin_version: pluginVersion,
                    }
                } catch (error) {
                    return {
                        ok: false,
                        root: projectRoot,
                        initialized: false,
                        engine: message(error),
                        plugin_version: pluginVersion,
                    }
                }
            }),
            ensure: traceRpc("ensure", true, async (_input, projectRoot) =>
                withPluginVersion(stripCapabilities(await enginePort(projectRoot).ensure(projectRoot)), pluginVersion),
            ),
            call: traceRpc("call", false, async (input, projectRoot) => {
                const { method, params } = input as { method: string; params?: JsonObject }
                if (method === "log_ingest" || method === "gui_log" || method === "tui_log") {
                    throw methodNotCallable(method)
                }
                if (method !== "restart_loop" && !isQueryCallMethod(method)) {
                    rememberRoot(projectRoot)
                }
                let result: unknown
                if (method === "ensure") {
                    result = withPluginVersion(
                        stripCapabilities(await enginePort(projectRoot).ensure(projectRoot)),
                        pluginVersion,
                    )
                } else {
                    const called = await enginePort(projectRoot).call(method, params ?? {}, projectRoot)
                    result =
                        method === "ping" && typeof called === "object" && called !== null
                            ? stripCapabilities(called)
                            : called
                }
                if (method === "status" && typeof result === "object" && result !== null) {
                    return {
                        result: withPluginVersion(result as Record<string, unknown>, pluginVersion),
                    }
                }
                return { result }
            }),
            gui_log: traceRpc("gui_log", true, (input, projectRoot) => acceptLogBatch("gui", projectRoot, input)),
            tui_log: traceRpc("tui_log", true, (input, projectRoot) => acceptLogBatch("tui", projectRoot, input)),
            tick: traceRpc("tick", true, async (input, projectRoot) => {
                const { force, parent } = input as { force?: boolean; parent?: string }
                return await runTick(projectRoot, force ?? false, parent)
            }),
            pause: traceRpc("pause", true, async (_input, projectRoot) => await pauseFleet(projectRoot)),
            resume: traceRpc("resume", true, async (_input, projectRoot) => await resumeFleet(projectRoot)),
            loop: traceRpc("loop", false, async (_input, projectRoot) => await loopInfo(projectRoot)),
            restart_loop: traceRpc("restart_loop", false, async (input, projectRoot) => {
                const { expected_session: expected, parent } = input as { expected_session?: string; parent?: string }
                const result = await restartLoopFor(projectRoot, parent, expected, releaseRequestOf(input))
                // A replaced loop may have orphaned workers; reconcile them now.
                const owners = result.action === "restarted" ? await reconcileOwnersSafely(projectRoot) : {}
                return { ...result, ...owners }
            }),
        }),
    )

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
                      consoleOutput.error(`[oc-fleet] cannot install the opencode CLI guard: ${message(error)}`)
                      return undefined
                  })
            : undefined

    const sessionRoot = async (requestSession: string): Promise<string> => {
        let info: Awaited<ReturnType<SessionClient["get"]>>
        try {
            info = await session.get(requestSession)
        } catch {
            throw new Error("fleet tool session has no project root")
        }
        const directory = info.location?.directory
        if (typeof directory !== "string" || directory.trim().length === 0) {
            throw new Error("fleet tool session has no project root")
        }
        return await resolveRoot(directory.trim())
    }

    const pauseOrResumeTool = async (
        name: string,
        projectRoot: string,
        params: JsonObject,
        requestSession: string,
    ): Promise<{ content: string }> => {
        const result =
            name === "fleet_pause"
                ? await pauseFleet(
                      projectRoot,
                      typeof params.reason === "string" ? params.reason : undefined,
                      requestSession,
                      true,
                  )
                : await resumeFleet(projectRoot)
        const content = JSON.stringify(result)
        return { content }
    }

    const tickToolResult = async (projectRoot: string, params: JsonObject): Promise<{ content: string }> => {
        const forced = params.force === true
        let preflight: TickPreflight | undefined
        try {
            preflight = await enginePort(projectRoot).call<TickPreflight | undefined>("loop_preflight", {}, projectRoot)
        } catch (error) {
            const content = JSON.stringify({ action: "error", reason: message(error) })
            return { content }
        }
        const paused = preflight?.paused === true
        const proceed = forced || !paused
        if (proceed) {
            const reattached = await withLoopOperation(
                projectRoot,
                () => ({ ok: true as const, reconciled: { state: "busy" as const } }),
                () => reattachLoopForTick(projectRoot, loopSessionDeps),
                "loop-tick",
            )
            if (!reattached.ok) {
                return { content: JSON.stringify({ action: "error", reason: reattached.error }) }
            }
            const reconciled = reattached.reconciled
            const owners = mergeAdmissionOwners(projectRoot, await reconcileOwnersSafely(projectRoot))
            const content = JSON.stringify({
                action: "proceed",
                paused,
                ...owners,
                ...(reconciled.state === "found" ? { session: reconciled.session } : {}),
                ...(forced ? { forced: true } : {}),
                ...(paused && typeof preflight?.paused_reason === "string" ? { reason: preflight.paused_reason } : {}),
            })
            return { content }
        }
        const content = JSON.stringify({
            action: "paused",
            paused,
            ...(typeof preflight?.paused_reason === "string" ? { reason: preflight.paused_reason } : {}),
        })
        return { content }
    }

    const modelsToolResult = async (projectRoot: string): Promise<{ content: string }> => {
        const status = await loopModelStatusFor(projectRoot)
        const content = JSON.stringify(withOverrideReport(projectRoot, status))
        return { content }
    }

    const modelRecoverToolResult = async (
        projectRoot: string,
        requestSession: string,
    ): Promise<{ content: string }> => {
        const result = await recoverModelsFor(projectRoot, requestSession)
        // A replaced loop may have orphaned workers; reconcile them now.
        const owners = await reconcileOwnersSafely(projectRoot)
        const content = JSON.stringify({ ...result, ...owners })
        return { content }
    }

    const loopRestartToolResult = async (
        projectRoot: string,
        requestSession: string,
        params: JsonObject,
    ): Promise<{ content: string }> => {
        const expected = typeof params.expected_session === "string" ? params.expected_session : undefined
        const result = await restartLoopFor(projectRoot, requestSession, expected, releaseRequestOf(params))
        // A replaced loop may have orphaned workers; reconcile them now.
        const owners = result.action === "restarted" ? await reconcileOwnersSafely(projectRoot) : {}
        const content = JSON.stringify({ ...result, ...owners })
        return { content }
    }

    const captureAttachmentToolResult = async (
        projectRoot: string,
        params: JsonObject,
        requestSession: string,
    ): Promise<{ content: string }> => {
        const taskId = typeof params.id === "string" ? params.id : ""
        const reference = typeof params.reference === "string" ? params.reference : undefined
        const command: BoardAttachmentCommand = {
            async attachFile(input) {
                const result = await enginePort(projectRoot).call<{ content?: string }>(
                    "tool",
                    {
                        name: "fleet_attach_file",
                        input: {
                            id: input.task_id,
                            file_name: input.file_name,
                            media_type: input.media_type,
                            content: input.content_base64,
                        },
                        session: requestSession,
                    },
                    projectRoot,
                )
                return { content: result.content }
            },
        }
        const result = await captureAttachment(createSessionAttachmentSource(session, requestSession), command, {
            task_id: taskId,
            reference,
        })
        return {
            content: result.ok ? result.content : JSON.stringify({ ok: false, error: result.error }),
        }
    }

    const spawnToolResult = async (
        projectRoot: string,
        params: JsonObject,
        requestSession: string,
    ): Promise<{ content: string }> => {
        for (const forbidden of ["location", "path", "directory"]) {
            if (forbidden in params) {
                throw new Error(`fleet_spawn does not accept a ${forbidden} input`)
            }
        }
        if (params.model !== undefined && typeof params.model !== "string") {
            throw new Error("fleet_spawn model must be a string")
        }
        const input: SpawnTaskInput = {
            id: typeof params.id === "string" ? params.id : "",
            role: (typeof params.role === "string" ? params.role : "") as SpawnTaskInput["role"],
            slot: typeof params.slot === "string" ? params.slot : "",
            brief: typeof params.brief === "string" ? params.brief : "",
            ...(typeof params.model === "string" ? { model: params.model } : {}),
        }
        const caller = await session.get(requestSession)
        const result = await spawnTask(
            {
                caller: {
                    id: requestSession,
                    agent: typeof caller.agent === "string" ? caller.agent : "",
                },
                session,
                spawnActivity,
                spawnTarget: async (targetInput) =>
                    await enginePort(projectRoot).call<SpawnTargetResult>("spawn_target", targetInput, projectRoot),
                attachWorker: async (attachInput) => {
                    await enginePort(projectRoot).call(
                        "tool",
                        {
                            name: "fleet_attach",
                            input: { id: attachInput.id, session: attachInput.session },
                            session: requestSession,
                        },
                        projectRoot,
                    )
                },
                sleep: async (milliseconds) => {
                    await new Promise<void>((resolveSleep) => setTimeout(resolveSleep, milliseconds))
                },
                log: ({ role, stage, outcome }) => {
                    emit(
                        projectRoot,
                        "plugin.rpc.call",
                        { method: pluginLogToken(`spawn.${role}.${stage}`, "unknown") },
                        { outcome },
                    )
                },
            },
            input,
        )
        return { content: JSON.stringify(result) }
    }

    const specialToolResult = async (
        name: string,
        projectRoot: string,
        params: JsonObject,
        requestSession: string,
    ): Promise<{ content: string } | undefined> => {
        if (name === "fleet_pause" || name === "fleet_resume") {
            return await pauseOrResumeTool(name, projectRoot, params, requestSession)
        }
        if (name === "fleet_tick") {
            return await tickToolResult(projectRoot, params)
        }
        if (name === "fleet_models") {
            return await modelsToolResult(projectRoot)
        }
        if (name === "fleet_model_recover") {
            return await modelRecoverToolResult(projectRoot, requestSession)
        }
        if (name === "fleet_loop_restart") {
            return await loopRestartToolResult(projectRoot, requestSession, params)
        }
        if (name === "fleet_capture_attachment") {
            return await captureAttachmentToolResult(projectRoot, params, requestSession)
        }
        if (name === "fleet_spawn") {
            return await spawnToolResult(projectRoot, params, requestSession)
        }
        return undefined
    }

    const validateReceiptInput = (params: JsonObject): void => {
        if (!Object.prototype.hasOwnProperty.call(params, "receipt_id")) return
        const keys = Object.keys(params)
        if (keys.length !== 2 || !Object.prototype.hasOwnProperty.call(params, "id")) {
            throw new Error("fleet_attach_file accepts exactly id and receipt_id when receipt_id is present")
        }
        if (
            typeof params.id !== "string" ||
            params.id.trim().length === 0 ||
            typeof params.receipt_id !== "string" ||
            params.receipt_id.trim().length === 0
        ) {
            throw new Error("fleet_attach_file requires non-empty string id and receipt_id")
        }
    }

    const genericToolResult = async (
        name: string,
        projectRoot: string,
        params: JsonObject,
        requestSession: string,
    ): Promise<{ content: string }> => {
        if (name === "fleet_attach_file") validateReceiptInput(params)
        // An older engine would silently ignore tag inputs, so require the
        // advertised capability on the serving engine before forwarding them.
        if (usesTaskTags(name, params)) {
            const info = await enginePort(projectRoot).ping(projectRoot)
            if (!info.capabilities?.includes(TASK_TAGS_CAPABILITY)) {
                return { content: `fleet error: ${TASK_TAGS_UPGRADE_MESSAGE}` }
            }
        }
        // Recover and status carry owner liveness so dead workers are
        // released and reported without the loop agent inferring anything.
        const observed =
            name === "fleet_recover" || name === "fleet_status" ? await ownerLivenessFor(projectRoot) : undefined
        // Idle owners are confirmed and released one at a time after the
        // call; status only displays them, so it keeps every reading.
        const owner_liveness =
            observed && name === "fleet_recover"
                ? Object.fromEntries(Object.entries(observed).filter(([, reading]) => !needsConfirmation(reading)))
                : observed
        const result = await enginePort(projectRoot).call<{ content?: string }>(
            "tool",
            {
                name,
                input: owner_liveness ? { ...params, owner_liveness } : params,
                session: requestSession,
            },
            projectRoot,
        )
        if (name === "fleet_recover" && observed) {
            const idle = await releaseConfirmableOwners(projectRoot, observed)
            const all = [...parseRecovered(result.content), ...idle.recovered]
            reportReleased(projectRoot, all)
            // Idle releases happen after the engine call, so the reply must include them.
            if (idle.recovered.length > 0) {
                return { content: JSON.stringify(all) }
            }
        }
        const reply = result.content ?? ""
        return { content: name === "fleet_status" ? await withLoopModelNotice(projectRoot, reply) : reply }
    }

    const toolResult = async (
        method: string,
        params: JsonObject,
        requestSession: string | undefined,
        enroll: boolean,
    ): Promise<{ content: string }> => {
        const name = method
        try {
            if (!requestSession) {
                throw new Error("fleet tool request is missing its session")
            }
            const projectRoot = await sessionRoot(requestSession)
            if (enroll) {
                rememberRoot(projectRoot)
            }
            const special = await specialToolResult(name, projectRoot, params, requestSession)
            if (special) {
                return special
            }
            return await genericToolResult(name, projectRoot, params, requestSession)
        } catch (error) {
            return { content: `fleet error: ${message(error)}` }
        }
    }

    const runTool =
        (name: string, enroll = false) =>
        async (input: unknown, context: { sessionID?: string }): Promise<{ content: string }> =>
            await toolResult(name, (input ?? {}) as JsonObject, context.sessionID, enroll)

    const runSyncTool =
        (name: string, enroll = false) =>
        async (input: unknown, context: { sessionID?: string }): Promise<{ content: string }> => {
            try {
                return await toolResult(
                    name,
                    normalizeRemoteBoard((input ?? {}) as JsonObject),
                    context.sessionID,
                    enroll,
                )
            } catch (error) {
                return { content: `fleet error: ${message(error)}` }
            }
        }

    await ctx.tool.transform((editor) => {
        registerFleetTools(editor, { runTool, runSyncTool })
    })

    // After a reload, the first poll that owns the ticker retries cleanup of a
    // replacement candidate an earlier failed rollback left behind. It is best
    // effort, runs once per root, and never fails a tick; the tick starts after
    // it so a replacement is never created beside an unsettled candidate.
    const candidateSettled = new Set<string>()
    const settleCandidateOnce = async (projectRoot: string): Promise<void> => {
        if (candidateSettled.has(projectRoot)) return
        candidateSettled.add(projectRoot)
        await withLoopOperation(
            projectRoot,
            (): LoopCandidateOutcome => ({ action: "busy" }),
            () => settleLoopCandidateOnStartup(projectRoot, loopSessionDeps),
            "candidate-cleanup",
        ).catch((error: unknown) => {
            consoleOutput.warn(`[oc-fleet] replacement candidate cleanup failed: ${message(error)}`)
        })
    }

    const pollLoopStall = async (projectRoot: string): Promise<void> => {
        const warnings: string[] = []
        const warn = (line: string): void => {
            warnings.push(line.replace("[oc-fleet] ", ""))
        }
        try {
            await watchLoopStall(projectRoot, { ...loopStallDeps, warn })
            if (warnings.length === 0) tickFailures.clear(projectRoot, "stall")
            else tickFailures.record(projectRoot, "stall", warnings.join("; "), reportWarning)
        } catch (error) {
            tickFailures.record(projectRoot, "stall", `loop stall watch: ${message(error)}`, reportError)
        }
    }

    const pollTick = async (projectRoot: string): Promise<void> => {
        try {
            await settleCandidateOnce(projectRoot)
            const outcome = await runTick(projectRoot)
            if (!outcome.started && !ordinarySkips.has(outcome)) {
                tickFailures.record(projectRoot, "tick", outcome.reason, reportError, "tick loop")
            }
        } catch (error) {
            tickFailures.record(projectRoot, "tick", message(error), reportError, "tick loop")
        }
    }

    let timer: FleetInterval | undefined
    if (ownsTicker) {
        timer = deps.setInterval(() => {
            for (const projectRoot of tickRoots) {
                void claimTicker(projectRoot).then((claimed) => {
                    if (claimed) {
                        // The stall poll runs before and independent of the tick, so a
                        // wedged turn that blocks every new tick is still recovered.
                        void pollLoopStall(projectRoot)
                        void pollTick(projectRoot)
                        return
                    }
                    // A denied claim means the engine is paused or another live
                    // ticker owns the loop. Only the paused path needs maintenance;
                    // the live owner bounds context through tick admission.
                    void maintainPausedLoopContext(projectRoot).catch((error: unknown) => {
                        const reason = `paused context maintenance: ${message(error)}`
                        tickFailures.record(projectRoot, "maintenance", reason, reportError)
                    })
                })
            }
        }, POLL_MS)
        consoleOutput.info(
            `[oc-fleet] ready for ${root}; board loop every ${String(POLL_MS / 1000)}s; ` +
                `rpc=${registration ? "ok" : "missing"}`,
        )
    } else {
        consoleOutput.info(`[oc-fleet] ready for ${root}; worktree session; rpc=${registration ? "ok" : "missing"}`)
    }

    return () => {
        disposed = true
        if (timer !== undefined) deps.clearInterval(timer)
        void guardRegistration?.dispose()
        for (const projectRoot of tickRoots) {
            void releaseTicker(projectRoot)
        }
        // The shared engine is owned by the process and stops after its idle timeout.
    }
}

const pluginVersion = loadPluginVersion(nodeEnginePorts.filesystem)
const nodePluginLog = new PluginLog({
    clock: { now: () => nodeClock.now() },
    timer: nodeLogTimer,
    transport: {
        ingest: async (records, origin, batchRoot) => {
            const port = engineFor(batchRoot, { ports: nodeEnginePorts, pluginLog: nodePluginLog })
            return await port.ingest(records, origin, batchRoot)
        },
    },
})

export const serverDeps: FleetServerDeps = {
    boardRoot: nodeBoardRootQuery,
    engine: (projectRoot) => engineFor(projectRoot, { ports: nodeEnginePorts, pluginLog: nodePluginLog }),
    pluginLog: nodePluginLog,
    config: (projectRoot) => readProjectConfig(nodeEnginePorts.filesystem, projectRoot),
    overrides: (projectRoot) =>
        readOpenCodeOverrides(nodeEnginePorts.filesystem, projectRoot, { env: process.env, home: homedir() }),
    maintenanceLease: createFileMaintenanceLease(nodeEnginePorts.filesystem, nodeClock, console.warn.bind(console)),
    ids: nodeIds,
    clock: nodeClock,
    pid: process.pid,
    setInterval,
    clearInterval,
    defer: setTimeout,
    console,
}

/** Read the optional project fleet config through the narrow filesystem port. */
export function readProjectConfig(filesystem: PluginFilesystem, projectRoot: string): string | undefined {
    const path = filesystem.join(projectRoot, ".fleet", "config.json")
    let bytes: Uint8Array
    try {
        bytes = filesystem.readBytes(path)
    } catch (error) {
        const code = (error as { code?: string }).code
        if (code === "ENOENT" || code === "ENOTDIR") {
            return undefined
        }
        throw error
    }
    return decodeConfigBytes(bytes)
}

export default Plugin.define({
    id: "oc-fleet",
    async setup(ctx) {
        return await setupFleetServer(ctx as unknown as FleetServerHost, serverDeps)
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

/** Shape of the remote project board a sync names, shared by remote_board and its older board alias. */
function remoteBoardSchema(): Record<string, unknown> {
    return {
        type: "object",
        properties: {
            owner: { type: "string" },
            repo: { type: "string" },
            number: { type: "integer" },
        },
        additionalProperties: false,
    }
}

function syncSchema(required?: string[]): ToolSchema {
    return schema(
        {
            provider: { type: "string", enum: ["github", "gitlab"] },
            mode: { type: "string", enum: ["plan", "pull", "push", "bidirectional"] },
            board: remoteBoardSchema(),
            remote_board: remoteBoardSchema(),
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

interface FleetToolCommandHandlers {
    readonly fleet_init: ToolHandler
    readonly fleet_model_recover: ToolHandler
    readonly fleet_loop_restart: ToolHandler
    readonly fleet_tick: ToolHandler
    readonly fleet_pause: ToolHandler
    readonly fleet_resume: ToolHandler
    readonly fleet_add: ToolHandler
    readonly fleet_claim_next: ToolHandler
    readonly fleet_claim: ToolHandler
    readonly fleet_checkpoint: ToolHandler
    readonly fleet_handoff: ToolHandler
    readonly fleet_submit: ToolHandler
    readonly fleet_review: ToolHandler
    readonly fleet_verify: ToolHandler
    readonly fleet_finish: ToolHandler
    readonly fleet_deliver: ToolHandler
    readonly fleet_delivery: ToolHandler
    readonly fleet_delivery_review: ToolHandler
    readonly fleet_merge_pr: ToolHandler
    readonly fleet_integrate: ToolHandler
    readonly fleet_block: ToolHandler
    readonly fleet_cancel: ToolHandler
    readonly fleet_archive: ToolHandler
    readonly fleet_restore: ToolHandler
    readonly fleet_export: ToolHandler
    readonly fleet_import: ToolHandler
    readonly fleet_assume: ToolHandler
    readonly fleet_rule_add: ToolHandler
    readonly fleet_rule_update: ToolHandler
    readonly fleet_rule_archive: ToolHandler
    readonly fleet_postmortem_add: ToolHandler
    readonly fleet_postmortem_update: ToolHandler
    readonly fleet_postmortem_close: ToolHandler
    readonly fleet_term_add: ToolHandler
    readonly fleet_term_update: ToolHandler
    readonly fleet_term_archive: ToolHandler
    readonly fleet_rules_review: ToolHandler
    readonly fleet_rules_review_complete: ToolHandler
    readonly fleet_board_review: ToolHandler
    readonly fleet_board_review_complete: ToolHandler
    readonly fleet_sync_enable: ToolHandler
    readonly fleet_sync_now: ToolHandler
    readonly fleet_sync_disable: ToolHandler
    readonly fleet_refine: ToolHandler
    readonly fleet_dep: ToolHandler
    readonly fleet_attach: ToolHandler
    readonly fleet_attach_file: ToolHandler
    readonly fleet_capture_attachment: ToolHandler
    readonly fleet_spawn: ToolHandler
    readonly fleet_remove_attachment: ToolHandler
    readonly fleet_red: ToolHandler
    readonly fleet_green: ToolHandler
    readonly fleet_tdd_skip: ToolHandler
    readonly fleet_tdd_map: ToolHandler
    readonly fleet_tdd_revert: ToolHandler
    readonly fleet_heartbeat: ToolHandler
    readonly fleet_quota_wait: ToolHandler
    readonly fleet_unblock: ToolHandler
    readonly fleet_retry: ToolHandler
    readonly fleet_gc: ToolHandler
    readonly fleet_recover: ToolHandler
}

interface FleetToolQueryHandlers {
    readonly fleet_board: ToolHandler
    readonly fleet_status: ToolHandler
    readonly fleet_models: ToolHandler
    readonly fleet_context: ToolHandler
    readonly fleet_list: ToolHandler
    readonly fleet_show: ToolHandler
    readonly fleet_rules: ToolHandler
    readonly fleet_rule_show: ToolHandler
    readonly fleet_postmortems: ToolHandler
    readonly fleet_postmortem_show: ToolHandler
    readonly fleet_glossary: ToolHandler
    readonly fleet_glossary_show: ToolHandler
    readonly fleet_rules_review_status: ToolHandler
    readonly fleet_board_review_status: ToolHandler
    readonly fleet_sync_plan: ToolHandler
    readonly fleet_sync_status: ToolHandler
    readonly fleet_attachments: ToolHandler
    readonly fleet_open_attachment: ToolHandler
    readonly fleet_doctor: ToolHandler
    readonly fleet_quota: ToolHandler
    readonly fleet_stats: ToolHandler
}

/** Bind the command tool executors from the host handler factories. */
function fleetCommandHandlers(handlers: FleetToolHandlers): FleetToolCommandHandlers {
    const runTool = (name: string) => handlers.runTool(name, true)
    const runSyncTool = (name: string) => handlers.runSyncTool(name, true)
    return {
        fleet_init: runTool("fleet_init"),
        fleet_model_recover: runTool("fleet_model_recover"),
        fleet_loop_restart: handlers.runTool("fleet_loop_restart", false),
        fleet_tick: runTool("fleet_tick"),
        fleet_pause: runTool("fleet_pause"),
        fleet_resume: runTool("fleet_resume"),
        fleet_add: runTool("fleet_add"),
        fleet_claim_next: runTool("fleet_claim_next"),
        fleet_claim: runTool("fleet_claim"),
        fleet_checkpoint: runTool("fleet_checkpoint"),
        fleet_handoff: runTool("fleet_handoff"),
        fleet_submit: runTool("fleet_submit"),
        fleet_review: runTool("fleet_review"),
        fleet_verify: runTool("fleet_verify"),
        fleet_finish: runTool("fleet_finish"),
        fleet_deliver: runTool("fleet_deliver"),
        fleet_delivery: runTool("fleet_delivery"),
        fleet_delivery_review: runTool("fleet_delivery_review"),
        fleet_merge_pr: runTool("fleet_merge_pr"),
        fleet_integrate: runTool("fleet_integrate"),
        fleet_block: runTool("fleet_block"),
        fleet_cancel: runTool("fleet_cancel"),
        fleet_archive: runTool("fleet_archive"),
        fleet_restore: runTool("fleet_restore"),
        fleet_export: runTool("fleet_export"),
        fleet_import: runTool("fleet_import"),
        fleet_assume: runTool("fleet_assume"),
        fleet_rule_add: runTool("fleet_rule_add"),
        fleet_rule_update: runTool("fleet_rule_update"),
        fleet_rule_archive: runTool("fleet_rule_archive"),
        fleet_postmortem_add: runTool("fleet_postmortem_add"),
        fleet_postmortem_update: runTool("fleet_postmortem_update"),
        fleet_postmortem_close: runTool("fleet_postmortem_close"),
        fleet_term_add: runTool("fleet_term_add"),
        fleet_term_update: runTool("fleet_term_update"),
        fleet_term_archive: runTool("fleet_term_archive"),
        fleet_rules_review: runTool("fleet_rules_review"),
        fleet_rules_review_complete: runTool("fleet_rules_review_complete"),
        fleet_board_review: runTool("fleet_board_review"),
        fleet_board_review_complete: runTool("fleet_board_review_complete"),
        fleet_sync_enable: runSyncTool("fleet_sync_enable"),
        fleet_sync_now: runTool("fleet_sync_now"),
        fleet_sync_disable: runTool("fleet_sync_disable"),
        fleet_refine: runTool("fleet_refine"),
        fleet_dep: runTool("fleet_dep"),
        fleet_attach: runTool("fleet_attach"),
        fleet_attach_file: runTool("fleet_attach_file"),
        fleet_capture_attachment: runTool("fleet_capture_attachment"),
        fleet_spawn: runTool("fleet_spawn"),
        fleet_remove_attachment: runTool("fleet_remove_attachment"),
        fleet_red: runTool("fleet_red"),
        fleet_green: runTool("fleet_green"),
        fleet_tdd_skip: runTool("fleet_tdd_skip"),
        fleet_tdd_map: runTool("fleet_tdd_map"),
        fleet_tdd_revert: runTool("fleet_tdd_revert"),
        fleet_heartbeat: runTool("fleet_heartbeat"),
        fleet_quota_wait: runTool("fleet_quota_wait"),
        fleet_unblock: runTool("fleet_unblock"),
        fleet_retry: runTool("fleet_retry"),
        fleet_gc: runTool("fleet_gc"),
        fleet_recover: runTool("fleet_recover"),
    }
}

/** Bind the query tool executors from the host handler factories. */
function fleetQueryHandlers(handlers: FleetToolHandlers): FleetToolQueryHandlers {
    const runTool = (name: string) => handlers.runTool(name, false)
    const runSyncTool = (name: string) => handlers.runSyncTool(name, false)
    return {
        fleet_board: runTool("fleet_board"),
        fleet_status: runTool("fleet_status"),
        fleet_models: runTool("fleet_models"),
        fleet_context: runTool("fleet_context"),
        fleet_list: runTool("fleet_list"),
        fleet_show: runTool("fleet_show"),
        fleet_rules: runTool("fleet_rules"),
        fleet_rule_show: runTool("fleet_rule_show"),
        fleet_postmortems: runTool("fleet_postmortems"),
        fleet_postmortem_show: runTool("fleet_postmortem_show"),
        fleet_glossary: runTool("fleet_glossary"),
        fleet_glossary_show: runTool("fleet_glossary_show"),
        fleet_rules_review_status: runTool("fleet_rules_review_status"),
        fleet_board_review_status: runTool("fleet_board_review_status"),
        fleet_sync_plan: runSyncTool("fleet_sync_plan"),
        fleet_sync_status: runTool("fleet_sync_status"),
        fleet_attachments: runTool("fleet_attachments"),
        fleet_open_attachment: runTool("fleet_open_attachment"),
        fleet_doctor: runTool("fleet_doctor"),
        fleet_quota: runTool("fleet_quota"),
        fleet_stats: runTool("fleet_stats"),
    }
}

interface FleetToolDefinition {
    readonly name: string
    readonly description: string
    readonly input: ToolSchema
}

interface FleetAliasedToolDefinition {
    readonly description: string
    readonly input: ToolSchema
}

interface FleetToolRegistration {
    register(editor: ToolEditor): void
}

function commandTool(execute: ToolHandler, definition: FleetToolDefinition): FleetToolRegistration {
    return {
        register(editor) {
            editor.add({ ...definition, execute })
        },
    }
}

function queryTool(execute: ToolHandler, definition: FleetToolDefinition): FleetToolRegistration {
    return {
        register(editor) {
            editor.add({ ...definition, execute })
        },
    }
}

function commandRenamedTool(
    renamed: keyof typeof DEPRECATED_TOOL_ALIASES,
    definition: FleetAliasedToolDefinition,
    execute: ToolHandler,
): FleetToolRegistration {
    return {
        register(editor) {
            registerRenamedTool(editor, renamed, definition, execute)
        },
    }
}

function queryRenamedTool(
    renamed: keyof typeof DEPRECATED_TOOL_ALIASES,
    definition: FleetAliasedToolDefinition,
    execute: ToolHandler,
): FleetToolRegistration {
    return {
        register(editor) {
            registerRenamedTool(editor, renamed, definition, execute)
        },
    }
}

function commandPermanentTool(
    neutral: keyof typeof PERMANENT_TOOL_ALIASES,
    definition: FleetAliasedToolDefinition,
    execute: ToolHandler,
): FleetToolRegistration {
    return {
        register(editor) {
            registerPermanentTool(editor, neutral, definition, execute)
        },
    }
}

/** Ordered tool registration entries, each classified by command or query responsibility. */
function fleetToolEntries(
    commands: FleetToolCommandHandlers,
    queries: FleetToolQueryHandlers,
): readonly FleetToolRegistration[] {
    return [
        commandTool(commands.fleet_init, {
            name: "fleet_init",
            description: "Initialize the fleet board in the current git repository.",
            input: schema({
                base_branch: { type: "string" },
                wip: { type: "integer" },
                force: { type: "boolean" },
            }),
        }),

        queryTool(queries.fleet_board, {
            name: "fleet_board",
            description: "Render the fleet board as text, Markdown, or HTML.",
            input: schema({
                format: { type: "string", enum: ["text", "markdown", "html"] },
            }),
        }),

        queryTool(queries.fleet_status, {
            name: "fleet_status",
            description: "Read fleet counts, capacity, in-flight work, reviews, and whether a tick is needed.",
            input: schema({}),
        }),

        queryTool(queries.fleet_models, {
            name: "fleet_models",
            description:
                "Report the live loop session model, whether it matches the configured agent models, and the exact recovery step.",
            input: schema({}),
        }),

        commandTool(commands.fleet_model_recover, {
            name: "fleet_model_recover",
            description:
                "Apply the configured agent models and retarget or safely replace the live loop session without restarting the host.",
            input: schema({}),
        }),

        commandTool(commands.fleet_loop_restart, {
            name: "fleet_loop_restart",
            description:
                "Stop the Fleet loop and start a fresh one with empty context, even when its model already matches. Board state, checkpoints, leases, workers, and the pause marker are untouched; pass expected_session to replace only that session. To release a create left pending with no Fleet loop, restart the OpenCode host first, then pass release_pending_create with the reported id and confirm_host_restarted true; this releases the reservation and creates nothing.",
            input: schema({
                expected_session: { type: "string" },
                release_pending_create: { type: "string" },
                confirm_host_restarted: { type: "boolean" },
            }),
        }),

        commandTool(commands.fleet_tick, {
            name: "fleet_tick",
            description:
                "Resolve the current fleet tick before any board work. Without force, returns action paused with the reason while the marker exists; with force true, an operator-forced tick proceeds even while paused. On engine failure returns action error with the reason.",
            input: schema({ force: { type: "boolean" } }),
        }),

        commandTool(commands.fleet_pause, {
            name: "fleet_pause",
            description:
                "Pause automatic fleet ticks for this project. The pause marker is the only stop source; record why.",
            input: schema({ reason: { type: "string" } }),
        }),

        commandTool(commands.fleet_resume, {
            name: "fleet_resume",
            description: "Resume automatic fleet ticks by clearing the engine pause marker.",
            input: schema({}),
        }),

        queryTool(queries.fleet_context, {
            name: "fleet_context",
            description:
                "Read-only situational snapshot: board, branch/HEAD, git status, last commit author, diff stat, recent commits, and tracked files. Use this for status questions, foreign WIP, and empty boards.",
            input: schema({}),
        }),

        commandTool(commands.fleet_add, {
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
                    tags: { type: "array", items: { type: "string" } },
                    ready: { type: "boolean" },
                },
                ["title"],
            ),
        }),

        queryTool(queries.fleet_list, {
            name: "fleet_list",
            description: "List tasks, optionally filtered by status, readiness, or one tag.",
            input: schema({
                status: { type: "string" },
                tag: { type: "string" },
                ready: { type: "boolean" },
                limit: { type: "integer" },
                offset: { type: "integer" },
                include_archived: { type: "boolean" },
            }),
        }),

        queryTool(queries.fleet_show, {
            name: "fleet_show",
            description: "Show a task, including dependencies, reviews, attachments, and checkpoint when available.",
            input: schema({ id: { type: "string" }, reviews: { type: "boolean" } }, ["id"]),
        }),

        commandTool(commands.fleet_claim_next, {
            name: "fleet_claim_next",
            description: "Claim the highest-priority eligible ready task and create its worktree.",
            input: schema({ owner: { type: "string" } }),
        }),

        commandTool(commands.fleet_claim, {
            name: "fleet_claim",
            description: "Claim a specific ready task and create its worktree.",
            input: schema({ id: { type: "string" }, owner: { type: "string" } }, ["id"]),
        }),

        commandTool(commands.fleet_checkpoint, {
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
        }),

        commandTool(commands.fleet_handoff, {
            name: "fleet_handoff",
            description: "Return a task to ready with a checkpoint so another worker can continue it.",
            input: schema({ id: { type: "string" }, note: { type: "string" }, next: { type: "string" } }, [
                "id",
                "note",
                "next",
            ]),
        }),

        commandTool(commands.fleet_submit, {
            name: "fleet_submit",
            description: "Submit a committed task for review. The worktree must be clean and HEAD must be committed.",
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
        }),

        commandTool(commands.fleet_review, {
            name: "fleet_review",
            description: "Record an independent review. APPROVE_WITH_NOTES counts as approval; BLOCK reopens the task.",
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
        }),

        commandTool(commands.fleet_verify, {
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
        }),

        commandTool(commands.fleet_finish, {
            name: "fleet_finish",
            description: "Finish a reviewed task. Use degraded_review only when reviewers are genuinely unavailable.",
            input: schema(
                {
                    id: { type: "string" },
                    summary: { type: "string" },
                    degraded_review: { type: "string" },
                    force: { type: "boolean" },
                },
                ["id"],
            ),
        }),

        commandTool(commands.fleet_deliver, {
            name: "fleet_deliver",
            description:
                "Push a reviewed task branch and open or reuse its GitHub/GitLab pull request. delivery_body is the public explanation (why, what in behavior terms, limits/trade-offs); a file list, placeholder, or empty body is rejected. base_branch optionally targets the request at that branch instead of the stacked parent or configured base (for example the configured base after the parent was cancelled); it is stored and reused on reruns, and a blank value keeps the stored one.",
            input: schema(
                { id: { type: "string" }, delivery_body: { type: "string" }, base_branch: { type: "string" } },
                ["id"],
            ),
        }),

        commandRenamedTool(
            "fleet_delivery_refresh",
            {
                description:
                    "Refresh the task's PR/MR CI, review, and mergeability state. For a stacked child whose parent merged, also rebase the child's own commits onto the configured base, force-push its branch with a lease, and edit the request base; a merged or closed request or an unreviewed worktree head is refused without a push.",
                input: schema({ id: { type: "string" } }, ["id"]),
            },
            commands.fleet_delivery,
        ),

        commandTool(commands.fleet_delivery_review, {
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
        }),

        commandPermanentTool(
            "fleet_merge_change_request",
            {
                description: "Merge a green, fleet-reviewed, mergeable change request, then mark the task done.",
                input: schema({ id: { type: "string" } }, ["id"]),
            },
            commands.fleet_merge_pr,
        ),

        commandTool(commands.fleet_integrate, {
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
        }),

        commandTool(commands.fleet_block, {
            name: "fleet_block",
            description: "Block a task with a concrete reason.",
            input: schema({ id: { type: "string" }, reason: { type: "string" } }, ["id", "reason"]),
        }),

        commandTool(commands.fleet_cancel, {
            name: "fleet_cancel",
            description:
                "Cancel an obsolete or superseded task with a reason. Cancelled tasks are terminal and do not need attention.",
            input: schema({ id: { type: "string" }, reason: { type: "string" } }, ["id", "reason"]),
        }),

        commandTool(commands.fleet_archive, {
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
        }),

        commandTool(commands.fleet_restore, {
            name: "fleet_restore",
            description: "Restore an archived task to the active board.",
            input: schema({ id: { type: "string" }, actor: { type: "string" } }, ["id"]),
        }),

        commandTool(commands.fleet_export, {
            name: "fleet_export",
            description:
                "Export a portable archive of durable fleet state from any project layout. Set include_config to include .fleet/config.json with a warning that it may contain local model identifiers and machine paths.",
            input: schema({ archive: { type: "string" }, include_config: { type: "boolean" } }, ["archive"]),
        }),

        commandTool(commands.fleet_import, {
            name: "fleet_import",
            description:
                "Import a portable fleet archive into an empty fleet root, or replace a non-empty fleet only when replace is true. Set verify_only to report manifest, checksum, and attachment status without modifying the target. Validation must pass before any durable state is written; unrelated local config, sync, and loop state are preserved unless the archive includes it.",
            input: schema(
                {
                    archive: { type: "string" },
                    replace: { type: "boolean" },
                    verify_only: { type: "boolean" },
                },
                ["archive"],
            ),
        }),

        commandTool(commands.fleet_assume, {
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
        }),

        queryTool(queries.fleet_rules, {
            name: "fleet_rules",
            description:
                "List durable project rules and constraints for this repository. Use this before planning or reviewing work; empty scope means repo-wide.",
            input: schema({
                include_inactive: { type: "boolean" },
                touches: { type: "array", items: { type: "string" } },
            }),
        }),

        queryTool(queries.fleet_rule_show, {
            name: "fleet_rule_show",
            description: "Read one durable project rule by ID.",
            input: schema({ id: { type: "string" } }, ["id"]),
        }),

        commandTool(commands.fleet_rule_add, {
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
        }),

        commandTool(commands.fleet_rule_update, {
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
        }),

        commandTool(commands.fleet_rule_archive, {
            name: "fleet_rule_archive",
            description: "Archive a project rule that no longer applies. Prefer this over deleting history.",
            input: schema({ id: { type: "string" } }, ["id"]),
        }),

        queryTool(queries.fleet_postmortems, {
            name: "fleet_postmortems",
            description:
                "List bug post-mortems for this repository. Post-mortems turn major bugs into lasting rules, gates, or linked prevention tasks.",
            input: schema({ include_closed: { type: "boolean" } }),
        }),

        queryTool(queries.fleet_postmortem_show, {
            name: "fleet_postmortem_show",
            description: "Read one bug post-mortem by ID.",
            input: schema({ id: { type: "string" } }, ["id"]),
        }),

        commandTool(commands.fleet_postmortem_add, {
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
        }),

        commandTool(commands.fleet_postmortem_update, {
            name: "fleet_postmortem_update",
            description: "Update a bug post-mortem, including its prevention, linked rules, gate tasks, and status.",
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
        }),

        commandTool(commands.fleet_postmortem_close, {
            name: "fleet_postmortem_close",
            description: "Close a bug post-mortem after its rules and prevention tasks are recorded.",
            input: schema({ id: { type: "string" } }, ["id"]),
        }),

        queryTool(queries.fleet_glossary, {
            name: "fleet_glossary",
            description:
                "List the project's ubiquitous-language glossary: canonical terms, definitions, and aliases to avoid. Pass touches to get only global terms and terms scoped to those paths. Read-only.",
            input: schema({
                touches: { type: "array", items: { type: "string" } },
                include_archived: { type: "boolean" },
            }),
        }),

        queryTool(queries.fleet_glossary_show, {
            name: "fleet_glossary_show",
            description: "Read one glossary term by its canonical name. Read-only.",
            input: schema({ term: { type: "string" } }, ["term"]),
        }),

        commandTool(commands.fleet_term_add, {
            name: "fleet_term_add",
            description:
                "Add a canonical term to the project glossary. Aliases are the words the project avoids in favor of the term; a term or alias may not collide with another active term.",
            input: schema(
                {
                    term: { type: "string" },
                    definition: { type: "string" },
                    aliases: { type: "array", items: { type: "string" } },
                    scope: { type: "array", items: { type: "string" } },
                },
                ["term", "definition"],
            ),
        }),

        commandTool(commands.fleet_term_update, {
            name: "fleet_term_update",
            description:
                "Update a glossary term's definition, aliases to avoid, or scope paths. Set active to true to restore an archived term.",
            input: schema(
                {
                    term: { type: "string" },
                    definition: { type: "string" },
                    aliases: { type: "array", items: { type: "string" } },
                    scope: { type: "array", items: { type: "string" } },
                    active: { type: "boolean" },
                },
                ["term"],
            ),
        }),

        commandTool(commands.fleet_term_archive, {
            name: "fleet_term_archive",
            description: "Archive a glossary term that no longer applies. The term is kept for history, never deleted.",
            input: schema({ term: { type: "string" } }, ["term"]),
        }),

        commandTool(commands.fleet_rules_review, {
            name: "fleet_rules_review",
            description:
                "Create or reuse the periodic project-rules review task. Use when rules are due for cleanup and contradiction checks.",
            input: schema({
                interval_days: { type: "integer" },
            }),
        }),

        queryTool(queries.fleet_rules_review_status, {
            name: "fleet_rules_review_status",
            description:
                "Read whether the project rule book is due for periodic review and which board task owns the review.",
            input: schema({}),
        }),

        commandTool(commands.fleet_rules_review_complete, {
            name: "fleet_rules_review_complete",
            description:
                "Mark the periodic rules review complete and schedule the next one. Call only after duplicates, stale rules, and contradictions are resolved.",
            input: schema({
                interval_days: { type: "integer" },
            }),
        }),

        commandRenamedTool(
            "fleet_hygiene_pass",
            {
                description: "Create or reuse the periodic hygiene pass task. Use when a hygiene pass is due.",
                input: schema({ interval_days: { type: "integer" } }),
            },
            commands.fleet_board_review,
        ),

        queryRenamedTool(
            "fleet_hygiene_pass_status",
            {
                description:
                    "Read whether the fleet board is due for its periodic hygiene pass and which task owns it.",
                input: schema({}),
            },
            queries.fleet_board_review_status,
        ),

        commandRenamedTool(
            "fleet_hygiene_pass_complete",
            {
                description:
                    "Mark the periodic hygiene pass complete and schedule the next one. Call only after task columns and metadata are clean.",
                input: schema({ interval_days: { type: "integer" } }),
            },
            commands.fleet_board_review_complete,
        ),

        queryTool(queries.fleet_sync_plan, {
            name: "fleet_sync_plan",
            description:
                "Dry-run GitHub/GitLab board sync. Discovers the board, snapshots it, and reports import/export/conflict actions without writing anything.",
            input: syncSchema(),
        }),

        commandTool(commands.fleet_sync_enable, {
            name: "fleet_sync_enable",
            description:
                "Enable opt-in board sync after the user explicitly confirms the dry-run plan. Never call without user confirmation.",
            input: syncSchema(["confirmed"]),
        }),

        queryTool(queries.fleet_sync_status, {
            name: "fleet_sync_status",
            description: "Read opt-in board sync configuration, links, last run, and conflict count.",
            input: schema({}),
        }),

        commandTool(commands.fleet_sync_now, {
            name: "fleet_sync_now",
            description: "Run one safe board sync reconciliation using the saved opt-in configuration.",
            input: schema({ dry_run: { type: "boolean" } }),
        }),

        commandTool(commands.fleet_sync_disable, {
            name: "fleet_sync_disable",
            description: "Disable board sync without deleting links or remote data.",
            input: schema({}),
        }),

        commandTool(commands.fleet_refine, {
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
                    tags: { type: "array", items: { type: "string" } },
                    ready: { type: "boolean" },
                },
                ["id"],
            ),
        }),

        commandTool(commands.fleet_dep, {
            name: "fleet_dep",
            description: "Add a dependency edge between two tasks.",
            input: schema({ id: { type: "string" }, depends_on: { type: "string" } }, ["id", "depends_on"]),
        }),

        commandRenamedTool(
            "fleet_bind_session",
            {
                description: "Attach the OpenCode session ID that is executing a claimed task.",
                input: schema({ id: { type: "string" }, session: { type: "string" } }, ["id", "session"]),
            },
            commands.fleet_attach,
        ),

        commandTool(commands.fleet_attach_file, {
            name: "fleet_attach_file",
            description:
                "Attach a file to a task. Provide exactly one of path (a file inside the task worktree, absolute or worktree-relative; preferred for screenshots), content (base64), or receipt_id (the published identifier of a signed VM run receipt). file_name or label names a direct file attachment and with path defaults to the file name; media_type is required for content or path. With receipt_id only id and receipt_id are accepted; file_name, label, media_type, path, and content are rejected, and the engine reads the receipt files from its host-configured receipt root and pin. Bytes are size-capped, hashed, stored locally in the board and never uploaded to a remote.",
            input: schema(
                {
                    id: { type: "string" },
                    file_name: { type: "string" },
                    label: { type: "string" },
                    media_type: { type: "string" },
                    content: { type: "string" },
                    path: { type: "string" },
                    receipt_id: { type: "string" },
                },
                ["id"],
            ),
        }),

        commandTool(commands.fleet_capture_attachment, {
            name: "fleet_capture_attachment",
            description:
                "Capture a pasted or attached file from the current OpenCode session's user messages and attach it to a task through the board attachment command. Matches an optional filename or mention (for example @pasted-image-1.png or [Image 1]); omits the reference to use the most recent file. Only embedded bytes from approved session attachments are read, never arbitrary filesystem paths. Missing, expired, or path-only attachments return a clear error without blocking other work.",
            input: schema({ id: { type: "string" }, reference: { type: "string" } }, ["id"]),
        }),

        commandTool(commands.fleet_spawn, {
            name: "fleet_spawn",
            description:
                "Start a task-bound agent in its assigned worktree. Resolves the worktree from the board, creates a child of the caller, moves it to the verified linked checkout, reads it back, binds a worker, prompts, and blocks until the child finishes before returning the reply.",
            input: schema(
                {
                    id: { type: "string" },
                    role: { type: "string", enum: [...SPAWN_ROLES] },
                    slot: { type: "string" },
                    brief: { type: "string" },
                    model: { type: "string" },
                },
                ["id", "role", "slot", "brief"],
            ),
        }),

        queryTool(queries.fleet_attachments, {
            name: "fleet_attachments",
            description: "List a task's attachment metadata and count.",
            input: schema({ id: { type: "string" } }, ["id"]),
        }),

        queryTool(queries.fleet_open_attachment, {
            name: "fleet_open_attachment",
            description: "Open one task attachment and return its metadata with base64-encoded bytes.",
            input: schema({ id: { type: "string" }, attachment_id: { type: "string" } }, ["id", "attachment_id"]),
        }),

        commandTool(commands.fleet_remove_attachment, {
            name: "fleet_remove_attachment",
            description: "Remove one task attachment and its stored bytes.",
            input: schema({ id: { type: "string" }, attachment_id: { type: "string" } }, ["id", "attachment_id"]),
        }),

        commandTool(commands.fleet_red, {
            name: "fleet_red",
            description:
                "Record the RED result of test-first work: the test command you ran, the failing test names, and why they fail. The engine stores the claim and records the worktree head; it does not run the command.",
            input: schema(
                {
                    id: { type: "string" },
                    command: { type: "string" },
                    tests: { type: "array", items: { type: "string" } },
                    reason: { type: "string" },
                },
                ["id", "command", "tests"],
            ),
        }),

        commandTool(commands.fleet_green, {
            name: "fleet_green",
            description:
                "Record the GREEN result of test-first work: the same test command now passing. The engine stores the claim and records the worktree head; it does not run the command.",
            input: schema(
                {
                    id: { type: "string" },
                    command: { type: "string" },
                    tests: { type: "array", items: { type: "string" } },
                    reason: { type: "string" },
                },
                ["id", "command"],
            ),
        }),

        commandTool(commands.fleet_tdd_skip, {
            name: "fleet_tdd_skip",
            description:
                "Record that a task has no testable behavior, with the reason, instead of a red and green result.",
            input: schema(
                {
                    id: { type: "string" },
                    reason: { type: "string" },
                },
                ["id", "reason"],
            ),
        }),

        commandTool(commands.fleet_tdd_map, {
            name: "fleet_tdd_map",
            description:
                "Record the acceptance-to-test mapping for one acceptance criterion: put the criterion text (or its 1-based number) in reason and the proving test names in tests. Record one per criterion; the engine stores the claim and does not run the tests.",
            input: schema(
                {
                    id: { type: "string" },
                    tests: { type: "array", items: { type: "string" } },
                    reason: { type: "string" },
                },
                ["id", "tests", "reason"],
            ),
        }),

        commandTool(commands.fleet_tdd_revert, {
            name: "fleet_tdd_revert",
            description:
                "Record the revert-fails check: the test command you ran with the production change reverted, and the mapped tests that failed. The engine stores the claim and the worktree head of the reverted state; it does not run the command. Never commit the revert.",
            input: schema(
                {
                    id: { type: "string" },
                    command: { type: "string" },
                    tests: { type: "array", items: { type: "string" } },
                    reason: { type: "string" },
                },
                ["id", "command", "tests"],
            ),
        }),

        commandTool(commands.fleet_heartbeat, {
            name: "fleet_heartbeat",
            description: "Extend a task lease while a worker is still active.",
            input: schema({ id: { type: "string" }, minutes: { type: "integer" } }, ["id"]),
        }),

        commandTool(commands.fleet_quota_wait, {
            name: "fleet_quota_wait",
            description:
                "Mark a ready or review task as waiting for quota after every configured fallback is exhausted. The task keeps its lane; a later fleet_recover resumes it when a model is available. Never use fleet_block for quota.",
            input: schema(
                {
                    id: { type: "string" },
                    role: { type: "string" },
                    stage: { type: "string", enum: ["ready", "review"] },
                    reason: { type: "string" },
                },
                ["id", "role", "stage"],
            ),
        }),

        commandTool(commands.fleet_unblock, {
            name: "fleet_unblock",
            description: "Return a blocked task to ready.",
            input: schema({ id: { type: "string" } }, ["id"]),
        }),

        commandTool(commands.fleet_retry, {
            name: "fleet_retry",
            description: "Schedule another attempt for a blocked or failed task.",
            input: schema({ id: { type: "string" } }, ["id"]),
        }),

        commandTool(commands.fleet_gc, {
            name: "fleet_gc",
            description: "Remove integrated task worktrees and branches.",
            input: schema({ force: { type: "boolean" }, dry_run: { type: "boolean" } }),
        }),

        queryTool(queries.fleet_doctor, {
            name: "fleet_doctor",
            description: "Check git, board, engine, and capacity health.",
            input: schema({}),
        }),

        queryTool(queries.fleet_quota, {
            name: "fleet_quota",
            description:
                "Probe reviewer quota and select fallback reviewers. Never blocks when smart models are exhausted.",
            input: schema({
                for_review: { type: "integer" },
                refresh: { type: "boolean" },
                max_age: { type: "integer" },
                task: { type: "string" },
                role: { type: "string" },
                diff_lines: { type: "integer" },
            }),
        }),

        queryTool(queries.fleet_stats, {
            name: "fleet_stats",
            description: "Read throughput, cycle time, review block rate, blocked reasons, and assumptions.",
            input: schema({}),
        }),

        commandRenamedTool(
            "fleet_recover_leases",
            {
                description: "Recover expired leases and return them to ready or block after the retry limit.",
                input: schema({}),
            },
            commands.fleet_recover,
        ),
    ]
}

function registerFleetTools(editor: ToolEditor, handlers: FleetToolHandlers): void {
    editor.namespace({
        name: "fleet",
        description: "Durable kanban board for the OpenCode fleet",
    })
    const commands = fleetCommandHandlers(handlers)
    const queries = fleetQueryHandlers(handlers)
    for (const entry of fleetToolEntries(commands, queries)) {
        entry.register(editor)
    }
}

function pausedMessage(reason?: string | null): string {
    return reason ? `fleet auto-ticks are paused: ${reason}` : "fleet auto-ticks are paused"
}

function releaseRequestOf(input: unknown): LoopReleaseRequest {
    const { release_pending_create: pending, confirm_host_restarted: restarted } = input as JsonObject
    return {
        ...(typeof pending === "string" ? { pendingCreate: pending } : {}),
        hostRestarted: restarted === true,
    }
}

/** Loop-model drift as reported beside a status read. */
function modelNotice(loopModel: LoopModelStatus): JsonObject {
    return {
        loop_model: {
            state: loopModel.state,
            matches: false,
            next_step: loopModel.next_step,
            ...(loopModel.error === undefined ? {} : { error: loopModel.error }),
        },
    }
}

/** Discovery beside a status read, omitted for an absent or normally tracked Fleet loop. */
function discoveryNotice(discovery: LoopDiscoveryResult): JsonObject {
    if (discovery.state === "none" || (discovery.state === "found" && discovery.source === "tracked")) return {}
    return {
        loop_discovery: {
            state: discovery.state,
            sessions: discovery.sessions,
            ...(discovery.session ? { session: discovery.session } : {}),
            ...(discovery.source ? { source: discovery.source } : {}),
            ...(discovery.error === undefined ? {} : { error: discovery.error }),
        },
    }
}

function maintenanceBackoffMs(failures: number): number {
    return Math.min(POLL_MS * 2 ** Math.max(0, failures - 1), MAINTENANCE_BACKOFF_MAX_MS)
}

/** Parse the engine's recover reply; anything that is not a list of tasks is empty. */
function parseRecovered(content: string | undefined): RecoveredOwner[] {
    try {
        const parsed: unknown = JSON.parse(content ?? "")
        return Array.isArray(parsed) ? (parsed as RecoveredOwner[]) : []
    } catch {
        return []
    }
}

function isAlreadyExists(error: unknown): boolean {
    return (error as { code?: string }).code === "EEXIST"
}

function isNotFound(error: unknown): boolean {
    return (error as { code?: string }).code === "ENOENT"
}

/**
 * File-backed compaction lease under `.fleet/loop` so every plugin instance
 * serving the same root agrees on who may compact a loop. Acquisition is an
 * atomic exclusive create that records its owner. An existing lease is
 * inspected before it is touched: a lease younger than the timeout, including
 * an empty or unreadable one, is left alone, so a live holder never loses its
 * file. Only a confirmed-stale lease is captured, under a name unique to the
 * attempt, and the captured file is checked again; a lease that was replaced
 * by a live one in the meantime is restored with a hard link, so it can never
 * overwrite a newer holder and a captured stale lease is cleaned up. Release
 * captures the file the same way, deletes it only while it still names the
 * caller, restores a record that is not the caller's, and treats a vanished
 * lease as already released. A failed release is reported and leaves the lease
 * to age out instead of blocking the root forever.
 */
export function createFileMaintenanceLease(
    filesystem: PluginFilesystem,
    clock: EngineClock,
    warn: (line: string) => void,
): MaintenanceLease {
    const warned = new Map<string, string>()
    const pathFor = (projectRoot: string) => filesystem.join(projectRoot, ".fleet", "loop", "maintenance.lock")
    const warnLine = (line: string) => {
        warn(scrubSessionIds(line))
    }
    const warnOnce = (projectRoot: string, error: unknown) => {
        const text = message(error)
        if (warned.get(projectRoot) === text) {
            return
        }
        warned.set(projectRoot, text)
        warnLine(`[oc-fleet] cannot use the loop maintenance lease; paused compaction may overlap: ${text}`)
    }
    // Put a captured record back under the lease path unless a concurrent
    // holder already recreated it, then drop our captured name.
    const restore = (captured: string, path: string) => {
        try {
            filesystem.link(captured, path)
        } catch {
            // A newer holder owns the path now; never overwrite it.
        }
        filesystem.unlink(captured)
    }
    return {
        tryAcquire(projectRoot, owner) {
            const path = pathFor(projectRoot)
            const claim = `${path}.claim.${owner}`
            try {
                filesystem.mkdir(filesystem.dirname(path))
                try {
                    filesystem.writeNew(path, JSON.stringify({ owner }))
                    return true
                } catch (error) {
                    if (!isAlreadyExists(error)) {
                        throw error
                    }
                }
                const leaseMtime = filesystem.stat(path).mtimeMs
                if (clock.now() - leaseMtime < MAINTENANCE_LEASE_MS) {
                    return false
                }
                filesystem.rename(path, claim)
                if (clock.now() - filesystem.stat(claim).mtimeMs < MAINTENANCE_LEASE_MS) {
                    restore(claim, path)
                    return false
                }
                filesystem.remove(claim)
            } catch (error) {
                if (!isNotFound(error)) {
                    warnOnce(projectRoot, error)
                }
            }
            return false
        },
        release(projectRoot, owner) {
            const path = pathFor(projectRoot)
            const captured = `${path}.release.${owner}`
            try {
                filesystem.rename(path, captured)
            } catch (error) {
                // A missing lease was already released or reclaimed.
                if (!isNotFound(error)) {
                    warnLine(`[oc-fleet] cannot release the loop maintenance lease: ${message(error)}`)
                }
                return
            }
            let owned = false
            try {
                const record = JSON.parse(filesystem.read(captured)) as { owner?: unknown }
                owned = record.owner === owner
            } catch (error) {
                warnLine(`[oc-fleet] cannot release the loop maintenance lease: ${message(error)}`)
            }
            try {
                if (owned) {
                    filesystem.remove(captured)
                } else {
                    restore(captured, path)
                }
            } catch (error) {
                warnLine(`[oc-fleet] cannot release the loop maintenance lease: ${message(error)}`)
            }
        },
    }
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

/** Error text for log lines with any echoed raw session id replaced by its reference. */
function logMessage(error: unknown, ...ids: readonly string[]): string {
    return redactSessionIds(message(error), ...ids)
}
