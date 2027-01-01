import assert from "node:assert/strict"
import test from "node:test"
import type { Plugin } from "@opencode/plugin"
import {
    createSessionClient,
    type SessionClient,
    type SessionForm,
    type SessionHost,
    type SessionMessage,
    type SessionRecord,
} from "../../src/ports.ts"
import { defineContractSuite, type ContractCase } from "./contract-suite.ts"

// Boundary kind (R-0003): contract tests for the session port. The same
// semantic cases run for the read (SessionQuery) and write (SessionCommand)
// views against the OpenCode host adapter and the exported memory client; the
// denied host is the crash-test double for the failure response of every host
// call. A collaboration test that stubs a host result points at the matching
// case here, and an expectation points at the action the case states.
//
// The runtime OpenCode host is only available inside OpenCode, so the happy
// host below is the structural contract boundary. `SessionSdkConformance`
// keeps that boundary honest against the installed SDK at typecheck time.

type RealSessionHost = Plugin.Context["session"]
type Assert<T extends true> = T
type IsAny<T> = 0 extends 1 & T ? true : false
type RealUserFiles = NonNullable<
    Extract<Awaited<ReturnType<RealSessionHost["context"]>>[number], { type: "user" }>["files"]
>
type RealAssistantMessage = Extract<Awaited<ReturnType<RealSessionHost["context"]>>[number], { type: "assistant" }>
type AdapterFiles = NonNullable<SessionMessage["files"]>
type RealListInput = NonNullable<Parameters<RealSessionHost["list"]>[0]>
type RealListResult = Awaited<ReturnType<RealSessionHost["list"]>>
type AdapterListInput = Parameters<SessionHost["list"]>[0]
type AdapterListResult = Awaited<ReturnType<SessionHost["list"]>>
type AdapterListNextCursor = NonNullable<AdapterListResult["cursor"]>["next"]
type RealMoveInput = NonNullable<Parameters<NonNullable<RealSessionHost["move"]>>[0]>
type AdapterMoveInput = NonNullable<Parameters<NonNullable<SessionHost["move"]>>[0]>

/**
 * Compile-time structural checks against the installed OpenCode SDK. These
 * fail `npm run typecheck` if the real session surface stops satisfying the
 * narrow `SessionHost` methods the adapter calls.
 *
 * The `context` result is the SDK message union, so only its input shape, user
 * files, and assistant messages are asserted.
 */
export type SessionSdkConformance = {
    realHostIsTyped: Assert<IsAny<RealSessionHost> extends false ? true : false>
    get: Assert<RealSessionHost["get"] extends SessionHost["get"] ? true : false>
    list: Assert<RealSessionHost["list"] extends SessionHost["list"] ? true : false>
    listCursorInputName: Assert<"cursor" extends keyof RealListInput ? true : false>
    listCursorInputType: Assert<
        IsAny<RealListInput["cursor"]> extends false
            ? RealListInput["cursor"] extends string | undefined
                ? true
                : false
            : false
    >
    listCursorOutputName: Assert<"cursor" extends keyof RealListResult ? true : false>
    listCursorNextName: Assert<"next" extends keyof RealListResult["cursor"] ? true : false>
    listCursorNextType: Assert<
        IsAny<RealListResult["cursor"]["next"]> extends false
            ? RealListResult["cursor"]["next"] extends string | null | undefined
                ? true
                : false
            : false
    >
    listCursorForwardInput: Assert<RealListInput["cursor"] extends AdapterListInput["cursor"] ? true : false>
    listCursorForwardOutput: Assert<
        NonNullable<RealListResult["cursor"]["next"]> extends AdapterListNextCursor ? true : false
    >
    switchAgent: Assert<RealSessionHost["switchAgent"] extends SessionHost["switchAgent"] ? true : false>
    update: Assert<RealSessionHost["update"] extends SessionHost["update"] ? true : false>
    remove: Assert<RealSessionHost["remove"] extends SessionHost["remove"] ? true : false>
    contextInput: Assert<
        Parameters<SessionHost["context"]>[0] extends Parameters<RealSessionHost["context"]>[0] ? true : false
    >
    contextAssistant: Assert<RealAssistantMessage extends SessionMessage ? true : false>
    contextAssistantContent: Assert<"content" extends keyof RealAssistantMessage ? true : false>
    contextUserFiles: Assert<RealUserFiles[number] extends AdapterFiles[number] ? true : false>
    forms: Assert<RealSessionHost["form"]["list"] extends SessionHost["form"]["list"] ? true : false>
    compact: Assert<RealSessionHost["compact"] extends SessionHost["compact"] ? true : false>
    wait: Assert<RealSessionHost["wait"] extends SessionHost["wait"] ? true : false>
    create: Assert<RealSessionHost["create"] extends SessionHost["create"] ? true : false>
    interrupt: Assert<RealSessionHost["interrupt"] extends SessionHost["interrupt"] ? true : false>
    prompt: Assert<RealSessionHost["prompt"] extends SessionHost["prompt"] ? true : false>
    move: Assert<RealSessionHost["move"] extends NonNullable<SessionHost["move"]> ? true : false>
    moveInputSessionID: Assert<"sessionID" extends keyof RealMoveInput ? true : false>
    moveInputDirectory: Assert<"directory" extends keyof RealMoveInput ? true : false>
    moveInputForward: Assert<RealMoveInput extends AdapterMoveInput ? true : false>
}

