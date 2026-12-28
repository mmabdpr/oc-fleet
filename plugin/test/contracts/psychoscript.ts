import assert from "node:assert/strict"
import {
    createFakeTask,
    createFakeUi,
    createPsychoscriptHostFixture,
    defaultRpcOutput,
    loadPsychoscript,
    psychoscriptPath,
    type BridgeModule,
    type BoardModelModule,
    type HostModule,
    type OwnedRpcResponse,
    type RpcTransport,
    type RpcTransportRequest,
} from "../support/psychoscript.ts"
import { defineContractSuite, type ContractCase, type ContractImplementation } from "./contract-suite.ts"

// Boundary kind (R-0003): contract tests for the Psychoscript RPC bridge and
// the owned PsychoscriptRpcTransport port. The same semantic cases run against
// two implementations clients can receive: the memory transport fake and the
// real host adapter pinned to the documented Psychoscript host contract. Cases
// assert request shape, output unwrapping, and the CQRS guardrail that a query
// port cannot invoke a command/write handler and vice versa.

type RpcContractSubject = {
    bridge: ReturnType<BridgeModule["createRpcBridge"]>
    calls(): Array<{ rpcId: string; method: string; input: Record<string, unknown>; directory: string }>
}

type RpcContractCall = {
    rpcId: string
    method: string
    input: Record<string, unknown>
    directory: string
}

const PASSIVE_TIMERS = {
    setTimer: () => ({}),
    clearTimer: () => {},
}

export type MemoryRpcTransportFixture = {
    transport: RpcTransport
    calls: RpcContractCall[]
}

export function createMemoryRpcTransport(): MemoryRpcTransportFixture {
    const calls: RpcContractCall[] = []
    return {
        calls,
        transport: {
            async send(request: RpcTransportRequest): Promise<OwnedRpcResponse> {
                calls.push({
                    rpcId: request.rpcId,
                    method: request.method,
                    input: request.input,
                    directory: request.directory,
                })
                return {
                    ok: true,
                    status: 200,
                    json: { output: defaultRpcOutput(request) },
                    text: "",
                }
            },
        },
    }
}

const bridgeModule = loadPsychoscript<BridgeModule>(psychoscriptPath("bridge.js"))
const modelModule = loadPsychoscript<BoardModelModule>(psychoscriptPath("board-model.js"))
const hostModule = loadPsychoscript<HostModule>(psychoscriptPath("host.js"))

const implementations: readonly ContractImplementation<RpcContractSubject>[] = [
    {
        name: "memory transport",
        create() {
            const fixture = createMemoryRpcTransport()
            return {
                bridge: bridgeModule.createRpcBridge({ transport: fixture.transport, timers: PASSIVE_TIMERS }),
                calls: () => fixture.calls,
            }
        },
    },
    {
        name: "host adapter transport",
        create() {
            const fixture = createPsychoscriptHostFixture()
            const host = hostModule.createPsychoscriptHost(
                fixture.ctx,
                createFakeUi(),
                createFakeTask().task,
                modelModule.PANEL_DESIGN_TOKENS,
            )
            return {
                bridge: bridgeModule.createRpcBridge({ transport: host.transport, timers: PASSIVE_TIMERS }),
                calls: () =>
                    fixture.rpcCalls.map((call) => ({
                        rpcId: call.rpcId,
                        method: call.method,
                        input: call.input,
                        directory: call.options?.directory ?? "",
                    })),
            }
        },
    },
]

