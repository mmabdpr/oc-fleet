import assert from "node:assert/strict"
import test from "node:test"
import {
    MAX_TICK_DECISION_ATTEMPTS,
    classifyTickDecision,
    initialTickDecisionState,
    recordCompactionResult,
    requestTickDecision,
    requestsLoopCompaction,
} from "../src/loop-policy.ts"
import type { LoopDecision, TickDecisionRequest, TickDecisionState } from "../src/loop-policy.ts"

// Boundary kind (R-0003): state-based unit tests for the pure tick decision
// policy. Each table row feeds a state and decision into a helper and checks
// the returned state or step, with no collaborators.

const state = (attempts: number, compactionFailed = false): TickDecisionState => ({ attempts, compactionFailed })
const decision = (action: LoopDecision["action"], reason?: string): LoopDecision =>
    reason === undefined ? ({ action } as LoopDecision) : { action, reason }

test("requestTickDecision asks with the carried compaction flag until the attempt limit", () => {
    // Arrange
    const cases: Array<{
        state: TickDecisionState
        lastReason?: string
        expected: TickDecisionRequest
    }> = [
        { state: initialTickDecisionState, expected: { kind: "decide", compactionFailed: false } },
        { state: state(1, true), expected: { kind: "decide", compactionFailed: true } },
        { state: state(MAX_TICK_DECISION_ATTEMPTS - 1, false), expected: { kind: "decide", compactionFailed: false } },
        {
            state: state(MAX_TICK_DECISION_ATTEMPTS, false),
            lastReason: "still full",
            expected: { kind: "fail", reason: "still full" },
        },
        {
            state: state(MAX_TICK_DECISION_ATTEMPTS, true),
            expected: { kind: "fail", reason: "loop decision failed" },
        },
    ]

    // Act
    const results = cases.map((item) => requestTickDecision(item.state, item.lastReason))

    // Assert
    assert.deepEqual(
        results,
        cases.map((item) => item.expected),
    )
})

test("classifyTickDecision consumes an attempt for compaction and carries the failure flag", () => {
    // Arrange
    const cases: Array<{
        state: TickDecisionState
        decision: LoopDecision
        expected: ReturnType<typeof classifyTickDecision>
    }> = [
        {
            state: initialTickDecisionState,
            decision: decision("compact", "full"),
            expected: { kind: "compact", state: state(1, false) },
        },
        {
            state: state(2, true),
            decision: decision("compact", "full"),
            expected: { kind: "compact", state: state(3, true) },
        },
    ]

    // Act
    const steps = cases.map((item) => classifyTickDecision(item.state, item.decision))

    // Assert
    assert.deepEqual(
        steps,
        cases.map((item) => item.expected),
    )
})

test("classifyTickDecision rotates to a fresh state and resets the failure flag", () => {
    // Arrange
    const cases: Array<{
        state: TickDecisionState
        reason: string
        expected: ReturnType<typeof classifyTickDecision>
    }> = [
        {
            state: state(1, true),
            reason: "overflow",
            expected: { kind: "rotate", reason: "overflow", state: state(2, false) },
        },
        {
            state: state(3, false),
            reason: "limit",
            expected: { kind: "rotate", reason: "limit", state: state(4, false) },
        },
    ]

    // Act
    const steps = cases.map((item) => classifyTickDecision(item.state, { action: "rotate", reason: item.reason }))

    // Assert
    assert.deepEqual(
        steps,
        cases.map((item) => item.expected),
    )
})

test("classifyTickDecision accepts tick and fails other actions with their reason or the fallback", () => {
    // Arrange
    const cases: Array<{ decision: LoopDecision; expected: ReturnType<typeof classifyTickDecision> }> = [
        { decision: decision("tick", "ready"), expected: { kind: "tick" } },
        { decision: decision("wait", "waiting"), expected: { kind: "fail", reason: "waiting" } },
        { decision: decision("wait"), expected: { kind: "fail", reason: "loop decision failed" } },
    ]

    // Act
    const steps = cases.map((item) => classifyTickDecision(initialTickDecisionState, item.decision))

    // Assert
    assert.deepEqual(
        steps,
        cases.map((item) => item.expected),
    )
})

test("recordCompactionResult tracks success and failure without consuming another attempt", () => {
    // Arrange
    const cases: Array<{ state: TickDecisionState; compacted: boolean; expected: TickDecisionState }> = [
        { state: state(1, false), compacted: true, expected: state(1, false) },
        { state: state(1, false), compacted: false, expected: state(1, true) },
        { state: state(2, true), compacted: false, expected: state(2, true) },
        { state: state(2, true), compacted: true, expected: state(2, false) },
    ]

    // Act
    const results = cases.map((item) => recordCompactionResult(item.state, item.compacted))

    // Assert
    assert.deepEqual(
        results,
        cases.map((item) => item.expected),
    )
})

test("tick decision state carries compaction failure across attempts and resets it on rotation", () => {
    // Arrange
    const cases: Array<{
        rounds: Array<{ decision: LoopDecision; compacted?: boolean }>
        expected: TickDecisionRequest
    }> = [
        {
            rounds: [
                { decision: decision("compact", "full"), compacted: false },
                { decision: decision("compact", "full"), compacted: false },
            ],
            expected: { kind: "decide", compactionFailed: true },
        },
        {
            rounds: [
                { decision: decision("compact", "full"), compacted: false },
                { decision: decision("rotate", "overflow") },
            ],
            expected: { kind: "decide", compactionFailed: false },
        },
        {
            rounds: [
                { decision: decision("compact", "still full"), compacted: false },
                { decision: decision("compact", "still full"), compacted: false },
                { decision: decision("compact", "still full"), compacted: false },
                { decision: decision("compact", "still full"), compacted: false },
            ],
            expected: { kind: "fail", reason: "still full" },
        },
    ]

    // Act
    const results = cases.map((item) => {
        let current = initialTickDecisionState
        let lastReason: string | undefined
        for (const round of item.rounds) {
            const step = classifyTickDecision(current, round.decision)
            lastReason = round.decision.reason
            if (step.kind === "compact") {
                current = recordCompactionResult(step.state, round.compacted ?? true)
                continue
            }
            if (step.kind === "rotate") {
                current = step.state
                continue
            }
            throw new Error("unexpected tick decision step")
        }
        return requestTickDecision(current, lastReason)
    })

    // Assert
    assert.deepEqual(
        results,
        cases.map((item) => item.expected),
    )
})

test("requestsLoopCompaction accepts only compact decisions", () => {
    // Arrange
    const cases: Array<{ decision: LoopDecision | undefined; expected: boolean }> = [
        { decision: undefined, expected: false },
        { decision: decision("wait", "waiting"), expected: false },
        { decision: decision("compact", "full"), expected: true },
    ]

    // Act
    const results = cases.map((item) => requestsLoopCompaction(item.decision))

    // Assert
    assert.deepEqual(
        results,
        cases.map((item) => item.expected),
    )
})
