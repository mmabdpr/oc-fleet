import type { SessionQuery, SessionRecord } from "./ports.ts"

/**
 * What the host reports about the loop session at one poll. `null` means the
 * host could not say, which the engine treats as unknown, never as silence.
 */
export type LoopActivity = {
    readonly busy: boolean | null
    readonly lastActivityMs: number | null
    readonly pendingForms: number
}

/** Narrow read-only host query: the loop's busy state, last activity, and open forms. */
export type LoopActivityQuery = Pick<SessionQuery, "get" | "forms">

/**
 * Read the loop session's activity through the query port. A failed lookup is
 * unknown. An unreadable form list counts as one pending form so the engine
 * never restarts a loop that may be waiting on a person.
 */
export async function readLoopActivity(query: LoopActivityQuery, sessionID: string): Promise<LoopActivity> {
    let record: SessionRecord
    try {
        record = await query.get(sessionID)
    } catch {
        return { busy: null, lastActivityMs: null, pendingForms: 0 }
    }
    const busyAt = record.time.busy ?? null
    const idleAt = record.time.idle ?? null
    const busy = busyAt !== null && (idleAt === null || busyAt > idleAt)
    const lastActivityMs = record.time.updated ?? busyAt
    const pendingForms = await query.forms(sessionID).then(
        (forms) => forms.length,
        () => 1,
    )
    return { busy, lastActivityMs, pendingForms }
}

/** The engine's verdict for one stall observation. */
export type LoopStallVerdict = {
    readonly restart?: boolean
    readonly session?: string | null
}

/** Ports the stall poll drives; all host and engine effects go through these. */
export type LoopStallDeps = {
    findLoop(projectRoot: string): Promise<string | undefined>
    activity(sessionID: string): Promise<LoopActivity>
    observe(projectRoot: string, input: Record<string, unknown>): Promise<LoopStallVerdict>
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
    const activity: LoopActivity = session
        ? await deps.activity(session)
        : { busy: null, lastActivityMs: null, pendingForms: 0 }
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
