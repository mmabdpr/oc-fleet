import type { SessionMessage, SessionQuery, SessionRecord } from "./ports.ts"
import type { HeldSpawn, SpawnActivity, SpawnActivitySnapshot } from "./spawn-activity.ts"

/**
 * What the host reports about the loop session at one poll. `null` means the
 * host could not say, which the engine treats as unknown, never as silence.
 */
export interface LoopActivity {
    readonly busy: boolean | null
    readonly lastActivityMs: number | null
    readonly pendingForms: number
    /** Whether the busy session is mid-turn (and so possibly mid tool call); null when unknown. */
    readonly toolInFlight: boolean | null
    /** Milliseconds since the session was created; null when the host reports no creation time. */
    readonly contextAgeMs: number | null
    /** Tokens the last assistant message reports; null when the context could not be read. */
    readonly contextTokens: number | null
}

const UNKNOWN_ACTIVITY: LoopActivity = {
    busy: null,
    lastActivityMs: null,
    pendingForms: 0,
    toolInFlight: null,
    contextAgeMs: null,
    contextTokens: null,
}

/** Narrow read-only host query: the loop's busy state, last activity, and open forms. */
export type LoopActivityQuery = Pick<SessionQuery, "get" | "forms" | "context">

const NO_SPAWNS: SpawnActivitySnapshot = { holds: [], lastReleasedAt: null }

function maxTimestamp(...values: readonly (number | null)[]): number | null {
    const known = values.filter((value): value is number => value !== null)
    return known.length === 0 ? null : Math.max(...known)
}

async function heldChildActivity(query: LoopActivityQuery, hold: HeldSpawn, nowMs: number | null): Promise<number> {
    let child: SessionRecord
    try {
        child = await query.get(hold.child)
    } catch {
        return nowMs ?? hold.startedAt
    }
    const busyAt = child.time.busy ?? null
    const idleAt = child.time.idle ?? null
    const busy = busyAt !== null && (idleAt === null || busyAt > idleAt)
    if (busy) return nowMs ?? hold.startedAt
    return Math.max(hold.startedAt, idleAt ?? hold.startedAt)
}

/**
 * Read the loop session's activity through the query port. A failed lookup is
 * unknown. An unreadable form list counts as one pending form so the engine
 * never restarts a loop that may be waiting on a person. A held spawn keeps
 * the parent active while its child is busy or unreadable, and ages out with
 * an idle child or a released hold.
 */
export async function readLoopActivity(
    query: LoopActivityQuery,
    sessionID: string,
    nowMs: number | null = null,
    spawnActivity?: SpawnActivity,
): Promise<LoopActivity> {
    let record: SessionRecord
    try {
        record = await query.get(sessionID)
    } catch {
        return UNKNOWN_ACTIVITY
    }
    const busyAt = record.time.busy ?? null
    const idleAt = record.time.idle ?? null
    const busy = busyAt !== null && (idleAt === null || busyAt > idleAt)
    const snapshot = spawnActivity?.read(sessionID) ?? NO_SPAWNS
    let lastActivityMs = maxTimestamp(record.time.updated ?? busyAt, snapshot.lastReleasedAt)
    for (const hold of snapshot.holds) {
        lastActivityMs = maxTimestamp(lastActivityMs, await heldChildActivity(query, hold, nowMs))
    }
    const pendingForms = await query.forms(sessionID).then(
        (forms) => forms.length,
        () => 1,
    )
    const created = (record.time as { readonly created?: number | null }).created ?? null
    const contextTokens = await query.context(sessionID).then(
        (messages) => lastAssistantTokens(messages),
        () => null,
    )
    return {
        busy,
        lastActivityMs,
        pendingForms,
        toolInFlight: busy,
        contextAgeMs: created === null || nowMs === null ? null : Math.max(0, nowMs - created),
        contextTokens,
    }
}

