import { NET_WHITESPACE, evaluateConfig, type AgentModelBinding } from "./config-acceptance.ts"
import type { SessionModel } from "./ports.ts"

/** The prompt text that represents an automatic fleet tick. */
export const TICK_PROMPT = "fleet tick"
/** The prompt text for an explicit operator-forced tick. */
export const FORCE_TICK_PROMPT = "fleet tick (forced)"
export const LOOP_AGENT = "fleet-loop"
export const LOOP_TITLE = "Fleet loop · background"
export const LOOP_MODEL_MARKER_KEY = "fleet-loop-model"
export const LOOP_ROUTING_MARKER_KEY = "fleet-agent-routing"

/** The project-relative configuration file that owns agent model routing. */
export const FLEET_CONFIG_PATH = ".fleet/config.json"

/** Roles the plugin routes from `agent_models`; reviewers use `review_models`. */
export const AGENT_MODEL_ROLES = ["fleet", "fleet-loop", "worker", "verifier", "scout"] as const
export type AgentModelRole = (typeof AGENT_MODEL_ROLES)[number]
export type AgentModelRouting = Readonly<Record<AgentModelRole, SessionModel>>

/** Installed agent ids that receive each configured role model. */
export const AGENT_MODEL_IDS: Readonly<Record<AgentModelRole, string>> = {
    fleet: "fleet",
    "fleet-loop": "fleet-loop",
    worker: "fleet-worker",
    verifier: "fleet-verifier",
    scout: "fleet-scout",
}

export const loopSessionKey = (projectRoot: string) => `fleet-loop-session:${projectRoot}`
export const loopParentKey = (projectRoot: string) => `fleet-loop-parent:${projectRoot}`
export const loopModelMarkerKey = (projectRoot: string) => `${LOOP_MODEL_MARKER_KEY}:${projectRoot}`
export const loopRoutingMarkerKey = (projectRoot: string) => `${LOOP_ROUTING_MARKER_KEY}:${projectRoot}`

export interface LoopSessionIdentity {
    readonly id: string
    readonly agent?: string | null
    readonly title?: string | null
}

export interface LoopParentCandidate {
    readonly id: string
    readonly parentID?: string | null
    readonly agent?: string | null
    readonly title?: string | null
    readonly location?: {
        readonly directory?: string | null
    } | null
    readonly time?: {
        readonly archived?: number
        readonly updated?: number
    }
}

export interface LoopParentScope {
    /** Only accept a parent session created in this project root. */
    readonly projectRoot?: string
    /** Loop session ids already known to the caller; never valid as parents. */
    readonly loopIDs?: readonly string[]
}

/**
 * A loop parent must be a live root foreground fleet agent session. Reject archived and child
 * sessions, loop sessions (including sessions created as the `fleet` agent
 * under the loop title), known loop ids, and sessions from other
 * project roots so a tick can never nest the loop under itself, another loop,
 * or a worker child.
 */
export function isLoopParentEligible(session: LoopParentCandidate, scope: LoopParentScope = {}): boolean {
    if (session.parentID) {
        return false
    }
    if (session.time?.archived) {
        return false
    }
    if (session.agent !== "fleet") {
        return false
    }
    if (session.title === LOOP_TITLE) {
        return false
    }
    if (scope.loopIDs?.includes(session.id)) {
        return false
    }
    if (scope.projectRoot !== undefined && session.location?.directory !== scope.projectRoot) {
        return false
    }
    return true
}

/**
 * Pick the root foreground fleet agent session that should own the Fleet loop.
 * Returns the most recently active eligible candidate, or `undefined` when no
 * root foreground fleet agent session exists. The caller must fail in that case instead of
 * attaching the loop to an unrelated session or creating a top-level loop.
 */
export function selectLoopParent(
    sessions: readonly LoopParentCandidate[],
    loopIDs: readonly string[] = [],
): string | undefined {
    const candidates = sessions.filter((session) => isLoopParentEligible(session, { loopIDs }))
    let selected: LoopParentCandidate | undefined
    for (const session of candidates) {
        if (!selected || (session.time?.updated ?? 0) > (selected.time?.updated ?? 0)) {
            selected = session
        }
    }
    return selected?.id
}

/**
 * Resolve the session that must own the Fleet loop. An explicit parent is
 * used only after the caller has validated it; otherwise the loop attaches to
 * the root orchestrator found by the caller. `undefined` means no owner exists,
 * so the caller must fail instead of creating a top-level loop session.
 */
export function pickLoopParent(
    explicitParent: string | undefined,
    orchestrator: string | undefined,
): string | undefined {
    if (explicitParent) {
        return explicitParent
    }
    if (orchestrator) {
        return orchestrator
    }
    return undefined
}

export interface LoopArchiveOps {
    archive(input: { sessionID: string }): Promise<void>
}

/**
 * A short, stable correlation reference for a session id. Log text must carry this
 * instead of the raw id so lines can be correlated without exposing the identifier.
 * It is a pure, non-cryptographic 48-bit digest (two seeded FNV-1a lanes) because this
 * module stays free of runtime imports; it blurs correlation on collision, never security.
 */
export const sessionRef = (sessionID: string): string => {
    let high = 0x811c9dc5
    let low = 0x01000193
    for (let index = 0; index < sessionID.length; index += 1) {
        const unit = sessionID.charCodeAt(index)
        high = Math.imul(high ^ unit, 0x01000193)
        low = Math.imul(low ^ unit, 0x85ebca6b)
    }
    const lane = (value: number): string => (value >>> 0).toString(16).padStart(8, "0")
    return `${lane(high)}${lane(low)}`.slice(0, 12)
}

const describeError = (error: unknown): string => {
    if (error instanceof Error) {
        return error.message
    }
    if (typeof error === "object" && error !== null && "message" in error) {
        return String(error.message)
    }
    return String(error)
}

/** Replaces every occurrence of the given raw session ids in text with their log reference. */
export const redactSessionIds = (text: string, ...ids: readonly string[]): string =>
    ids.reduce((result, id) => (id ? result.split(id).join(sessionRef(id)) : result), text)

/** Replace every session id token in free text with its stable reference. */
export const scrubSessionIds = (text: string): string =>
    text.replace(/(?<![A-Za-z0-9])ses_[A-Za-z0-9_-]+/g, (token) => sessionRef(token))

/** Error text safe for log lines: any echoed raw session id is replaced by its reference. */
const logText = (error: unknown, ...ids: readonly string[]): string => redactSessionIds(describeError(error), ...ids)

/** A clear, user-actionable configuration failure instead of a silent host default. */
function configError(detail: string): Error {
    return new Error(`Fleet config ${FLEET_CONFIG_PATH} ${detail}`)
}

/**
 * Parse one configured model reference. Local configuration uses
 * `provider/model` with an optional `#variant` suffix; the model id may itself
 * contain slashes, so only the first slash separates the provider.
 */
export function parseAgentModel(role: AgentModelRole, value: unknown): SessionModel {
    const field = `agent_models["${role}"]`
    if (typeof value !== "string" || value.length === 0 || allNetWhitespace(value)) {
        throw configError(`is missing ${field}; set it to a provider/model reference.`)
    }
    const raw = value
    if (NET_WHITESPACE.test(raw)) {
        throw configError(`${field} must not contain whitespace; use provider/model.`)
    }
    const hash = raw.indexOf("#")
    const spec = hash === -1 ? raw : raw.slice(0, hash)
    const variant = hash === -1 ? undefined : raw.slice(hash + 1)
    if (variant?.length === 0) {
        throw configError(`${field} has an empty variant; use provider/model#variant.`)
    }
    const slash = spec.indexOf("/")
    if (slash <= 0 || slash === spec.length - 1) {
        throw configError(`${field} must be a provider/model reference.`)
    }
    const model = { providerID: spec.slice(0, slash), id: spec.slice(slash + 1) }
    return variant === undefined ? model : { ...model, variant }
}

function allNetWhitespace(value: string): boolean {
    for (const ch of value) {
        if (!NET_WHITESPACE.test(ch)) return false
    }
    return true
}

/**
 * Resolve every fleet agent model from the raw `.fleet/config.json` text. All
 * five agent roles are required: silently falling back to the host default
 * would route the fleet onto an unconfigured model.
 */
