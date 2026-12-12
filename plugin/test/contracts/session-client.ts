import assert from "node:assert/strict"
import test from "node:test"
import type { Plugin } from "@opencode/plugin"
import {
    createSessionClient,
    nodeIds,
    type SessionCommand,
    type SessionForm,
    type SessionHost,
    type SessionMessage,
    type SessionQuery,
    type SessionRecord,
} from "../../src/ports.ts"

// Boundary kind (R-0003): contract tests for the real session-client adapter
// over a fake OpenCode session host, plus the real id adapter. Each expectation
// is one semantic behavior the plugin server relies on, not only a signature.
//
// The runtime OpenCode host is only available inside OpenCode, so the fake
// below is the structural contract boundary. `SessionSdkConformance` keeps that
// boundary honest against the installed SDK at typecheck time.

type RealSessionHost = Plugin.Context["session"]
type Assert<T extends true> = T
type IsAny<T> = 0 extends 1 & T ? true : false

/**
 * Compile-time structural checks against the installed OpenCode SDK. These
 * fail `npm run typecheck` if the real session surface stops satisfying the
 * narrow `SessionHost` methods the adapter calls.
 *
 * `context` is excluded on purpose: the SDK returns a richer message union in
 * which `text` is optional, while the server's observation path treats `text`
 * as present inside a try/catch. Only the shared input shape is asserted.
 */
export type SessionSdkConformance = {
    realHostIsTyped: Assert<IsAny<RealSessionHost> extends false ? true : false>
    get: Assert<RealSessionHost["get"] extends SessionHost["get"] ? true : false>
    list: Assert<RealSessionHost["list"] extends SessionHost["list"] ? true : false>
    switchAgent: Assert<RealSessionHost["switchAgent"] extends SessionHost["switchAgent"] ? true : false>
    update: Assert<RealSessionHost["update"] extends SessionHost["update"] ? true : false>
    remove: Assert<RealSessionHost["remove"] extends SessionHost["remove"] ? true : false>
    contextInput: Assert<
        Parameters<SessionHost["context"]>[0] extends Parameters<RealSessionHost["context"]>[0] ? true : false
    >
    forms: Assert<RealSessionHost["form"]["list"] extends SessionHost["form"]["list"] ? true : false>
    compact: Assert<RealSessionHost["compact"] extends SessionHost["compact"] ? true : false>
    wait: Assert<RealSessionHost["wait"] extends SessionHost["wait"] ? true : false>
    create: Assert<RealSessionHost["create"] extends SessionHost["create"] ? true : false>
    interrupt: Assert<RealSessionHost["interrupt"] extends SessionHost["interrupt"] ? true : false>
    prompt: Assert<RealSessionHost["prompt"] extends SessionHost["prompt"] ? true : false>
}