function lastAssistantTokens(messages: readonly SessionMessage[]): number {
    const last = [...messages].reverse().find((entry) => entry.type === "assistant" && entry.tokens !== undefined)
    const tokens = last?.tokens
    return tokens ? (tokens.input ?? 0) + (tokens.cache?.read ?? 0) + (tokens.output ?? 0) + (tokens.reasoning ?? 0) : 0
}

/** The parameters of one refresh observation. An absent field means unknown, never zero or false. */
export function refreshObserveParams(session: string, activity: LoopActivity): Record<string, unknown> {
    return {
        session,
        ...(activity.contextAgeMs === null ? {} : { context_age_ms: activity.contextAgeMs }),
        ...(activity.contextTokens === null ? {} : { context_tokens: activity.contextTokens }),
        ...(activity.toolInFlight === null ? {} : { tool_in_flight: activity.toolInFlight }),
    }
}

/** The engine's verdict for one stall or refresh observation. */
export interface LoopStallVerdict {
    readonly restart?: boolean
    readonly session?: string | null
}

/** Ports the stall poll drives; all host and engine effects go through these. */
export interface LoopStallDeps {
    findLoop(projectRoot: string): Promise<string | undefined>
    activity(sessionID: string): Promise<LoopActivity>
    observe(projectRoot: string, input: Record<string, unknown>): Promise<LoopStallVerdict>
    /** Ask the engine whether a stale context may be replaced; absent on hosts that do not wire it. */
    observeRefresh?(projectRoot: string, input: Record<string, unknown>): Promise<LoopStallVerdict>
    restart(projectRoot: string, expectedSession: string): Promise<{ readonly action?: string }>
    interrupt(sessionID: string): Promise<void>
    recordOutcome(projectRoot: string, session: string, outcome: string): Promise<void>
    warn(line: string): void
}

const describe = (error: unknown): string => (error instanceof Error ? error.message : String(error))

/**
 * One watchdog poll for a root: report the loop session to the engine and, when
 * the engine says the busy loop is stalled, replace it through the shared
 * restart path and interrupt the old turn so it cannot keep blocking ticks.
 * The engine owns every timing and eligibility decision.
 */
export async function watchLoopStall(projectRoot: string, deps: LoopStallDeps): Promise<void> {
    const session = await deps.findLoop(projectRoot).catch(() => undefined)
    const activity: LoopActivity = session ? await deps.activity(session) : UNKNOWN_ACTIVITY
    let verdict: LoopStallVerdict
    try {
        verdict = await deps.observe(projectRoot, {
            ...(session ? { session } : {}),
            ...(activity.busy === null ? {} : { busy: activity.busy }),
            ...(activity.lastActivityMs === null ? {} : { last_activity_ms: activity.lastActivityMs }),
            pending_forms: activity.pendingForms,
        })
    } catch (error) {
        deps.warn(`[oc-fleet] loop stall observation failed: ${describe(error)}`)
        return
    }
    if (!verdict.restart && session && deps.observeRefresh) {
        // A stall verdict wins; otherwise ask whether a stale context may be replaced now.
        // The same restart path runs below, and the engine never asks while work is in flight.
        try {
            verdict = await deps.observeRefresh(projectRoot, refreshObserveParams(session, activity))
        } catch (error) {
            deps.warn(`[oc-fleet] loop refresh observation failed: ${describe(error)}`)
            return
        }
    }
    if (!verdict.restart || !verdict.session) {
        return
    }
    const target = verdict.session
    let outcome: string
    try {
        const result = await deps.restart(projectRoot, target)
        outcome = result.action ?? "failed"
        if (outcome === "restarted") {
            await deps.interrupt(target).catch((error: unknown) => {
                deps.warn(`[oc-fleet] could not interrupt the stalled loop turn: ${describe(error)}`)
            })
        }
    } catch (error) {
        outcome = "failed"
        deps.warn(`[oc-fleet] loop stall restart failed: ${describe(error)}`)
    }
    await deps.recordOutcome(projectRoot, target, outcome).catch((error: unknown) => {
        deps.warn(`[oc-fleet] could not record the loop stall outcome: ${describe(error)}`)
    })
}