export function resolveAgentModels(configText: string | undefined): AgentModelRouting {
    if (configText === undefined) {
        throw configError(
            "is missing; create it from config/fleet.example.json and set agent_models for " +
                "fleet, fleet-loop, worker, verifier, and scout.",
        )
    }
    const decision = evaluateConfig(configText)
    if (!decision.accepted) {
        throw rejectedConfigError()
    }
    return routingFromBinding(decision.agentModels)
}

/** The failure for config text the engine would reject. */
export function rejectedConfigError(): Error {
    return configError("is not valid JSON or is not accepted by the engine; fix it to apply the change.")
}

/** Resolve routing from the engine-equivalent binding of the agent_models section. */
export function routingFromBinding(binding: AgentModelBinding | undefined): AgentModelRouting {
    if (binding === undefined) {
        throw configError("is missing the agent_models section; set fleet, fleet-loop, worker, verifier, and scout.")
    }
    const routing = {} as Record<AgentModelRole, SessionModel>
    for (const role of AGENT_MODEL_ROLES) {
        routing[role] = parseAgentModel(role, binding[role])
    }
    return routing
}

/** The narrow agent editor the server uses to apply configured models. */
export interface AgentModelTarget {
    model?: SessionModel | null
}

export interface AgentModelEditor {
    update(id: string, update: (agent: AgentModelTarget) => void): void
}

/** Apply each configured role model to its installed agent definition. */
export function applyAgentModels(editor: AgentModelEditor, routing: AgentModelRouting): void {
    for (const role of AGENT_MODEL_ROLES) {
        editor.update(AGENT_MODEL_IDS[role], (agent) => {
            agent.model = routing[role]
        })
    }
}

/**
 * Stable fingerprint of every configured agent role. The loop model alone is
 * not enough: a worker, verifier, or scout change leaves those transforms
 * stale even while the live loop already runs the configured model.
 */
export function routingFingerprint(routing: AgentModelRouting): string {
    return JSON.stringify(
        AGENT_MODEL_ROLES.map((role) => {
            const model = routing[role]
            return [role, model.providerID, model.id, model.variant ?? null]
        }),
    )
}

/**
 * A freshly created loop session must come back as a child session. Archive
 * the accidental top-level session and return the error the caller must throw.
 * An archive failure is reported with the session id alongside the original
 * refusal instead of replacing or hiding it.
 */
export async function refuseParentlessLoopSession(sessionID: string, ops: LoopArchiveOps): Promise<Error> {
    const refusal =
        `OpenCode created the loop session ${sessionID} without a parent; ` +
        "refusing to run a top-level loop session."
    try {
        await ops.archive({ sessionID })
        return new Error(refusal)
    } catch (error) {
        return new Error(`${refusal} Archiving session ${sessionID} failed: ${describeError(error)}.`, {
            cause: error,
        })
    }
}

/**
 * Replacing a live loop session requires archiving it first. Surface a failed
 * archive with the session id so the caller aborts before creating a
 * replacement and the still-running orphan stays identifiable.
 */
export function loopSessionArchiveFailure(sessionID: string, error: unknown): Error {
    return new Error(`Loop session ${sessionID} cannot be archived; refusing to replace it: ${describeError(error)}.`, {
        cause: error,
    })
}

export interface LoopSessionInfo {
    readonly id: string
    readonly parentID?: string | null
    readonly agent?: string | null
    readonly title?: string | null
    readonly model?: SessionModel | null
    readonly location?: {
        readonly directory?: string | null
    } | null
}

export interface LoopSessionCreateInput {
    readonly title: string
    readonly agent: string
    readonly parentID: string
    readonly model: SessionModel
}

export type LoopSessionCreated = LoopSessionInfo

/** A held single-owner loop lease; releasing it lets the next caller create or replace the loop. */
export interface LoopLeaseHandle {
    /** Opaque acquisition token of the live lease holder, passed to fenced engine commands. */
    readonly owner: string
    /**
     * Stop renewing and give the lease up. The port renews a live holder on its
     * own schedule; a holder that crashes stops renewing and lapses.
     */
    release(): Promise<void>
}

/**
 * Port to the engine-owned single-owner loop lease. Only the holder may create
 * or replace the loop session, so concurrent tick admission, restart, model
 * recovery, and watchdog or refresh replacement cannot each start one.
 */
export interface LoopLeasePort {
    /** The lease handle, or undefined when another live owner holds the lease. */
    acquire(projectRoot: string): Promise<LoopLeaseHandle | undefined>
}

/** Thrown when another operation holds the loop lease, so no session may be created now. */
export class LoopLeaseHeldError extends Error {
    constructor() {
        super(
            "Another Fleet loop operation holds the loop lease; no loop session was created. " +
                "Retry once it finishes (run fleet_models to check the result).",
        )
        this.name = "LoopLeaseHeldError"
    }
}

/**
 * Run `run` while holding the loop lease and release it afterwards even when
 * `run` throws. When the lease is held elsewhere, `run` never starts and
 * `whenHeld` supplies the result.
 */
export async function withLoopLease<T>(
    projectRoot: string,
    lease: LoopLeasePort,
    whenHeld: () => T | Promise<T>,
    run: (handle: LoopLeaseHandle) => Promise<T>,
): Promise<T> {
    const handle = await lease.acquire(projectRoot)
    if (!handle) return whenHeld()
    try {
        return await run(handle)
    } finally {
        await handle.release()
    }
}

/** A journaled request to retire one stale loop session; replays and the acknowledgement carry the same id. */
export interface QuotaStopIntent {
    readonly id: string
    readonly session: string
}

/** The engine's persisted view of the quota stop journal at one generation. */
export interface QuotaStopView {
    readonly generation: number
    readonly intent?: QuotaStopIntent | null
}

/**
 * Port to the engine-owned quota stop journal. The engine persists the intent
 * before any host effect and treats a repeated acknowledgement as idempotent.
 * The plugin keeps no authoritative copy.
 */
export interface QuotaStopPort {
    newId(): string
    read(projectRoot: string): Promise<QuotaStopView>
    record(projectRoot: string, input: { generation: number; id: string; session: string }): Promise<{ action: string }>
    ack(projectRoot: string, input: { generation: number; id: string }): Promise<{ action: string }>
}

/** Build the journal port over the engine RPC; the engine owns persistence and idempotence. */
export function createQuotaStopPort(
    call: <T>(method: string, params: Record<string, unknown>, projectRoot: string) => Promise<T>,
    newId: () => string,
): QuotaStopPort {
    return {
        newId,
        read: async (projectRoot) => {
            const reply = await call<{
                generation: number
                quota_stop?: QuotaStopIntent | null
            }>("loop_candidate_read", {}, projectRoot)
            return { generation: reply.generation, intent: reply.quota_stop }
        },
        record: (projectRoot, input) => call("loop_quota_stop_record", input, projectRoot),
        ack: (projectRoot, input) => call("loop_quota_stop_ack", input, projectRoot),
    }
}

export type QuotaStopAction =
    "none" | "retired" | "dropped" | "busy" | "journal_unavailable" | "lookup_failed" | "retire_failed" | "ack_pending"

export interface QuotaStopResult {
    readonly action: QuotaStopAction
    readonly id?: string
    readonly session?: string
    readonly error?: string
}

/** Ports the quota stop delivery and replay need. */
export type QuotaStopDeps = LoopSessionLookupDeps & {
    readonly lease: LoopLeasePort
    readonly quotaStop: QuotaStopPort
    /**
     * Look up one named session. Undefined means the host reports it gone or
     * archived; any other lookup failure must throw.
     */
    targetSession(sessionID: string): Promise<LoopSessionInfo | undefined>
    retireSession(projectRoot: string, sessionID: string): Promise<void>
    logError(message: string): void
}

/**
 * Replay the journaled intent, if any. Only the session the intent names can be
 * retired, whether or not it is still tracked. It must belong to this project;
 * a session that is gone, archived, or foreign is dropped without a host
 * change. A failed lookup or retirement leaves the intent pending. After a
 * retirement or drop the journal is read again so the acknowledgement uses the
 * generation the lifecycle commands advanced to, and an intent another path
 * already cleared is settled without acknowledging. A failed acknowledgement
 * leaves the intent pending for the next replay.
 */
