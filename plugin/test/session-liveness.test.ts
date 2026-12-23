// Owner-session liveness readings: the adapter reports what the host says and
// never decides that a worker is dead.
import assert from "node:assert/strict"
import test from "node:test"
import type { SessionRecord } from "../src/ports.ts"
import {
    confirmReading,
    type ArchivedReading,
    isSessionNotFound,
    type IdleReading,
    needsConfirmation,
    readOwner,
    readOwners,
    readSession,
    reportOwners,
    type OwnerLivenessMap,
    type OwnerReading,
} from "../src/session-liveness.ts"

function record(time: SessionRecord["time"]): SessionRecord {
    return { id: "ses_owner", time }
}

const IDLE_AT = Date.UTC(2026, 0, 2, 3, 4, 5)
const IDLE_SINCE = "2026-01-02T03:04:05.000Z"

test("isSessionNotFound recognizes the typed error for the requested session", () => {
    // Arrange
    const error = { _tag: "SessionNotFoundError", sessionID: "ses_owner", message: "gone" }

    // Act
    const result = isSessionNotFound(error, "ses_owner")

    // Assert
    assert.equal(result, true)
})

const NOT_EVIDENCE: Array<[string, unknown]> = [
    ["a generic 404", { status: 404 }],
    ["a status-code 404", { statusCode: 404 }],
    ["a NotFoundError name", { name: "NotFoundError" }],
    ["a not-found message", new Error("Session not found: ses_owner")],
    ["a missing location", { _tag: "LocationNotFoundError", message: "location not found" }],
    ["a different session", { _tag: "SessionNotFoundError", sessionID: "ses_other" }],
    ["a server error", { status: 500 }],
    ["a string", "not found"],
    ["null", null],
    ["undefined", undefined],
]

for (const [label, error] of NOT_EVIDENCE) {
    test(`isSessionNotFound does not treat ${label} as a missing session`, () => {
        // Act
        const result = isSessionNotFound(error, "ses_owner")

        // Assert
        assert.equal(result, false)
    })
}

test("readSession reports an archived session as missing", () => {
    // Arrange
    const session = record({ archived: 1 })

    // Act
    const reading = readSession(session)

    // Assert
    assert.deepEqual(reading, { state: "missing", archived: true })
})

