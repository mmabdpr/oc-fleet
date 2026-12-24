import assert from "node:assert/strict"
import test from "node:test"
import { Schema } from "effect"
import { FleetGui, bridgeHttp, callServer, clearInbox, describeServerFailure } from "../src/gui-ipc.ts"
import type { BridgeHttp } from "../src/gui-ipc.ts"

// Collaboration/contract tests: gui-ipc receives an injected HTTP/timer port;
// the fakes implement the narrow BridgeHttp contract. FleetGui schemas are
// checked for the validation clients rely on.

type Endpoint = { url: string; headers: Readonly<Record<string, string>> }

function endpoint(): Endpoint {
    return { url: "http://sidecar.local:4096", headers: { authorization: "Bearer secret" } }
}

function context(get: (id: string) => Endpoint | undefined) {
    return { serverEndpoints: { get } }
}

function fakeHttp(respond: (url: URL, init?: RequestInit) => Response | Promise<Response>) {
    const calls: Array<{ url: URL; init?: RequestInit }> = []
    const sleeps: number[] = []
    const http: BridgeHttp = {
        fetch: async (url, init) => {
            calls.push({ url, init })
            return await respond(url, init)
        },
        sleep: async (ms) => {
            sleeps.push(ms)
        },
    }
    return { http, calls, sleeps }
}

test("the default bridge delay resolves only after the requested wait", async (t) => {
    t.mock.timers.enable({ apis: ["setTimeout"] })
    let resolved = false
    const pending = bridgeHttp.sleep(5).then(() => {
        resolved = true
    })

    await Promise.resolve()
    assert.equal(resolved, false, "sleep must not resolve synchronously")
    t.mock.timers.tick(4)
    await Promise.resolve()
    assert.equal(resolved, false, "sleep must wait for the full delay")
    t.mock.timers.tick(1)
    await pending
    assert.equal(resolved, true)
})

test("callServer posts the input to the sidecar RPC and unwraps output", async () => {
    const { http, calls } = fakeHttp(() => Response.json({ output: { ok: true, root: "/repo" } }))
    const result = await callServer(
        context(() => endpoint()),
        "/repo",
        "call",
        {
            method: "fleet_status",
            params: { ready: true },
        },
        http,
    )

    assert.deepEqual(result, { ok: true, root: "/repo" })
    assert.equal(calls.length, 1)
    const request = calls[0]
    assert.ok(request)
    assert.equal(request.url.origin, "http://sidecar.local:4096")
    assert.equal(request.url.pathname, "/api/rpc/oc-fleet/call")
    assert.equal(request.url.searchParams.get("location[directory]"), "/repo")
    assert.equal(request.init?.method, "POST")
    const headers = request.init?.headers as Record<string, string>
    assert.equal(headers.authorization, "Bearer secret")
    assert.equal(headers["content-type"], "application/json")
    const body = request.init?.body
    assert.ok(typeof body === "string")
    assert.deepEqual(JSON.parse(body), {
        input: { root: "/repo", method: "fleet_status", params: { ready: true } },
    })
})

test("callServer waits for the sidecar endpoint before sending", async () => {
    const { http, sleeps } = fakeHttp(() => Response.json({ output: "ready" }))
    let misses = 2
    const ctx = context(() => {
        if (misses > 0) {
            misses -= 1
            return undefined
        }
        return endpoint()
    })

    assert.equal(await callServer(ctx, "/repo", "loop", {}, http), "ready")
    assert.deepEqual(sleeps, [100, 100])
})

test("callServer fails after the endpoint never appears", async () => {
    const { http, sleeps } = fakeHttp(() => Response.json({ output: true }))
    await assert.rejects(
        callServer(
            context(() => undefined),
            "/repo",
            "loop",
            {},
            http,
        ),
        /local server is not ready/,
    )
    assert.equal(sleeps.length, 20)
})

test("callServer distinguishes non-JSON success and failure responses", async () => {
    const success = fakeHttp(() => new Response("not json", { status: 200 }))
    await assert.rejects(
        callServer(
            context(() => endpoint()),
            "/repo",
            "ensure",
            {},
            success.http,
        ),
        /non-JSON response \(200\)/,
    )

    const failure = fakeHttp(() => new Response("<html>", { status: 502 }))
    await assert.rejects(
        callServer(
            context(() => endpoint()),
            "/repo",
            "ensure",
            {},
            failure.http,
        ),
        /non-JSON response \(502\)/,
    )
})

