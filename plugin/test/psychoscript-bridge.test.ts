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

// Immediate responses never fire the deadline; the timer port still has to be
// present because the bridge never reaches for ambient global timers.
const PASSIVE_TIMERS = {
    setTimer: () => ({}),
    clearTimer: () => {},
}

function bridgeWith(response: OwnedRpcResponse | undefined): {
    bridge: ReturnType<BridgeModule["createRpcBridge"]>
    calls: RpcTransportRequest[]
} {
    const fixture = recordingTransport(() => response as OwnedRpcResponse)
    return {
        bridge: bridgeModule.createRpcBridge({ transport: fixture.transport, timers: PASSIVE_TIMERS }),
        calls: fixture.calls,
    }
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
    assert.ok(query.includes("glossary"))
    assert.equal(query.includes("ensure"), false)
    assert.equal(query.includes("loop_decision"), false)
    assert.ok(command.includes("add"))
    assert.ok(command.includes("delivery"))
    assert.ok(command.includes("ensure"))
    assert.ok(command.includes("loop_decision"))
    assert.equal(command.includes("glossary"), false)
    assert.equal(command.includes("log"), false)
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

// Boundary kind (R-0003): allowlist guardrail for the read-only glossary view.
// The glossary is queried through the query port and is never a command.
test("glossary is classified as a query method rather than a command method", () => {
    // Arrange
    const query = new Set(bridgeModule.QUERY_METHODS)
    const command = new Set(bridgeModule.COMMAND_METHODS)

    // Act
    const classification = {
        query: query.has("glossary"),
        command: command.has("glossary"),
    }

    // Assert
    assert.deepEqual(classification, { query: true, command: false })
})

test("query call forwards glossary through the server call handler", async () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success({ terms: [] }))

    // Act
    const result = await bridge.query.call("/repo", "glossary", {})

    // Assert
    assert.deepEqual(result, { terms: [] })
    assert.deepEqual(calls[0]?.input, { root: "/repo", method: "glossary", params: {} })
})

test("command call rejects glossary before touching the transport", () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success("unused"))

    // Act
    const failure = captureFailure(() => bridge.command.call("/repo", "glossary", {}))

    // Assert
    assert.equal(failure, 'fleet RPC command cannot invoke "glossary"')
    assert.equal(calls.length, 0)
})

test("query call forwards model_selections through the server call handler", async () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success({ roles: [] }))

    // Act
    const result = await bridge.query.call("/repo", "model_selections", {})

    // Assert
    assert.deepEqual(result, { roles: [] })
    assert.deepEqual(calls[0]?.input, { root: "/repo", method: "model_selections", params: {} })
})

test("command call forwards set_model_selections through the server call handler", async () => {
    // Arrange
    const selection = { models: { worker: "p/a-model" } }
    const { bridge, calls } = bridgeWith(success({ roles: [] }))

    // Act
    const result = await bridge.command.call("/repo", "set_model_selections", selection)

    // Assert
    assert.deepEqual(result, { roles: [] })
    assert.deepEqual(calls[0]?.input, { root: "/repo", method: "set_model_selections", params: selection })
})

test("command call forwards model_recover through the server call handler", async () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success({ ok: true, action: "retargeted" }))

    // Act
    const result = await bridge.command.call("/repo", "model_recover", { parent: "ses_parent" })

    // Assert
    assert.deepEqual(result, { ok: true, action: "retargeted" })
    assert.deepEqual(calls[0]?.input, { root: "/repo", method: "model_recover", params: { parent: "ses_parent" } })
})

test("command call forwards loop_restart through the server call handler", async () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success({ ok: true, action: "restarted" }))

    // Act
    const result = await bridge.command.call("/repo", "loop_restart", { parent: "ses_parent" })

    // Assert
    assert.deepEqual(result, { ok: true, action: "restarted" })
    assert.deepEqual(calls[0]?.input, { root: "/repo", method: "loop_restart", params: { parent: "ses_parent" } })
})

test("query call rejects set_model_selections before touching the transport", () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success("unused"))

    // Act
    const failure = captureFailure(() => bridge.query.call("/repo", "set_model_selections", {}))

    // Assert
    assert.equal(failure, 'fleet RPC query cannot invoke "set_model_selections"')
    assert.equal(calls.length, 0)
})

test("query call rejects model_recover before touching the transport", () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success("unused"))

    // Act
    const failure = captureFailure(() => bridge.query.call("/repo", "model_recover", {}))

    // Assert
    assert.equal(failure, 'fleet RPC query cannot invoke "model_recover"')
    assert.equal(calls.length, 0)
})

