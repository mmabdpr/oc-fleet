import assert from "node:assert/strict"
import test from "node:test"

import { createSpawnActivity } from "../src/spawn-activity.ts"

// Test kind: state-based unit. The tracker owns hold/release state and reads
// through an injected clock; parsing or host calls are outside this module.

function mutableClock(start = 100) {
    let current = start
    return {
        now: () => current,
        set: (value: number) => {
            current = value
        },
    }
}

test("a hold records the child and its start time", () => {
    // Arrange
    const clock = mutableClock(100)
    const activity = createSpawnActivity(clock)

    // Act
    const release = activity.hold("ses_parent", "ses_child")

    // Assert
    assert.equal(typeof release, "function")
    assert.deepEqual(activity.read("ses_parent"), {
        holds: [{ child: "ses_child", startedAt: 100 }],
        lastReleasedAt: null,
    })
})

test("a release records a fresh release time and clears the hold", () => {
    // Arrange
    const clock = mutableClock(100)
    const activity = createSpawnActivity(clock)
    const release = activity.hold("ses_parent", "ses_child")
    clock.set(150)

    // Act
    release()

    // Assert
    assert.deepEqual(activity.read("ses_parent"), { holds: [], lastReleasedAt: 150 })
})

test("a repeated release keeps the first release time", () => {
    // Arrange
    const clock = mutableClock(100)
    const activity = createSpawnActivity(clock)
    const release = activity.hold("ses_parent", "ses_child")
    clock.set(150)
    release()
    clock.set(250)

    // Act
    release()

    // Assert
    assert.deepEqual(activity.read("ses_parent"), { holds: [], lastReleasedAt: 150 })
})

test("releasing one child preserves another held child", () => {
    // Arrange
    const clock = mutableClock(100)
    const activity = createSpawnActivity(clock)
    const releaseFirst = activity.hold("ses_parent", "ses_first")
    const releaseSecond = activity.hold("ses_parent", "ses_second")
    clock.set(200)

    // Act
    releaseFirst()

    // Assert
    assert.deepEqual(activity.read("ses_parent"), {
        holds: [{ child: "ses_second", startedAt: 100 }],
        lastReleasedAt: 200,
    })
    releaseSecond()
})

test("reading never stamps or releases a hold", () => {
    // Arrange
    const clock = mutableClock(100)
    const activity = createSpawnActivity(clock)
    activity.hold("ses_parent", "ses_child")
    clock.set(500)

    // Act
    const first = activity.read("ses_parent")
    const second = activity.read("ses_parent")

    // Assert
    assert.deepEqual(first, { holds: [{ child: "ses_child", startedAt: 100 }], lastReleasedAt: null })
    assert.deepEqual(second, first)
})

test("an unknown parent has no holds and no release time", () => {
    // Arrange
    const activity = createSpawnActivity(mutableClock())

    // Act
    const snapshot = activity.read("ses_missing")

    // Assert
    assert.deepEqual(snapshot, { holds: [], lastReleasedAt: null })
})
