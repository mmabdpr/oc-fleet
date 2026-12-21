import assert from "node:assert/strict"
import test from "node:test"
import { definePsychoscriptRpcContracts } from "./contracts/psychoscript.ts"
import {
    loadPsychoscript,
    psychoscriptPath,
    type BridgeModule,
    type OwnedRpcResponse,
    type RpcTransport,
    type RpcTransportRequest,
} from "./support/psychoscript.ts"

// Contract/collaboration tests for the pure-core RPC bridge. The bridge
// receives an owned transport port; the fakes below implement that narrow port
// and never mock unowned host types. The shared contract suite runs the same
// semantic cases against the memory transport and the real host adapter.

definePsychoscriptRpcContracts()

const bridgeModule = loadPsychoscript<BridgeModule>(psychoscriptPath("bridge.js"))

function recordingTransport(respond: (request: RpcTransportRequest) => OwnedRpcResponse | Promise<OwnedRpcResponse>): {
    transport: RpcTransport
    calls: RpcTransportRequest[]
} {
    const calls: RpcTransportRequest[] = []
    return {
        calls,
        transport: {
            async send(request) {
                calls.push(request)
                return await respond(request)
            },
        },
    }
}

function success(output: unknown): OwnedRpcResponse {
    return { ok: true, status: 200, json: { output }, text: "" }
}

function bridgeWith(response: OwnedRpcResponse | undefined): {
    bridge: ReturnType<BridgeModule["createRpcBridge"]>
    calls: RpcTransportRequest[]
} {
    const fixture = recordingTransport(() => response as OwnedRpcResponse)
    return { bridge: bridgeModule.createRpcBridge({ transport: fixture.transport }), calls: fixture.calls }
}

// Boundary kind (R-0003): contract guardrail for the CQRS split (R-0011). The
// bridge rejects a wrong-class method before touching its transport, and the
// query/command allowlists never overlap.
test("the query and command method allowlists are populated", () => {
    // Arrange
    const query = bridgeModule.QUERY_METHODS
    const command = bridgeModule.COMMAND_METHODS

    // Act
    const populated = query.length > 0 && command.length > 0

    // Assert
    assert.equal(populated, true)
    assert.ok(query.includes("status"))
    assert.ok(query.includes("export"))
    assert.equal(query.includes("ensure"), false)
    assert.equal(query.includes("loop_decision"), false)
    assert.ok(command.includes("add"))
    assert.ok(command.includes("delivery"))
    assert.ok(command.includes("ensure"))
    assert.ok(command.includes("loop_decision"))
})

test("the query and command method allowlists are disjoint", () => {
    // Arrange
    const query = new Set(bridgeModule.QUERY_METHODS)

    // Act
    const overlap = bridgeModule.COMMAND_METHODS.filter((method) => query.has(method))

    // Assert
    assert.deepEqual(overlap, [])
})

// Boundary kind (R-0003): state-based guardrail for the CQRS split (R-0011).
// Quota probing refreshes the engine cache and diagnostics, so quota is a
// command method and never a read-only query method.
test("quota is classified as a command method rather than a query method", () => {
    // Arrange
    const query = new Set(bridgeModule.QUERY_METHODS)
    const command = new Set(bridgeModule.COMMAND_METHODS)

    // Act
    const classification = {
        query: query.has("quota"),
        command: command.has("quota"),
    }

    // Assert
    assert.deepEqual(classification, { query: false, command: true })
})

function bridgeFailure(options: unknown): string {
    try {
        bridgeModule.createRpcBridge(options as { transport?: RpcTransport })
        return "resolved"
    } catch (error) {
        return error instanceof Error ? error.message : String(error)
    }
}

test("the bridge rejects missing bridge options", () => {
    // Arrange
    const options = undefined

    // Act
    const failure = bridgeFailure(options)

    // Assert
    assert.equal(failure, "fleet RPC bridge requires a transport with send()")
})

test("the bridge rejects bridge options without a transport", () => {
    // Arrange
    const options = {}

    // Act
    const failure = bridgeFailure(options)

    // Assert
    assert.equal(failure, "fleet RPC bridge requires a transport with send()")
})

test("the bridge rejects a transport without a send method", () => {
    // Arrange
    const options = { transport: {} }

    // Act
    const failure = bridgeFailure(options)

    // Assert
    assert.equal(failure, "fleet RPC bridge requires a transport with send()")
})

test("the bridge rejects a transport whose send is not a function", () => {
    // Arrange
    const options = { transport: { send: "not-a-function" } }

    // Act
    const failure = bridgeFailure(options)

    // Assert
    assert.equal(failure, "fleet RPC bridge requires a transport with send()")
})

function captureFailure(run: () => unknown): string {
    try {
        run()
        return "resolved"
    } catch (error) {
        return error instanceof Error ? error.message : String(error)
    }
}

test("command ensure rejects a missing root before touching the transport", () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success("unused"))

    // Act
    const failure = captureFailure(() => bridge.command.ensure(undefined as unknown as string))

    // Assert
    assert.equal(failure, "fleet RPC request requires a project root")
    assert.equal(calls.length, 0)
})