export type SessionCall = {
    method: string
    input: unknown
}

export type SessionContractSubject = {
    client: SessionClient
    calls: SessionCall[]
    created: SessionRecord
    messages: readonly SessionMessage[]
    forms: readonly SessionForm[]
}

export type SessionHostFixture = Omit<SessionContractSubject, "client"> & {
    host: SessionHost
}

function sessionRecord(id: string, overrides: Partial<SessionRecord> = {}): SessionRecord {
    return {
        id,
        parentID: null,
        agent: "fleet",
        title: "Main fleet chat",
        location: { directory: "/repo" },
        time: {},
        ...overrides,
    }
}

const ROOT_SESSION = sessionRecord("ses_root", { time: { updated: 10 } })
const CHILD_SESSION = sessionRecord("ses_child", { parentID: ROOT_SESSION.id, time: { updated: 20 } })
const ARCHIVED_SESSION = sessionRecord("ses_archived", { time: { archived: 5 } })
const OTHER_DIRECTORY_SESSION = sessionRecord("ses_other", { location: { directory: "/other" } })
const LOOP_SESSION = sessionRecord("ses_loop", {
    parentID: ROOT_SESSION.id,
    agent: "fleet-loop",
    title: "Fleet loop",
    metadata: { dcpOob: true, dcpOobTarget: "ses_root" },
})
const CREATE_INPUT = { title: "Fleet loop", agent: "fleet-loop", parentID: "ses_parent" } as const
const CREATED_SESSION = sessionRecord("ses_created", CREATE_INPUT)
const SEEDED_SESSIONS = [ROOT_SESSION, CHILD_SESSION, ARCHIVED_SESSION, OTHER_DIRECTORY_SESSION, LOOP_SESSION]
// Shaped like the SDK: an assistant message carries its text in content parts.
const CONTEXT_MESSAGES: readonly SessionMessage[] = [
    { type: "assistant", content: [{ type: "text", text: "working" }], tokens: { input: 7 } },
]
const FORM_LIST: readonly SessionForm[] = [{ title: "Approval" }]

type SessionListInput = Parameters<SessionClient["list"]>[0]
type SessionPageResponse = {
    data: SessionRecord[]
    cursor: { next?: string }
}
type SessionListQuery = SessionListInput & { cursor?: string; limit?: number }
const SESSION_PAGE_LIMIT = 50

type SessionStore = {
    get(sessionID: string): SessionRecord
    list(input: SessionListQuery): SessionPageResponse
    switchAgent(sessionID: string, agent: string): void
    update(sessionID: string, changes: { title?: string; archived?: boolean }): void
    remove(sessionID: string): void
    move(sessionID: string, directory: string): void
    create(input: { title: string; agent: string; parentID: string }): SessionRecord
}

/**
 * In-memory session store shared by the host fixture and the exported memory
 * client. It is a faithful store rather than a call recorder: `list` applies
 * every filter, paginates at the host default page size, commands mutate
 * stored state, and reads observe earlier writes.
 */
