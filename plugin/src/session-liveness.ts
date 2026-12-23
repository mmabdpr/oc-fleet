import type { SessionQuery, SessionRecord } from "./ports.ts"

/** What the host says about one owner session. `unknown` is never acted on. */
export type OwnerState =
    { readonly state: "alive" | "missing" | "unknown" } | { readonly state: "idle"; readonly idle_since: string }

/**
 * The claim a reading was taken against. The engine releases a task only while
 * its row still carries exactly this owner session, lease, and attempt count.
 */
export type OwnerClaim = {
    readonly owner_session: string | null
    readonly lease_until: string | null
    readonly attempts: number
}

/** One owner-session reading sent to the engine, bound to the observed claim. */
export type OwnerReading = OwnerState & OwnerClaim

/** Readings keyed by task id, in the shape the engine's `owner_liveness` parameter takes. */
export type OwnerLivenessMap = Record<string, OwnerReading>

/** A task in progress, as far as liveness is concerned. */
export type OwnedTask = {
    readonly id: string
    readonly owner_session?: string | null
    readonly lease_until?: string | null
    readonly attempts?: number
}

/**
 * Whether a lookup error is the host's typed not-found error for exactly the
 * requested session. Generic 404s, other not-found errors (for example a
 * missing location), and timeouts say nothing about the worker, so they are
 * not evidence that it died.
 */
export function isSessionNotFound(error: unknown, sessionID: string): boolean {
    if (typeof error !== "object" || error === null) {
        return false
    }
    const candidate = error as { _tag?: unknown; sessionID?: unknown }
    return candidate._tag === "SessionNotFoundError" && candidate.sessionID === sessionID
}

/** Map one host session record to a state. */
export function readSession(record: SessionRecord): OwnerState {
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
export async function readOwner(query: Pick<SessionQuery, "get">, sessionID: string): Promise<OwnerState> {
    try {
        return readSession(await query.get(sessionID))
    } catch (error) {
        return isSessionNotFound(error, sessionID) ? { state: "missing" } : { state: "unknown" }
    }
}

/**
 * Build the liveness map for every task in progress. A task with no owner
 * session is `unknown`, so the engine never acts on it and the report still
 * lists it.
 */
export async function readOwners(
    query: Pick<SessionQuery, "get">,
    tasks: readonly OwnedTask[],
): Promise<OwnerLivenessMap> {
    const entries = await Promise.all(
        tasks.map(async (task) => {
            const session = task.owner_session ?? null
            const state: OwnerState = session ? await readOwner(query, session) : { state: "unknown" }
            const reading: OwnerReading = {
                ...state,
                owner_session: session,
                lease_until: task.lease_until ?? null,
                attempts: task.attempts ?? -1,
            }
            return [task.id, reading] as const
        }),
    )
    return Object.fromEntries(entries)
}

/** Keep the observed claim but replace the state with a fresh reading. */
function rebind(reading: OwnerReading, fresh: OwnerState): OwnerReading {
    const { owner_session, lease_until, attempts } = reading
    return { owner_session, lease_until, attempts, ...fresh }
}

/** Whether a reading is an idle owner that must be re-read before the engine may act on it. */
export function needsConfirmation(reading: OwnerReading): reading is IdleReading {
    return reading.state === "idle" && Boolean(reading.owner_session)
}

/** An idle reading of a task that has an owner session to re-read. */
export type IdleReading = OwnerReading & {
    readonly state: "idle"
    readonly idle_since: string
    readonly owner_session: string
}

/**
 * Re-read one idle owner. The caller sends the result to the engine right
 * away, on its own, so a worker that resumed while other lookups ran is not
 * released on a stale idle reading. The reading is kept only while the session
 * is still idle since the same moment; otherwise the fresh reading replaces it.
 */
export async function confirmReading(query: Pick<SessionQuery, "get">, reading: IdleReading): Promise<OwnerReading> {
    const fresh = await readOwner(query, reading.owner_session)
    const unchanged = fresh.state === "idle" && fresh.idle_since === reading.idle_since
    return unchanged ? reading : rebind(reading, fresh)
}

/** What the tick reports for one task after reconciliation. */
export type OwnerDisposition = "requeued" | "blocked" | "alive" | "idle" | "missing" | "unknown"

/** One recovered task, as the engine's recover command reports it. */
export type RecoveredOwner = { readonly id: string; readonly status?: string; readonly cause?: string }

/** The per-task verdict the tick carries to the loop agent. */
export type OwnerReport = {
    readonly id: string
    readonly owner_session: string | null
    readonly liveness: OwnerState["state"]
    readonly idle_since: string | null
    readonly disposition: OwnerDisposition
}

/**
 * Combine the readings taken before recovery with what recovery released, so a
 * released task stays in the report. `missing` or `idle` without a release
 * means the engine kept the task: the owner is within grace or the claim moved.
 */
export function reportOwners(readings: OwnerLivenessMap, recovered: readonly RecoveredOwner[]): OwnerReport[] {
    const released = new Map(recovered.filter((task) => task.cause === "dead_owner_requeued").map((t) => [t.id, t]))
    return Object.entries(readings).map(([id, reading]) => {
        const task = released.get(id)
        return {
            id,
            owner_session: reading.owner_session,
            liveness: reading.state,
            idle_since: reading.state === "idle" ? reading.idle_since : null,
            disposition: task ? (task.status === "blocked" ? "blocked" : "requeued") : reading.state,
        }
    })
}