test("the query port does not expose an ensure entry point", () => {
    // Arrange
    const { bridge } = bridgeWith(success("unused"))

    // Act
    const exposed = Object.prototype.hasOwnProperty.call(bridge.query, "ensure")

    // Assert
    assert.equal(exposed, false)
})

test("query call rejects ensure before touching the transport", () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success("unused"))
    let failure: unknown

    // Act
    try {
        bridge.query.call("/repo", "ensure", {})
    } catch (error) {
        failure = error
    }

    // Assert
    assert.ok(failure instanceof Error)
    assert.match(failure.message, /query cannot invoke "ensure"/)
    assert.equal(calls.length, 0)
})

test("command ensure sends the dedicated ensure RPC method with a trimmed root", async () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success({ initialized: true }))

    // Act
    await bridge.command.ensure(" /repo ")

    // Assert
    assert.deepEqual(calls[0], {
        rpcId: "oc-fleet",
        method: "ensure",
        input: { root: "/repo" },
        directory: "/repo",
    })
})

test("command call forwards ensure through the server call handler", async () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success({ ok: true }))

    // Act
    await bridge.command.call("/repo", "ensure")

    // Assert
    assert.deepEqual(calls[0]?.input, { root: "/repo", method: "ensure", params: {} })
})

test("query call rejects quota before touching the transport", () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success("unused"))

    // Act
    const failure = captureFailure(() => bridge.query.call("/repo", "quota", { refresh: true }))

    // Assert
    assert.equal(failure, 'fleet RPC query cannot invoke "quota"')
    assert.equal(calls.length, 0)
})

test("query call rejects loop_decision before touching the transport", () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success("unused"))
    let failure: unknown

    // Act
    try {
        bridge.query.call("/repo", "loop_decision", { force: true })
    } catch (error) {
        failure = error
    }

    // Assert
    assert.ok(failure instanceof Error)
    assert.match(failure.message, /query cannot invoke "loop_decision"/)
    assert.equal(calls.length, 0)
})

test("command call forwards loop_decision through the server call handler", async () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success({ action: "tick" }))

    // Act
    const result = await bridge.command.call("/repo", "loop_decision", { force: true })

    // Assert
    assert.deepEqual(result, { action: "tick" })
    assert.deepEqual(calls[0]?.input, {
        root: "/repo",
        method: "loop_decision",
        params: { force: true },
    })
})

test("command call forwards quota through the server call handler", async () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success({ probe_ok: true }))

    // Act
    const result = await bridge.command.call("/repo", "quota", { refresh: true })

    // Assert
    assert.deepEqual(result, { probe_ok: true })
    assert.deepEqual(calls[0]?.input, {
        root: "/repo",
        method: "quota",
        params: { refresh: true },
    })
})

test("query call rejects a blank root before touching the transport", () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success("unused"))

    // Act
    const failure = captureFailure(() => bridge.query.call("", "status", {}))

    // Assert
    assert.equal(failure, "fleet RPC request requires a project root")
    assert.equal(calls.length, 0)
})

test("command tick rejects a whitespace root before touching the transport", () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success("unused"))

    // Act
    const failure = captureFailure(() => bridge.command.tick("   ", {}))

    // Assert
    assert.equal(failure, "fleet RPC request requires a project root")
    assert.equal(calls.length, 0)
})

test("command call rejects a non-string root before touching the transport", () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success("unused"))

    // Act
    const failure = captureFailure(() => bridge.command.call(42 as unknown as string, "add", {}))

    // Assert
    assert.equal(failure, "fleet RPC request requires a project root")
    assert.equal(calls.length, 0)
})

test("query call defaults missing params to an empty object", async () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success({ result: true }))

    // Act
    await bridge.query.call("/repo", "status")

    // Assert
    assert.deepEqual(calls[0]?.input, { root: "/repo", method: "status", params: {} })
})

test("command tick omits optional fields that are not supplied", async () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success({ started: true }))

    // Act
    await bridge.command.tick("/repo")

    // Assert
    assert.deepEqual(calls[0]?.input, { root: "/repo" })
})

test("command tick forwards force without inventing a parent", async () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success({ started: true }))

    // Act
    await bridge.command.tick("/repo", { force: true })

    // Assert
    assert.deepEqual(calls[0]?.input, { root: "/repo", force: true })
})

test("command tick forwards parent without inventing force", async () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success({ started: true }))

    // Act
    await bridge.command.tick("/repo", { parent: "ses_parent" })

    // Assert
    assert.deepEqual(calls[0]?.input, { root: "/repo", parent: "ses_parent" })
})

test("query call unwraps an output nested under data", async () => {
    // Arrange
    const { bridge } = bridgeWith({
        ok: true,
        status: 200,
        json: { data: { output: { nested: true } } },
        text: "",
    })

    // Act
    const result = await bridge.query.call("/repo", "list")

    // Assert
    assert.deepEqual(result, { nested: true })
})

test("command call defaults missing params to an empty object", async () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success({ result: true }))

    // Act
    await bridge.command.call("/repo", "add")

    // Assert
    assert.deepEqual(calls[0]?.input, { root: "/repo", method: "add", params: {} })
})