function memorySessionStore(): SessionStore {
    const sessions = new Map<string, SessionRecord>(SEEDED_SESSIONS.map((record) => [record.id, record]))
    let archiveClock = 0

    const require = (sessionID: string): SessionRecord => {
        const record = sessions.get(sessionID)
        if (!record) {
            throw new Error(`unknown session: ${sessionID}`)
        }
        return record
    }

    const offsetFor = (cursor: string | undefined): number => {
        if (cursor === undefined) {
            return 0
        }
        const match = /^page:(\d+)$/.exec(cursor)
        if (!match) {
            throw new Error(`unknown session cursor: ${cursor}`)
        }
        return Number(match[1])
    }

    const list = (input: SessionListQuery): SessionPageResponse => {
        const matching = [...sessions.values()].filter((record) => {
            if (record.location?.directory !== input.directory) {
                return false
            }
            if (input.parentID !== undefined && (record.parentID ?? null) !== input.parentID) {
                return false
            }
            if (input.archived !== undefined && (record.time.archived !== undefined) !== input.archived) {
                return false
            }
            return true
        })
        const offset = offsetFor(input.cursor)
        const limit = input.limit ?? SESSION_PAGE_LIMIT
        const data = matching.slice(offset, offset + limit)
        const next = offset + data.length
        return { data, cursor: next < matching.length ? { next: `page:${next}` } : {} }
    }

    return {
        get: require,
        list,
        switchAgent: (sessionID, agent) => {
            sessions.set(sessionID, { ...require(sessionID), agent })
        },
        update: (sessionID, changes) => {
            const record = require(sessionID)
            if (changes.archived !== undefined) {
                archiveClock += 1
            }
            sessions.set(sessionID, {
                ...record,
                title: changes.title ?? record.title,
                time: {
                    ...record.time,
                    archived:
                        changes.archived === undefined
                            ? record.time.archived
                            : changes.archived
                              ? archiveClock
                              : undefined,
                },
            })
        },
        remove: (sessionID) => {
            require(sessionID)
            sessions.delete(sessionID)
        },
        move: (sessionID, directory) => {
            const record = require(sessionID)
            sessions.set(sessionID, { ...record, location: { directory } })
        },
        create: (input) => {
            const record = sessionRecord(CREATED_SESSION.id, input)
            sessions.set(record.id, record)
            return record
        },
    }
}

/** Happy-path host fake: records forwarded calls and keeps faithful session state. */
export function sessionHostFixture(): SessionHostFixture {
    const calls: SessionCall[] = []
    const store = memorySessionStore()
    const host: SessionHost = {
        get: async (input) => {
            calls.push({ method: "get", input })
            return store.get(input.sessionID)
        },
        list: async (input) => {
            calls.push({ method: "list", input })
            return store.list(input)
        },
        switchAgent: async (input) => {
            calls.push({ method: "switchAgent", input })
            store.switchAgent(input.sessionID, input.agent)
        },
        update: async (input) => {
            calls.push({ method: "update", input })
            store.update(input.sessionID, { title: input.title, archived: input.archived })
        },
        remove: async (input) => {
            calls.push({ method: "remove", input })
            store.remove(input.sessionID)
        },
        move: async (input) => {
            calls.push({ method: "move", input })
            store.move(input.sessionID, input.directory)
        },
        context: async (input) => {
            calls.push({ method: "context", input })
            return [...CONTEXT_MESSAGES]
        },
        form: {
            list: async (input) => {
                calls.push({ method: "forms", input })
                return [...FORM_LIST]
            },
        },
        compact: async (input) => {
            calls.push({ method: "compact", input })
        },
        wait: async (input) => {
            calls.push({ method: "wait", input })
            return { waited: true }
        },
        create: async (input) => {
            calls.push({ method: "create", input })
            return store.create(input)
        },
        interrupt: async (input) => {
            calls.push({ method: "interrupt", input })
        },
        prompt: async (input) => {
            calls.push({ method: "prompt", input })
            return { queued: true }
        },
    }
    return {
        host,
        calls,
        created: CREATED_SESSION,
        messages: CONTEXT_MESSAGES,
        forms: FORM_LIST,
    }
}

/** The production adapter over the happy host fixture. */
export function sessionClientSubject(): SessionContractSubject {
    const fixture = sessionHostFixture()
    return {
        client: createSessionClient(fixture.host),
        calls: fixture.calls,
        created: fixture.created,
        messages: fixture.messages,
        forms: fixture.forms,
    }
}