async function replayQuotaStopLeased(projectRoot: string, deps: QuotaStopDeps): Promise<QuotaStopResult> {
    let view: QuotaStopView
    try {
        view = await deps.quotaStop.read(projectRoot)
    } catch (error) {
        return { action: "journal_unavailable", error: logText(error) }
    }
    if (!view.intent) return { action: "none" }
    const { id, session } = view.intent
    let target: LoopSessionInfo | undefined
    try {
        target = await deps.targetSession(session)
    } catch (error) {
        return { action: "lookup_failed", id, session, error: logText(error, session) }
    }
    const owned = target?.location?.directory === projectRoot
    const outcome: QuotaStopAction = owned ? "retired" : "dropped"
    if (outcome === "dropped") {
        deps.logError(
            `[oc-fleet] quota stop ${sessionRef(id)} dropped without retiring ${sessionRef(session)}: ` +
                "no such session in this project",
        )
    }
    if (outcome === "retired") {
        try {
            await deps.retireSession(projectRoot, session)
        } catch (error) {
            deps.logError(
                `[oc-fleet] quota stop ${sessionRef(id)} could not retire ${sessionRef(session)}: ${logText(error, session)}`,
            )
            return { action: "retire_failed", id, session, error: logText(error, session) }
        }
    }
    try {
        const fresh = await deps.quotaStop.read(projectRoot)
        if (fresh.intent?.id !== id) return { action: outcome, id, session }
        const reply = await deps.quotaStop.ack(projectRoot, { generation: fresh.generation, id })
        if (reply.action !== "acked" && reply.action !== "none") return { action: "ack_pending", id, session }
    } catch (error) {
        deps.logError(`[oc-fleet] quota stop ${sessionRef(id)} acknowledgement is pending: ${logText(error, session)}`)
        return { action: "ack_pending", id, session, error: logText(error, session) }
    }
    return { action: outcome, id, session }
}

/** Replay a pending quota stop intent under the loop lease. Never called from status. */
export function replayQuotaStop(projectRoot: string, deps: QuotaStopDeps): Promise<QuotaStopResult> {
    return withLoopLease(
        projectRoot,
        deps.lease,
        (): QuotaStopResult => ({ action: "busy" }),
        () => replayQuotaStopLeased(projectRoot, deps),
    )
}

/**
 * Deliver a quota stop for the live loop session: journal the intent with a
 * fresh correlation id before any host effect, then replay it. When the
 * journal cannot be written nothing is touched. An intent already pending is
 * replayed instead of recording a second one.
 */
export function deliverQuotaStop(projectRoot: string, deps: QuotaStopDeps): Promise<QuotaStopResult> {
    return withLoopLease(
        projectRoot,
        deps.lease,
        (): QuotaStopResult => ({ action: "busy" }),
        async () => {
            try {
                const view = await deps.quotaStop.read(projectRoot)
                if (!view.intent) {
                    const found = await findLoopSession(projectRoot, deps)
                    if (!found) return { action: "none" }
                    const recorded = await deps.quotaStop.record(projectRoot, {
                        generation: view.generation,
                        id: deps.quotaStop.newId(),
                        session: found.id,
                    })
                    if (recorded.action !== "recorded") return { action: "journal_unavailable" }
                }
            } catch (error) {
                return { action: "journal_unavailable", error: logText(error) }
            }
            return replayQuotaStopLeased(projectRoot, deps)
        },
    )
}

/** Run a replay at a start or tick path; a failed replay is logged and never aborts the caller. */
async function replayBeforeStart(projectRoot: string, deps: LoopSessionDeps): Promise<void> {
    if (!deps.quotaStop) return
    const result = await replayQuotaStopLeased(projectRoot, { ...deps, quotaStop: deps.quotaStop })
    if (result.action !== "none" && result.action !== "retired" && result.action !== "dropped") {
        deps.logError(`[oc-fleet] quota stop replay ${result.action}${result.error ? `: ${result.error}` : ""}`)
    }
}

/** A session was retired by another path: its journaled intent is moot, so acknowledge it. */
async function settleQuotaStop(
    port: QuotaStopPort | undefined,
    projectRoot: string,
    session: string,
    logError: (message: string) => void,
) {
    if (!port) return
    try {
        const view = await port.read(projectRoot)
        if (view.intent?.session === session)
            await port.ack(projectRoot, { generation: view.generation, id: view.intent.id })
    } catch (error) {
        logError(`[oc-fleet] could not settle the quota stop for ${sessionRef(session)}: ${logText(error, session)}`)
    }
}

/** Narrow ports the server wires to the OpenCode session host. */
export interface LoopSessionDeps {
    /** Optional quota stop journal replayed at every loop start or tick. */
    readonly quotaStop?: QuotaStopPort
    /** Strict lookup for the session a quota stop names; see QuotaStopDeps.targetSession. */
    targetSession(sessionID: string): Promise<LoopSessionInfo | undefined>
    /** Engine-owned single-owner lease that must be held before any loop session is created. */
    readonly lease: LoopLeasePort
    /** Resolve the root foreground fleet agent session that must own the Fleet loop; undefined means none exists. */
    resolveParent(projectRoot: string, parentSessionID?: string): Promise<string | undefined>
    /** Loop session id tracked in memory for this project root, if any. */
    liveSession(projectRoot: string): string | undefined
    /** Drop the in-memory tracking for this project root. */
    forgetSession(projectRoot: string): void
    /** Session metadata, or undefined when the session no longer exists. */
    sessionInfo(sessionID: string): Promise<LoopSessionInfo | undefined>
    /** Persisted per-root loop session key, or undefined when unset. */
    readSessionKey(projectRoot: string): Promise<string | undefined>
    rememberSession(projectRoot: string, sessionID: string): Promise<void>
    prepareSession(projectRoot: string, session: LoopSessionInfo, parentSessionID?: string): Promise<void>
    /** Archive a live loop session that cannot be used or replaced in place. */
    retireSession(projectRoot: string, sessionID: string): Promise<void>
    /** Archive a created session that OpenCode returned without a parent. */
    archiveSession(sessionID: string): Promise<void>
    /** The configured loop model; throws a clear config error when unset or invalid. */
    resolveModel(projectRoot: string): SessionModel
    createSession(input: LoopSessionCreateInput, projectRoot: string, owner: string): Promise<LoopSessionCreated>
    /**
     * Record the model applied to a loop session and, when the caller applied
     * it, the all-role routing fingerprint that was actually applied.
     */
    rememberAppliedModel(projectRoot: string, model: SessionModel, appliedRouting?: string): Promise<void>
    logError(message: string): void
}

function requireLoopParent(): never {
    throw new Error(
        "The Fleet loop must be a subagent of a foreground fleet agent session. Open a foreground fleet agent session and run a tick.",
    )
}

/**
 * Ensure the project root has a live Fleet loop parented to the
 * resolved root foreground fleet agent session. Reuse only sessions that are owned by the root
 * and already have a parent; archive orphan sessions and replace them. Never
 * create a top-level loop: fail when no parent resolves or when the created
 * session comes back without a parent.
 */
export function ensureLoopSession(
    projectRoot: string,
    parentSessionID: string | undefined,
    deps: LoopSessionDeps,
): Promise<string> {
    return withLoopLease(
        projectRoot,
        deps.lease,
        () => reuseLiveLoopReadOnly(projectRoot, deps),
        (handle) => ensureLoopSessionLeased(projectRoot, parentSessionID, deps, handle.owner),
    )
}

/**
 * Another operation holds the lease: a tick may still use the live loop
 * session read-only, but must never create, retire, or prepare anything. With
 * no live parented session the caller is told to retry.
 */
async function reuseLiveLoopReadOnly(projectRoot: string, deps: LoopSessionDeps): Promise<string> {
    const live = deps.liveSession(projectRoot)
    const info = live ? await deps.sessionInfo(live) : undefined
    if (live && info?.parentID && info.location?.directory === projectRoot) return live
    throw new LoopLeaseHeldError()
}

/**
 * Rotate an exhausted loop: retire it and create the next one inside a single
 * lease hold, so no other caller can create a session between the two steps.
 * When the lease is held elsewhere nothing is retired.
 */
export function rotateLoopSession(
    projectRoot: string,
    parentSessionID: string | undefined,
    retire: () => Promise<void>,
    deps: LoopSessionDeps,
): Promise<string> {
    return withLoopLease(
        projectRoot,
        deps.lease,
        () => {
            throw new LoopLeaseHeldError()
        },
        async (handle) => {
            await retire()
            return ensureLoopSessionLeased(projectRoot, parentSessionID, deps, handle.owner)
        },
    )
}

