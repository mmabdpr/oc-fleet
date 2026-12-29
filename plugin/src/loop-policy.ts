/** One engine decision evaluated while admitting a tick. */
export interface LoopDecision {
    action: "tick" | "wait" | "compact" | "rotate"
    reason: string
    phase?: string
    next_tick_at?: string | null
    context_limit?: number
}

/** Maximum decision, compaction, and rotation rounds per tick admission. */
export const MAX_TICK_DECISION_ATTEMPTS = 4

/** State the admission loop carries between engine decisions. */
export interface TickDecisionState {
    readonly attempts: number
    readonly compactionFailed: boolean
}

export const initialTickDecisionState: TickDecisionState = {
    attempts: 0,
    compactionFailed: false,
}

export type TickDecisionRequest =
    { readonly kind: "decide"; readonly compactionFailed: boolean } | { readonly kind: "fail"; readonly reason: string }

export type TickDecisionStep =
    | { readonly kind: "compact"; readonly state: TickDecisionState }
    | { readonly kind: "rotate"; readonly reason: string; readonly state: TickDecisionState }
    | { readonly kind: "tick" }
    | { readonly kind: "fail"; readonly reason: string }

/**
 * Decide whether admission may request another engine decision. Once the
 * attempt limit is spent, admission fails with the last decision reason (or the
 * generic fallback) instead of asking the engine a fifth time.
 */
export function requestTickDecision(state: TickDecisionState, lastReason?: string): TickDecisionRequest {
    if (state.attempts >= MAX_TICK_DECISION_ATTEMPTS) {
        return { kind: "fail", reason: lastReason ?? "loop decision failed" }
    }
    return { kind: "decide", compactionFailed: state.compactionFailed }
}

/**
 * Classify an engine decision into the next admission step. Compaction and
 * rotation consume one attempt; rotation resets any carried compaction failure,
 * while compaction carries it until the caller records the attempt result.
 */
export function classifyTickDecision(state: TickDecisionState, decision: LoopDecision): TickDecisionStep {
    if (decision.action === "compact") {
        return {
            kind: "compact",
            state: { attempts: state.attempts + 1, compactionFailed: state.compactionFailed },
        }
    }
    if (decision.action === "rotate") {
        return {
            kind: "rotate",
            reason: decision.reason,
            state: { attempts: state.attempts + 1, compactionFailed: false },
        }
    }
    if (decision.action === "tick") {
        return { kind: "tick" }
    }
    return { kind: "fail", reason: decisionFailReason(decision.reason) }
}

function decisionFailReason(reason: string | undefined): string {
    return reason ?? "loop decision failed"
}

/** Record whether the compaction attempt succeeded for the next engine decision. */
export function recordCompactionResult(state: TickDecisionState, compacted: boolean): TickDecisionState {
    return { attempts: state.attempts, compactionFailed: !compacted }
}

/** True only when the engine explicitly asks to compact the loop context. */
export function requestsLoopCompaction(decision: LoopDecision | undefined): boolean {
    return decision?.action === "compact"
}