type HostCall = {
    method: string
    input: unknown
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

function fakeHost() {
    const calls: HostCall[] = []
    const created = sessionRecord("ses_created", { parentID: "ses_parent" })
    const host: SessionHost = {
        get: async (input) => {
            calls.push({ method: "get", input })
            return sessionRecord(input.sessionID)
        },
        list: async (input) => {
            calls.push({ method: "list", input })
            return { data: [sessionRecord("ses_listed")] }
        },
        switchAgent: async (input) => {
            calls.push({ method: "switchAgent", input })
        },
        update: async (input) => {
            calls.push({ method: "update", input })
        },
        remove: async (input) => {
            calls.push({ method: "remove", input })
        },
        context: async (input) => {
            calls.push({ method: "context", input })
            return [{ type: "assistant", text: "working", tokens: { input: 7 } }]
        },
        form: {
            list: async (input) => {
                calls.push({ method: "forms", input })
                return [{ title: "Approval" }]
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
            return created
        },
        interrupt: async (input) => {
            calls.push({ method: "interrupt", input })
        },
        prompt: async (input) => {
            calls.push({ method: "prompt", input })
            return { queued: true }
        },
    }
    return { host, calls, created }
}

export function defineSessionClientContracts(): void {
    test("session client contract: get forwards the id and returns the record", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const query: SessionQuery = createSessionClient(host)

        // Act
        const record = await query.get("ses_one")

        // Assert
        assert.deepEqual(calls, [{ method: "get", input: { sessionID: "ses_one" } }])
        assert.equal(record.id, "ses_one")
    })

    test("session client contract: list forwards filters and unwraps the data array", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const query: SessionQuery = createSessionClient(host)

        // Act
        const records = await query.list({ directory: "/repo", parentID: null, archived: false })

        // Assert
        assert.deepEqual(calls, [{ method: "list", input: { directory: "/repo", parentID: null, archived: false } }])
        assert.deepEqual(
            records.map((record) => record.id),
            ["ses_listed"],
        )
    })

    test("session client contract: switchAgent forwards the session and agent", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const command: SessionCommand = createSessionClient(host)

        // Act
        await command.switchAgent("ses_loop", "fleet-loop")

        // Assert
        assert.deepEqual(calls, [{ method: "switchAgent", input: { sessionID: "ses_loop", agent: "fleet-loop" } }])
    })

    test("session client contract: update merges title and archived changes", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const command: SessionCommand = createSessionClient(host)

        // Act
        await command.update("ses_loop", { title: "Fleet loop", archived: true })

        // Assert
        assert.deepEqual(calls, [
            { method: "update", input: { sessionID: "ses_loop", title: "Fleet loop", archived: true } },
        ])
    })

    test("session client contract: remove forwards the session id", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const command: SessionCommand = createSessionClient(host)

        // Act
        await command.remove("ses_loop")

        // Assert
        assert.deepEqual(calls, [{ method: "remove", input: { sessionID: "ses_loop" } }])
    })

    test("session client contract: context returns the message list", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const query: SessionQuery = createSessionClient(host)

        // Act
        const messages: readonly SessionMessage[] = await query.context("ses_loop")

        // Assert
        assert.deepEqual(calls, [{ method: "context", input: { sessionID: "ses_loop" } }])
        assert.deepEqual(messages, [{ type: "assistant", text: "working", tokens: { input: 7 } }])
    })

    test("session client contract: forms reads the nested form list", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const query: SessionQuery = createSessionClient(host)

        // Act
        const forms: readonly SessionForm[] = await query.forms("ses_loop")

        // Assert
        assert.deepEqual(calls, [{ method: "forms", input: { sessionID: "ses_loop" } }])
        assert.deepEqual(forms, [{ title: "Approval" }])
    })

    test("session client contract: compact forwards the session id", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const command: SessionCommand = createSessionClient(host)

        // Act
        await command.compact("ses_loop")

        // Assert
        assert.deepEqual(calls, [{ method: "compact", input: { sessionID: "ses_loop" } }])
    })

    test("session client contract: wait forwards the session id and resolves", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const command: SessionCommand = createSessionClient(host)

        // Act
        const result = await command.wait("ses_loop")

        // Assert
        assert.deepEqual(calls, [{ method: "wait", input: { sessionID: "ses_loop" } }])
        assert.equal(result, undefined)
    })

    test("session client contract: create forwards the loop input and returns the session", async () => {
        // Arrange
        const { host, calls, created } = fakeHost()
        const command: SessionCommand = createSessionClient(host)
        const input = { title: "Fleet loop", agent: "fleet-loop", parentID: "ses_parent" }

        // Act
        const record = await command.create(input)

        // Assert
        assert.deepEqual(calls, [{ method: "create", input }])
        assert.deepEqual(record, created)
    })

    test("session client contract: interrupt forwards the session id", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const command: SessionCommand = createSessionClient(host)

        // Act
        await command.interrupt("ses_loop")

        // Assert
        assert.deepEqual(calls, [{ method: "interrupt", input: { sessionID: "ses_loop" } }])
    })

    test("session client contract: prompt forwards the queued tick prompt", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const command: SessionCommand = createSessionClient(host)
        const input = { sessionID: "ses_loop", text: "fleet tick", delivery: "queue" as const }

        // Act
        const result = await command.prompt(input)

        // Assert
        assert.deepEqual(calls, [{ method: "prompt", input }])
        assert.equal(result, undefined)
    })

    test("session client contract: host failures reach the caller", async () => {
        // Arrange
        const { host } = fakeHost()
        host.compact = async () => {
            throw new Error("compact denied")
        }
        const command: SessionCommand = createSessionClient(host)

        // Act
        const attempt = command.compact("ses_loop")

        // Assert
        await assert.rejects(attempt, /compact denied/)
    })

    test("id contract: uuid returns a unique version-4 identifier", () => {
        // Arrange - the real id adapter is stateless; no fixture is needed.

        // Act
        const first = nodeIds.uuid()
        const second = nodeIds.uuid()

        // Assert
        assert.match(first, /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/)
        assert.notEqual(first, second)
    })
}
