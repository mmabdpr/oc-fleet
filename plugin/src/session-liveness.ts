import type { SessionQuery, SessionRecord } from "./ports.ts"

/**
 * One owner-session reading sent to the engine. The engine decides whether the
 * owner is dead; this adapter only reports what the host says. A reading it is
 * not sure about is `unknown`, which the engine never acts on.
 */
export type OwnerReading =
    { readonly state: "alive" | "missing" | "unknown" } | { readonly state: "idle"; readonly idle_since: string }

/** Readings keyed by task id, in the shape the engine's `owner_liveness` parameter takes. */
export type OwnerLivenessMap = Record<string, OwnerReading>

/** A task in progress, as far as liveness is concerned. */
export type OwnedTask = { readonly id: string; readonly owner_session?: string | null }

/**
 * Whether a lookup error means the host no longer has the session. Only an
 * explicit not-found signal counts; a timeout or transport failure is not
 * evidence that the worker died.
 */
export function isSessionNotFound(error: unknown): boolean {
    if (typeof error !== "object" || error === null) {
        return false
    }
    const candidate = error as { status?: unknown; statusCode?: unknown; name?: unknown; message?: unknown }
    if (candidate.status === 404 || candidate.statusCode === 404) {
        return true
    }
    if (candidate.name === "NotFoundError") {
        return true
    }
    return typeof candidate.message === "string" && /\bnot found\b/i.test(candidate.message)
}

/** Map one host session record to a reading. */
export function readSession(record: SessionRecord): OwnerReading {
    if (record.time.archived) {
        return { state: "missing" }
    }
    const busy = record.time.busy ?? null
    const idle = record.time.idle ?? null
    if (busy !== null && (idle === null || busy > idle)) {
        return { state: "alive" }
    }
    if (idle !== null) {
        return { state: "idle", idle_since: new Date(idle).toISOString() }
    }
    return { state: "unknown" }
}

/** Read one owner session through the read-only query port. */
export async function readOwner(query: Pick<SessionQuery, "get">, sessionID: string): Promise<OwnerReading> {
    try {
        return readSession(await query.get(sessionID))
    } catch (error) {
        return isSessionNotFound(error) ? { state: "missing" } : { state: "unknown" }
    }
}

/**
 * Build the liveness map for every task that has an owner session. Tasks
 * without one are left out, so the engine treats them as unknown.
 */
export async function readOwners(
    query: Pick<SessionQuery, "get">,
    tasks: readonly OwnedTask[],
): Promise<OwnerLivenessMap> {
    const entries = await Promise.all(
        tasks
            .filter((task): task is OwnedTask & { owner_session: string } => Boolean(task.owner_session))
            .map(async (task) => [task.id, await readOwner(query, task.owner_session)] as const),
    )
    return Object.fromEntries(entries)
}
