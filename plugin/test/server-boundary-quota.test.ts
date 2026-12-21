// Test kind: collaboration and contract tests for quota tool diagnostics.
// The harness injects the engine and loading ports so the logging behavior can
// be asserted without touching the host filesystem. Quota probes are commands;
// the returned plan content stays intact while only whitelisted diagnostics are
// summarized into the structured tool_end entry.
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
        {
            family: "secondary",
            model: "secondary-model",
            status: "ok",
            rank: 0,
            error: null,
            warnings: [],
        },
    ],
})

async function quotaHarness(content: string) {
    const h = await harness()
    h.setEngine("tool", () => ({ content }))
    return h
}

test("quota tool_end logs bounded model error and warning diagnostics and preserves the result", async () => {
    // Test kind: collaboration test between the plugin tool boundary and the
    // structured loading log port.
    const h = await quotaHarness(FULL_PLAN)
    try {
        // Act
        const result = await h.tool("fleet_quota").execute({}, { sessionID: "ses_quota" })
        const end = h.loading.findLast((entry) => entry.event === "tool_end")

        // Assert
        assert.equal(result.content, FULL_PLAN)
        assert.equal(end?.data?.method, "fleet_quota")
        assert.equal(end?.data?.ok, true)
        assert.deepEqual(end?.data?.quota, {
            probe_ok: true,
            probe_error: null,
            degraded: false,
            cached: true,
            attempts: 2,
            config_errors: [
                "quota_status_keys.primary 'primary' is not emitted by the quota probe (emitted models: alpha)",
            ],
            models: [
                {
                    family: "primary",
                    status: "unknown",
                    rank: 1,
                    error: "claude_timeout",
                    warnings: ["slow window"],
                },
                {
                    family: "secondary",
                    status: "ok",
                    rank: 0,
                    error: null,
                    warnings: [],
                },
            ],
        })
        assert.equal(Object.prototype.hasOwnProperty.call(end?.data, "content"), false)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("quota tool_end logs a probe error and degraded empty-smart diagnostics", async () => {
    // Test kind: collaboration test for the probe error diagnostics shape.
    const content = JSON.stringify({
        probe_ok: false,
        probe_error: "quota probe output has no models",
        degraded: true,
        cached: false,
        probe_attempts: 1,
        config_errors: [],
        smart: [],
    })
    const h = await quotaHarness(content)
    try {
        // Act
        const result = await h.tool("fleet_quota").execute({}, { sessionID: "ses_quota" })
        const end = h.loading.findLast((entry) => entry.event === "tool_end")

        // Assert
        assert.equal(result.content, content)
        assert.deepEqual(end?.data?.quota, {
            probe_ok: false,
            probe_error: "quota probe output has no models",
            degraded: true,
            cached: false,
            attempts: 1,
            config_errors: [],
            models: [],
        })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("quota tool_end normalizes missing or mistyped plan fields", async () => {
    // Test kind: contract test for the quota summary's defensive field mapping.
    const content = JSON.stringify({
        probe_ok: false,
        probe_error: 7,
        degraded: 0,
        cached: null,
        probe_attempts: "two",
        config_errors: [7, "kept-config-error"],
        smart: [
            7,
            null,
            {
                family: 2,
                status: false,
                rank: "one",
                error: 7,
                warnings: [9, "kept-warning"],
            },
            {
                family: "secondary",
                status: "ok",
                warnings: "not-a-list",
            },
        ],
    })
    const h = await quotaHarness(content)
    try {
        // Act
        const result = await h.tool("fleet_quota").execute({}, { sessionID: "ses_quota" })
        const end = h.loading.findLast((entry) => entry.event === "tool_end")

        // Assert
        assert.equal(result.content, content)
        assert.deepEqual(end?.data?.quota, {
            probe_ok: false,
            probe_error: null,
            degraded: false,
            cached: false,
            attempts: 0,
            config_errors: ["kept-config-error"],
            models: [
                {
                    family: "unknown",
                    status: "unknown",
                    rank: null,
                    error: null,
                    warnings: ["kept-warning"],
                },
                {
                    family: "secondary",
                    status: "ok",
                    rank: null,
                    error: null,
                    warnings: [],
                },
            ],
        })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("quota tool_end accepts a plan with only a smart list", async () => {
    // Test kind: contract test for the smart-list diagnostic fallback.
    const content = JSON.stringify({ smart: "not-a-list" })
    const h = await quotaHarness(content)
    try {
        // Act
        const result = await h.tool("fleet_quota").execute({}, { sessionID: "ses_quota" })
        const end = h.loading.findLast((entry) => entry.event === "tool_end")

        // Assert
        assert.equal(result.content, content)
        assert.deepEqual(end?.data?.quota, {
            probe_ok: false,
            probe_error: null,
            degraded: false,
            cached: false,
            attempts: 0,
            config_errors: [],
            models: [],
        })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("quota tool_end ignores non-plan JSON results", async () => {
    // Test kind: contract test rejecting a non-plan tool response.
    const content = JSON.stringify({ command: "quota" })
    const h = await quotaHarness(content)
    try {
        // Act
        const result = await h.tool("fleet_quota").execute({}, { sessionID: "ses_quota" })
        const end = h.loading.findLast((entry) => entry.event === "tool_end")

        // Assert
        assert.equal(result.content, content)
        assert.equal(Object.prototype.hasOwnProperty.call(end?.data ?? {}, "quota"), false)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("quota tool_end ignores malformed JSON", async () => {
    // Test kind: contract test for malformed quota output.
    const content = "not-json"
    const h = await quotaHarness(content)
    try {
        // Act
        const result = await h.tool("fleet_quota").execute({}, { sessionID: "ses_quota" })
        const end = h.loading.findLast((entry) => entry.event === "tool_end")

        // Assert
        assert.equal(result.content, content)
        assert.equal(Object.prototype.hasOwnProperty.call(end?.data ?? {}, "quota"), false)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("quota tool_end ignores primitive JSON", async () => {
    // Test kind: contract test for a non-object quota response.
    const content = "5"
    const h = await quotaHarness(content)
    try {
        // Act
        const result = await h.tool("fleet_quota").execute({}, { sessionID: "ses_quota" })
        const end = h.loading.findLast((entry) => entry.event === "tool_end")

        // Assert
        assert.equal(result.content, content)
        assert.equal(Object.prototype.hasOwnProperty.call(end?.data ?? {}, "quota"), false)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("quota tool_end ignores null JSON", async () => {
    // Test kind: contract test for a null quota response.
    const content = "null"
    const h = await quotaHarness(content)
    try {
        // Act
        const result = await h.tool("fleet_quota").execute({}, { sessionID: "ses_quota" })
        const end = h.loading.findLast((entry) => entry.event === "tool_end")

        // Assert
        assert.equal(result.content, content)
        assert.equal(Object.prototype.hasOwnProperty.call(end?.data ?? {}, "quota"), false)
    } finally {
        h.runCleanup()
        await flush()
    }
})