test("readSession reports an archived busy session as alive", () => {
    // Arrange
    const session = record({ archived: 1, busy: 5 })

    // Act
    const reading = readSession(session)

    // Assert
    assert.deepEqual(reading, { state: "alive" })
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
            throw { _tag: "SessionNotFoundError", sessionID: "ses_owner", message: "gone" }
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

test("readOwner reports a generic 404 lookup as unknown", async () => {
    // Arrange
    const query = {
        get: async (): Promise<SessionRecord> => {
            throw Object.assign(new Error("gone"), { status: 404 })
        },
    }

    // Act
    const reading = await readOwner(query, "ses_owner")

    // Assert
    assert.deepEqual(reading, { state: "unknown" })
})

test("readOwners binds each reading to the observed claim and lists tasks without an owner as unknown", async () => {
    // Arrange
    const query = { get: async (id: string): Promise<SessionRecord> => record(id === "ses_a" ? { busy: 1 } : {}) }
    const tasks = [
        { id: "T-1", owner_session: "ses_a", lease_until: "2026-01-01T00:00:00Z", attempts: 2 },
        { id: "T-2", owner_session: "ses_b" },
        { id: "T-3", owner_session: null },
        { id: "T-4" },
    ]

    // Act
    const readings = await readOwners(query, tasks)

    // Assert
    assert.deepEqual(readings, {
        "T-1": { state: "alive", owner_session: "ses_a", lease_until: "2026-01-01T00:00:00Z", attempts: 2 },
        "T-2": { state: "unknown", owner_session: "ses_b", lease_until: null, attempts: -1 },
        "T-3": { state: "unknown", owner_session: null, lease_until: null, attempts: -1 },
        "T-4": { state: "unknown", owner_session: null, lease_until: null, attempts: -1 },
    })
})

const CLAIM = { lease_until: null, attempts: 1 } as const

test("needsConfirmation confirms an idle owner", () => {
    // Arrange
    const reading: OwnerReading = { state: "idle", idle_since: IDLE_SINCE, owner_session: "ses_owner", ...CLAIM }

    // Act
    const confirm = needsConfirmation(reading)

    // Assert
    assert.equal(confirm, true)
})

test("needsConfirmation confirms an archived owner", () => {
    // Arrange
    const reading: OwnerReading = { state: "missing", archived: true, owner_session: "ses_owner", ...CLAIM }

    // Act
    const confirm = needsConfirmation(reading)

    // Assert
    assert.equal(confirm, true)
})

test("needsConfirmation leaves an alive owner settled", () => {
    // Arrange
    const reading: OwnerReading = { state: "alive", owner_session: "ses_owner", ...CLAIM }

    // Act
    const confirm = needsConfirmation(reading)

    // Assert
    assert.equal(confirm, false)
})

test("needsConfirmation leaves a missing owner without an archive settled", () => {
    // Arrange
    const reading: OwnerReading = { state: "missing", owner_session: "ses_owner", ...CLAIM }

    // Act
    const confirm = needsConfirmation(reading)

    // Assert
    assert.equal(confirm, false)
})

test("needsConfirmation leaves an ownerless reading settled", () => {
    // Arrange
    const reading: OwnerReading = { state: "alive", owner_session: null, ...CLAIM }

    // Act
    const confirm = needsConfirmation(reading)

    // Assert
    assert.equal(confirm, false)
})

test("confirmReading keeps an archived reading while the session stays archived", async () => {
    // Arrange
    const query = { get: async (): Promise<SessionRecord> => record({ archived: 1 }) }
    const reading: ArchivedReading = {
        state: "missing",
        archived: true,
        owner_session: "ses_owner",
        ...CLAIM,
    }

    // Act
    const confirmed = await confirmReading(query, reading)

    // Assert
    assert.deepEqual(confirmed, reading)
})

test("confirmReading reports an archived owner that resumed as alive", async () => {
    // Arrange
    const query = { get: async (): Promise<SessionRecord> => record({ busy: 7 }) }
    const reading: ArchivedReading = {
        state: "missing",
        archived: true,
        owner_session: "ses_owner",
        ...CLAIM,
    }

    // Act
    const confirmed = await confirmReading(query, reading)

    // Assert
    assert.deepEqual(confirmed, { state: "alive", owner_session: "ses_owner", ...CLAIM })
})

test("confirmReading keeps an idle reading while the owner is still idle since the same moment", async () => {
    // Arrange
    const query = { get: async (): Promise<SessionRecord> => record({ idle: IDLE_AT }) }
    const reading: IdleReading = { state: "idle", idle_since: IDLE_SINCE, owner_session: "ses_owner", ...CLAIM }

    // Act
    const confirmed = await confirmReading(query, reading)

    // Assert
    assert.deepEqual(confirmed, reading)
})

test("confirmReading reports an owner idle since a later moment with the fresh idle moment", async () => {
    // Arrange
    const later = Date.UTC(2026, 0, 2, 3, 5, 6)
    const query = { get: async (): Promise<SessionRecord> => record({ idle: later }) }
    const reading: IdleReading = { state: "idle", idle_since: IDLE_SINCE, owner_session: "ses_owner", ...CLAIM }

    // Act
    const confirmed = await confirmReading(query, reading)

    // Assert
    assert.deepEqual(confirmed, {
        state: "idle",
        idle_since: "2026-01-02T03:05:06.000Z",
        owner_session: "ses_owner",
        ...CLAIM,
    })
})

test("reportOwners keeps released tasks and names each disposition", () => {
    // Arrange
    const claim = { lease_until: null, attempts: 1 }
    const readings: OwnerLivenessMap = {
        "T-1": { state: "missing", owner_session: "ses_1", ...claim },
        "T-2": { state: "missing", owner_session: "ses_2", ...claim },
        "T-3": { state: "idle", idle_since: "2026-01-01T00:00:00.000Z", owner_session: "ses_3", ...claim },
        "T-4": { state: "alive", owner_session: "ses_4", ...claim },
    }
    const recovered = [
        { id: "T-1", status: "ready", cause: "dead_owner_requeued" },
        { id: "T-2", status: "blocked", cause: "dead_owner_requeued" },
        { id: "T-9", status: "ready", cause: "lease_expired" },
    ]

    // Act
    const report = reportOwners(readings, recovered)

    // Assert
    assert.deepEqual(
        report.map((entry) => [entry.id, entry.liveness, entry.idle_since, entry.disposition]),
        [
            ["T-1", "missing", null, "requeued"],
            ["T-2", "missing", null, "blocked"],
            ["T-3", "idle", "2026-01-01T00:00:00.000Z", "idle"],
            ["T-4", "alive", null, "alive"],
        ],
    )
})