/**
 * In-memory client for collaboration tests. It records the same call shapes as
 * the host fixture and runs the same store, so the shared cases cannot tell
 * which implementation they are exercising.
 */
export function memorySessionClient(): SessionContractSubject {
    const calls: SessionCall[] = []
    const store = memorySessionStore()
    const client: SessionClient = {
        get: async (sessionID) => {
            calls.push({ method: "get", input: { sessionID } })
            return store.get(sessionID)
        },
        list: async (input) => {
            calls.push({ method: "list", input })
            return store.list(input).data
        },
        listPage: async (input) => {
            calls.push({ method: "list", input })
            const response = store.list(input)
            return { records: response.data, continuation: response.cursor.next }
        },
        context: async (sessionID) => {
            calls.push({ method: "context", input: { sessionID } })
            return [...CONTEXT_MESSAGES]
        },
        forms: async (sessionID) => {
            calls.push({ method: "forms", input: { sessionID } })
            return [...FORM_LIST]
        },
        switchAgent: async (sessionID, agent) => {
            calls.push({ method: "switchAgent", input: { sessionID, agent } })
            store.switchAgent(sessionID, agent)
        },
        update: async (sessionID, changes) => {
            calls.push({ method: "update", input: { sessionID, ...changes } })
            store.update(sessionID, changes)
        },
        remove: async (sessionID) => {
            calls.push({ method: "remove", input: { sessionID } })
            store.remove(sessionID)
        },
        canMove: () => true,
        move: async (sessionID, directory) => {
            calls.push({ method: "move", input: { sessionID, directory } })
            store.move(sessionID, directory)
        },
        compact: async (sessionID) => {
            calls.push({ method: "compact", input: { sessionID } })
        },
        wait: async (sessionID) => {
            calls.push({ method: "wait", input: { sessionID } })
        },
        create: async (input) => {
            calls.push({ method: "create", input })
            return store.create(input)
        },
        interrupt: async (sessionID) => {
            calls.push({ method: "interrupt", input: { sessionID } })
        },
        prompt: async (input) => {
            calls.push({ method: "prompt", input })
        },
    }
    return {
        client,
        calls,
        created: CREATED_SESSION,
        messages: CONTEXT_MESSAGES,
        forms: FORM_LIST,
    }
}

/**
 * Crash-test double: every host call rejects. The adapter must propagate the
 * failure unchanged for every method, so this single double collectively covers
 * the contract's failure response instead of one double per method.
 */
export function deniedSessionHost(): SessionHost {
    const deny = async (): Promise<never> => {
        throw new Error("host denied")
    }
    return {
        get: deny,
        list: deny,
        switchAgent: deny,
        update: deny,
        remove: deny,
        move: deny,
        context: deny,
        form: { list: deny },
        compact: deny,
        wait: deny,
        create: deny,
        interrupt: deny,
        prompt: deny,
    }
}

export type SessionFailurePoint = "create" | "move" | "get" | "remove" | "prompt" | "wait" | "context"

/**
 * Failure-only double: the named calls reject exactly as the adapter does over
 * the denied host, and every other call keeps the base behavior.
 */
export function crashingSessionClient(base: SessionClient, ...points: readonly SessionFailurePoint[]): SessionClient {
    const denied = createSessionClient(deniedSessionHost())
    return { ...base, ...Object.fromEntries(points.map((point) => [point, denied[point]])) }
}

/** Failure double: the host accepts a move and leaves the session where it was. */
export function ignoredMoveSessionClient(base: SessionClient): SessionClient {
    return { ...base, move: async () => undefined }
}

/** Failure double: every read reports the given fields instead of the stored ones. */
export function misreportingSessionClient(base: SessionClient, reported: Partial<SessionRecord>): SessionClient {
    return { ...base, get: async (sessionID) => ({ ...(await base.get(sessionID)), ...reported }) }
}

/**
 * Failure double: reads keep reporting a stale directory for a bounded number
 * of calls after a move; later reads reflect the stored session.
 */
export function delayedReadbackSessionClient(
    base: SessionClient,
    staleDirectory = "/repo",
    staleReads = 1,
): SessionClient {
    let remaining = staleReads
    return {
        ...base,
        get: async (sessionID) => {
            const record = await base.get(sessionID)
            if (remaining === 0) {
                return record
            }
            remaining -= 1
            return { ...record, location: { directory: staleDirectory } }
        },
    }
}

