// Deprecated tool-name alias tests. Each renamed public tool must share its
// schema, engine wire name, payload, and reply with the older name that stays
// registered for at least one release. The engine port is the recording double
// from the boundary harness.
import assert from "node:assert/strict"
import test from "node:test"
import {
    DEPRECATED_TOOL_ALIASES,
    PERMANENT_TOOL_ALIASES,
    REMOTE_BOARD_CONFLICT,
    normalizeRemoteBoard,
} from "../src/server.ts"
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

const PERMANENT_PAIRS = Object.entries(PERMANENT_TOOL_ALIASES)

for (const [neutral, permanent] of PERMANENT_PAIRS) {
    // Test kind: contract. Clients rely on the older name never being deprecated.
    test(`${neutral} shares its schema with ${permanent}, which is a permanent alias and not deprecated`, async () => {
        // Arrange
        const h = await harness()
        try {
            // Act
            const fresh = h.tool(neutral)
            const old = h.tool(permanent)

            // Assert
            assert.deepEqual(fresh.input, old.input)
            assert.equal(old.description, `Compatibility alias of ${neutral}. ${fresh.description}`)
            assert.equal(/deprecat/i.test(old.description), false)
            assert.equal(/deprecat/i.test(fresh.description), false)
        } finally {
            h.runCleanup()
        }
    })

    // Test kind: contract.
    test(`${neutral} and ${permanent} send the same engine payload and return the same content`, async () => {
        // Arrange
        const h = await harness()
        h.setEngine("tool", () => ({ content: '{"ok":true}' }))
        try {
            // Act
            const viaNeutral = await h.tool(neutral).execute({ id: "T-1" }, { sessionID: "ses_call" })
            const viaOld = await h.tool(permanent).execute({ id: "T-1" }, { sessionID: "ses_call" })

            // Assert
            const payloads = h.engineCalls.filter((call) => call.method === "tool").map((call) => call.params)
            assert.equal(payloads.length, 2)
            assert.deepEqual(payloads[0], payloads[1])
            assert.equal(payloads[0]?.name, permanent)
            assert.deepEqual(viaNeutral, viaOld)
        } finally {
            h.runCleanup()
            await flush()
        }
    })
}

// Test kind: state-based unit. The public names the glossary decisions require.
test("the hygiene pass tools and the neutral change request tool are registered", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const names = [...h.registrations.tools.keys()]

        // Assert
        for (const name of [
            "fleet_hygiene_pass",
            "fleet_hygiene_pass_status",
            "fleet_hygiene_pass_complete",
            "fleet_merge_change_request",
            "fleet_board_review",
            "fleet_board_review_status",
            "fleet_board_review_complete",
            "fleet_merge_pr",
        ]) {
            assert.ok(names.includes(name), name)
        }
    } finally {
        h.runCleanup()
    }
})

const BOARD = { owner: "acme", repo: "work", number: 3 }

// Test kind: state-based unit for each normalizer case.
test("normalizeRemoteBoard maps remote_board onto board", () => {
    // Arrange
    const input = { provider: "github", remote_board: BOARD }

    // Act
    const result = normalizeRemoteBoard(input)

    // Assert
    assert.deepEqual(result, { provider: "github", board: BOARD })
})

test("normalizeRemoteBoard leaves a board-only input unchanged", () => {
    // Arrange
    const input = { provider: "github", board: BOARD }

    // Act
    const result = normalizeRemoteBoard(input)

    // Assert
    assert.deepEqual(result, { provider: "github", board: BOARD })
})

test("normalizeRemoteBoard accepts board and remote_board with equal values", () => {
    // Arrange
    const input = { board: { ...BOARD }, remote_board: { ...BOARD } }

    // Act
    const result = normalizeRemoteBoard(input)

    // Assert
    assert.deepEqual(result, { board: BOARD })
})

