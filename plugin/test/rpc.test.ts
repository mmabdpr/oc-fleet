import assert from "node:assert/strict"
import test from "node:test"
import { FleetRpc } from "../src/rpc.ts"

// Contract tests: the RPC schema is the wire contract the GUI/TUI clients rely
// on. Assert required fields, closed objects, and per-method semantics rather
// than only the exported type shape.

type JsonSchema = {
    type?: string
    properties?: Readonly<Record<string, JsonSchema>>
    required?: readonly string[]
    additionalProperties?: boolean | JsonSchema
}

function input(method: keyof typeof FleetRpc.methods): JsonSchema {
    return FleetRpc.methods[method].input
}

function output(method: keyof typeof FleetRpc.methods): JsonSchema {
    return FleetRpc.methods[method].output
}

test("the fleet RPC surface exposes every client method and change event", () => {
    assert.equal(FleetRpc.id, "oc-fleet")
    assert.deepEqual(Object.keys(FleetRpc.methods).sort(), [
        "call",
        "ensure",
        "loop",
        "pause",
        "ping",
        "resume",
        "tick",
    ])
    assert.deepEqual(Object.keys(FleetRpc.events), ["changed"])
    assert.equal(FleetRpc.events.changed.schema.additionalProperties, true)
})

test("ping accepts an optional root and always returns an ok/root/initialized result", () => {
    const schema = input("ping")
    assert.equal(schema.type, "object")
    assert.deepEqual(Object.keys(schema.properties ?? {}), ["root"])
    assert.equal(schema.required, undefined)
    assert.equal(schema.additionalProperties, false)

    assert.deepEqual(output("ping").required, ["ok", "root", "initialized"])
    assert.equal(output("ping").additionalProperties, false)
})

test("ensure requires a root and reports version, protocol, and restart state", () => {
    assert.deepEqual(input("ensure").required, ["root"])
    assert.deepEqual(output("ensure").required, ["ok", "root", "initialized", "version", "protocol", "restarted"])
    assert.equal(input("ensure").additionalProperties, false)
})

test("call requires a method and forwards an open params object", () => {
    const schema = input("call")
    assert.deepEqual(schema.required, ["method"])
    assert.equal(schema.additionalProperties, false)
    assert.equal(schema.properties?.params?.type, "object")
    assert.equal(schema.properties?.params?.additionalProperties, true)
    assert.deepEqual(output("call").required, ["result"])
})

test("tick accepts force/parent and only requires the started flag in the reply", () => {
    const schema = input("tick")
    assert.equal(schema.required, undefined)
    assert.deepEqual(Object.keys(schema.properties ?? {}).sort(), ["force", "parent", "root"])
    assert.deepEqual(output("tick").required, ["started"])
    assert.equal(output("tick").additionalProperties, false)
})

test("pause, resume, and loop are root-only requests with their required reply fields", () => {
    for (const method of ["pause", "resume", "loop"] as const) {
        assert.deepEqual(input(method).required, undefined)
        assert.deepEqual(Object.keys(input(method).properties ?? {}), ["root"])
        assert.deepEqual(output(method).required, ["paused"])
        assert.equal(input(method).additionalProperties, false)
        assert.equal(output(method).additionalProperties, false)
    }
    assert.deepEqual(Object.keys(output("loop").properties ?? {}).sort(), [
        "last_tick_at",
        "next_tick_at",
        "parent",
        "paused",
        "paused_reason",
        "phase",
        "running",
        "session",
        "ticks",
        "title",
        "waiting_for",
    ])
})