/** Double for a child whose context holds the given SDK-shaped messages. */
export function replyingSessionClient(base: SessionClient, messages: readonly SessionMessage[]): SessionClient {
    return { ...base, context: async () => messages }
}

/** Failure-only double for the worker bind. */
export async function deniedAttach(): Promise<never> {
    throw new Error("attach denied")
}

/** Failure-only double for a worker bind that rejects with a non-Error value. */
export async function stringAttachFailure(): Promise<never> {
    throw "bind string"
}

function sessionIDs(records: readonly SessionRecord[]): string[] {
    return records.map((record) => record.id).sort()
}

const queryCases: readonly ContractCase<SessionContractSubject>[] = [
    {
        name: "get returns the stored record",
        async run(_t, subject) {
            // Act
            const record = await subject.client.get(ROOT_SESSION.id)

            // Assert
            assert.deepEqual(subject.calls, [{ method: "get", input: { sessionID: ROOT_SESSION.id } }])
            assert.deepEqual(record, ROOT_SESSION)
        },
    },
    {
        name: "get rejects an unknown session",
        async run(_t, subject) {
            // Act
            const attempt = subject.client.get("ses_unknown")

            // Assert
            await assert.rejects(attempt, /unknown session/)
        },
    },
    {
        name: "list applies the directory filter",
        async run(_t, subject) {
            // Act
            const records = await subject.client.list({ directory: "/repo" })

            // Assert
            assert.deepEqual(subject.calls, [{ method: "list", input: { directory: "/repo" } }])
            assert.deepEqual(sessionIDs(records), ["ses_archived", "ses_child", "ses_loop", "ses_root"])
        },
    },
    {
        name: "list applies the root-parent filter",
        async run(_t, subject) {
            // Act
            const records = await subject.client.list({ directory: "/repo", parentID: null })

            // Assert
            assert.deepEqual(sessionIDs(records), ["ses_archived", "ses_root"])
        },
    },
    {
        name: "list excludes archived sessions when archived is false",
        async run(_t, subject) {
            // Act
            const records = await subject.client.list({ directory: "/repo", archived: false })

            // Assert
            assert.deepEqual(sessionIDs(records), ["ses_child", "ses_loop", "ses_root"])
        },
    },
    {
        name: "list returns only archived sessions when archived is true",
        async run(_t, subject) {
            // Act
            const records = await subject.client.list({ directory: "/repo", archived: true })

            // Assert
            assert.deepEqual(sessionIDs(records), ["ses_archived"])
        },
    },
    {
        name: "listPage returns a page of records and an opaque continuation",
        async run(_t, subject) {
            // Act
            const page = await subject.client.listPage({ directory: "/repo", archived: false, limit: 2 })

            // Assert
            assert.deepEqual(subject.calls, [
                { method: "list", input: { directory: "/repo", archived: false, limit: 2 } },
            ])
            assert.deepEqual(sessionIDs(page.records), ["ses_child", "ses_root"])
            assert.equal(typeof page.continuation, "string")
            assert.notEqual(page.continuation, "")
        },
    },
    {
        name: "listPage forwards the continuation cursor and ends at exhaustion",
        async run(_t, subject) {
            // Arrange
            const first = await subject.client.listPage({ directory: "/repo", archived: false, limit: 2 })
            const continuation = first.continuation
            if (continuation === undefined) {
                throw new Error("fixture did not return a continuation cursor")
            }
            subject.calls.length = 0

            // Act
            const page = await subject.client.listPage({
                directory: "/repo",
                archived: false,
                limit: 2,
                cursor: continuation,
            })

            // Assert
            assert.deepEqual(subject.calls, [
                {
                    method: "list",
                    input: { directory: "/repo", archived: false, limit: 2, cursor: continuation },
                },
            ])
            assert.deepEqual(sessionIDs(page.records), ["ses_loop"])
            assert.equal(page.continuation, undefined)
        },
    },
    {
        name: "get and listPage keep session metadata",
        async run(_t, subject) {
            // Act
            const [record, page] = await Promise.all([
                subject.client.get(LOOP_SESSION.id),
                subject.client.listPage({ directory: "/repo", archived: false }),
            ])

            // Assert
            const listed = page.records.find((candidate) => candidate.id === LOOP_SESSION.id)
            assert.deepEqual(record.metadata, LOOP_SESSION.metadata)
            assert.deepEqual(listed?.metadata, LOOP_SESSION.metadata)
        },
    },
    {
        name: "context returns the message list",
        async run(_t, subject) {
            // Act
            const messages = await subject.client.context(LOOP_SESSION.id)

            // Assert
            assert.deepEqual(subject.calls, [{ method: "context", input: { sessionID: LOOP_SESSION.id } }])
            assert.deepEqual(messages, subject.messages)
        },
    },
    {
        name: "forms reads the nested form list",
        async run(_t, subject) {
            // Act
            const forms = await subject.client.forms(LOOP_SESSION.id)

            // Assert
            assert.deepEqual(subject.calls, [{ method: "forms", input: { sessionID: LOOP_SESSION.id } }])
            assert.deepEqual(forms, subject.forms)
        },
    },
]

