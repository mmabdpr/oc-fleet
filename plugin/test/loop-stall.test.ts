import assert from "node:assert/strict"
import test from "node:test"

import { readLoopActivity, watchLoopStall, type LoopStallDeps, type LoopStallVerdict } from "../src/loop-stall.ts"
import type { SessionRecord } from "../src/ports.ts"

// State-based unit tests: the poll talks only to narrow ports, so each case
// drives fakes and asserts the observable calls.

type Time = SessionRecord["time"]

const query = (time: Time | Error, forms: readonly unknown[] | Error = []) => ({
    get: async (id: string): Promise<SessionRecord> => {
        if (time instanceof Error) throw time
        return { id, time }
    },
    forms: async () => {
        if (forms instanceof Error) throw forms
        return forms as never
    },
})

test("a busy session reports its last update and open forms", async () => {
    // Arrange
    const port = query({ busy: 20, idle: 10, updated: 30 }, [{}, {}])

    // Act
    const activity = await readLoopActivity(port, "ses")

    // Assert
    assert.deepEqual(activity, { busy: true, lastActivityMs: 30, pendingForms: 2 })
})

test("a session that went idle after busy is not busy", async () => {
    // Arrange
    const port = query({ busy: 10, idle: 20, updated: 25 })

    // Act
    const activity = await readLoopActivity(port, "ses")

    // Assert
    assert.deepEqual(activity, { busy: false, lastActivityMs: 25, pendingForms: 0 })
})

test("a session that never ran is idle and falls back to the busy stamp", async () => {
    // Arrange
    const port = query({})

    // Act
    const activity = await readLoopActivity(port, "ses")

    // Assert
    assert.deepEqual(activity, { busy: false, lastActivityMs: null, pendingForms: 0 })
})

test("busy with no idle stamp is busy and uses the busy time as activity", async () => {
    // Arrange
    const port = query({ busy: 5, idle: null })

    // Act
    const activity = await readLoopActivity(port, "ses")

    // Assert
    assert.deepEqual(activity, { busy: true, lastActivityMs: 5, pendingForms: 0 })
})

test("a failed session lookup is unknown", async () => {
    // Arrange
    const port = query(new Error("gone"))

    // Act
    const activity = await readLoopActivity(port, "ses")

    // Assert
    assert.deepEqual(activity, { busy: null, lastActivityMs: null, pendingForms: 0 })
})

test("an unreadable form list counts as one pending form", async () => {
    // Arrange
    const port = query({ busy: 2, updated: 3 }, new Error("forms down"))

    // Act
    const activity = await readLoopActivity(port, "ses")

    // Assert
    assert.equal(activity.pendingForms, 1)
})

type Calls = {
    observed: Record<string, unknown>[]
    restarts: string[]
    interrupts: string[]
    outcomes: string[]
    warns: string[]
}

const rig = (
    over: Partial<LoopStallDeps> = {},
    verdict: LoopStallVerdict = { restart: true, session: "ses_old" },
): { deps: LoopStallDeps; calls: Calls } => {
    const calls: Calls = { observed: [], restarts: [], interrupts: [], outcomes: [], warns: [] }
    const deps: LoopStallDeps = {
        findLoop: async () => "ses_old",
        activity: async () => ({ busy: true, lastActivityMs: 7, pendingForms: 0 }),
        observe: async (_root, input) => {
            calls.observed.push(input)
            return verdict
        },
        restart: async (_root, expected) => {
            calls.restarts.push(expected)
            return { action: "restarted" }
        },
        interrupt: async (id) => {
            calls.interrupts.push(id)
        },
        recordOutcome: async (_root, _session, outcome) => {
            calls.outcomes.push(outcome)
        },
        warn: (line) => calls.warns.push(line),
        ...over,
    }
    return { deps, calls }
}

test("a stalled loop is replaced, its turn interrupted, and the outcome recorded", async () => {
    // Arrange
    const { deps, calls } = rig()

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.deepEqual(calls.observed, [{ session: "ses_old", busy: true, last_activity_ms: 7, pending_forms: 0 }])
    assert.deepEqual(calls.restarts, ["ses_old"])
    assert.deepEqual(calls.interrupts, ["ses_old"])
    assert.deepEqual(calls.outcomes, ["restarted"])
})

test("no loop session still reports an observation and restarts nothing", async () => {
    // Arrange
    const { deps, calls } = rig({ findLoop: async () => undefined }, { restart: false })

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.deepEqual(calls.observed, [{ pending_forms: 0 }])
    assert.deepEqual(calls.restarts, [])
})

test("a failing loop lookup is treated as no session", async () => {
    // Arrange
    const { deps, calls } = rig(
        {
            findLoop: async () => {
                throw new Error("storage")
            },
        },
        { restart: false },
    )

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.deepEqual(calls.observed, [{ pending_forms: 0 }])
})

test("unknown activity omits busy and the activity stamp", async () => {
    // Arrange
    const { deps, calls } = rig(
        { activity: async () => ({ busy: null, lastActivityMs: null, pendingForms: 0 }) },
        { restart: false },
    )

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.deepEqual(calls.observed, [{ session: "ses_old", pending_forms: 0 }])
})

test("a verdict that does not ask for a restart leaves the loop alone", async () => {
    // Arrange
    const { deps, calls } = rig({}, { restart: false })

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.deepEqual(calls.restarts, [])
    assert.deepEqual(calls.outcomes, [])
})

test("a restart request without a session is ignored", async () => {
    // Arrange
    const { deps, calls } = rig({}, { restart: true, session: null })

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.deepEqual(calls.restarts, [])
})

test("a failed observation is warned and does not throw", async () => {
    // Arrange
    const { deps, calls } = rig({
        observe: async () => {
            throw new Error("engine down")
        },
    })

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.match(calls.warns[0] ?? "", /observation failed: engine down/)
    assert.deepEqual(calls.restarts, [])
})

test("a restart that did not replace the loop is recorded without interrupting", async () => {
    // Arrange
    const { deps, calls } = rig({ restart: async () => ({ action: "unchanged" }) })

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.deepEqual(calls.interrupts, [])
    assert.deepEqual(calls.outcomes, ["unchanged"])
})

test("a restart result with no action is recorded as failed", async () => {
    // Arrange
    const { deps, calls } = rig({ restart: async () => ({}) })

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.deepEqual(calls.outcomes, ["failed"])
})

test("a restart that throws is warned and recorded as failed", async () => {
    // Arrange
    const { deps, calls } = rig({
        restart: async () => {
            throw "boom"
        },
    })

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.match(calls.warns[0] ?? "", /restart failed: boom/)
    assert.deepEqual(calls.outcomes, ["failed"])
})

test("an interrupt failure is warned and the outcome is still recorded", async () => {
    // Arrange
    const { deps, calls } = rig({
        interrupt: async () => {
            throw new Error("abort refused")
        },
    })

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.match(calls.warns[0] ?? "", /could not interrupt.*abort refused/)
    assert.deepEqual(calls.outcomes, ["restarted"])
})

test("an outcome recording failure is warned and does not throw", async () => {
    // Arrange
    const { deps, calls } = rig({
        recordOutcome: async () => {
            throw new Error("rpc closed")
        },
    })

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.match(calls.warns[0] ?? "", /could not record.*rpc closed/)
})
