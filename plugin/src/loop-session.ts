export const LOOP_AGENT = "fleet-loop"
export const LOOP_TITLE = "Fleet loop · background"
export const LOOP_SESSION_KEY = "fleet-loop-session"
export const LOOP_PARENT_KEY = "fleet-loop-parent"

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
    readonly time?: {
        readonly archived?: number
        readonly updated?: number
    }
}

/**
 * Pick the root fleet session that should own the background loop session.
 * Returns the most recently active candidate, or `undefined` when no root
 * fleet session exists. The caller must fail in that case instead of
 * attaching the loop to an unrelated session or creating a top-level loop.
 */
export function selectLoopParent(sessions: ReadonlyArray<LoopParentCandidate>): string | undefined {
    const candidates = sessions.filter(
        (session) => !session.parentID && !session.time?.archived && session.agent === "fleet",
    )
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

const describeError = (error: unknown): string => (error instanceof Error ? error.message : String(error))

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