async function ensureLoopSessionLeased(
    projectRoot: string,
    parentSessionID: string | undefined,
    deps: LoopSessionDeps,
    owner: string,
): Promise<string> {
    await replayBeforeStart(projectRoot, deps)
    const parent = await deps.resolveParent(projectRoot, parentSessionID)
    const ownsSession = (info: LoopSessionInfo) => info.location?.directory === projectRoot

    const live = deps.liveSession(projectRoot)
    if (live) {
        const info = await deps.sessionInfo(live)
        if (info && ownsSession(info)) {
            if (info.parentID) {
                await deps.prepareSession(projectRoot, info, parent)
                return live
            }
            if (!parent) requireLoopParent()
            await deps.retireSession(projectRoot, live)
        } else {
            deps.forgetSession(projectRoot)
        }
    }

    const stored = await deps.readSessionKey(projectRoot).catch(() => undefined)
    if (typeof stored === "string" && stored.length > 0) {
        const info = await deps.sessionInfo(stored)
        if (info && ownsSession(info)) {
            if (info.parentID) {
                await deps.rememberSession(projectRoot, stored)
                await deps.prepareSession(projectRoot, info, parent)
                return stored
            }
            if (!parent) requireLoopParent()
            await deps.retireSession(projectRoot, stored)
        }
    }

    if (!parent) requireLoopParent()
    const model = deps.resolveModel(projectRoot)
    let created: LoopSessionCreated
    try {
        created = await deps.createSession(
            { title: LOOP_TITLE, agent: LOOP_AGENT, parentID: parent, model },
            projectRoot,
            owner,
        )
    } catch (error) {
        throw new Error(
            `The Fleet loop requires agent ${LOOP_AGENT} and a parent foreground fleet agent session: ${describeError(error)}. ` +
                "Install agents/fleet-loop.md and reload OpenCode.",
            { cause: error },
        )
    }
    if (!created.parentID) {
        const error = await refuseParentlessLoopSession(created.id, {
            archive: async ({ sessionID }) => {
                await deps.archiveSession(sessionID)
            },
        })
        deps.logError(`[oc-fleet] ${redactSessionIds(error.message, created.id)}`)
        throw error
    }
    await deps.rememberSession(projectRoot, created.id)
    await deps.prepareSession(projectRoot, created, parent)
    await deps.rememberAppliedModel(projectRoot, model)
    return created.id
}

/**
 * True when both references name the same provider and model. A host that does
 * not report a variant returns it absent or null; that is treated as
 * compatible with any configured variant so a sparse host record cannot cause
 * a permanent mismatch. When both sides carry a variant, the variants must
 * match.
 *
 * The same wildcard applies to the persisted applied-model marker. A marker or
 * host record without a variant cannot prove whether the configured variant
 * was applied, so it stays compatible and recovery is a no-op instead of
 * claiming to have changed a variant the host does not expose. Only a record
 * that reports a conflicting variant triggers a retarget.
 */
export function sameModel(first?: SessionModel | null, second?: SessionModel | null): boolean {
    if (!first || !second) {
        return false
    }
    if (first.providerID !== second.providerID || first.id !== second.id) {
        return false
    }
    if (first.variant == null || second.variant == null) {
        return true
    }
    return first.variant === second.variant
}

export type LoopModelState = "matches" | "mismatch" | "config-changed" | "unknown"
export type LoopModelSource = "session" | "marker" | "routing" | "none"

export interface LoopModelComparison {
    readonly state: LoopModelState
    readonly source: LoopModelSource
    readonly current?: SessionModel
}

/**
 * Classify the live loop model without writing anything. A model reported by
 * the host is authoritative: it proves a mismatch even when the persisted
 * marker is absent. The marker detects a configuration change only when the
 * host does not report the live model.
 */
export function compareLoopModel(input: {
    readonly sessionModel?: SessionModel | null
    readonly appliedModel?: SessionModel
    readonly configuredModel: SessionModel
}): LoopModelComparison {
    const sessionModel = input.sessionModel ?? undefined
    if (sessionModel) {
        return sameModel(sessionModel, input.configuredModel)
            ? { state: "matches", source: "session", current: sessionModel }
            : { state: "mismatch", source: "session", current: sessionModel }
    }
    if (input.appliedModel) {
        return sameModel(input.appliedModel, input.configuredModel)
            ? { state: "matches", source: "marker", current: input.appliedModel }
            : { state: "config-changed", source: "marker", current: input.appliedModel }
    }
    return { state: "unknown", source: "none" }
}

/** Parse the persisted applied-model marker; malformed or absent data is unknown. */
export function parseAppliedModel(value: string | undefined): SessionModel | undefined {
    if (value === undefined) {
        return undefined
    }
    let parsed: unknown
    try {
        parsed = JSON.parse(value)
    } catch {
        return undefined
    }
    if (typeof parsed !== "object" || parsed === null || Array.isArray(parsed)) {
        return undefined
    }
    const record = parsed as { providerID?: unknown; id?: unknown; variant?: unknown }
    if (typeof record.providerID !== "string" || record.providerID.length === 0) {
        return undefined
    }
    if (typeof record.id !== "string" || record.id.length === 0) {
        return undefined
    }
    if (record.variant !== undefined && typeof record.variant !== "string") {
        return undefined
    }
    return record.variant === undefined
        ? { providerID: record.providerID, id: record.id }
        : { providerID: record.providerID, id: record.id, variant: record.variant }
}

/** Serialize the model recorded when a loop session was last placed. */
export function serializeAppliedModel(model: SessionModel): string {
    return JSON.stringify(
        model.variant === undefined
            ? { providerID: model.providerID, id: model.id }
            : { providerID: model.providerID, id: model.id, variant: model.variant },
    )
}

/** Read-only ports needed to locate the loop session owned by a project root. */
export interface LoopSessionLookupDeps {
    liveSession(projectRoot: string): string | undefined
    readSessionKey(projectRoot: string): Promise<string | undefined>
    sessionInfo(sessionID: string): Promise<LoopSessionInfo | undefined>
}

export interface FoundLoopSession {
    readonly id: string
    readonly info: LoopSessionInfo
}

/** Find the first owned live loop session without changing tracking or host state. */
export async function findLoopSession(
    projectRoot: string,
    deps: LoopSessionLookupDeps,
): Promise<FoundLoopSession | undefined> {
    const stored = await deps.readSessionKey(projectRoot).catch(() => undefined)
    const candidates = [deps.liveSession(projectRoot), stored].filter(
        (candidate): candidate is string => typeof candidate === "string" && candidate.length > 0,
    )
    for (const sessionID of new Set(candidates)) {
        let info: LoopSessionInfo | undefined
        try {
            info = await deps.sessionInfo(sessionID)
        } catch {
            info = undefined
        }
        if (info && info.location?.directory === projectRoot) {
            return { id: sessionID, info }
        }
    }
    return undefined
}

export interface LoopModelStatus {
    readonly ok: boolean
    readonly state: LoopModelState
    readonly source: LoopModelSource
    readonly matches: boolean
    readonly retarget_supported: boolean
    readonly session?: string
    readonly configured_model?: SessionModel
    readonly current_model?: SessionModel
    /** Whether the persisted all-role routing fingerprint matches config. */
    readonly routing_matches?: boolean
    readonly next_step: string
    readonly error?: string
}

/**
 * Read-only ports for the model status surface. There is deliberately no
 * create, retarget, archive, or tracking-write member here: a status query
 * cannot mutate session state.
 */
export type LoopModelStatusDeps = LoopSessionLookupDeps & {
    resolveRouting(projectRoot: string): AgentModelRouting
    readAppliedModel(projectRoot: string): Promise<SessionModel | undefined>
    readRoutingFingerprint(projectRoot: string): Promise<string | undefined>
    retargetSupported(): boolean
}

function configNextStep(): string {
    return (
        `Create ${FLEET_CONFIG_PATH} with agent_models for fleet, fleet-loop, worker, verifier, and scout, ` +
        "then run fleet_model_recover."
    )
}

