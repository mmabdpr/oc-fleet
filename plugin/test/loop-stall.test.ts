import assert from "node:assert/strict"
import test from "node:test"

import {
    readLoopActivity,
    refreshObserveParams,
    watchLoopStall,
    type LoopActivity,
    type LoopStallDeps,
    type LoopStallVerdict,
} from "../src/loop-stall.ts"
import { createSpawnActivity } from "../src/spawn-activity.ts"
import type { SessionMessage, SessionRecord } from "../src/ports.ts"

// State-based unit tests: the poll talks only to narrow ports, so each case
// drives fakes and asserts the observable calls.

type Time = SessionRecord["time"] & { created?: number }

const query = (
    time: Time | Error,
    forms: readonly unknown[] | Error = [],
    messages: readonly SessionMessage[] | Error = [],
) => ({
    get: async (id: string): Promise<SessionRecord> => {
        if (time instanceof Error) throw time
        return { id, time }
    },
    context: async (): Promise<readonly SessionMessage[]> => {
        if (messages instanceof Error) throw messages
        return messages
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
    assert.deepEqual(activity, {
        busy: true,
        lastActivityMs: 30,
        pendingForms: 2,
        toolInFlight: true,
        contextAgeMs: null,
        contextTokens: 0,
    })
})

test("a session that went idle after busy is not busy", async () => {
    // Arrange
    const port = query({ busy: 10, idle: 20, updated: 25 })

    // Act
    const activity = await readLoopActivity(port, "ses")

    // Assert
    assert.deepEqual(activity, {
        busy: false,
        lastActivityMs: 25,
        pendingForms: 0,
        toolInFlight: false,
        contextAgeMs: null,
        contextTokens: 0,
    })
})

test("a session that never ran is idle and falls back to the busy stamp", async () => {
    // Arrange
    const port = query({})

    // Act
    const activity = await readLoopActivity(port, "ses")

    // Assert
    assert.deepEqual(activity, {
        busy: false,
        lastActivityMs: null,
        pendingForms: 0,
        toolInFlight: false,
        contextAgeMs: null,
        contextTokens: 0,
    })
})

test("busy with no idle stamp is busy and uses the busy time as activity", async () => {
    // Arrange
    const port = query({ busy: 5, idle: null })

    // Act
    const activity = await readLoopActivity(port, "ses")

    // Assert
    assert.deepEqual(activity, {
        busy: true,
        lastActivityMs: 5,
        pendingForms: 0,
        toolInFlight: true,
        contextAgeMs: null,
        contextTokens: 0,
    })
})

test("a failed session lookup is unknown", async () => {
    // Arrange
    const port = query(new Error("gone"))

    // Act
    const activity = await readLoopActivity(port, "ses")

    // Assert
    assert.deepEqual(activity, {
        busy: null,
        lastActivityMs: null,
        pendingForms: 0,
        toolInFlight: null,
        contextAgeMs: null,
        contextTokens: null,
    })
})

test("an unreadable form list counts as one pending form", async () => {
    // Arrange
    const port = query({ busy: 2, updated: 3 }, new Error("forms down"))

    // Act
    const activity = await readLoopActivity(port, "ses")

    // Assert
    assert.equal(activity.pendingForms, 1)
})

test("the context age is the time since creation and the size is the last assistant total", async () => {
    // Arrange
    const messages = [
        { type: "assistant", text: "", tokens: { input: 1, cache: { read: 2 }, output: 3, reasoning: 4 } },
        { type: "user", text: "next" },
    ]
    const port = query({ busy: 5, idle: 9, updated: 9, created: 400 }, [], messages)

    // Act
    const activity = await readLoopActivity(port, "ses", 1000)

    // Assert
    assert.equal(activity.contextAgeMs, 600)
    assert.equal(activity.contextTokens, 10)
})

test("an assistant message without token fields counts as zero and a clock before creation is age zero", async () => {
    // Arrange
    const port = query({ created: 2000 }, [], [{ type: "assistant", text: "", tokens: {} }])

    // Act
    const activity = await readLoopActivity(port, "ses", 1000)

    // Assert
    assert.deepEqual([activity.contextAgeMs, activity.contextTokens], [0, 0])
})

test("without a clock the context age is unknown", async () => {
    // Arrange
    const port = query({ busy: 5, created: 400 })

    // Act
    const activity = await readLoopActivity(port, "ses")

    // Assert
    assert.equal(activity.contextAgeMs, null)
})

test("an unreadable context leaves the size unknown", async () => {
    // Arrange
    const port = query({ busy: 5 }, [], new Error("context down"))

    // Act
    const activity = await readLoopActivity(port, "ses")

    // Assert
    assert.equal(activity.contextTokens, null)
})

const sessionQuery = (records: Readonly<Record<string, Time | Error>>) => ({
    get: async (id: string): Promise<SessionRecord> => {
        if (!(id in records)) throw new Error(`missing session ${id}`)
        const time = records[id]
        if (time instanceof Error) throw time
        return { id, time }
    },
    context: async (): Promise<readonly SessionMessage[]> => [],
    forms: async () => [],
})

test("a held busy child keeps the parent active at the current poll time", async () => {
    // Arrange
    const clock = { current: 600 }
    const activity = createSpawnActivity({ now: () => clock.current })
    activity.hold("ses", "ses_child")
    clock.current = 1000
    const port = sessionQuery({
        ses: { busy: 20, idle: 10, updated: 30 },
        ses_child: { busy: 500 },
    })

    // Act
    const result = await readLoopActivity(port, "ses", 1000, activity)

    // Assert
    assert.equal(result.lastActivityMs, 1000)
})

test("a held busy child without a clock falls back to the hold start", async () => {
    // Arrange
    const clock = { current: 600 }
    const activity = createSpawnActivity({ now: () => clock.current })
    activity.hold("ses", "ses_child")
    const port = sessionQuery({
        ses: { busy: 20, idle: 10, updated: 30 },
        ses_child: { busy: 500 },
    })

    // Act
    const result = await readLoopActivity(port, "ses", null, activity)

    // Assert
    assert.equal(result.lastActivityMs, 600)
})

test("releasing a hold grants a fresh activity window", async () => {
    // Arrange
    const clock = { current: 100 }
    const activity = createSpawnActivity({ now: () => clock.current })
    const release = activity.hold("ses", "ses_child")
    clock.current = 400
    release()
    clock.current = 500
    const port = sessionQuery({
        ses: { busy: 20, idle: 10, updated: 30 },
        ses_child: { busy: 300 },
    })

    // Act
    const result = await readLoopActivity(port, "ses", 500, activity)

    // Assert
    assert.equal(result.lastActivityMs, 400)
})

test("an idle held child ages out to its last idle time", async () => {
    // Arrange
    const clock = { current: 400 }
    const activity = createSpawnActivity({ now: () => clock.current })
    activity.hold("ses", "ses_child")
    const port = sessionQuery({
        ses: { busy: 20, idle: 10, updated: 30 },
        ses_child: { busy: 100, idle: 450 },
    })

    // Act
    const result = await readLoopActivity(port, "ses", 5000, activity)

    // Assert
    assert.equal(result.lastActivityMs, 450)
})

test("an idle held child without an idle stamp ages out from the hold start", async () => {
    // Arrange
    const clock = { current: 400 }
    const activity = createSpawnActivity({ now: () => clock.current })
    activity.hold("ses", "ses_child")
    const port = sessionQuery({
        ses: { busy: 20, idle: 10, updated: 30 },
        ses_child: { busy: null, idle: null },
    })

    // Act
    const result = await readLoopActivity(port, "ses", 5000, activity)

    // Assert
    assert.equal(result.lastActivityMs, 400)
})

test("an unreadable held child reports the current poll time", async () => {
    // Arrange
    const clock = { current: 600 }
    const activity = createSpawnActivity({ now: () => clock.current })
    activity.hold("ses", "ses_child")
    const port = sessionQuery({
        ses: { busy: 20, idle: 10, updated: 30 },
        ses_child: new Error("child offline"),
    })

    // Act
    const result = await readLoopActivity(port, "ses", 1000, activity)

    // Assert
    assert.equal(result.lastActivityMs, 1000)
})

test("an unreadable held child without a clock falls back to the hold start", async () => {
    // Arrange
    const clock = { current: 600 }
    const activity = createSpawnActivity({ now: () => clock.current })
    activity.hold("ses", "ses_child")
    const port = sessionQuery({
        ses: { busy: 20, idle: 10, updated: 30 },
        ses_child: new Error("child offline"),
    })

    // Act
    const result = await readLoopActivity(port, "ses", null, activity)

    // Assert
    assert.equal(result.lastActivityMs, 600)
})

test("an unreadable parent is unknown even with an active hold", async () => {
    // Arrange
    const activity = createSpawnActivity({ now: () => 600 })
    activity.hold("ses", "ses_child")
    const port = sessionQuery({ ses: new Error("parent offline"), ses_child: { busy: 500 } })

    // Act
    const result = await readLoopActivity(port, "ses", 1000, activity)

    // Assert
    assert.deepEqual(result, {
        busy: null,
        lastActivityMs: null,
        pendingForms: 0,
        toolInFlight: null,
        contextAgeMs: null,
        contextTokens: null,
    })
})

test("guardrail: an activity read writes nothing and never stamps the hold", async () => {
    // Arrange
    const activity = createSpawnActivity({ now: () => 600 })
    activity.hold("ses", "ses_child")
    const base = sessionQuery({
        ses: { busy: 20, idle: 10, updated: 30 },
        ses_child: { busy: 500 },
    })
    const writes: string[] = []
    const guarded = new Proxy(base, {
        get(target, property, receiver) {
            if (
                typeof property === "string" &&
                ["create", "move", "remove", "prompt", "wait", "attach", "canMove"].includes(property)
            ) {
                writes.push(property)
                throw new Error(`activity read touched write port ${property}`)
            }
            return Reflect.get(target, property, receiver)
        },
    })

    // Act
    const result = await readLoopActivity(guarded, "ses", 1000, activity)

    // Assert
    assert.equal(result.lastActivityMs, 1000)
    assert.deepEqual(writes, [])
    assert.deepEqual(activity.read("ses"), {
        holds: [{ child: "ses_child", startedAt: 600 }],
        lastReleasedAt: null,
    })
})

const known: LoopActivity = {
    busy: false,
    lastActivityMs: 1,
    pendingForms: 0,
    toolInFlight: false,
    contextAgeMs: 90,
    contextTokens: 7,
}

// Contract test: the JSON the engine's refresh command reads. An absent field means unknown.
test("the refresh parameters carry every known fact under the engine's field names", () => {
    // Arrange
    const activity = known

    // Act
    const params = refreshObserveParams("ses", activity)

    // Assert
    assert.deepEqual(params, { session: "ses", context_age_ms: 90, context_tokens: 7, tool_in_flight: false })
})

test("the refresh parameters omit every unknown fact instead of guessing", () => {
    // Arrange
    const activity: LoopActivity = {
        ...known,
        toolInFlight: null,
        contextAgeMs: null,
        contextTokens: null,
    }

    // Act
    const params = refreshObserveParams("ses", activity)

    // Assert
    assert.deepEqual(params, { session: "ses" })
})

type Calls = {
    refreshes: Record<string, unknown>[]
    observed: Record<string, unknown>[]
    restarts: string[]
    interrupts: string[]
    outcomes: string[]
    warns: string[]
}

const rig = (
    over: Partial<LoopStallDeps> = {},
    verdict: LoopStallVerdict = { restart: true, session: "ses_old" },
    refreshVerdict: LoopStallVerdict = { restart: false },
): { deps: LoopStallDeps; calls: Calls } => {
    const calls: Calls = { refreshes: [], observed: [], restarts: [], interrupts: [], outcomes: [], warns: [] }
    const deps: LoopStallDeps = {
        findLoop: async () => "ses_old",
        activity: async () => ({
            busy: true,
            lastActivityMs: 7,
            pendingForms: 0,
            toolInFlight: true,
            contextAgeMs: 5,
            contextTokens: 6,
        }),
        observeRefresh: async (_root, input) => {
            calls.refreshes.push(input)
            return refreshVerdict
        },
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
        {
            activity: async () => ({
                busy: null,
                lastActivityMs: null,
                pendingForms: 0,
                toolInFlight: null,
                contextAgeMs: null,
                contextTokens: null,
            }),
        },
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

test("a stall restart skips the refresh question", async () => {
    // Arrange
    const { deps, calls } = rig()

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.deepEqual(calls.refreshes, [])
})

test("a healthy loop is asked about a refresh with the host facts and no stall restart", async () => {
    // Arrange
    const { deps, calls } = rig({}, { restart: false })

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.deepEqual(calls.refreshes, [
        { session: "ses_old", context_age_ms: 5, context_tokens: 6, tool_in_flight: true },
    ])
    assert.deepEqual(calls.restarts, [])
})

test("a refresh verdict replaces the loop through the shared restart path", async () => {
    // Arrange
    const { deps, calls } = rig({}, { restart: false }, { restart: true, session: "ses_old" })

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.deepEqual(calls.restarts, ["ses_old"])
    assert.deepEqual(calls.outcomes, ["restarted"])
})

test("no session means no refresh question", async () => {
    // Arrange
    const { deps, calls } = rig({ findLoop: async () => undefined }, { restart: false })

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.deepEqual(calls.refreshes, [])
})

test("a host without the refresh port still polls the stall watchdog", async () => {
    // Arrange
    const { deps, calls } = rig({ observeRefresh: undefined }, { restart: false })

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.equal(calls.observed.length, 1)
})

test("a failed refresh observation is warned and restarts nothing", async () => {
    // Arrange
    const { deps, calls } = rig(
        {
            observeRefresh: async () => {
                throw new Error("engine down")
            },
        },
        { restart: false },
    )

    // Act
    await watchLoopStall("/root", deps)

    // Assert
    assert.match(calls.warns[0] ?? "", /refresh observation failed: engine down/)
    assert.deepEqual(calls.restarts, [])
})