test("callServer reports server errors from error, message, and opaque payloads", async () => {
    const errorPayload = fakeHttp(() => Response.json({ error: { message: "engine offline" } }, { status: 500 }))
    await assert.rejects(
        callServer(
            context(() => endpoint()),
            "/repo",
            "ensure",
            {},
            errorPayload.http,
        ),
        /engine offline/,
    )

    const messagePayload = fakeHttp(() => Response.json({ message: "board locked" }, { status: 409 }))
    await assert.rejects(
        callServer(
            context(() => endpoint()),
            "/repo",
            "ensure",
            {},
            messagePayload.http,
        ),
        /board locked/,
    )

    const opaque = fakeHttp(() => Response.json({ error: {}, message: 42 }, { status: 500 }))
    await assert.rejects(
        callServer(
            context(() => endpoint()),
            "/repo",
            "ensure",
            {},
            opaque.http,
        ),
        /request failed \(500\)/,
    )

    const empty = fakeHttp(() => new Response("", { status: 503 }))
    await assert.rejects(
        callServer(
            context(() => endpoint()),
            "/repo",
            "ensure",
            {},
            empty.http,
        ),
        /request failed \(503\)/,
    )

    const text = fakeHttp(() => new Response("plain failure", { status: 500 }))
    await assert.rejects(
        callServer(
            context(() => endpoint()),
            "/repo",
            "ensure",
            {},
            text.http,
        ),
        /non-JSON response \(500\)/,
    )
})

test("callServer rejects successful responses without output", async () => {
    const missing = fakeHttp(() => Response.json({ result: true }))
    await assert.rejects(
        callServer(
            context(() => endpoint()),
            "/repo",
            "ensure",
            {},
            missing.http,
        ),
        /did not include output/,
    )

    const empty = fakeHttp(() => new Response("", { status: 200 }))
    await assert.rejects(
        callServer(
            context(() => endpoint()),
            "/repo",
            "ensure",
            {},
            empty.http,
        ),
        /did not include output/,
    )

    const nullPayload = fakeHttp(() => Response.json(null))
    await assert.rejects(
        callServer(
            context(() => endpoint()),
            "/repo",
            "ensure",
            {},
            nullPayload.http,
        ),
        /did not include output/,
    )
})

test("clearInbox cancels only fleet tick prompts", async () => {
    // Arrange
    const { http, calls } = fakeHttp((url, init) => {
        if (init?.method === "DELETE") {
            return new Response("", { status: url.pathname.endsWith("/gone") ? 404 : 200 })
        }
        return Response.json({
            data: [
                { id: "one", type: "user", payload: { text: "fleet tick" } },
                { id: "gone", type: "user", payload: { text: "fleet tick" } },
                { id: "forced", type: "user", payload: { text: "fleet tick (forced)" } },
                { id: "user", type: "user", payload: { text: "keep my message" } },
                { id: "synthetic", type: "synthetic" },
                {},
                { id: 7 },
            ],
        })
    })

    // Act
    const count = await clearInbox(
        context(() => endpoint()),
        "ses/loop",
        http,
    )

    // Assert
    assert.equal(count, 3)
    assert.equal(calls.length, 4)

    const list = calls[0]
    assert.ok(list)
    assert.equal(list.url.pathname, "/api/session/ses%2Floop/inbox")
    assert.deepEqual(list.init?.headers, { authorization: "Bearer secret" })

    assert.deepEqual(
        calls.slice(1).map((call) => [call.init?.method, call.url.pathname]),
        [
            ["DELETE", "/api/session/ses%2Floop/inbox/one"],
            ["DELETE", "/api/session/ses%2Floop/inbox/gone"],
            ["DELETE", "/api/session/ses%2Floop/inbox/forced"],
        ],
    )
})

test("clearInbox tolerates a missing data array", async () => {
    // Arrange
    const empty = fakeHttp(() => Response.json({}))

    // Act
    const count = await clearInbox(
        context(() => endpoint()),
        "ses_loop",
        empty.http,
    )

    // Assert
    assert.equal(count, 0)
})

test("clearInbox rejects a list failure", async () => {
    // Arrange
    const listFailure = fakeHttp(() => new Response("", { status: 500 }))

    // Act
    const pending = clearInbox(
        context(() => endpoint()),
        "ses_loop",
        listFailure.http,
    )

    // Assert
    await assert.rejects(pending, /inbox request failed \(500\)/)
})