const commandCases: readonly ContractCase<SessionContractSubject>[] = [
    {
        name: "switchAgent forwards the session and agent",
        async run(_t, subject) {
            // Act
            await subject.client.switchAgent(LOOP_SESSION.id, "fleet-loop")

            // Assert
            assert.deepEqual(subject.calls, [
                { method: "switchAgent", input: { sessionID: LOOP_SESSION.id, agent: "fleet-loop" } },
            ])
        },
    },
    {
        name: "switchAgent stores the new agent",
        async run(_t, subject) {
            // Act
            await subject.client.switchAgent(LOOP_SESSION.id, "fleet-reviewer")

            // Assert
            assert.equal((await subject.client.get(LOOP_SESSION.id)).agent, "fleet-reviewer")
        },
    },
    {
        name: "update merges title and archived changes",
        async run(_t, subject) {
            // Act
            await subject.client.update(LOOP_SESSION.id, { title: "Fleet loop", archived: true })

            // Assert
            assert.deepEqual(subject.calls, [
                { method: "update", input: { sessionID: LOOP_SESSION.id, title: "Fleet loop", archived: true } },
            ])
        },
    },
    {
        name: "update stores the title change",
        async run(_t, subject) {
            // Act
            await subject.client.update(LOOP_SESSION.id, { title: "Renamed loop" })

            // Assert
            assert.equal((await subject.client.get(LOOP_SESSION.id)).title, "Renamed loop")
        },
    },
    {
        name: "update archives the session",
        async run(_t, subject) {
            // Act
            await subject.client.update(LOOP_SESSION.id, { archived: true })

            // Assert
            assert.equal(typeof (await subject.client.get(LOOP_SESSION.id)).time.archived, "number")
        },
    },
    {
        name: "update unarchives the session",
        async run(_t, subject) {
            // Arrange
            await subject.client.update(LOOP_SESSION.id, { archived: true })

            // Act
            await subject.client.update(LOOP_SESSION.id, { archived: false })

            // Assert
            assert.equal((await subject.client.get(LOOP_SESSION.id)).time.archived, undefined)
        },
    },
    {
        name: "remove forwards the session id",
        async run(_t, subject) {
            // Act
            await subject.client.remove(LOOP_SESSION.id)

            // Assert
            assert.deepEqual(subject.calls, [{ method: "remove", input: { sessionID: LOOP_SESSION.id } }])
        },
    },
    {
        name: "remove deletes the session",
        async run(_t, subject) {
            // Act
            await subject.client.remove(LOOP_SESSION.id)

            // Assert
            await assert.rejects(subject.client.get(LOOP_SESSION.id), /unknown session/)
        },
    },
    {
        name: "move forwards the session and directory",
        async run(_t, subject) {
            // Act
            await subject.client.move(LOOP_SESSION.id, "/moved")

            // Assert
            assert.equal(subject.client.canMove(), true)
            assert.deepEqual(subject.calls, [
                { method: "move", input: { sessionID: LOOP_SESSION.id, directory: "/moved" } },
            ])
        },
    },
    {
        name: "move updates the readable session directory",
        async run(_t, subject) {
            // Act
            await subject.client.move(LOOP_SESSION.id, "/moved")

            // Assert
            assert.equal((await subject.client.get(LOOP_SESSION.id)).location?.directory, "/moved")
        },
    },
    {
        name: "compact forwards the session id",
        async run(_t, subject) {
            // Act
            await subject.client.compact(LOOP_SESSION.id)

            // Assert
            assert.deepEqual(subject.calls, [{ method: "compact", input: { sessionID: LOOP_SESSION.id } }])
        },
    },
    {
        name: "wait forwards the session id and resolves",
        async run(_t, subject) {
            // Act
            const result = await subject.client.wait(LOOP_SESSION.id)

            // Assert
            assert.deepEqual(subject.calls, [{ method: "wait", input: { sessionID: LOOP_SESSION.id } }])
            assert.equal(result, undefined)
        },
    },
    {
        name: "create forwards the loop input and returns the session",
        async run(_t, subject) {
            // Act
            const record = await subject.client.create(CREATE_INPUT)

            // Assert
            assert.deepEqual(subject.calls, [{ method: "create", input: CREATE_INPUT }])
            assert.deepEqual(record, subject.created)
        },
    },
    {
        name: "get returns the session created earlier",
        async run(_t, subject) {
            // Arrange
            const created = await subject.client.create(CREATE_INPUT)
            subject.calls.length = 0

            // Act
            const record = await subject.client.get(created.id)

            // Assert
            assert.deepEqual(record, subject.created)
        },
    },
    {
        // The host create is not idempotent by id, so a reserved id is recoverable
        // only by lookup: the id carried in the title must find exactly the created
        // session, and an id that was never created must find nothing.
        name: "a reserved id in the create title is found by listing for that id and for no other id",
        async run(_t, subject) {
            // Arrange
            await subject.client.create({ ...CREATE_INPUT, title: "Fleet loop create_1" })

            // Act
            const records = await subject.client.list({ directory: "/repo" })

            // Assert
            const lookup = (id: string) =>
                records.filter((record) => record.title?.includes(id)).map((record) => record.id)
            assert.deepEqual(lookup("create_1"), [subject.created.id])
            assert.deepEqual(lookup("create_2"), [])
        },
    },
    {
        name: "interrupt forwards the session id",
        async run(_t, subject) {
            // Act
            await subject.client.interrupt(LOOP_SESSION.id)

            // Assert
            assert.deepEqual(subject.calls, [{ method: "interrupt", input: { sessionID: LOOP_SESSION.id } }])
        },
    },
    {
        name: "prompt forwards the queued tick prompt",
        async run(_t, subject) {
            // Arrange
            const input = { sessionID: LOOP_SESSION.id, text: "fleet tick", delivery: "queue" as const }

            // Act
            const result = await subject.client.prompt(input)

            // Assert
            assert.deepEqual(subject.calls, [{ method: "prompt", input }])
            assert.equal(result, undefined)
        },
    },
]

