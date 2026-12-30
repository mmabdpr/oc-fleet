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
    // Arrange
    const expected = ["call", "ensure", "gui_log", "loop", "pause", "ping", "restart_loop", "resume", "tick", "tui_log"]

    // Act
    const observed = {
        id: FleetRpc.id,
        methods: Object.keys(FleetRpc.methods).sort(),
        events: Object.keys(FleetRpc.events),
        changedOpen: FleetRpc.events.changed.schema.additionalProperties,
    }

    // Assert
    assert.equal(observed.id, "oc-fleet")
    assert.deepEqual(observed.methods, expected)
    assert.deepEqual(observed.events, ["changed"])
    assert.equal(observed.changedOpen, true)
})

// Test kind: contract test for the ping output schema.
test("ping accepts an optional root and always returns an ok/root/initialized result", () => {
    // Arrange
    const schema = input("ping")
    const result = output("ping")

    // Act
    const observed = {
        inputType: schema.type,
        inputKeys: Object.keys(schema.properties ?? {}),
        inputRequired: schema.required,
        inputClosed: schema.additionalProperties,
        required: result.required,
        closed: result.additionalProperties,
        hasCapabilities: Object.hasOwn(result.properties ?? {}, "capabilities"),
        hasLoadingLog: Object.hasOwn(result.properties ?? {}, "loading_log"),
    }

    // Assert
    assert.equal(observed.inputType, "object")
    assert.deepEqual(observed.inputKeys, ["root"])
    assert.equal(observed.inputRequired, undefined)
    assert.equal(observed.inputClosed, false)
    assert.deepEqual(observed.required, ["ok", "root", "initialized"])
    assert.equal(observed.closed, false)
    assert.equal(observed.hasCapabilities, false)
    assert.equal(observed.hasLoadingLog, false)
})

// Test kind: contract test for the ensure output schema.
test("ensure requires a root and reports version, protocol, and restart state", () => {
    // Arrange
    const schema = input("ensure")
    const result = output("ensure")

    // Act
    const observed = {
        inputRequired: schema.required,
        inputClosed: schema.additionalProperties,
        required: result.required,
        closed: result.additionalProperties,
        hasCapabilities: Object.hasOwn(result.properties ?? {}, "capabilities"),
        hasLoadingLog: Object.hasOwn(result.properties ?? {}, "loading_log"),
    }

    // Assert
    assert.deepEqual(observed.inputRequired, ["root"])
    assert.deepEqual(observed.required, ["ok", "root", "initialized", "version", "protocol", "restarted"])
    assert.equal(observed.inputClosed, false)
    assert.equal(observed.closed, false)
    assert.equal(observed.hasCapabilities, false)
    assert.equal(observed.hasLoadingLog, false)
})

for (const method of ["gui_log", "tui_log"] as const) {
    test(`${method} input is a distinct closed batch that never accepts a client origin`, () => {
        // Arrange
        const batch = input(method)
        const records = batch.properties?.records
        const record = records?.items
        const attrs = record?.properties?.attrs

        // Act
        const observed = {
            keys: Object.keys(batch.properties ?? {}).sort(),
            required: batch.required,
            additionalProperties: batch.additionalProperties,
            recordsType: records?.type,
            maxItems: records?.maxItems,
            recordRequired: record?.required,
            recordAdditionalProperties: record?.additionalProperties,
            recordKeys: Object.keys(record?.properties ?? {}).sort(),
            eventEnum: record?.properties?.event?.enum,
            levelEnum: record?.properties?.level?.enum,
            outcomeEnum: record?.properties?.outcome?.enum,
            durUsMinimum: record?.properties?.dur_us?.minimum,
            corrPattern: record?.properties?.corr?.pattern,
            spanPattern: record?.properties?.span?.pattern,
            parentPattern: record?.properties?.parent?.pattern,
            taskPattern: record?.properties?.task?.pattern,
            sessionPattern: record?.properties?.session?.pattern,
            attrsAdditionalProperties: attrs?.additionalProperties,
            attrsHasOrigin: Object.hasOwn(attrs?.properties ?? {}, "origin"),
            attrsHasReason: Object.hasOwn(attrs?.properties ?? {}, "reason"),
            attrsHasMethod: Object.hasOwn(attrs?.properties ?? {}, "method"),
        }

        // Assert
        assert.deepEqual(observed.keys, ["records", "root"])
        assert.deepEqual(observed.required, ["root", "records"])
        assert.equal(observed.additionalProperties, false)
        assert.equal(observed.recordsType, "array")
        assert.equal(observed.maxItems, 64)
        assert.deepEqual(observed.recordRequired, ["event", "attrs"])
        assert.equal(observed.recordAdditionalProperties, false)
        assert.equal(observed.recordKeys.includes("origin"), false)
        assert.deepEqual(observed.eventEnum, LOG_EVENT_CODES)
        assert.deepEqual(observed.levelEnum, LOG_LEVELS)
        assert.deepEqual(observed.outcomeEnum, LOG_OUTCOMES)
        assert.equal(observed.durUsMinimum, 0)
        assert.equal(observed.corrPattern, "^(?!0{32})[0-9a-f]{32}$")
        assert.equal(observed.spanPattern, "^(?!0{16})[0-9a-f]{16}$")
        assert.equal(observed.parentPattern, "^(?!0{16})[0-9a-f]{16}$")
        assert.equal(observed.taskPattern, "^[A-Za-z0-9._-]{1,32}$")
        assert.equal(observed.sessionPattern, "^[A-Za-z0-9._:-]{1,64}$")
        assert.equal(observed.attrsAdditionalProperties, false)
        assert.equal(observed.attrsHasOrigin, false)
        assert.equal(observed.attrsHasReason, true)
        assert.equal(observed.attrsHasMethod, true)
    })

    test(`${method} output is a closed accepted-count reply`, () => {
        // Arrange
        const reply = output(method)

        // Act
        const observed = {
            keys: Object.keys(reply.properties ?? {}),
            required: reply.required,
            additionalProperties: reply.additionalProperties,
            acceptedMinimum: reply.properties?.accepted?.minimum,
            acceptedMaximum: reply.properties?.accepted?.maximum,
        }

        // Assert
        assert.deepEqual(observed.keys, ["accepted"])
        assert.deepEqual(observed.required, ["accepted"])
        assert.equal(observed.additionalProperties, false)
        assert.equal(observed.acceptedMinimum, 0)
        assert.equal(observed.acceptedMaximum, 64)
    })
}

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
    for (const method of ["pause", "resume"] as const) {
        assert.deepEqual(input(method).required, undefined)
        assert.deepEqual(Object.keys(input(method).properties ?? {}), ["root"])
        assert.deepEqual(output(method).required, ["paused"])
        assert.equal(input(method).additionalProperties, false)
        assert.equal(output(method).additionalProperties, false)
    }
    assert.deepEqual(input("loop").required, undefined)
    assert.deepEqual(Object.keys(input("loop").properties ?? {}), ["root"])
    assert.deepEqual(output("loop").required, ["paused", "state", "sessions"])
    assert.equal(input("loop").additionalProperties, false)
    assert.equal(output("loop").additionalProperties, false)
    assert.deepEqual(Object.keys(output("loop").properties ?? {}).sort(), [
        "last_tick_at",
        "last_tick_error",
        "next_tick_at",
        "parent",
        "paused",
        "paused_reason",
        "phase",
        "running",
        "session",
        "sessions",
        "state",
        "ticks",
        "title",
        "waiting_for",
    ])
})
