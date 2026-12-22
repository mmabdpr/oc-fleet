// Owner-session liveness readings: the adapter reports what the host says and
// never decides that a worker is dead.
import assert from "node:assert/strict"
import test from "node:test"
import type { SessionRecord } from "../src/ports.ts"
import { isSessionNotFound, readOwner, readOwners, readSession } from "../src/session-liveness.ts"

function record(time: SessionRecord["time"]): SessionRecord {
    return { id: "ses_owner", time }
}

const IDLE_AT = Date.UTC(2026, 0, 2, 3, 4, 5)

test("isSessionNotFound recognizes explicit not-found signals", () => {
    // Arrange
    const signals = [
        { status: 404 },
        { statusCode: 404 },
        { name: "NotFoundError" },
        new Error("Session not found: ses_1"),
    ]

    // Act
    const results = signals.map(isSessionNotFound)

    // Assert
    assert.deepEqual(results, [true, true, true, true])
})

test("isSessionNotFound rejects transient failures and non-objects", () => {
    // Arrange
    const signals = [{ status: 500 }, new Error("socket hang up"), { message: 7 }, "not found", null, undefined]

    // Act
    const results = signals.map(isSessionNotFound)

    // Assert
    assert.deepEqual(results, [false, false, false, false, false, false])
})

test("readSession reports an archived session as missing", () => {
    // Arrange
    const session = record({ archived: 1, busy: 5 })

    // Act
    const reading = readSession(session)

    // Assert
    assert.deepEqual(reading, { state: "missing" })
})

test("readSession reports a busy session as alive", () => {
    // Arrange
    const session = record({ busy: 10 })

    // Act
    const reading = readSession(session)

    // Assert
    assert.deepEqual(reading, { state: "alive" })
})

test("readSession reports busy after idle as alive", () => {
    // Arrange
    const session = record({ busy: 10, idle: 5 })

    // Act
    const reading = readSession(session)

    // Assert
    assert.deepEqual(reading, { state: "alive" })
})

test("readSession reports idle with the idle-since instant", () => {
    // Arrange
    const session = record({ busy: 5, idle: IDLE_AT })

    // Act
    const reading = readSession(session)

    // Assert
    assert.deepEqual(reading, { state: "idle", idle_since: "2026-01-02T03:04:05.000Z" })
})

test("readSession reports an idle-only session as idle", () => {
    // Arrange
    const session = record({ idle: IDLE_AT })

    // Act
    const reading = readSession(session)

    // Assert
    assert.deepEqual(reading, { state: "idle", idle_since: "2026-01-02T03:04:05.000Z" })
})

test("readSession reports a session without activity times as unknown", () => {
    // Arrange
    const session = record({ updated: 3 })

    // Act
    const reading = readSession(session)

    // Assert
    assert.deepEqual(reading, { state: "unknown" })
})

test("readOwner reports a not-found lookup as missing", async () => {
    // Arrange
    const query = {
        get: async (): Promise<SessionRecord> => {
            throw Object.assign(new Error("gone"), { status: 404 })
        },
    }

    // Act
    const reading = await readOwner(query, "ses_owner")

    // Assert
    assert.deepEqual(reading, { state: "missing" })
})

test("readOwner reports a transient lookup failure as unknown", async () => {
    // Arrange
    const query = {
        get: async (): Promise<SessionRecord> => {
            throw new Error("timeout")
        },
    }

    // Act
    const reading = await readOwner(query, "ses_owner")

    // Assert
    assert.deepEqual(reading, { state: "unknown" })
})

test("readOwners reads each owned task and skips tasks without an owner", async () => {
    // Arrange
    const query = { get: async (id: string): Promise<SessionRecord> => record(id === "ses_a" ? { busy: 1 } : {}) }
    const tasks = [
        { id: "T-1", owner_session: "ses_a" },
        { id: "T-2", owner_session: "ses_b" },
        { id: "T-3", owner_session: null },
        { id: "T-4" },
    ]

    // Act
    const readings = await readOwners(query, tasks)

    // Assert
    assert.deepEqual(readings, { "T-1": { state: "alive" }, "T-2": { state: "unknown" } })
})