type FailureInvocation = {
    readonly name: string
    run(client: SessionClient): Promise<unknown>
}

const failureInvocations: readonly FailureInvocation[] = [
    { name: "get", run: (client) => client.get(LOOP_SESSION.id) },
    { name: "list", run: (client) => client.list({ directory: "/repo" }) },
    { name: "listPage", run: (client) => client.listPage({ directory: "/repo" }) },
    { name: "context", run: (client) => client.context(LOOP_SESSION.id) },
    { name: "forms", run: (client) => client.forms(LOOP_SESSION.id) },
    { name: "switchAgent", run: (client) => client.switchAgent(LOOP_SESSION.id, "fleet-loop") },
    { name: "update", run: (client) => client.update(LOOP_SESSION.id, { archived: true }) },
    { name: "remove", run: (client) => client.remove(LOOP_SESSION.id) },
    { name: "move", run: (client) => client.move(LOOP_SESSION.id, "/moved") },
    { name: "compact", run: (client) => client.compact(LOOP_SESSION.id) },
    { name: "wait", run: (client) => client.wait(LOOP_SESSION.id) },
    {
        name: "create",
        run: (client) => client.create(CREATE_INPUT),
    },
    { name: "interrupt", run: (client) => client.interrupt(LOOP_SESSION.id) },
    {
        name: "prompt",
        run: (client) => client.prompt({ sessionID: LOOP_SESSION.id, text: "fleet tick", delivery: "queue" }),
    },
]