test("clearInbox rejects a cancel failure", async () => {
    // Arrange
    const cancelFailure = fakeHttp((_url, init) =>
        init?.method === "DELETE"
            ? new Response("", { status: 500 })
            : Response.json({
                  data: [{ id: "one", type: "user", payload: { text: "fleet tick" } }],
              }),
    )

    // Act
    const pending = clearInbox(
        context(() => endpoint()),
        "ses_loop",
        cancelFailure.http,
    )

    // Assert
    await assert.rejects(pending, /inbox cancel failed \(500\)/)
})

test("FleetGui validates the root and method on every call frame", () => {
    assert.equal(FleetGui.id, "oc-fleet.gui")
    assert.deepEqual(Object.keys(FleetGui.spec.methods).sort(), [
        "call",
        "ensure",
        "log",
        "loop",
        "pause",
        "restartLoop",
        "resume",
        "tick",
    ])

    const call = FleetGui.spec.methods.call.input
    assert.deepEqual(
        Schema.decodeUnknownSync(call)({
            root: "/repo",
            method: "fleet_status",
            params: { ready: true },
        }),
        { root: "/repo", method: "fleet_status", params: { ready: true } },
    )
    assert.throws(() => Schema.decodeUnknownSync(call)({ method: "fleet_status" }))
    assert.throws(() => Schema.decodeUnknownSync(call)({ root: "/repo" }))

    const tick = FleetGui.spec.methods.tick.input
    assert.deepEqual(Schema.decodeUnknownSync(tick)({ root: "/repo", force: true, parent: "ses_parent" }), {
        root: "/repo",
        force: true,
        parent: "ses_parent",
    })
    assert.deepEqual(Schema.decodeUnknownSync(tick)({ root: "/repo" }), { root: "/repo" })
    assert.throws(() => Schema.decodeUnknownSync(tick)({ root: "/repo", force: "yes" }))

    for (const method of ["ensure", "pause", "resume", "loop"] as const) {
        const schema = FleetGui.spec.methods[method].input
        assert.deepEqual(Schema.decodeUnknownSync(schema)({ root: "/repo" }), { root: "/repo" })
        assert.throws(() => Schema.decodeUnknownSync(schema)({}))
    }
})

// Contract tests for the GUI log path: the schema is closed, bounded, and never accepts origin.
test("FleetGui.log validates closed bounded batches without origin", () => {
    // Arrange
    const log = FleetGui.spec.methods.log.input
    const record = {
        event: "ui.action.invoke",
        attrs: { action: "run" },
    }

    // Act
    const decoded = Schema.decodeUnknownSync(log)({ root: "/repo", records: [record] })

    // Assert
    assert.deepEqual(decoded, { root: "/repo", records: [record] })
    assert.throws(() => Schema.decodeUnknownSync(log)({ root: "/repo", records: [record], origin: "gui" }))
    assert.throws(() => Schema.decodeUnknownSync(log)({ root: "/repo", records: [{ ...record, origin: "gui" }] }))
    assert.throws(() =>
        Schema.decodeUnknownSync(log)({
            root: "/repo",
            records: [{ ...record, attrs: { action: "run", origin: "gui" } }],
        }),
    )
    assert.throws(() =>
        Schema.decodeUnknownSync(log)({ root: "/repo", records: Array.from({ length: 65 }, () => record) }),
    )
    assert.throws(() => Schema.decodeUnknownSync(log)({ root: "/repo" }))
    assert.throws(() => Schema.decodeUnknownSync(log)({ records: [record] }))
})

test("describeServerFailure replaces the host's generic text with the failing call and a log reference", () => {
    // Arrange
    const cases: Array<[string | undefined, string, unknown, number]> = [
        ["RPC call failed", "call", "board_tasks", 500],
        ["RPC call failed", "ensure", undefined, 502],
        ["engine busy with deliver (42s)", "call", "status", 500],
        [undefined, "call", "status", 503],
    ]

    // Act
    const messages = cases.map(([reported, path, method, status]) =>
        describeServerFailure(reported, path, method, status),
    )

    // Assert
    assert.deepEqual(messages, [
        "fleet call board_tasks failed (HTTP 500, host gave no reason); see plugin.engine.rpc_failed in the log",
        "fleet ensure failed (HTTP 502, host gave no reason); see plugin.engine.rpc_failed in the log",
        "engine busy with deliver (42s)",
        "OpenCode server request failed (503)",
    ])
})