function loopModelNextStep(state: LoopModelState, retargetSupported: boolean): string {
    if (state === "matches") {
        return "The loop session already uses the configured model; no recovery is needed."
    }
    if (state === "unknown") {
        return "Run fleet_model_recover to apply the configured model to the live loop session."
    }
    return retargetSupported
        ? "Run fleet_model_recover to retarget the live loop session in place."
        : "Run fleet_model_recover to replace the live loop session with the configured model."
}

function routingNextStep(): string {
    return `Run fleet_model_recover to reapply every configured agent model from ${FLEET_CONFIG_PATH}.`
}

/**
 * Report the live loop model against `agent_models["fleet-loop"]` and the
 * persisted all-role routing fingerprint. This path is read-only: status must
 * never retarget, create, archive, or rewrite tracking.
 */
export async function describeLoopModel(projectRoot: string, deps: LoopModelStatusDeps): Promise<LoopModelStatus> {
    let routing: AgentModelRouting
    try {
        routing = deps.resolveRouting(projectRoot)
    } catch (error) {
        return {
            ok: false,
            state: "unknown",
            source: "none",
            matches: false,
            retarget_supported: deps.retargetSupported(),
            next_step: configNextStep(),
            error: describeError(error),
        }
    }
    const configured = routing["fleet-loop"]
    const retargetSupported = deps.retargetSupported()
    const appliedFingerprint = await deps.readRoutingFingerprint(projectRoot).catch(() => undefined)
    const routingMatches =
        appliedFingerprint === undefined ? undefined : appliedFingerprint === routingFingerprint(routing)
    const withRouting = routingMatches === undefined ? {} : { routing_matches: routingMatches }
    const found = await findLoopSession(projectRoot, deps)
    if (!found) {
        if (routingMatches === false) {
            return {
                ok: true,
                state: "config-changed",
                source: "routing",
                matches: false,
                retarget_supported: retargetSupported,
                configured_model: configured,
                routing_matches: false,
                next_step: routingNextStep(),
            }
        }
        return {
            ok: true,
            state: "unknown",
            source: "none",
            matches: false,
            retarget_supported: retargetSupported,
            configured_model: configured,
            ...withRouting,
            next_step: "No live loop session is tracked; run fleet_tick to start one with the configured model.",
        }
    }
    const applied = await deps.readAppliedModel(projectRoot).catch(() => undefined)
    const comparison = compareLoopModel({
        sessionModel: found.info.model,
        appliedModel: applied,
        configuredModel: configured,
    })
    if (routingMatches === false) {
        // Routing drift is reported first because one recovery reapplies every
        // role and then retargets or replaces the loop, correcting a live model
        // mismatch that coincides with the drift. Until then the routing cause
        // masks that mismatch in `state`, while `current_model` still carries
        // the live model for diagnosis.
        return {
            ok: true,
            state: "config-changed",
            source: "routing",
            session: found.id,
            configured_model: configured,
            ...(comparison.current ? { current_model: comparison.current } : {}),
            matches: false,
            retarget_supported: retargetSupported,
            routing_matches: false,
            next_step: routingNextStep(),
        }
    }
    return {
        ok: true,
        state: comparison.state,
        source: comparison.source,
        session: found.id,
        configured_model: configured,
        ...(comparison.current ? { current_model: comparison.current } : {}),
        matches: comparison.state === "matches",
        retarget_supported: retargetSupported,
        ...withRouting,
        next_step: loopModelNextStep(comparison.state, retargetSupported),
    }
}

export type LoopModelRecoveryAction =
    "noop" | "retargeted" | "recreated" | "no-live-session" | "config-error" | "busy" | "failed"

export interface LoopModelRecoveryResult {
    readonly ok: boolean
    readonly action: LoopModelRecoveryAction
    readonly state: LoopModelState
    readonly matches: boolean
    readonly agents_applied: boolean
    readonly reload_required: boolean
    readonly next_step: string
    readonly session?: string
    readonly previous_model?: SessionModel
    readonly current_model?: SessionModel
    readonly configured_model?: SessionModel
    readonly retirement_failed?: boolean
    /** A replacement tracking write failed and the recovery was rolled back or adopted. */
    readonly tracking_failed?: boolean
    /** The live loop is correct but recording its applied model failed. */
    readonly marker_failed?: boolean
    readonly error?: string
}

/** Read and write ports the recovery command needs. */
export type LoopModelRecoveryDeps = LoopModelStatusDeps & {
    /** Engine-owned single-owner lease held for the whole recovery or restart. */
    readonly lease: LoopLeasePort
    retargetModel(sessionID: string, model: SessionModel): Promise<boolean>
    applyAgentModels(routing: AgentModelRouting): Promise<void>
    resolveParent(projectRoot: string, parentSessionID?: string): Promise<string | undefined>
    rememberSession(projectRoot: string, sessionID: string): Promise<void>
    prepareSession(projectRoot: string, session: LoopSessionInfo, parentSessionID?: string): Promise<void>
    retireSession(projectRoot: string, sessionID: string): Promise<void>
    archiveSession(sessionID: string): Promise<void>
    rememberAppliedModel(projectRoot: string, model: SessionModel, appliedRouting?: string): Promise<void>
    rememberRoutingFingerprint(projectRoot: string, fingerprint: string): Promise<void>
    createSession(input: LoopSessionCreateInput, projectRoot: string, owner: string): Promise<LoopSessionCreated>
    logError(message: string): void
}

/**
 * Apply configured agent models and move the live loop session onto
 * `agent_models["fleet-loop"]`. This is the only recovery entry point: status
 * never calls it. A live session is retargeted in place when the host supports
 * it; otherwise a replacement is created, tracked, and the old session is
 * archived. Configuration errors fail closed before any session change.
 */
export function recoverLoopModel(
    projectRoot: string,
    parentSessionID: string | undefined,
    deps: LoopModelRecoveryDeps,
): Promise<LoopModelRecoveryResult> {
    return withLoopLease(
        projectRoot,
        deps.lease,
        (): LoopModelRecoveryResult => ({
            ok: false,
            action: "busy",
            state: "unknown",
            matches: false,
            agents_applied: false,
            reload_required: false,
            next_step:
                "Another Fleet loop operation holds the loop lease; run fleet_models to check the result or retry fleet_model_recover.",
            error: new LoopLeaseHeldError().message,
        }),
        (handle) => recoverLoopModelLeased(projectRoot, parentSessionID, deps, handle.owner),
    )
}

async function recoverLoopModelLeased(
    projectRoot: string,
    parentSessionID: string | undefined,
    deps: LoopModelRecoveryDeps,
    owner: string,
): Promise<LoopModelRecoveryResult> {
    let routing: AgentModelRouting
    try {
        routing = deps.resolveRouting(projectRoot)
    } catch (error) {
        return {
            ok: false,
            action: "config-error",
            state: "unknown",
            matches: false,
            agents_applied: false,
            reload_required: false,
            next_step: configNextStep(),
            error: describeError(error),
        }
    }
    const configured = routing["fleet-loop"]

    const { agentsApplied, appliedRouting } = await applyRecoveryAgentModels(projectRoot, routing, deps)
    const withReload = (nextStep: string): string =>
        agentsApplied ? nextStep : `${nextStep} Reload the host to apply the remaining agent models.`

    const found = await findLoopSession(projectRoot, deps)
    if (!found) {
        return {
            ok: agentsApplied,
            action: "no-live-session",
            state: "unknown",
            matches: false,
            agents_applied: agentsApplied,
            reload_required: !agentsApplied,
            configured_model: configured,
            next_step: withReload("Run fleet_tick to start the loop with the configured model."),
        }
    }

    const appliedModel = await deps.readAppliedModel(projectRoot).catch(() => undefined)
    const sessionModel = found.info.model ?? undefined
    const comparison = compareLoopModel({
        sessionModel,
        appliedModel,
        configuredModel: configured,
    })
    const previous = sessionModel ?? appliedModel
    const base: RecoveryBase = {
        state: comparison.state,
        configured_model: configured,
        agents_applied: agentsApplied,
        reload_required: !agentsApplied,
        ...(previous ? { previous_model: previous } : {}),
    }

    if (comparison.state === "matches") {
        return recoverMatchingLoop(
            projectRoot,
            deps,
            found,
            configured,
            appliedModel,
            sessionModel,
            appliedRouting,
            agentsApplied,
            base,
            withReload,
        )
    }

    if (deps.retargetSupported()) {
        const retargeted = await retargetRecoveryLoop(
            projectRoot,
            deps,
            found,
            configured,
            appliedRouting,
            agentsApplied,
            base,
            withReload,
        )
        if (retargeted !== undefined) return retargeted
    }

    return replaceRecoveryLoop(
        projectRoot,
        parentSessionID,
        deps,
        owner,
        found,
        configured,
        appliedRouting,
        agentsApplied,
        base,
        withReload,
    )
}