// Boundary kind (R-0003): contract tests for the failure responses the host
// and server can return. The doubles exercise every documented error shape.
test("failure responses surface body error object messages", async () => {
    // Arrange
    const { bridge } = bridgeWith({
        ok: false,
        status: 500,
        json: { error: { message: "engine offline" } },
        text: "",
    })

    // Act
    const failure = await bridge.command.ensure("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, "engine offline")
})

test("failure responses surface string body errors", async () => {
    // Arrange
    const { bridge } = bridgeWith({
        ok: false,
        status: 400,
        json: { error: "board locked" },
        text: "",
        error: "",
    })

    // Act
    const failure = await bridge.command.ensure("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, "board locked")
})

test("failure responses surface body messages when the error object has no message", async () => {
    // Arrange
    const { bridge } = bridgeWith({
        ok: false,
        status: 409,
        json: { error: { code: "conflict" }, message: "conflict detected" },
        text: "",
    })

    // Act
    const failure = await bridge.command.ensure("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, "conflict detected")
})

test("failure responses surface the transport error when the body is absent", async () => {
    // Arrange
    const { bridge } = bridgeWith({ ok: false, status: 502, text: "", error: "gateway down" })

    // Act
    const failure = await bridge.command.ensure("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, "gateway down")
})

test("failure responses fall back to the status when no body or transport message exists", async () => {
    // Arrange
    const { bridge } = bridgeWith({ ok: false, status: 503, json: null, text: "", error: "" })

    // Act
    const failure = await bridge.command.ensure("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, "fleet RPC request failed (503)")
})

test("missing response objects fail with the opaque status message", async () => {
    // Arrange
    const { bridge } = bridgeWith(undefined)

    // Act
    const failure = await bridge.command.ensure("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, "fleet RPC request failed (undefined)")
})

test("a failed response with no error field still reports its status", async () => {
    // Arrange
    const { bridge } = bridgeWith({ ok: false, status: 0, text: "" })

    // Act
    const failure = await bridge.command.ensure("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, "fleet RPC request failed (0)")
})

async function missingOutputFailure(response: OwnedRpcResponse): Promise<string> {
    const { bridge } = bridgeWith(response)
    try {
        await bridge.command.ensure("/repo")
        return "resolved"
    } catch (error) {
        return error instanceof Error ? error.message : String(error)
    }
}

test("success responses with a null json body fail clearly", async () => {
    // Arrange
    const response: OwnedRpcResponse = { ok: true, status: 200, json: null, text: "" }

    // Act
    const failure = await missingOutputFailure(response)

    // Assert
    assert.equal(failure, "fleet RPC ensure response did not include output")
})

test("success responses with a non-object json body fail clearly", async () => {
    // Arrange
    const response: OwnedRpcResponse = { ok: true, status: 200, json: "plain text", text: "plain text" }

    // Act
    const failure = await missingOutputFailure(response)

    // Assert
    assert.equal(failure, "fleet RPC ensure response did not include output")
})

test("success responses with an empty json body fail clearly", async () => {
    // Arrange
    const response: OwnedRpcResponse = { ok: true, status: 200, json: {}, text: "" }

    // Act
    const failure = await missingOutputFailure(response)

    // Assert
    assert.equal(failure, "fleet RPC ensure response did not include output")
})

test("success responses with a non-object data field fail clearly", async () => {
    // Arrange
    const response: OwnedRpcResponse = { ok: true, status: 200, json: { data: "not-an-object" }, text: "" }

    // Act
    const failure = await missingOutputFailure(response)

    // Assert
    assert.equal(failure, "fleet RPC ensure response did not include output")
})

test("success responses with a data object without output fail clearly", async () => {
    // Arrange
    const response: OwnedRpcResponse = { ok: true, status: 200, json: { data: {} }, text: "" }

    // Act
    const failure = await missingOutputFailure(response)

    // Assert
    assert.equal(failure, "fleet RPC ensure response did not include output")
})

test("transport rejections propagate through the bridge unchanged", async () => {
    // Arrange
    const transport: RpcTransport = {
        async send() {
            throw new Error("transport offline")
        },
    }
    const bridge = bridgeModule.createRpcBridge({ transport })

    // Act
    const failure = await bridge.query.loop("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, "transport offline")
})

test("unknown query methods are rejected by name", () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success("unused"))
    let failure: unknown

    // Act
    try {
        bridge.query.call("/repo", "not_a_method", {})
    } catch (error) {
        failure = error
    }

    // Assert
    assert.ok(failure instanceof Error)
    assert.match(failure.message, /query cannot invoke "not_a_method"/)
    assert.equal(calls.length, 0)
})

test("unknown command methods are rejected by name", () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success("unused"))
    let failure: unknown

    // Act
    try {
        bridge.command.call("/repo", "not_a_method", {})
    } catch (error) {
        failure = error
    }

    // Assert
    assert.ok(failure instanceof Error)
    assert.match(failure.message, /command cannot invoke "not_a_method"/)
    assert.equal(calls.length, 0)
})
