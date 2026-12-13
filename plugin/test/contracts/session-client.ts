import assert from "node:assert/strict"
import test from "node:test"
import type { Plugin } from "@opencode/plugin"
import {
    createSessionClient,
    type SessionCommand,
    type SessionClient,
    type SessionForm,
    type SessionHost,
    type SessionMessage,
    type SessionQuery,
    type SessionRecord,
} from "../../src/ports.ts"
import { defineContractSuite, type ContractCase } from "./contract-suite.ts"

// Boundary kind (R-0003): contract tests for the session-client adapter. The
// same semantic cases run for the read (SessionQuery) and write (SessionCommand)
// views; the denied host is the crash-test double for the failure response of
// every host call. A collaboration test that stubs a host result points at the
// matching case here, and an expectation points at the action the case states.
//
// The runtime OpenCode host is only available inside OpenCode, so the happy
// host below is the structural contract boundary. `SessionSdkConformance`
// keeps that boundary honest against the installed SDK at typecheck time.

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

export type SessionHostFixture = {
    host: SessionHost
    calls: HostCall[]
    created: SessionRecord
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

/** Happy-path host fake: records the calls the adapter forwards. */
export function sessionHostFixture(): SessionHostFixture {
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
        context: deny,
        form: { list: deny },
        compact: deny,
        wait: deny,
        create: deny,
        interrupt: deny,
        prompt: deny,
    }
}

const queryCases: readonly ContractCase<SessionHostFixture>[] = [
    {
        name: "get forwards the id and returns the record",
        async run(_t, fixture) {
            // Arrange
            const query: SessionQuery = createSessionClient(fixture.host)

            // Act
            const record = await query.get("ses_one")

            // Assert
            assert.deepEqual(fixture.calls, [{ method: "get", input: { sessionID: "ses_one" } }])
            assert.equal(record.id, "ses_one")
        },
    },
    {
        name: "list forwards filters and unwraps the data array",
        async run(_t, fixture) {
            // Arrange
            const query: SessionQuery = createSessionClient(fixture.host)

            // Act
            const records = await query.list({ directory: "/repo", parentID: null, archived: false })

            // Assert
            assert.deepEqual(fixture.calls, [
                { method: "list", input: { directory: "/repo", parentID: null, archived: false } },
            ])
            assert.deepEqual(
                records.map((record) => record.id),
                ["ses_listed"],
            )
        },
    },
    {
        name: "context returns the message list",
        async run(_t, fixture) {
            // Arrange
            const query: SessionQuery = createSessionClient(fixture.host)

            // Act
            const messages: readonly SessionMessage[] = await query.context("ses_loop")

            // Assert
            assert.deepEqual(fixture.calls, [{ method: "context", input: { sessionID: "ses_loop" } }])
            assert.deepEqual(messages, [{ type: "assistant", text: "working", tokens: { input: 7 } }])
        },
    },
    {
        name: "forms reads the nested form list",
        async run(_t, fixture) {
            // Arrange
            const query: SessionQuery = createSessionClient(fixture.host)

            // Act
            const forms: readonly SessionForm[] = await query.forms("ses_loop")

            // Assert
            assert.deepEqual(fixture.calls, [{ method: "forms", input: { sessionID: "ses_loop" } }])
            assert.deepEqual(forms, [{ title: "Approval" }])
        },
    },
]