interface RecoveryBase {
    readonly state: LoopModelState
    readonly configured_model: SessionModel
    readonly agents_applied: boolean
    readonly reload_required: boolean
    readonly previous_model?: SessionModel
}

interface AppliedRecoveryRouting {
    readonly agentsApplied: boolean
    readonly appliedRouting: string | undefined
}

async function applyRecoveryAgentModels(
    projectRoot: string,
    routing: AgentModelRouting,
    deps: LoopModelRecoveryDeps,
): Promise<AppliedRecoveryRouting> {
    let agentsApplied = true
    let appliedRouting: string | undefined
    try {
        await deps.applyAgentModels(routing)
        appliedRouting = routingFingerprint(routing)
        try {
            await deps.rememberRoutingFingerprint(projectRoot, appliedRouting)
        } catch (error) {
            deps.logError(`[oc-fleet] could not record the agent routing fingerprint: ${describeError(error)}`)
        }
    } catch (error) {
        agentsApplied = false
        deps.logError(`[oc-fleet] could not apply agent models: ${describeError(error)}`)
    }
    return { agentsApplied, appliedRouting }
}

async function rememberRecoveryModel(
    projectRoot: string,
    deps: LoopModelRecoveryDeps,
    configured: SessionModel,
    appliedRouting: string | undefined,
    sessionID: string,
    failureDetail: string,
): Promise<boolean> {
    try {
        await deps.rememberAppliedModel(projectRoot, configured, appliedRouting)
        return false
    } catch (error) {
        deps.logError(`[oc-fleet] loop session ${sessionRef(sessionID)} ${failureDetail}: ${logText(error, sessionID)}`)
        return true
    }
}

async function recoverMatchingLoop(
    projectRoot: string,
    deps: LoopModelRecoveryDeps,
    found: FoundLoopSession,
    configured: SessionModel,
    appliedModel: SessionModel | undefined,
    sessionModel: SessionModel | undefined,
    appliedRouting: string | undefined,
    agentsApplied: boolean,
    base: RecoveryBase,
    withReload: (nextStep: string) => string,
): Promise<LoopModelRecoveryResult> {
    let markerFailed = false
    if (!appliedModel || !sameModel(appliedModel, configured)) {
        markerFailed = await rememberRecoveryModel(
            projectRoot,
            deps,
            configured,
            appliedRouting,
            found.id,
            "already used the configured model but the applied model could not be recorded",
        )
    }
    return {
        ...base,
        ok: agentsApplied,
        action: "noop",
        matches: true,
        session: found.id,
        current_model: sessionModel ?? configured,
        ...(markerFailed
            ? {
                  marker_failed: true,
                  error: "The live loop session already used the configured model, but recording the applied model failed.",
              }
            : {}),
        next_step: withReload("The loop session already uses the configured model; no recovery is needed."),
    }
}

async function retargetRecoveryLoop(
    projectRoot: string,
    deps: LoopModelRecoveryDeps,
    found: FoundLoopSession,
    configured: SessionModel,
    appliedRouting: string | undefined,
    agentsApplied: boolean,
    base: RecoveryBase,
    withReload: (nextStep: string) => string,
): Promise<LoopModelRecoveryResult | undefined> {
    let retargeted = false
    try {
        retargeted = await deps.retargetModel(found.id, configured)
    } catch (error) {
        deps.logError(
            `[oc-fleet] could not retarget loop session ${sessionRef(found.id)}: ${logText(error, found.id)}; replacing it instead.`,
        )
    }
    if (!retargeted) return undefined
    const markerFailed = await rememberRecoveryModel(
        projectRoot,
        deps,
        configured,
        appliedRouting,
        found.id,
        "was retargeted but the applied model could not be recorded",
    )
    return {
        ...base,
        ok: agentsApplied,
        action: "retargeted",
        matches: true,
        session: found.id,
        current_model: configured,
        ...(markerFailed
            ? {
                  marker_failed: true,
                  error: "The live loop session was retargeted, but recording the applied model failed.",
              }
            : {}),
        next_step: withReload("The live loop session now uses the configured model."),
    }
}

async function replaceRecoveryLoop(
    projectRoot: string,
    parentSessionID: string | undefined,
    deps: LoopModelRecoveryDeps,
    owner: string,
    found: FoundLoopSession,
    configured: SessionModel,
    appliedRouting: string | undefined,
    agentsApplied: boolean,
    base: RecoveryBase,
    withReload: (nextStep: string) => string,
): Promise<LoopModelRecoveryResult> {
    const parent = found.info.parentID ?? (await deps.resolveParent(projectRoot, parentSessionID))
    if (!parent) {
        return {
            ...base,
            ok: false,
            action: "failed",
            matches: false,
            session: found.id,
            error: "no parent foreground fleet agent session is available for the loop replacement",
            next_step: withReload(
                "Open a foreground fleet agent session in this project, then run fleet_model_recover again; " +
                    "the live loop session was left unchanged.",
            ),
        }
    }

    // Retire first: the old loop is archived before any replacement exists, so a
    // failed archive can never leave two live loop sessions.
    try {
        await deps.retireSession(projectRoot, found.id)
    } catch (error) {
        return {
            ...base,
            ok: false,
            action: "failed",
            matches: false,
            session: found.id,
            retirement_failed: true,
            error: describeError(error),
            next_step: withReload(
                `Archiving the live loop session ${found.id} failed, so no replacement was created; ` +
                    "archive it manually or run fleet_model_recover again.",
            ),
        }
    }
    const noLiveLoop = (error: string, extra: Partial<LoopModelRecoveryResult> = {}): LoopModelRecoveryResult => ({
        ...base,
        ok: false,
        action: "failed",
        matches: false,
        error,
        ...extra,
        next_step: withReload(
            "The previous loop session was retired and no replacement is live; " +
                "run fleet_tick to start one with the configured model.",
        ),
    })

    let created: LoopSessionCreated
    try {
        created = await deps.createSession(
            {
                title: LOOP_TITLE,
                agent: LOOP_AGENT,
                parentID: parent,
                model: configured,
            },
            projectRoot,
            owner,
        )
    } catch (error) {
        return noLiveLoop(describeError(error))
    }
    if (!created.parentID) {
        const error = await refuseParentlessLoopSession(created.id, {
            archive: async ({ sessionID }) => {
                await deps.archiveSession(sessionID)
            },
        })
        deps.logError(`[oc-fleet] ${redactSessionIds(error.message, created.id)}`)
        return noLiveLoop(error.message)
    }

    try {
        await deps.rememberSession(projectRoot, created.id)
        await deps.rememberAppliedModel(projectRoot, configured, appliedRouting)
    } catch (error) {
        const trackingError = describeError(error)
        try {
            await deps.archiveSession(created.id)
        } catch (archiveError) {
            // Keep the live replacement tracked so a retry finds one session.
            await deps.rememberSession(projectRoot, created.id).catch(() => undefined)
            return {
                ...base,
                ok: false,
                action: "recreated",
                matches: true,
                session: created.id,
                current_model: configured,
                tracking_failed: true,
                error:
                    `The replacement session ${created.id} is live but its tracking write failed: ${trackingError}. ` +
                    `Archiving it failed too (${describeError(archiveError)}).`,
                next_step: withReload(
                    `Archive session ${created.id} manually or fix session storage, then run fleet_model_recover.`,
                ),
            }
        }
        return noLiveLoop(
            `The replacement session ${created.id} was archived after its tracking write failed: ${trackingError}.`,
            { tracking_failed: true },
        )
    }
    let prepareError: unknown
    try {
        await deps.prepareSession(projectRoot, created, parent)
    } catch (failure) {
        prepareError = failure
        deps.logError(
            `[oc-fleet] could not prepare replacement session ${sessionRef(created.id)}: ${logText(failure, created.id)}`,
        )
    }
    if (prepareError) {
        return {
            ...base,
            ok: false,
            action: "recreated",
            matches: true,
            session: created.id,
            current_model: configured,
            error: describeError(prepareError),
            next_step: withReload(
                `The loop now uses session ${created.id}; fix the session error and run fleet_tick so the ` +
                    "replacement is prepared for the loop agent.",
            ),
        }
    }
    return {
        ...base,
        ok: agentsApplied,
        action: "recreated",
        matches: true,
        session: created.id,
        current_model: configured,
        next_step: withReload("The loop was recreated with the configured model."),
    }
}

