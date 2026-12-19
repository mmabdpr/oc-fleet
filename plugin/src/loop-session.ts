import type { SessionModel } from "./ports.ts"

/** The prompt text that represents an automatic fleet tick. */
export const TICK_PROMPT = "fleet tick"
/** The prompt text for an explicit operator-forced tick. */
export const FORCE_TICK_PROMPT = "fleet tick (forced)"
export const LOOP_AGENT = "fleet-loop"
export const LOOP_TITLE = "Fleet loop · background"
export const LOOP_SESSION_KEY = "fleet-loop-session"
export const LOOP_PARENT_KEY = "fleet-loop-parent"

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

export const loopSessionKey = (projectRoot: string) => `${LOOP_SESSION_KEY}:${projectRoot}`
export const loopParentKey = (projectRoot: string) => `${LOOP_PARENT_KEY}:${projectRoot}`

export type LoopSessionIdentity = {
    readonly id: string
    readonly agent?: string | null
    readonly title?: string | null
}

export type LoopParentCandidate = {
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

export type LoopParentScope = {
    /** Only accept a parent session created in this project root. */
    readonly projectRoot?: string
    /** Loop session ids already known to the caller; never valid as parents. */
    readonly loopIDs?: ReadonlyArray<string>
}

/**
 * A loop parent must be a live root fleet session. Reject archived and child
 * sessions, loop sessions (including legacy loops that were created as the
 * `fleet` agent under the loop title), known loop ids, and sessions from other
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
 * Pick the root fleet session that should own the background loop session.
 * Returns the most recently active eligible candidate, or `undefined` when no
 * root fleet session exists. The caller must fail in that case instead of
 * attaching the loop to an unrelated session or creating a top-level loop.
 */
export function selectLoopParent(
    sessions: ReadonlyArray<LoopParentCandidate>,
    loopIDs: ReadonlyArray<string> = [],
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
 * Resolve the session that must own the background loop. An explicit parent is
 * used only after the caller has validated it; otherwise the loop attaches to
 * the root coordinator found by the caller. `undefined` means no owner exists,
 * so the caller must fail instead of creating a top-level loop session.
 */
export function pickLoopParent(
    explicitParent: string | undefined,
    coordinator: string | undefined,
): string | undefined {
    if (explicitParent) {
        return explicitParent
    }
    return coordinator || undefined
}

export type LoopArchiveOps = {
    archive(input: { sessionID: string }): Promise<void>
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
    if (typeof value !== "string" || value.trim().length === 0) {
        throw configError(`is missing ${field}; set it to a provider/model reference.`)
    }
    const raw = value.trim()
    if (/\s/.test(raw)) {
        throw configError(`${field} must not contain whitespace; use provider/model.`)
    }
    const hash = raw.indexOf("#")
    const spec = hash === -1 ? raw : raw.slice(0, hash)
    const variant = hash === -1 ? undefined : raw.slice(hash + 1)
    if (variant !== undefined && variant.length === 0) {
        throw configError(`${field} has an empty variant; use provider/model#variant.`)
    }
    const slash = spec.indexOf("/")
    if (slash <= 0 || slash === spec.length - 1) {
        throw configError(`${field} must be a provider/model reference.`)
    }
    const model = { providerID: spec.slice(0, slash), id: spec.slice(slash + 1) }
    return variant === undefined ? model : { ...model, variant }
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
    let parsed: unknown
    try {
        parsed = JSON.parse(configText)
    } catch (error) {
        throw configError(`is not valid JSON: ${describeError(error)}`)
    }
    if (typeof parsed !== "object" || parsed === null || Array.isArray(parsed)) {
        throw configError("must contain a JSON object with an agent_models section.")
    }
    const section = (parsed as { agent_models?: unknown }).agent_models
    if (typeof section !== "object" || section === null || Array.isArray(section)) {
        throw configError("is missing the agent_models section; set fleet, fleet-loop, worker, verifier, and scout.")
    }
    const values = section as Record<string, unknown>
    const routing = {} as Record<AgentModelRole, SessionModel>
    for (const role of AGENT_MODEL_ROLES) {
        routing[role] = parseAgentModel(role, values[role])
    }
    return routing
}

/** The narrow agent editor the server uses to apply configured models. */
export type AgentModelTarget = {
    model?: SessionModel | null
}

export type AgentModelEditor = {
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
 * A freshly created loop session must come back as a child session. Archive
 * the accidental top-level session and return the error the caller must throw.
 * An archive failure is reported with the session id alongside the original
 * refusal instead of replacing or hiding it.
 */
export async function refuseParentlessLoopSession(sessionID: string, ops: LoopArchiveOps): Promise<Error> {
    const refusal =
        `OpenCode created the Fleet loop session ${sessionID} without a parent; ` +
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
    return new Error(
        `Fleet loop session ${sessionID} cannot be archived; refusing to replace it: ${describeError(error)}.`,
        { cause: error },
    )
}

export type LoopSessionInfo = {
    readonly id: string
    readonly parentID?: string | null
    readonly agent?: string | null
    readonly title?: string | null
    readonly location?: {
        readonly directory?: string | null
    } | null
}

export type LoopSessionCreateInput = {
    readonly title: string
    readonly agent: string
    readonly parentID: string
    readonly model: SessionModel
}

export type LoopSessionCreated = LoopSessionInfo

/** Narrow ports the server wires to the OpenCode session host. */
export type LoopSessionDeps = {
    /** Resolve the root fleet session that must own the loop; undefined means none exists. */
    resolveParent(projectRoot: string, parentSessionID?: string): Promise<string | undefined>
    /** Loop session id tracked in memory for this project root, if any. */
    liveSession(projectRoot: string): string | undefined
    /** Drop the in-memory tracking for this project root. */
    forgetSession(projectRoot: string): void
    /** Session metadata, or undefined when the session no longer exists. */
    sessionInfo(sessionID: string): Promise<LoopSessionInfo | undefined>
    /** Persisted per-root loop session key, or undefined when unset. */
    readSessionKey(projectRoot: string): Promise<string | undefined>
    /** Legacy shared loop session key, or undefined when unset. */
    readLegacySessionKey(): Promise<string | undefined>
    rememberSession(projectRoot: string, sessionID: string): Promise<void>
    prepareSession(projectRoot: string, session: LoopSessionInfo, parentSessionID?: string): Promise<void>
    /** Archive a live loop session that cannot be used or replaced in place. */
    retireSession(projectRoot: string, sessionID: string): Promise<void>
    /** Archive a created session that OpenCode returned without a parent. */
    archiveSession(sessionID: string): Promise<void>
    /** The configured loop model; throws a clear config error when unset or invalid. */
    resolveModel(projectRoot: string): SessionModel
    createSession(input: LoopSessionCreateInput): Promise<LoopSessionCreated>
    logError(message: string): void
}

function requireLoopParent(): never {
    throw new Error("Fleet loop sessions must be a subagent of a fleet session. Open a Fleet session and run a tick.")
}

/**
 * Ensure the project root has a live background loop session parented to the
 * resolved root fleet session. Reuse only sessions that are owned by the root
 * and already have a parent; archive orphan sessions and replace them. Never
 * create a top-level loop: fail when no parent resolves or when the created
 * session comes back without a parent.
 */
export async function ensureLoopSession(
    projectRoot: string,
    parentSessionID: string | undefined,
    deps: LoopSessionDeps,
): Promise<string> {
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

    // Migrate the old shared key only when its session belongs to this root.
    const legacy = await deps.readLegacySessionKey().catch(() => undefined)
    if (typeof legacy === "string" && legacy.length > 0 && legacy !== stored) {
        const info = await deps.sessionInfo(legacy)
        if (info && ownsSession(info)) {
            if (info.parentID) {
                await deps.rememberSession(projectRoot, legacy)
                await deps.prepareSession(projectRoot, info, parent)
                return legacy
            }
            if (!parent) requireLoopParent()
            await deps.retireSession(projectRoot, legacy)
        }
    }

    if (!parent) requireLoopParent()
    const model = deps.resolveModel(projectRoot)
    let created: LoopSessionCreated
    try {
        created = await deps.createSession({ title: LOOP_TITLE, agent: LOOP_AGENT, parentID: parent, model })
    } catch (error) {
        throw new Error(
            `Fleet loop sessions require agent ${LOOP_AGENT} and a parent fleet session: ${describeError(error)}. ` +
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
        deps.logError(`[oc-fleet] ${error.message}`)
        throw error
    }
    await deps.rememberSession(projectRoot, created.id)
    await deps.prepareSession(projectRoot, created, parent)
    return created.id
}

export type LoopIdentityOps = {
    switchAgent(input: { sessionID: string; agent: string }): Promise<void>
    update(input: { sessionID: string; title: string }): Promise<void>
}

export type LoopIdentityResult = {
    skipped: boolean
    changedAgent: boolean
    changedTitle: boolean
}

/**
 * Existing loop sessions were created as the main `fleet` agent. Move only the
 * loop session to `fleet-loop`; never touch the coordinator named by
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