test("query call rejects loop_restart before touching the transport", () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success("unused"))

    // Act
    const failure = captureFailure(() => bridge.query.call("/repo", "loop_restart", {}))

    // Assert
    assert.equal(failure, 'fleet RPC query cannot invoke "loop_restart"')
    assert.equal(calls.length, 0)
})

test("command call rejects model_selections before touching the transport", () => {
    // Arrange
    const { bridge, calls } = bridgeWith(success("unused"))

    // Act
    const failure = captureFailure(() => bridge.command.call("/repo", "model_selections", {}))

    // Assert
    assert.equal(failure, 'fleet RPC command cannot invoke "model_selections"')
    assert.equal(calls.length, 0)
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
    const bridge = bridgeModule.createRpcBridge({ transport, timers: PASSIVE_TIMERS })

    // Act
    const failure = await bridge.query.loop("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, "transport offline")
})

test("the bridge rejects options without a timer port", () => {
    // Arrange
    const { transport } = recordingTransport(() => success(undefined))
    const options = { transport }

    // Act
    const failure = bridgeFailure(options)

    // Assert
    assert.equal(failure, "fleet RPC bridge requires timers with setTimer() and clearTimer()")
})

test("the bridge rejects an incomplete timer port", () => {
    // Arrange
    const { transport } = recordingTransport(() => success(undefined))
    const options = { transport, timers: { setTimer: () => undefined } }

    // Act
    const failure = bridgeFailure(options)

    // Assert
    assert.equal(failure, "fleet RPC bridge requires timers with setTimer() and clearTimer()")
})

// Boundary kind (R-0003): collaboration tests for the owned transport port.
// They pin that a stopped engine always ends in one actionable message instead
// of leaving the panel to the host's opaque request timeout.
function manualTimers() {
    const scheduled: Array<{ run: () => void; ms: number; cleared: boolean }> = []
    return {
        scheduled,
        timers: {
            setTimer(run: () => void, ms: number) {
                const entry = { run, ms, cleared: false }
                scheduled.push(entry)
                return entry
            },
            clearTimer(handle: unknown) {
                ;(handle as { cleared: boolean }).cleared = true
            },
        },
    }
}

function hangingTransport(): RpcTransport {
    return {
        send() {
            return new Promise<OwnedRpcResponse>(() => {})
        },
    }
}

test("a query deadline stops a hanging transport with an actionable message", async () => {
    // Arrange
    const { scheduled, timers } = manualTimers()
    const bridge = bridgeModule.createRpcBridge({
        transport: hangingTransport(),
        timeoutMs: 2_000,
        timers,
    })
    const pending = bridge.query.call("/repo", "board_tasks", {})

    // Act
    scheduled[0]?.run()
    const failure = await pending.catch((error: unknown) => error)

    // Assert
    assert.equal(scheduled.length, 1)
    assert.ok(failure instanceof Error)
    assert.equal(
        failure.message,
        'Fleet request "call board_tasks" did not finish within 2 seconds, so the panel stopped waiting for it. ' +
            "Choose Retry. If this keeps happening, restart OpenCode so the Fleet engine can restart.",
    )
    assert.equal(scheduled[0]?.ms, 2_000)
    assert.equal(scheduled[0]?.cleared, true)
})

test("queries use the short bounded deadline by default", async () => {
    // Arrange
    const { scheduled, timers } = manualTimers()
    const bridge = bridgeModule.createRpcBridge({ transport: hangingTransport(), timers })
    const pending = bridge.query.ping("/repo")

    // Act
    scheduled[0]?.run()
    const failure = await pending.catch((error: unknown) => error)

    // Assert
    assert.equal(scheduled[0]?.ms, 30_000)
    assert.match(String((failure as Error).message), /within 30 seconds/)
})

for (const method of ["export", "open_attachment", "sync_plan"]) {
    test(`query ${method} uses the long deadline for long-running file or network work`, async () => {
        // Arrange
        const { scheduled, timers } = manualTimers()
        const bridge = bridgeModule.createRpcBridge({ transport: hangingTransport(), timers })
        const pending = bridge.query.call("/repo", method, {})

        // Act
        scheduled[0]?.run()
        const failure = await pending.catch((error: unknown) => error)

        // Assert
        assert.equal(scheduled[0]?.ms, 620_000)
        assert.match(String((failure as Error).message), /within 620 seconds/)
    })
}

test("commands use the long bounded deadline for git and network work", async () => {
    // Arrange
    const { scheduled, timers } = manualTimers()
    const bridge = bridgeModule.createRpcBridge({ transport: hangingTransport(), timers })
    const pending = bridge.command.call("/repo", "integrate", {})

    // Act
    scheduled[0]?.run()
    const failure = await pending.catch((error: unknown) => error)

    // Assert
    assert.equal(scheduled[0]?.ms, 620_000)
    assert.match(String((failure as Error).message), /within 620 seconds/)
})

test("command tick uses the long deadline because the loop tick can run long", async () => {
    // Arrange
    const { scheduled, timers } = manualTimers()
    const bridge = bridgeModule.createRpcBridge({ transport: hangingTransport(), timers })
    const pending = bridge.command.tick("/repo", { force: true })

    // Act
    scheduled[0]?.run()
    const failure = await pending.catch((error: unknown) => error)

    // Assert
    assert.equal(scheduled[0]?.ms, 620_000)
    assert.match(String((failure as Error).message), /within 620 seconds/)
})

test("lifecycle commands use the short deadline so opening the panel never waits for a stalled startup", async () => {
    // Arrange
    const { scheduled, timers } = manualTimers()
    const bridge = bridgeModule.createRpcBridge({ transport: hangingTransport(), timers })
    const pending = bridge.command.ensure("/repo")

    // Act
    scheduled[0]?.run()
    const failure = await pending.catch((error: unknown) => error)

    // Assert
    assert.equal(scheduled[0]?.ms, 30_000)
    assert.match(String((failure as Error).message), /within 30 seconds/)
})

test("a timeout error body is translated instead of surfaced verbatim", async () => {
    // Arrange
    const { bridge } = bridgeWith({ ok: false, status: 500, json: { error: "timeout" }, text: "" })

    // Act
    const failure = await bridge.query.loop("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.equal(
        failure.message,
        'Fleet request "loop" did not finish within 30 seconds, so the panel stopped waiting for it. ' +
            "Choose Retry. If this keeps happening, restart OpenCode so the Fleet engine can restart.",
    )
})

test("a host timeout response is translated instead of shown verbatim", async () => {
    // Arrange
    const transport: RpcTransport = {
        async send() {
            throw new Error("POST /api/rpc/oc-fleet/call?location%5Bdirectory%5D=%2Frepo: timeout")
        },
    }
    const bridge = bridgeModule.createRpcBridge({ transport, timeoutMs: 2_000, timers: PASSIVE_TIMERS })

    // Act
    const failure = await bridge.query.loop("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.match(failure.message, /^Fleet request "loop" did not finish within 2 seconds/)
    assert.equal(failure.message.includes("/api/rpc/"), false)
})

test("a non-timeout RPC URL failure keeps its own message", async () => {
    // Arrange
    const transport: RpcTransport = {
        async send() {
            throw new Error("POST /api/rpc/oc-fleet/call?location%5Bdirectory%5D=%2Frepo: internal error")
        },
    }
    const bridge = bridgeModule.createRpcBridge({ transport, timers: PASSIVE_TIMERS })

    // Act
    const failure = await bridge.query.loop("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, "POST /api/rpc/oc-fleet/call?location%5Bdirectory%5D=%2Frepo: internal error")
})

test("a non-error host timeout is translated into an actionable error", async () => {
    // Arrange
    const transport: RpcTransport = {
        async send() {
            throw "timeout"
        },
    }
    const bridge = bridgeModule.createRpcBridge({ transport, timeoutMs: 2_000, timers: PASSIVE_TIMERS })

    // Act
    const failure = await bridge.query.loop("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.match(failure.message, /^Fleet request "loop" did not finish within 2 seconds/)
})

test("a non-error transport failure that is not a timeout keeps its text", async () => {
    // Arrange
    const transport: RpcTransport = {
        async send() {
            throw "transport offline"
        },
    }
    const bridge = bridgeModule.createRpcBridge({ transport, timers: PASSIVE_TIMERS })

    // Act
    const failure = await bridge.query.loop("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, "transport offline")
})

test("an engine timeout keeps its already actionable message", async () => {
    // Arrange
    const message = "oc-fleet engine timed out on status after 10s; the engine was restarted, retry"
    const transport: RpcTransport = {
        async send() {
            throw new Error(message)
        },
    }
    const bridge = bridgeModule.createRpcBridge({ transport, timers: PASSIVE_TIMERS })

    // Act
    const failure = await bridge.query.loop("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, message)
})

test("a backend message that mentions a deadline keeps its own failure", async () => {
    // Arrange
    const message = "deadline exceeded while reading the board"
    const transport: RpcTransport = {
        async send() {
            throw new Error(message)
        },
    }
    const bridge = bridgeModule.createRpcBridge({ transport, timers: PASSIVE_TIMERS })

    // Act
    const failure = await bridge.query.loop("/repo").catch((error: unknown) => error)

    // Assert
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, message)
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
