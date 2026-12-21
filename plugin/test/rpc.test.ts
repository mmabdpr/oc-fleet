import assert from "node:assert/strict"
import test from "node:test"
import { LOG_EVENT_CODES, LOG_LEVELS, LOG_OUTCOMES } from "../src/log-catalog.generated.ts"
import { FleetRpc } from "../src/rpc.ts"

// Contract tests: the RPC schema is the wire contract the GUI/TUI clients rely
// on. Assert required fields, closed objects, and per-method semantics rather
// than only the exported type shape.

type JsonSchema = {
    type?: string
    properties?: Readonly<Record<string, JsonSchema>>
    required?: readonly string[]
    additionalProperties?: boolean | JsonSchema
    items?: JsonSchema
    maxItems?: number
    enum?: readonly unknown[]
    pattern?: string
    minimum?: number
    maximum?: number
    anyOf?: readonly JsonSchema[]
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
        "gui_log",
        "loop",
        "pause",
        "ping",
        "resume",
        "tick",
        "tui_log",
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
    assert.equal(Object.hasOwn(output("ping").properties ?? {}, "capabilities"), false)
})

test("ensure requires a root and reports version, protocol, and restart state", () => {
    assert.deepEqual(input("ensure").required, ["root"])
    assert.deepEqual(output("ensure").required, ["ok", "root", "initialized", "version", "protocol", "restarted"])
    assert.equal(input("ensure").additionalProperties, false)
    assert.equal(output("ensure").additionalProperties, false)
    assert.equal(Object.hasOwn(output("ensure").properties ?? {}, "capabilities"), false)
})

test("gui_log and tui_log are distinct closed batches that never accept a client origin", () => {
    for (const method of ["gui_log", "tui_log"] as const) {
        const batch = input(method)
        assert.deepEqual(Object.keys(batch.properties ?? {}).sort(), ["records", "root"])
        assert.deepEqual(batch.required, ["root", "records"])
        assert.equal(batch.additionalProperties, false)

        const records = batch.properties?.records
        assert.equal(records?.type, "array")
        assert.equal(records?.maxItems, 64)
        const record = records?.items
        assert.deepEqual(record?.required, ["event", "attrs"])
        assert.equal(record?.additionalProperties, false)
        assert.equal(Object.hasOwn(record?.properties ?? {}, "origin"), false)
        assert.deepEqual(record?.properties?.event?.enum, LOG_EVENT_CODES)
        assert.deepEqual(record?.properties?.level?.enum, LOG_LEVELS)
        assert.deepEqual(record?.properties?.outcome?.enum, LOG_OUTCOMES)
        assert.equal(record?.properties?.dur_us?.minimum, 0)

        const attrs = record?.properties?.attrs
        assert.equal(attrs?.additionalProperties, false)
        assert.equal(Object.hasOwn(attrs?.properties ?? {}, "origin"), false)
        assert.ok(Object.keys(attrs?.properties ?? {}).length > 0)

        const reply = output(method)
        assert.deepEqual(Object.keys(reply.properties ?? {}), ["accepted"])
        assert.deepEqual(reply.required, ["accepted"])
        assert.equal(reply.additionalProperties, false)
        assert.equal(reply.properties?.accepted?.minimum, 0)
        assert.equal(reply.properties?.accepted?.maximum, 64)
    }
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
