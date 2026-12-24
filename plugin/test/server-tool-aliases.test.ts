// Deprecated tool-name alias tests. Each renamed public tool must share its
// schema, engine wire name, payload, and reply with the older name that stays
// registered for at least one release. The engine port is the recording double
// from the boundary harness.
import assert from "node:assert/strict"
import test from "node:test"
import { DEPRECATED_TOOL_ALIASES } from "../src/server.ts"
import { flush, harness, sessionInfo } from "./support/server-boundary.ts"

const PAIRS = Object.entries(DEPRECATED_TOOL_ALIASES)

// Test kind: state-based unit. The registry is pure data.
test("every alias target is a registered tool and no new name is also a target", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const targets = Object.values(DEPRECATED_TOOL_ALIASES)
        const newNames = Object.keys(DEPRECATED_TOOL_ALIASES)

        // Assert
        assert.deepEqual(
            targets.filter((name) => !h.registrations.tools.has(name)),
            [],
        )
        assert.deepEqual(
            newNames.filter((name) => !h.registrations.tools.has(name) || targets.some((target) => target === name)),
            [],
        )
    } finally {
        h.runCleanup()
    }
})

for (const [renamed, canonical] of PAIRS) {
    // Test kind: state-based unit.
    test(`${renamed} shares its schema with ${canonical} and marks the old name deprecated`, async () => {
        // Arrange
        const h = await harness()
        try {
            // Act
            const fresh = h.tool(renamed)
            const old = h.tool(canonical)

            // Assert
            assert.deepEqual(fresh.input, old.input)
            assert.equal(
                old.description,
                `Deprecated alias of ${renamed}, kept for at least one release. ${fresh.description}`,
            )
            assert.equal(fresh.description.startsWith("Deprecated"), false)
        } finally {
            h.runCleanup()
        }
    })

    // Test kind: contract. Clients rely on both names sending the same engine
    // payload and getting the same reply.
    test(`${renamed} and ${canonical} send the same engine payload and return the same content`, async () => {
        // Arrange
        const h = await harness()
        h.setEngine("tool", () => ({ content: '{"ok":true}' }))
        h.setEngine("status", () => ({ in_flight: [] }))
        const input = { id: "T-1", session: "ses_x" }
        try {
            // Act
            const viaNew = await h.tool(renamed).execute(input, { sessionID: "ses_call" })
            const viaOld = await h.tool(canonical).execute(input, { sessionID: "ses_call" })

            // Assert
            const payloads = h.engineCalls.filter((call) => call.method === "tool").map((call) => call.params)
            assert.equal(payloads.length, 2)
            assert.deepEqual(payloads[0], payloads[1])
            assert.equal(payloads[0]?.name, canonical)
            assert.deepEqual(viaNew, viaOld)
        } finally {
            h.runCleanup()
            await flush()
        }
    })
}

// Test kind: collaboration. The special owner-liveness handling keys on the
// canonical name, so the renamed tool must keep it.
test("fleet_recover_leases keeps owner liveness and idle release behaviour of fleet_recover", async () => {
    // Arrange
    const h = await harness()
    h.behavior.get = async (sessionID: string) => {
        if (sessionID === "ses_gone") throw { _tag: "SessionNotFoundError", sessionID }
        return sessionInfo(sessionID)
    }
    const row = { id: "T-1", owner_session: "ses_gone", lease_until: "2099-01-01T00:00:00Z", attempts: 1 }
    h.setEngine("status", () => ({ in_flight: [row] }))
    h.setEngine("tool", () => ({ content: "[]" }))
    try {
        // Act
        await h.tool("fleet_recover_leases").execute({}, { sessionID: "ses_root" })

        // Assert
        const sent = h.engineCalls.find((call) => call.method === "tool")?.params.input as {
            owner_liveness?: Record<string, { state: string }>
        }
        assert.equal(sent.owner_liveness?.["T-1"]?.state, "missing")
    } finally {
        h.runCleanup()
        await flush()
    }
})