const cases: readonly ContractCase<RpcContractSubject>[] = [
    {
        name: "command ensure sends the trimmed root and returns the ensured state",
        async run(_t, subject) {
            // Arrange
            const root = " /repo "

            // Act
            const result = await subject.bridge.command.ensure(root)

            // Assert
            assert.deepEqual(result, {
                ok: true,
                root: "/repo",
                initialized: true,
                version: "1.0.0",
                protocol: 1,
                restarted: false,
            })
            assert.deepEqual(subject.calls().at(-1), {
                rpcId: "oc-fleet",
                method: "ensure",
                input: { root: "/repo" },
                directory: "/repo",
            })
        },
    },
    {
        name: "query loop uses the dedicated loop RPC method",
        async run(_t, subject) {
            // Arrange
            const root = "/repo"

            // Act
            const result = await subject.bridge.query.loop(root)

            // Assert
            assert.deepEqual(result, { paused: false, ticks: 3 })
            assert.deepEqual(subject.calls().at(-1), {
                rpcId: "oc-fleet",
                method: "loop",
                input: { root: "/repo" },
                directory: "/repo",
            })
        },
    },
    {
        name: "query ping uses the dedicated ping RPC method",
        async run(_t, subject) {
            // Arrange
            const root = "/repo"

            // Act
            const result = await subject.bridge.query.ping(root)

            // Assert
            assert.deepEqual(result, { ok: true, root: "/repo", initialized: true })
            assert.deepEqual(subject.calls().at(-1), {
                rpcId: "oc-fleet",
                method: "ping",
                input: { root: "/repo" },
                directory: "/repo",
            })
        },
    },
    {
        name: "command tick forwards force and parent through the tick RPC method",
        async run(_t, subject) {
            // Arrange
            const root = "/repo"
            const options = { force: true, parent: "ses_parent" }

            // Act
            const result = await subject.bridge.command.tick(root, options)

            // Assert
            assert.deepEqual(result, { started: true, session: "ses_loop" })
            assert.deepEqual(subject.calls().at(-1), {
                rpcId: "oc-fleet",
                method: "tick",
                input: { root: "/repo", force: true, parent: "ses_parent" },
                directory: "/repo",
            })
        },
    },
    {
        name: "command pause uses the dedicated pause RPC method",
        async run(_t, subject) {
            // Arrange
            const root = "/repo"

            // Act
            const paused = await subject.bridge.command.pause(root)

            // Assert
            assert.deepEqual(paused, { paused: true })
            assert.deepEqual(subject.calls().at(-1), {
                rpcId: "oc-fleet",
                method: "pause",
                input: { root: "/repo" },
                directory: "/repo",
            })
        },
    },
    {
        name: "command resume uses the dedicated resume RPC method",
        async run(_t, subject) {
            // Arrange
            const root = "/repo"

            // Act
            const result = await subject.bridge.command.resume(root)

            // Assert
            assert.deepEqual(result, { paused: false })
            assert.deepEqual(subject.calls().at(-1), {
                rpcId: "oc-fleet",
                method: "resume",
                input: { root: "/repo" },
                directory: "/repo",
            })
        },
    },
    {
        name: "command restartLoop sends the dedicated restart_loop RPC with the expected session and parent",
        async run(_t, subject) {
            // Arrange
            const root = " /repo "

            // Act
            const result = await subject.bridge.command.restartLoop(root, {
                expectedSession: "ses_loop",
                parent: "ses_main",
            })

            // Assert
            assert.deepEqual(result, {
                ok: true,
                action: "restarted",
                session: "ses_loop_restart",
                previous_session: "ses_loop",
            })
            assert.deepEqual(subject.calls().at(-1), {
                rpcId: "oc-fleet",
                method: "restart_loop",
                input: { root: "/repo", expected_session: "ses_loop", parent: "ses_main" },
                directory: "/repo",
            })
        },
    },
    {
        name: "command restartLoop omits absent optional fields from the restart_loop RPC input",
        async run(_t, subject) {
            // Arrange
            const root = "/repo"

            // Act
            await subject.bridge.command.restartLoop(root)

            // Assert
            assert.deepEqual(subject.calls().at(-1), {
                rpcId: "oc-fleet",
                method: "restart_loop",
                input: { root: "/repo" },
                directory: "/repo",
            })
        },
    },
    {
        name: "guardrail: the query port exposes no restartLoop entry point",
        async run(_t, subject) {
            // Arrange
            const query = subject.bridge.query as unknown as Record<string, unknown>

            // Act
            const restartLoop = query.restartLoop

            // Assert
            assert.equal(restartLoop, undefined)
        },
    },
    {
        name: "guardrail: a query call cannot invoke restart_loop",
        async run(_t, subject) {
            // Arrange
            const before = subject.calls().length
            let failure: unknown

            // Act
            try {
                subject.bridge.query.call("/repo", "restart_loop", { root: "/repo" })
            } catch (error) {
                failure = error
            }

            // Assert
            assert.ok(failure instanceof Error)
            assert.match(failure.message, /query cannot invoke "restart_loop"/)
            assert.equal(subject.calls().length, before)
        },
    },
    {
        name: "guardrail: a command call cannot invoke restart_loop outside command.restartLoop",
        async run(_t, subject) {
            // Arrange
            const before = subject.calls().length
            let failure: unknown

            // Act
            try {
                subject.bridge.command.call("/repo", "restart_loop", { root: "/repo" })
            } catch (error) {
                failure = error
            }

            // Assert
            assert.ok(failure instanceof Error)
            assert.match(failure.message, /command cannot invoke "restart_loop"/)
            assert.equal(subject.calls().length, before)
        },
    },
    {
        name: "query call forwards a read-only engine method through the server call handler",
        async run(_t, subject) {
            // Arrange
            const root = "/repo"
            const params = { ready: true }

            // Act
            const result = await subject.bridge.query.call(root, "doctor", params)

            // Assert
            assert.deepEqual(result, { result: { method: "doctor", params: { ready: true } } })
            assert.deepEqual(subject.calls().at(-1), {
                rpcId: "oc-fleet",
                method: "call",
                input: { root: "/repo", method: "doctor", params: { ready: true } },
                directory: "/repo",
            })
        },
    },
    {
        name: "command call forwards a write method through the server call handler",
        async run(_t, subject) {
            // Arrange
            const root = "/repo"
            const params = { title: "Ship it" }

            // Act
            const result = await subject.bridge.command.call(root, "rule_add", params)

            // Assert
            assert.deepEqual(result, { result: { method: "rule_add", params: { title: "Ship it" } } })
            assert.deepEqual(subject.calls().at(-1), {
                rpcId: "oc-fleet",
                method: "call",
                input: { root: "/repo", method: "rule_add", params: { title: "Ship it" } },
                directory: "/repo",
            })
        },
    },
    {
        name: "command call forwards ensure through the server call handler",
        async run(_t, subject) {
            // Arrange
            const root = "/repo"
            const params = { root: "/repo" }

            // Act
            const result = await subject.bridge.command.call(root, "ensure", params)

            // Assert
            assert.deepEqual(result, { result: { method: "ensure", params: { root: "/repo" } } })
            assert.deepEqual(subject.calls().at(-1), {
                rpcId: "oc-fleet",
                method: "call",
                input: { root: "/repo", method: "ensure", params: { root: "/repo" } },
                directory: "/repo",
            })
        },
    },
    {
        name: "command call forwards loop_decision through the server call handler",
        async run(_t, subject) {
            // Arrange
            const root = "/repo"
            const params = { force: true }

            // Act
            const result = await subject.bridge.command.call(root, "loop_decision", params)

            // Assert
            assert.deepEqual(result, { result: { method: "loop_decision", params: { force: true } } })
            assert.deepEqual(subject.calls().at(-1), {
                rpcId: "oc-fleet",
                method: "call",
                input: { root: "/repo", method: "loop_decision", params: { force: true } },
                directory: "/repo",
            })
        },
    },
    {
        name: "guardrail: the query port exposes no ensure entry point",
        async run(_t, subject) {
            // Arrange
            const query = subject.bridge.query as unknown as Record<string, unknown>

            // Act
            const ensure = query.ensure

            // Assert
            assert.equal(ensure, undefined)
        },
    },
    {
        name: "guardrail: a query call cannot invoke ensure",
        async run(_t, subject) {
            // Arrange
            const before = subject.calls().length
            let failure: unknown

            // Act
            try {
                subject.bridge.query.call("/repo", "ensure", {})
            } catch (error) {
                failure = error
            }

            // Assert
            assert.ok(failure instanceof Error)
            assert.match(failure.message, /query cannot invoke "ensure"/)
            assert.equal(subject.calls().length, before)
        },
    },
    {
        name: "guardrail: a query call cannot invoke a command/write handler",
        async run(_t, subject) {
            // Arrange
            const before = subject.calls().length
            let failure: unknown

            // Act
            try {
                subject.bridge.query.call("/repo", "add", { title: "Forbidden" })
            } catch (error) {
                failure = error
            }

            // Assert
            assert.ok(failure instanceof Error)
            assert.match(failure.message, /query cannot invoke "add"/)
            assert.equal(subject.calls().length, before)
        },
    },
    {
        name: "guardrail: a query call cannot invoke the delivery write handler",
        async run(_t, subject) {
            // Arrange
            const before = subject.calls().length
            let failure: unknown

            // Act
            try {
                subject.bridge.query.call("/repo", "delivery", { id: "del_pending" })
            } catch (error) {
                failure = error
            }

            // Assert
            assert.ok(failure instanceof Error)
            assert.match(failure.message, /query cannot invoke "delivery"/)
            assert.equal(subject.calls().length, before)
        },
    },
    {
        name: "guardrail: a query call cannot invoke the loop_decision write handler",
        async run(_t, subject) {
            // Arrange
            const before = subject.calls().length
            let failure: unknown

            // Act
            try {
                subject.bridge.query.call("/repo", "loop_decision", { force: true })
            } catch (error) {
                failure = error
            }

            // Assert
            assert.ok(failure instanceof Error)
            assert.match(failure.message, /query cannot invoke "loop_decision"/)
            assert.equal(subject.calls().length, before)
        },
    },
    {
        name: "guardrail: a command call cannot invoke the export query",
        async run(_t, subject) {
            // Arrange
            const before = subject.calls().length
            let failure: unknown

            // Act
            try {
                subject.bridge.command.call("/repo", "export", { archive: "fleet-backup.tgz" })
            } catch (error) {
                failure = error
            }

            // Assert
            assert.ok(failure instanceof Error)
            assert.match(failure.message, /command cannot invoke "export"/)
            assert.equal(subject.calls().length, before)
        },
    },
    {
        name: "guardrail: a command call cannot invoke a query handler",
        async run(_t, subject) {
            // Arrange
            const before = subject.calls().length
            let failure: unknown

            // Act
            try {
                subject.bridge.command.call("/repo", "status", {})
            } catch (error) {
                failure = error
            }

            // Assert
            assert.ok(failure instanceof Error)
            assert.match(failure.message, /command cannot invoke "status"/)
            assert.equal(subject.calls().length, before)
        },
    },
]

export function definePsychoscriptRpcContracts(): void {
    defineContractSuite("psychoscript RPC bridge", implementations, cases)
}