/** The persisted replacement-candidate record the engine lifecycle holds. */
export interface LoopCandidateSnapshot {
    readonly candidate?: string | null
    readonly placement?: string | null
    readonly generation: number
}

/** Reply of the generation-fenced candidate clear. */
export interface LoopCandidateClearReply {
    readonly action: "cleared" | "stale" | "none"
    readonly generation: number
}

/** Query port: reads the persisted candidate without writing anything. */
export interface LoopCandidateReader {
    readCandidate(projectRoot: string): Promise<LoopCandidateSnapshot>
}

/** Command port: clears the candidate only at the expected generation. */
export interface LoopCandidateWriter {
    clearCandidate(projectRoot: string, generation: number): Promise<LoopCandidateClearReply>
}

export type LoopCandidatePort = LoopCandidateReader & LoopCandidateWriter

/** Ports candidate cleanup needs; the lease is held by the caller. */
export type LoopCandidateDeps = LoopSessionLookupDeps & {
    readonly candidates: LoopCandidatePort
    archiveSession(sessionID: string): Promise<void>
    logError(message: string): void
}

/**
 * Clear the stored candidate when it still names `candidate`. The clear is
 * fenced by the generation just read; a stale reply is re-read once and never
 * forced, so a newer transition is never overwritten.
 */
export async function clearLoopCandidate(
    projectRoot: string,
    candidate: string,
    deps: Pick<LoopCandidateDeps, "candidates">,
): Promise<"cleared" | "none" | "stale"> {
    for (let attempt = 0; attempt < 2; attempt += 1) {
        const snapshot = await deps.candidates.readCandidate(projectRoot)
        if (snapshot.candidate !== candidate) return "none"
        const reply = await deps.candidates.clearCandidate(projectRoot, snapshot.generation)
        if (reply.action !== "stale") return reply.action
    }
    return "stale"
}

export interface LoopCandidateOutcome {
    readonly action: "none" | "committed" | "archived" | "retained" | "stale" | "busy"
    readonly candidate?: string
    readonly error?: string
}

/**
 * Settle a stored replacement candidate under the loop lease. A candidate that
 * is the tracked live Fleet loop or the engine's committed placement was
 * committed, so only the record is cleared. Otherwise the candidate is archived
 * (a session that no longer exists counts as archived) and the record is
 * cleared only after the archive is confirmed; a failed archive keeps the
 * record for the next retry. Never throws.
 */
export async function settleLoopCandidate(projectRoot: string, deps: LoopCandidateDeps): Promise<LoopCandidateOutcome> {
    let candidate: string | null | undefined
    try {
        const snapshot = await deps.candidates.readCandidate(projectRoot)
        candidate = snapshot.candidate
        if (!candidate) return { action: "none" }
        const tracked = await findLoopSession(projectRoot, deps)
        const committed = tracked?.id === candidate || snapshot.placement === candidate
        let action: "committed" | "archived" = "committed"
        if (!committed) {
            action = "archived"
            const info = await deps.sessionInfo(candidate).catch(() => undefined)
            if (info) await deps.archiveSession(candidate)
        }
        const cleared = await clearLoopCandidate(projectRoot, candidate, deps)
        return cleared === "stale" ? { action: "stale", candidate } : { action, candidate }
    } catch (error) {
        const ids = candidate ? [candidate] : []
        deps.logError(
            `[oc-fleet] replacement loop session ${candidate ? sessionRef(candidate) : "record"} is still pending cleanup: ${logText(error, ...ids)}`,
        )
        return { action: "retained", ...(candidate ? { candidate } : {}), error: describeError(error) }
    }
}

/** Settle a retained candidate under the engine loop lease; reload and restart call this. */
export function settleLoopCandidateLeased(
    projectRoot: string,
    deps: LoopCandidateDeps & { readonly lease: LoopLeasePort },
): Promise<LoopCandidateOutcome> {
    return withLoopLease(
        projectRoot,
        deps.lease,
        (): LoopCandidateOutcome => ({ action: "busy" }),
        () => settleLoopCandidate(projectRoot, deps),
    )
}

export type LoopRestartAction = "restarted" | "already_replaced" | "no_session" | "config-error" | "busy" | "failed"

/** The engine's compare-and-swap verdict for one restart request. */
export interface LoopRestartPlan {
    readonly action: "needs_session" | "already_replaced" | "no_session"
    readonly session?: string | null
    readonly paused?: boolean
}

export interface LoopRestartResult {
    readonly ok: boolean
    readonly action: LoopRestartAction
    /** The live loop session after the call (the fresh one when restarted). */
    readonly session?: string
    readonly previous_session?: string
    /** Whether the pause marker is set; restart never changes it. */
    readonly paused?: boolean
    readonly retirement_failed?: boolean
    readonly error?: string
    readonly next_step: string
}

/**
 * Ports a restart needs. The engine arbitrates (`planRestart`); the remaining
 * ports are the same session create, track, and archive ports recovery uses.
 */
export type LoopRestartDeps = LoopSessionLookupDeps &
    Pick<
        LoopModelRecoveryDeps,
        | "lease"
        | "resolveRouting"
        | "resolveParent"
        | "rememberSession"
        | "prepareSession"
        | "retireSession"
        | "archiveSession"
        | "rememberAppliedModel"
        | "createSession"
        | "logError"
    > & {
        readonly quotaStop?: QuotaStopPort
        planRestart(input: { current?: string; expected?: string }): Promise<LoopRestartPlan>
        /** Persisted replacement-candidate record: read to settle, cleared after a commit or confirmed archive. */
        readonly candidates: LoopCandidatePort
    }

/**
 * Replace the live loop session with a fresh, empty-context session even when
 * the configured model already matches. The engine's compare-and-swap decides
 * whether this call may proceed; the old session is retired only after the new
 * one is created and tracked, so a creation failure leaves the old session
 * live. Board state, leases, workers, and the pause marker are never touched.
 */
export function restartLoopSession(
    projectRoot: string,
    parentSessionID: string | undefined,
    expectedSession: string | undefined,
    deps: LoopRestartDeps,
): Promise<LoopRestartResult> {
    return withLoopLease(
        projectRoot,
        deps.lease,
        (): LoopRestartResult => ({
            ok: false,
            action: "busy",
            error: new LoopLeaseHeldError().message,
            next_step:
                "Another Fleet loop operation holds the loop lease; run fleet_models to check the result or retry fleet_loop_restart.",
        }),
        (handle) => restartLoopSessionLeased(projectRoot, parentSessionID, expectedSession, deps, handle.owner),
    )
}

async function restartLoopSessionLeased(
    projectRoot: string,
    parentSessionID: string | undefined,
    expectedSession: string | undefined,
    deps: LoopRestartDeps,
    owner: string,
): Promise<LoopRestartResult> {
    const found = await findLoopSession(projectRoot, deps)
    let plan: LoopRestartPlan
    try {
        plan = await deps.planRestart({
            ...(found ? { current: found.id } : {}),
            ...(expectedSession ? { expected: expectedSession } : {}),
        })
    } catch (error) {
        return {
            ok: false,
            action: "failed",
            error: describeError(error),
            next_step:
                "The engine could not arbitrate the restart; the loop session was left unchanged. Retry fleet_loop_restart.",
        }
    }
    const paused = plan.paused === true
    if (plan.action === "no_session" || !found) {
        return {
            ok: true,
            action: "no_session",
            paused,
            next_step: "There is no live loop session; run fleet_tick to start one with empty context.",
        }
    }
    if (plan.action === "already_replaced") {
        return {
            ok: true,
            action: "already_replaced",
            session: found.id,
            paused,
            next_step: `The loop already uses session ${found.id}; another restart replaced the one you expected.`,
        }
    }

    let configured: SessionModel
    try {
        configured = deps.resolveRouting(projectRoot)["fleet-loop"]
    } catch (error) {
        return {
            ok: false,
            action: "config-error",
            session: found.id,
            paused,
            error: describeError(error),
            next_step: configNextStep(),
        }
    }
    return restartPlannedLoop(projectRoot, parentSessionID, deps, owner, found, configured, paused)
}

