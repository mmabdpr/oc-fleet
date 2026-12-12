import assert from "node:assert/strict"
import test from "node:test"
import {
    createSessionClient,
    nodeIds,
    type SessionForm,
    type SessionHost,
    type SessionMessage,
    type SessionRecord,
} from "../../src/ports.ts"

// Boundary kind (R-0003): contract tests for the real session-client adapter
// over a fake OpenCode session host, plus the real id adapter. Each expectation
// is one semantic behavior the plugin server relies on, not only a signature.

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
        const client = createSessionClient(host)

        // Act
        const record = await client.get("ses_one")

        // Assert
        assert.deepEqual(calls, [{ method: "get", input: { sessionID: "ses_one" } }])
        assert.equal(record.id, "ses_one")
    })

    test("session client contract: list forwards filters and unwraps the data array", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const client = createSessionClient(host)

        // Act
        const records = await client.list({ directory: "/repo", parentID: null, archived: false })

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
        const client = createSessionClient(host)

        // Act
        await client.switchAgent("ses_loop", "fleet-loop")

        // Assert
        assert.deepEqual(calls, [{ method: "switchAgent", input: { sessionID: "ses_loop", agent: "fleet-loop" } }])
    })

    test("session client contract: update merges title and archived changes", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const client = createSessionClient(host)

        // Act
        await client.update("ses_loop", { title: "Fleet loop", archived: true })

        // Assert
        assert.deepEqual(calls, [
            { method: "update", input: { sessionID: "ses_loop", title: "Fleet loop", archived: true } },
        ])
    })

    test("session client contract: remove forwards the session id", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const client = createSessionClient(host)

        // Act
        await client.remove("ses_loop")

        // Assert
        assert.deepEqual(calls, [{ method: "remove", input: { sessionID: "ses_loop" } }])
    })

    test("session client contract: context returns the message list", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const client = createSessionClient(host)

        // Act
        const messages: readonly SessionMessage[] = await client.context("ses_loop")

        // Assert
        assert.deepEqual(calls, [{ method: "context", input: { sessionID: "ses_loop" } }])
        assert.deepEqual(messages, [{ type: "assistant", text: "working", tokens: { input: 7 } }])
    })

    test("session client contract: forms reads the nested form list", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const client = createSessionClient(host)

        // Act
        const forms: readonly SessionForm[] = await client.forms("ses_loop")

        // Assert
        assert.deepEqual(calls, [{ method: "forms", input: { sessionID: "ses_loop" } }])
        assert.deepEqual(forms, [{ title: "Approval" }])
    })

    test("session client contract: compact forwards the session id", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const client = createSessionClient(host)

        // Act
        await client.compact("ses_loop")

        // Assert
        assert.deepEqual(calls, [{ method: "compact", input: { sessionID: "ses_loop" } }])
    })

    test("session client contract: wait forwards the session id and resolves", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const client = createSessionClient(host)

        // Act
        const result = await client.wait("ses_loop")

        // Assert
        assert.deepEqual(calls, [{ method: "wait", input: { sessionID: "ses_loop" } }])
        assert.equal(result, undefined)
    })

    test("session client contract: create forwards the loop input and returns the session", async () => {
        // Arrange
        const { host, calls, created } = fakeHost()
        const client = createSessionClient(host)
        const input = { title: "Fleet loop", agent: "fleet-loop", parentID: "ses_parent" }

        // Act
        const record = await client.create(input)

        // Assert
        assert.deepEqual(calls, [{ method: "create", input }])
        assert.deepEqual(record, created)
    })

    test("session client contract: interrupt forwards the session id", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const client = createSessionClient(host)

        // Act
        await client.interrupt("ses_loop")

        // Assert
        assert.deepEqual(calls, [{ method: "interrupt", input: { sessionID: "ses_loop" } }])
    })

    test("session client contract: prompt forwards the queued tick prompt", async () => {
        // Arrange
        const { host, calls } = fakeHost()
        const client = createSessionClient(host)
        const input = { sessionID: "ses_loop", text: "fleet tick", delivery: "queue" as const }

        // Act
        const result = await client.prompt(input)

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
        const client = createSessionClient(host)

        // Act
        const attempt = client.compact("ses_loop")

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