test("normalizeRemoteBoard rejects board and remote_board with different values", () => {
    // Arrange
    const input = { board: BOARD, remote_board: { ...BOARD, number: 4 } }

    // Act
    const act = () => normalizeRemoteBoard(input)

    // Assert
    assert.throws(act, { message: REMOTE_BOARD_CONFLICT })
})

test("normalizeRemoteBoard leaves an input with neither parameter unchanged", () => {
    // Arrange
    const input = { provider: "gitlab" }

    // Act
    const result = normalizeRemoteBoard(input)

    // Assert
    assert.deepEqual(result, { provider: "gitlab" })
})

for (const name of ["fleet_sync_plan", "fleet_sync_enable"]) {
    // Test kind: contract. board and remote_board must reach the engine identically.
    test(`${name} sends identical engine payloads for board and remote_board`, async () => {
        // Arrange
        const h = await harness()
        h.setEngine("tool", () => ({ content: "{}" }))
        try {
            // Act
            await h.tool(name).execute({ board: BOARD, confirmed: true }, { sessionID: "ses_call" })
            await h.tool(name).execute({ remote_board: BOARD, confirmed: true }, { sessionID: "ses_call" })

            // Assert
            const payloads = h.engineCalls.filter((call) => call.method === "tool").map((call) => call.params)
            assert.equal(payloads.length, 2)
            assert.deepEqual(payloads[0], payloads[1])
            assert.deepEqual((payloads[0]?.input as { board?: unknown }).board, BOARD)
            assert.equal(h.tool(name).input.properties.remote_board !== undefined, true)
            assert.deepEqual(h.tool(name).input.properties.remote_board, h.tool(name).input.properties.board)
        } finally {
            h.runCleanup()
            await flush()
        }
    })

    // Test kind: contract. A conflicting pair is refused before the engine is called.
    test(`${name} rejects conflicting board and remote_board without calling the engine`, async () => {
        // Arrange
        const h = await harness()
        try {
            // Act
            const result = await h
                .tool(name)
                .execute({ board: BOARD, remote_board: { ...BOARD, repo: "other" } }, { sessionID: "ses_call" })

            // Assert
            assert.equal(result.content, `fleet error: ${REMOTE_BOARD_CONFLICT}`)
            assert.equal(
                h.engineCalls.some((call) => call.method === "tool"),
                false,
            )
        } finally {
            h.runCleanup()
            await flush()
        }
    })
}

// Test kind: contract. Existing installs sending only the old names and the
// board parameter keep executing unchanged.
test("old tool names and the board parameter still execute unchanged", async () => {
    // Arrange
    const h = await harness()
    h.setEngine("tool", () => ({ content: "{}" }))
    try {
        // Act
        await h.tool("fleet_board_review").execute({ interval_days: 7 }, { sessionID: "ses_call" })
        await h.tool("fleet_merge_pr").execute({ id: "T-1" }, { sessionID: "ses_call" })
        await h.tool("fleet_sync_plan").execute({ board: BOARD }, { sessionID: "ses_call" })

        // Assert
        const sent = h.engineCalls.filter((call) => call.method === "tool").map((call) => call.params)
        assert.deepEqual(
            sent.map((p) => p.name),
            ["fleet_board_review", "fleet_merge_pr", "fleet_sync_plan"],
        )
        assert.deepEqual(sent[0]?.input, { interval_days: 7 })
        assert.deepEqual(sent[2]?.input, { board: BOARD })
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: contract. A sync call without arguments still reaches the engine.
test("fleet_sync_plan accepts a call with no arguments", async () => {
    // Arrange
    const h = await harness()
    h.setEngine("tool", () => ({ content: "{}" }))
    try {
        // Act
        const result = await h.tool("fleet_sync_plan").execute(undefined, { sessionID: "ses_call" })

        // Assert
        assert.equal(result.content, "{}")
    } finally {
        h.runCleanup()
        await flush()
    }
})
