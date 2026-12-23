// Test kind: collaboration tests for the quota tool boundary. The harness
// injects the engine and PluginLog ports so catalog events are asserted
// without touching the host filesystem.
import assert from "node:assert/strict"
import test from "node:test"
import { flush, harness } from "./support/server-boundary.ts"

const FULL_PLAN = JSON.stringify({
    generated_at: "2026-12-08T00:00:00Z",
    probe_ok: true,
    probe_error: null,
    degraded: false,
    cached: true,
    probe_attempts: 2,
    config_errors: ["quota_status_keys.primary 'primary' is not emitted by the quota probe (emitted models: alpha)"],
    smart: [
        {
            family: "primary",
            model: "primary-model",
            status: "unknown",
            rank: 1,
            error: "claude_timeout",
            warnings: ["slow window"],
        },
    ],
})

async function quotaHarness(content: string) {
    const h = await harness()
    h.setEngine("tool", () => ({ content }))
    return h
}

test("quota tool preserves the engine plan and emits a catalog engine port event", async () => {
    // Arrange
    const h = await quotaHarness(FULL_PLAN)
    try {
        // Act
        const result = await h.tool("fleet_quota").execute({}, { sessionID: "ses_quota" })

        // Assert
        assert.equal(result.content, FULL_PLAN)
        const portCall = h.pluginRecords.find(
            (entry) =>
                (entry.record as { event?: string }).event === "plugin.port.call" &&
                (entry.record as { attrs?: Record<string, unknown> }).attrs?.port === "engine" &&
                (entry.record as { attrs?: Record<string, unknown> }).attrs?.method === "tool",
        )
        assert.ok(portCall)
        assert.equal(portCall.origin, "plugin")
        assert.equal(portCall.root, h.root)
        assert.equal((portCall.record as { attrs?: Record<string, unknown> }).attrs?.method, "tool")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("quota tool preserves malformed plan content without legacy summary writes", async () => {
    // Arrange
    const content = "not-json"
    const h = await quotaHarness(content)
    try {
        const recordsBefore = h.pluginRecords.length

        // Act
        const result = await h.tool("fleet_quota").execute({}, { sessionID: "ses_quota" })

        // Assert
        assert.equal(result.content, content)
        assert.equal(h.pluginRecords.length, recordsBefore + 1)
        assert.ok(
            h.pluginRecords.some(
                (entry) =>
                    (entry.record as { event?: string }).event === "plugin.port.call" &&
                    (entry.record as { attrs?: Record<string, unknown> }).attrs?.method === "tool",
            ),
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("quota tool forwards task, role, and diff_lines to the engine", async () => {
    // Arrange
    const h = await quotaHarness(FULL_PLAN)
    try {
        const args = { for_review: 3, task: "task-1", role: "architect", diff_lines: 42 }

        // Act
        await h.tool("fleet_quota").execute(args, { sessionID: "ses_quota" })

        // Assert
        const toolCall = h.engineCalls.find((call) => call.method === "tool")
        assert.equal(toolCall?.params.name, "fleet_quota")
        assert.deepEqual(toolCall?.params.input, args)
    } finally {
        h.runCleanup()
        await flush()
    }
})