const commandCases: readonly ContractCase<SessionHostFixture>[] = [
    {
        name: "switchAgent forwards the session and agent",
        async run(_t, fixture) {
            // Arrange
            const command: SessionCommand = createSessionClient(fixture.host)

            // Act
            await command.switchAgent("ses_loop", "fleet-loop")

            // Assert
            assert.deepEqual(fixture.calls, [
                { method: "switchAgent", input: { sessionID: "ses_loop", agent: "fleet-loop" } },
            ])
        },
    },
    {
        name: "update merges title and archived changes",
        async run(_t, fixture) {
            // Arrange
            const command: SessionCommand = createSessionClient(fixture.host)

            // Act
            await command.update("ses_loop", { title: "Fleet loop", archived: true })

            // Assert
            assert.deepEqual(fixture.calls, [
                { method: "update", input: { sessionID: "ses_loop", title: "Fleet loop", archived: true } },
            ])
        },
    },
    {
        name: "remove forwards the session id",
        async run(_t, fixture) {
            // Arrange
            const command: SessionCommand = createSessionClient(fixture.host)

            // Act
            await command.remove("ses_loop")

            // Assert
            assert.deepEqual(fixture.calls, [{ method: "remove", input: { sessionID: "ses_loop" } }])
        },
    },
    {
        name: "compact forwards the session id",
        async run(_t, fixture) {
            // Arrange
            const command: SessionCommand = createSessionClient(fixture.host)

            // Act
            await command.compact("ses_loop")

            // Assert
            assert.deepEqual(fixture.calls, [{ method: "compact", input: { sessionID: "ses_loop" } }])
        },
    },
    {
        name: "wait forwards the session id and resolves",
        async run(_t, fixture) {
            // Arrange
            const command: SessionCommand = createSessionClient(fixture.host)

            // Act
            const result = await command.wait("ses_loop")

            // Assert
            assert.deepEqual(fixture.calls, [{ method: "wait", input: { sessionID: "ses_loop" } }])
            assert.equal(result, undefined)
        },
    },
    {
        name: "create forwards the loop input and returns the session",
        async run(_t, fixture) {
            // Arrange
            const command: SessionCommand = createSessionClient(fixture.host)
            const input = { title: "Fleet loop", agent: "fleet-loop", parentID: "ses_parent" }

            // Act
            const record = await command.create(input)

            // Assert
            assert.deepEqual(fixture.calls, [{ method: "create", input }])
            assert.deepEqual(record, fixture.created)
        },
    },
    {
        name: "interrupt forwards the session id",
        async run(_t, fixture) {
            // Arrange
            const command: SessionCommand = createSessionClient(fixture.host)

            // Act
            await command.interrupt("ses_loop")

            // Assert
            assert.deepEqual(fixture.calls, [{ method: "interrupt", input: { sessionID: "ses_loop" } }])
        },
    },
    {
        name: "prompt forwards the queued tick prompt",
        async run(_t, fixture) {
            // Arrange
            const command: SessionCommand = createSessionClient(fixture.host)
            const input = { sessionID: "ses_loop", text: "fleet tick", delivery: "queue" as const }

            // Act
            const result = await command.prompt(input)

            // Assert
            assert.deepEqual(fixture.calls, [{ method: "prompt", input }])
            assert.equal(result, undefined)
        },
    },
]

type FailureInvocation = {
    readonly name: string
    run(client: SessionClient): Promise<unknown>
}

const failureInvocations: readonly FailureInvocation[] = [
    { name: "get", run: (client) => client.get("ses_loop") },
    { name: "list", run: (client) => client.list({ directory: "/repo" }) },
    { name: "context", run: (client) => client.context("ses_loop") },
    { name: "forms", run: (client) => client.forms("ses_loop") },
    { name: "switchAgent", run: (client) => client.switchAgent("ses_loop", "fleet-loop") },
    { name: "update", run: (client) => client.update("ses_loop", { archived: true }) },
    { name: "remove", run: (client) => client.remove("ses_loop") },
    { name: "compact", run: (client) => client.compact("ses_loop") },
    { name: "wait", run: (client) => client.wait("ses_loop") },
    {
        name: "create",
        run: (client) => client.create({ title: "Fleet loop", agent: "fleet-loop", parentID: "ses_parent" }),
    },
    { name: "interrupt", run: (client) => client.interrupt("ses_loop") },
    {
        name: "prompt",
        run: (client) => client.prompt({ sessionID: "ses_loop", text: "fleet tick", delivery: "queue" }),
    },
]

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
    defineContractSuite("session query", [{ name: "opencode host", create: () => sessionHostFixture() }], queryCases)
    defineContractSuite(
        "session command",
        [{ name: "opencode host", create: () => sessionHostFixture() }],
        commandCases,
    )
    defineFailureContracts()
}
