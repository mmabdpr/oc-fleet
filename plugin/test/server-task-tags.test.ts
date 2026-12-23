/**
 * Contract: task tag inputs are forwarded to the engine only when the serving
 * engine advertises the `task_tags` capability; an older engine would silently
 * ignore them, so the plugin reports that an engine upgrade is needed instead.
 */
import assert from "node:assert/strict"
import test from "node:test"
import { ENGINE_PROTOCOL, ENGINE_VERSION } from "../src/engine.ts"
import { ROOT, harness } from "./support/server-boundary.ts"

type Harness = Awaited<ReturnType<typeof harness>>

function installEngine(h: Harness, capabilities: string[] | undefined): void {
    h.setEngine("ping", () => ({
        ok: true,
        root: ROOT,
        initialized: true,
        version: ENGINE_VERSION,
        protocol: ENGINE_PROTOCOL,
        ...(capabilities ? { capabilities } : {}),
    }))
    h.setEngine("tool", (params) => ({ content: JSON.stringify({ forwarded: params.input }) }))
}

function toolCalls(h: Harness): Array<Record<string, unknown>> {
    return h.engineCalls.filter((call) => call.method === "tool").map((call) => call.params)
}

const TAGGED_CALLS: Array<[string, Record<string, unknown>]> = [
    ["fleet_add", { title: "x", tags: ["a"] }],
    ["fleet_add", { title: "x", tags: [] }],
    ["fleet_refine", { id: "T-1", tags: [] }],
    ["fleet_list", { tag: "a" }],
]

for (const [name, input] of TAGGED_CALLS) {
    test(`${name} forwards tag input when the engine advertises task_tags`, async () => {
        // Arrange
        const h = await harness()
        installEngine(h, ["log_ingest", "task_tags"])
        try {
            // Act
            const result = await h.tool(name).execute(input, { sessionID: "ses_tags" })

            // Assert
            assert.deepEqual(JSON.parse(result.content), { forwarded: input })
            assert.equal(toolCalls(h).length, 1)
        } finally {
            h.runCleanup()
        }
    })

    test(`${name} reports an engine upgrade when task_tags is missing`, async () => {
        // Arrange
        const h = await harness()
        installEngine(h, ["log_ingest"])
        try {
            // Act
            const result = await h.tool(name).execute(input, { sessionID: "ses_tags" })

            // Assert
            assert.match(result.content, /^fleet error: .*engine upgrade needed/)
            assert.deepEqual(toolCalls(h), [])
        } finally {
            h.runCleanup()
        }
    })
}

test("an engine that reports no capabilities rejects tag input", async () => {
    // Arrange
    const h = await harness()
    installEngine(h, undefined)
    try {
        // Act
        const result = await h.tool("fleet_add").execute({ title: "x", tags: ["a"] }, { sessionID: "ses_tags" })

        // Assert
        assert.match(result.content, /engine upgrade needed/)
        assert.deepEqual(toolCalls(h), [])
    } finally {
        h.runCleanup()
    }
})

for (const [name, input] of [
    ["fleet_add", { title: "x" }],
    ["fleet_refine", { id: "T-1", title: "y" }],
    ["fleet_list", { status: "ready" }],
    ["fleet_show", { id: "T-1" }],
] as Array<[string, Record<string, unknown>]>) {
    test(`${name} without tag input does not require the capability`, async () => {
        // Arrange
        const h = await harness()
        installEngine(h, undefined)
        try {
            // Act
            const result = await h.tool(name).execute(input, { sessionID: "ses_tags" })

            // Assert
            assert.deepEqual(JSON.parse(result.content), { forwarded: input })
        } finally {
            h.runCleanup()
        }
    })
}

for (const [name, field, pattern] of [
    ["fleet_add", "tags", /"tags":\{"type":"array","items":\{"type":"string"\}\}/],
    ["fleet_refine", "tags", /"tags":\{"type":"array","items":\{"type":"string"\}\}/],
    ["fleet_list", "tag", /"tag":\{"type":"string"\}/],
] as const) {
    test(`${name} schema declares the ${field} input`, async () => {
        // Arrange
        const h = await harness()
        try {
            // Act
            const schema = JSON.stringify(h.tool(name).input)

            // Assert
            assert.match(schema, pattern)
        } finally {
            h.runCleanup()
        }
    })
}
