// Guardrails for the plugin logging write path and the query boundary. Logging
// records leave through the injected PluginLog write port; query RPCs do not
// mutate host state and do not bypass the owned traced port seam.
//
// Boundary kind (R-0003): contract guardrails over the query path and
// composition seam, plus collaboration coverage through the boundary harness.
import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import test from "node:test"
import type { PluginLogRecord } from "../src/plugin-log.ts"
import { validatePluginLogRecord } from "../src/plugin-log.ts"
import { ROOT, harness } from "./support/server-boundary.ts"

function directEnginePortCalls(source: string): string[] {
    return [...source.matchAll(/\bdeps\.engine\([^)]*\)\.(?!ingest\b)([A-Za-z_][A-Za-z0-9_]*)/g)].map(
        (match) => match[1],
    )
}

function portTracingViolations(source: string): string[] {
    const violations: string[] = []
    if (source.includes('"plugin.port.call"')) {
        violations.push("manual plugin.port.call emission")
    }
    for (const method of directEnginePortCalls(source)) {
        violations.push(`direct engine port call: ${method}`)
    }
    return violations
}

type CapturedRecord = {
    origin: string
    root: string
    record: PluginLogRecord
}

// Boundary kind (R-0003): collaboration guardrail. A query RPC returns a read
// result without mutating board/session/storage state or bypassing the owned
// PluginLog write port; every emitted record validates against the catalog.
test("query RPC ping stays mutation-free and logs only through PluginLog", async () => {
    // Arrange
    const h = await harness()
    try {
        const recordsBefore = h.pluginRecords.length

        // Act
        const result = (await h.handlers().ping({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.ok, true)
        assert.equal(result.engine, "running")
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
        assert.deepEqual(h.sessionCalls.switchAgent, [])
        assert.deepEqual(h.sessionCalls.update, [])
        assert.deepEqual(h.sessionCalls.remove, [])
        assert.deepEqual(h.sessionCalls.compact, [])
        assert.deepEqual(h.sessionCalls.wait, [])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.interrupt, [])
        assert.deepEqual(h.sessionCalls.prompt, [])
        assert.deepEqual(
            h.engineCalls.map((call) => call.method),
            ["ping"],
        )

        const emitted = (h.pluginRecords.slice(recordsBefore) as CapturedRecord[]).map((entry) => ({
            ...entry,
            record: entry.record,
        }))
        assert.ok(emitted.length > 0)
        assert.deepEqual(
            emitted.filter((entry) => validatePluginLogRecord(entry.record) === null),
            [],
        )
        const portCall = emitted.find((entry) => entry.record.event === "plugin.port.call")
        assert.ok(portCall)
        assert.equal(portCall.origin, "plugin")
        assert.equal(portCall.root, ROOT)
        assert.deepEqual(portCall.record, {
            event: "plugin.port.call",
            level: "trace",
            attrs: { port: "engine", method: "ping" },
        })
        const rpcCall = emitted.find((entry) => entry.record.event === "plugin.rpc.call")
        assert.ok(rpcCall)
        assert.equal(rpcCall.record.attrs.method, "ping")
        assert.equal(rpcCall.record.outcome, "ok")
    } finally {
        h.runCleanup()
    }
})

// Boundary kind (R-0003): contract source guardrail over the composition seam.
// The engine port trace is emitted by the tracedPort decorator; the server must
// not manually emit the port event or call a port method outside the decorator.
test("the server composition seam routes engine port calls through the traced decorator", () => {
    // Arrange
    const source = readFileSync(new URL("../src/server.ts", import.meta.url), "utf8")
    const usesDecorator = source.includes("tracedPort(")

    // Act
    const violations = portTracingViolations(source)

    // Assert
    assert.deepEqual(violations, [])
    assert.equal(usesDecorator, true)
})

// Boundary kind (R-0003): state-based unit negative probe for the source
// guardrail above.
test("the port-tracing guardrail detects manual emission and direct port calls", () => {
    // Arrange
    const source = [
        'emit(root, "plugin.port.call", { port: "engine", method: "ping" })',
        'await deps.engine(root).call("loop_status", {}, root)',
    ].join("\n")

    // Act
    const violations = portTracingViolations(source)

    // Assert
    assert.deepEqual(violations, ["manual plugin.port.call emission", "direct engine port call: call"])
})