type RestartCreation =
    | { readonly kind: "created"; readonly created: LoopSessionCreated }
    | { readonly kind: "failed"; readonly failure: LoopRestartResult }

async function restartPlannedLoop(
    projectRoot: string,
    parentSessionID: string | undefined,
    deps: LoopRestartDeps,
    owner: string,
    found: FoundLoopSession,
    configured: SessionModel,
    paused: boolean,
): Promise<LoopRestartResult> {
    const unchanged = (error: string, next: string): LoopRestartResult => ({
        ok: false,
        action: "failed",
        session: found.id,
        paused,
        error,
        next_step: `The live loop session ${found.id} was left unchanged; ${next}`,
    })

    const parent = found.info.parentID ?? (await deps.resolveParent(projectRoot, parentSessionID))
    if (!parent) {
        return unchanged(
            "no parent foreground fleet agent session is available for the loop replacement",
            "open a foreground fleet agent session in this project and run fleet_loop_restart again.",
        )
    }
    // A candidate retained by an earlier failed rollback is settled before a new
    // one may be recorded; while it cannot be cleared the old loop stays as is.
    const pending = await settleLoopCandidate(projectRoot, deps)
    if (pending.action === "retained" || pending.action === "stale") {
        return unchanged(
            `the replacement candidate ${pending.candidate ?? "record"} from an earlier restart is still pending cleanup`,
            "run fleet_loop_restart again once the candidate is archived.",
        )
    }
    // Retire first: the old loop is archived before any replacement exists, so a
    // failed archive can never leave two live loop sessions.
    try {
        await deps.retireSession(projectRoot, found.id)
    } catch (error) {
        return {
            ...unchanged(
                describeError(error),
                "no replacement was created; archive it manually or run fleet_loop_restart again.",
            ),
            retirement_failed: true,
        }
    }
    await settleQuotaStop(deps.quotaStop, projectRoot, found.id, deps.logError)
    const noLiveLoop = (error: string): LoopRestartResult => ({
        ok: false,
        action: "failed",
        paused,
        previous_session: found.id,
        error,
        next_step:
            "The previous loop session was retired and no replacement is live; run fleet_tick to start one with empty context.",
    })

    // Clearing is best effort: a record that stays is settled on the next reload or restart.
    const dropCandidate = async (sessionID: string): Promise<void> => {
        try {
            await clearLoopCandidate(projectRoot, sessionID, deps)
        } catch (error) {
            deps.logError(
                `[oc-fleet] could not clear the replacement candidate ${sessionRef(sessionID)}: ${logText(error, sessionID)}`,
            )
        }
    }

    const creation = await createRestartSession(projectRoot, parent, deps, owner, configured, noLiveLoop)
    if (creation.kind === "failed") return creation.failure
    const created = creation.created
    const parentless = await handleParentlessRestart(created, deps, dropCandidate, noLiveLoop)
    if (parentless !== undefined) return parentless
    const trackingFailure = await trackRestartSession(
        projectRoot,
        deps,
        created,
        configured,
        found,
        paused,
        dropCandidate,
        noLiveLoop,
    )
    if (trackingFailure !== undefined) return trackingFailure
    // Committed: the candidate is now the tracked loop session.
    await dropCandidate(created.id)

    const prepareError = await prepareRestartSession(projectRoot, deps, created, parent)
    return {
        ok: prepareError === undefined,
        action: "restarted",
        session: created.id,
        previous_session: found.id,
        paused,
        ...(prepareError ? { error: `Preparing session ${created.id} failed: ${describeError(prepareError)}.` } : {}),
        next_step: prepareError
            ? `The loop now uses session ${created.id}; resolve the problem above and run fleet_models to confirm.`
            : `The loop now runs in fresh session ${created.id}.`,
    }
}

async function createRestartSession(
    projectRoot: string,
    parent: string,
    deps: LoopRestartDeps,
    owner: string,
    configured: SessionModel,
    noLiveLoop: (error: string) => LoopRestartResult,
): Promise<RestartCreation> {
    try {
        const created = await deps.createSession(
            {
                title: LOOP_TITLE,
                agent: LOOP_AGENT,
                parentID: parent,
                model: configured,
            },
            projectRoot,
            owner,
        )
        return { kind: "created", created }
    } catch (error) {
        return { kind: "failed", failure: noLiveLoop(describeError(error)) }
    }
}

async function handleParentlessRestart(
    created: LoopSessionCreated,
    deps: LoopRestartDeps,
    dropCandidate: (sessionID: string) => Promise<void>,
    noLiveLoop: (error: string) => LoopRestartResult,
): Promise<LoopRestartResult | undefined> {
    if (created.parentID) return undefined
    const archive = { succeeded: false }
    const refusal = await refuseParentlessLoopSession(created.id, {
        archive: async ({ sessionID }) => {
            await deps.archiveSession(sessionID)
            archive.succeeded = true
        },
    })
    deps.logError(`[oc-fleet] ${redactSessionIds(refusal.message, created.id)}`)
    if (archive.succeeded) await dropCandidate(created.id)
    return noLiveLoop(refusal.message)
}

async function trackRestartSession(
    projectRoot: string,
    deps: LoopRestartDeps,
    created: LoopSessionCreated,
    configured: SessionModel,
    found: FoundLoopSession,
    paused: boolean,
    dropCandidate: (sessionID: string) => Promise<void>,
    noLiveLoop: (error: string) => LoopRestartResult,
): Promise<LoopRestartResult | undefined> {
    try {
        await deps.rememberSession(projectRoot, created.id)
        await deps.rememberAppliedModel(projectRoot, configured)
        return undefined
    } catch (error) {
        const trackingError = describeError(error)
        try {
            await deps.archiveSession(created.id)
        } catch {
            // Rollback failed: the candidate record stays so a reload or the next restart retries the archive.
            return {
                ok: false,
                action: "failed",
                session: created.id,
                previous_session: found.id,
                paused,
                error: `Tracking the replacement session ${created.id} failed: ${trackingError}. Archiving it failed too; archive ${created.id} manually.`,
                next_step: `The loop uses session ${created.id}; fix the session storage failure and run fleet_models to confirm.`,
            }
        }
        await dropCandidate(created.id)
        return noLiveLoop(`Tracking the replacement session ${created.id} failed: ${trackingError}.`)
    }
}

async function prepareRestartSession(
    projectRoot: string,
    deps: LoopRestartDeps,
    created: LoopSessionCreated,
    parent: string,
): Promise<unknown> {
    try {
        await deps.prepareSession(projectRoot, created, parent)
        return undefined
    } catch (error) {
        deps.logError(
            `[oc-fleet] could not prepare replacement session ${sessionRef(created.id)}: ${logText(error, created.id)}`,
        )
        return error
    }
}

export interface LoopIdentityOps {
    switchAgent(input: { sessionID: string; agent: string }): Promise<void>
    update(input: { sessionID: string; title: string }): Promise<void>
}

export interface LoopIdentityResult {
    skipped: boolean
    changedAgent: boolean
    changedTitle: boolean
}

/**
 * Existing loop sessions were created as the main `fleet` agent. Move only the
 * loop session to `fleet-loop`; never touch the orchestrator named by
 * `parentSessionID`.
 */
export async function migrateLoopSession(
    session: LoopSessionIdentity,
    parentSessionID: string | undefined,
    ops: LoopIdentityOps,
): Promise<LoopIdentityResult> {
    if (parentSessionID && session.id === parentSessionID) {
        return { skipped: true, changedAgent: false, changedTitle: false }
    }

    const changedAgent = session.agent !== LOOP_AGENT
    const changedTitle = session.title !== LOOP_TITLE

    if (changedAgent) {
        await ops.switchAgent({ sessionID: session.id, agent: LOOP_AGENT })
    }
    if (changedTitle) {
        await ops.update({ sessionID: session.id, title: LOOP_TITLE })
    }

    return { skipped: false, changedAgent, changedTitle }
}