function defineAbsentCapabilityContracts(): void {
    const withoutMove = () => createSessionClient({ ...sessionHostFixture().host, move: undefined })

    test("session client contract [absent host]: a host without move reports it cannot move", () => {
        // Arrange
        const client = withoutMove()

        // Act
        const supported = client.canMove()

        // Assert
        assert.equal(supported, false)
    })

    test("session client contract [absent host]: move rejects when the host has no move", async () => {
        // Arrange
        const client = withoutMove()

        // Act
        const attempt = client.move(LOOP_SESSION.id, "/moved")

        // Assert
        await assert.rejects(attempt, /does not support move/)
    })
}

function defineDoubleContracts(): void {
    const points = ["create", "move", "get", "remove", "prompt", "wait", "context"] as const
    for (const point of points) {
        const invocation = failureInvocations.find((entry) => entry.name === point)
        test(`session client contract [failure double]: ${point} rejects like the denied host`, async () => {
            // Arrange
            const client = crashingSessionClient(memorySessionClient().client, point)

            // Act
            const attempt = invocation!.run(client)

            // Assert
            await assert.rejects(attempt, /host denied/)
        })
    }

    test("session client contract [failure double]: an ignored move leaves the directory unchanged", async () => {
        // Arrange
        const client = ignoredMoveSessionClient(memorySessionClient().client)
        await client.move(LOOP_SESSION.id, "/moved")

        // Act
        const record = await client.get(LOOP_SESSION.id)

        // Assert
        assert.equal(record.location?.directory, "/repo")
    })

    test("session client contract [failure double]: a misreporting read overrides the stored fields", async () => {
        // Arrange
        const client = misreportingSessionClient(memorySessionClient().client, { parentID: "ses_other" })

        // Act
        const record = await client.get(LOOP_SESSION.id)

        // Assert
        assert.deepEqual(record, { ...LOOP_SESSION, parentID: "ses_other" })
    })

    test("session client contract [double]: a delayed readback reports the stale directory first", async () => {
        // Arrange
        const base = memorySessionClient().client
        await base.move(LOOP_SESSION.id, "/moved")
        const client = delayedReadbackSessionClient(base, "/repo", 1)

        // Act
        const record = await client.get(LOOP_SESSION.id)

        // Assert
        assert.equal(record.location?.directory, "/repo")
    })

    test("session client contract [double]: a delayed readback catches up after the stale read", async () => {
        // Arrange
        const base = memorySessionClient().client
        await base.move(LOOP_SESSION.id, "/moved")
        const client = delayedReadbackSessionClient(base, "/repo", 1)
        await client.get(LOOP_SESSION.id)

        // Act
        const record = await client.get(LOOP_SESSION.id)

        // Assert
        assert.equal(record.location?.directory, "/moved")
    })

    test("session client contract [double]: a replying session returns the supplied SDK messages", async () => {
        // Arrange
        const messages: readonly SessionMessage[] = [
            {
                type: "assistant",
                content: [
                    { type: "text", text: "first" },
                    { type: "text", text: "second" },
                ],
            },
        ]
        const client = replyingSessionClient(memorySessionClient().client, messages)

        // Act
        const reply = await client.context(LOOP_SESSION.id)

        // Assert
        assert.deepEqual(reply, messages)
    })

    test("session client contract [failure double]: denied attach rejects as an error", async () => {
        // Act
        const attempt = deniedAttach()

        // Assert
        await assert.rejects(attempt, /attach denied/)
    })

    test("session client contract [failure double]: string attach failure preserves its non-Error value", async () => {
        // Act
        const attempt = stringAttachFailure()

        // Assert
        await assert.rejects(attempt, (error: unknown) => error === "bind string")
    })
}

function defineFailureContracts(): void {
    for (const invocation of failureInvocations) {
        test(`session client contract [denied host]: ${invocation.name} propagates the host failure`, async () => {
            // Arrange
            const client = createSessionClient(deniedSessionHost())

            // Act
            const attempt = invocation.run(client)

            // Assert
            await assert.rejects(attempt, /host denied/)
        })
    }
}

export function defineSessionClientContracts(): void {
    const implementations = [
        { name: "opencode host adapter", create: () => sessionClientSubject() },
        { name: "memory client", create: () => memorySessionClient() },
    ] as const
    defineContractSuite("session query", implementations, queryCases)
    defineContractSuite("session command", implementations, commandCases)
    defineAbsentCapabilityContracts()
    defineFailureContracts()
    defineDoubleContracts()
}
