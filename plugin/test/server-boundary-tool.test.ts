// Tool execution and ticker root-resolution collaboration tests: tool calls
// resolve the session root through the fake host and report engine failures
// through the registered tool contract.
import assert from "node:assert/strict"
import test from "node:test"
import { ENGINE_PROTOCOL, ENGINE_VERSION } from "../src/engine.ts"
import { loopSessionKey } from "../src/loop-session.ts"
import { AGENT_MODEL_CONFIG, ROOT, flush, harness, sessionInfo } from "./support/server-boundary.ts"

// ---------------------------------------------------------------------------
// Tool execution and session root resolution
// ---------------------------------------------------------------------------

test("tool execution rejects a request without a session", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const missing = await h.tool("fleet_show").execute({ id: "T-1" }, {})

        // Assert
        assert.equal(missing.content, "fleet error: fleet tool request is missing its session")
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: collaboration test between the tool handler, session client, and root query.
test("tool execution rejects a session with a blank project root", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: "  " } })

        // Act
        const noRoot = await h.tool("fleet_show").execute({ id: "T-1" }, { sessionID: "ses_blank" })

        // Assert
        assert.equal(noRoot.content, "fleet error: fleet tool session has no project root")
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: collaboration test between the tool handler, session client, and root query.
test("tool execution treats an unreadable session as having no project root", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.get = async () => {
            throw new Error("session offline")
        }

        // Act
        const unreadable = await h.tool("fleet_show").execute({ id: "T-1" }, { sessionID: "ses_error" })

        // Assert
        assert.equal(unreadable.content, "fleet error: fleet tool session has no project root")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("tool execution resolves the project root and returns empty content", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: " /other " } })
        h.setEngine("tool", () => ({ content: undefined }))

        // Act
        const empty = await h.tool("fleet_list").execute(undefined, { sessionID: "ses_other" })

        // Assert
        assert.equal(empty.content, "")
        const call = h.engineCalls.findLast((entry) => entry.method === "tool")
        assert.equal(call?.root, "/other")
        assert.deepEqual(call?.params.input, {})
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: collaboration test between the fleet tool handler, engine port, and PluginLog.
test("tool execution reports engine failures as a fleet error and emits a catalog port event", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: " /other " } })
        h.setEngine("tool", () => {
            throw new Error("tool offline")
        })

        // Act
        const failed = await h.tool("fleet_list").execute({ ready: true }, { sessionID: "ses_other" })

        // Assert
        assert.equal(failed.content, "fleet error: tool offline")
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

test("fleet_context description omits any goal claim", async () => {
    const h = await harness()
    try {
        const description = h.tool("fleet_context").description.toLowerCase()

        assert.ok(description.includes("board"))
        assert.ok(!description.includes("goal"))
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_export requires an archive path and routes generic workspace roots through the tool dispatcher", async () => {
    // Boundary kind (R-0003): contract test pinning the fleet_export tool schema.
    // Arrange
    const genericRoot = "/workspace/generic-app"
    const h = await harness({ root: genericRoot, canonical: genericRoot })
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: genericRoot } })
        h.setEngine("tool", () => ({ content: '{"archive":"/workspace/generic-app/exports/fleet.zip"}' }))
        const registration = h.tool("fleet_export")

        // Act
        const result = await h
            .tool("fleet_export")
            .execute(
                { archive: "/workspace/generic-app/exports/fleet.zip", include_config: true },
                { sessionID: "ses_export" },
            )

        // Assert
        assert.equal(registration.input.type, "object")
        assert.equal((registration.input.properties.archive as { type?: string }).type, "string")
        assert.equal((registration.input.properties.include_config as { type?: string }).type, "boolean")
        assert.deepEqual(registration.input.required, ["archive"])
        assert.equal(registration.input.additionalProperties, false)
        assert.equal(result.content, '{"archive":"/workspace/generic-app/exports/fleet.zip"}')
        const call = h.engineCalls.findLast((entry) => entry.method === "tool")
        assert.equal(call?.root, genericRoot)
        assert.deepEqual(call?.params, {
            name: "fleet_export",
            input: { archive: "/workspace/generic-app/exports/fleet.zip", include_config: true },
            session: "ses_export",
        })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_import requires an archive path, accepts explicit replace and verify_only, and routes generic workspace roots through the tool dispatcher", async () => {
    // Boundary kind (R-0003): contract test pinning the fleet_import tool schema.
    // Arrange
    const genericRoot = "/workspace/generic-app"
    const h = await harness({ root: genericRoot, canonical: genericRoot })
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: genericRoot } })
        h.setEngine("tool", () => ({ content: '{"archive":"/workspace/imports/fleet.zip"}' }))
        const registration = h.tool("fleet_import")

        // Act
        const result = await h
            .tool("fleet_import")
            .execute(
                { archive: "/workspace/imports/fleet.zip", replace: true, verify_only: false },
                { sessionID: "ses_import" },
            )

        // Assert
        assert.equal(registration.input.type, "object")
        assert.deepEqual(Object.keys(registration.input.properties), ["archive", "replace", "verify_only"])
        assert.equal((registration.input.properties.archive as { type?: string }).type, "string")
        assert.equal((registration.input.properties.replace as { type?: string }).type, "boolean")
        assert.equal((registration.input.properties.verify_only as { type?: string }).type, "boolean")
        assert.deepEqual(registration.input.required, ["archive"])
        assert.equal(registration.input.additionalProperties, false)
        assert.equal(result.content, '{"archive":"/workspace/imports/fleet.zip"}')
        const call = h.engineCalls.findLast((entry) => entry.method === "tool")
        assert.equal(call?.root, genericRoot)
        assert.deepEqual(call?.params, {
            name: "fleet_import",
            input: { archive: "/workspace/imports/fleet.zip", replace: true, verify_only: false },
            session: "ses_import",
        })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_import verify_only routes manifest, checksum, and attachment verification through the tool dispatcher", async () => {
    // Boundary kind (R-0003): contract test pinning verify-only dispatch.
    // Arrange
    const genericRoot = "/workspace/generic-app"
    const h = await harness({ root: genericRoot, canonical: genericRoot })
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: genericRoot } })
        h.setEngine("tool", () => ({
            content: '{"status":{"manifest":"valid","checksums":"valid","attachments":"none"}}',
        }))
        const registration = h.tool("fleet_import")

        // Act
        const result = await h
            .tool("fleet_import")
            .execute({ archive: "/workspace/imports/fleet.zip", verify_only: true }, { sessionID: "ses_verify" })

        // Assert
        assert.ok(registration.description.includes("verify_only"))
        assert.equal(result.content, '{"status":{"manifest":"valid","checksums":"valid","attachments":"none"}}')
        const call = h.engineCalls.findLast((entry) => entry.method === "tool")
        assert.equal(call?.root, genericRoot)
        assert.deepEqual(call?.params, {
            name: "fleet_import",
            input: { archive: "/workspace/imports/fleet.zip", verify_only: true },
            session: "ses_verify",
        })
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: collaboration test between a command tool, the injected root
// query, and the ticker loop.
test("command tool execution remembers a second project root for ticker release", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: "/second" } })
        h.setEngine("tool", () => ({ content: "ok" }))
        await h.tool("fleet_add").execute({ title: "second" }, { sessionID: "ses_second" })

        // Act
        h.runCleanup()
        await flush()

        // Assert
        const releaseRoots = h.engineCalls
            .filter((call) => call.method === "loop_ticker" && call.params.action === "release")
            .map((call) => call.root)
        assert.deepEqual(releaseRoots.sort(), ["/repo", "/second"])
    } finally {
        h.runCleanup()
    }
})

// Test kind: collaboration test between a query tool, the injected root query,
// and the ticker loop.
test("query tool execution does not enroll a second project root", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: "/second" } })
        h.setEngine("tool", () => ({ content: "ok" }))
        await h.tool("fleet_board").execute({}, { sessionID: "ses_second" })

        // Act
        h.runCleanup()
        await flush()

        // Assert
        const releaseRoots = h.engineCalls
            .filter((call) => call.method === "loop_ticker" && call.params.action === "release")
            .map((call) => call.root)
        assert.deepEqual(releaseRoots, ["/repo"])
    } finally {
        h.runCleanup()
    }
})

// Test kind: collaboration test between a command RPC, the injected root query,
// and the ticker loop.
test("command RPC roots are remembered for the ticker loop", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("ensure", () => ({
            ok: true,
            root: "",
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
            restarted: false,
        }))
        await h.handlers().ensure({ root: " /other " })

        // Act
        h.interval()
        await flush()

        // Assert
        const claims = h.engineCalls
            .filter((call) => call.method === "loop_ticker" && call.params.action === "claim")
            .map((call) => call.root)
        assert.deepEqual(claims.sort(), ["/other", "/repo"])
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: collaboration test between a query RPC, the injected root query,
// and the ticker loop.
test("query RPC roots are not remembered for the ticker loop", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("ping", () => ({
            ok: true,
            root: "",
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
        }))
        await h.handlers().ping({ root: " /other " })

        // Act
        h.interval()
        await flush()

        // Assert
        const claims = h.engineCalls
            .filter((call) => call.method === "loop_ticker" && call.params.action === "claim")
            .map((call) => call.root)
        assert.deepEqual(claims, ["/repo"])
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: collaboration test between board query ingress, the injected
// root query, the engine port, storage port, and timer port.
test("Board queries never enroll a ticker or write board state", async () => {
    // Arrange
    const h = await harness()
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: "/other" } })
        h.setEngine("tool", () => ({ content: "tool output" }))
        h.setEngine("ping", () => ({
            ok: true,
            root: "/other",
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
        }))
        h.setEngine("status", () => ({ initialized: true }))
        h.setEngine("loop_ticker", (params) => (params.action === "claim" ? false : undefined))
        const queries = async () => {
            await h.tool("fleet_board").execute({}, { sessionID: "ses_other" })
            await h.handlers().ping({ root: "/other" })
            await h.handlers().loop({ root: "/other" })
            await h.handlers().call({ root: "/other", method: "status" })
        }

        // Act
        await queries()
        h.interval()
        await flush()

        // Assert
        const claims = h.engineCalls
            .filter((call) => call.method === "loop_ticker" && call.params.action === "claim")
            .map((call) => call.root)
        assert.deepEqual(claims, ["/repo"])
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
        assert.deepEqual(h.setIntervalCalls, [15_000])
        assert.equal(
            h.engineCalls.some((call) => call.root === "/other" && call.method === "loop_ticker"),
            false,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: collaboration test between a command tool, the injected root
// query, the engine port, and storage.
test("Managed worktree commands target the main board", async () => {
    // Arrange
    const mainRoot = "/repo"
    const worktreeRoot = "/worktree"
    const h = await harness({
        root: mainRoot,
        boardRoot: {
            async resolve(location) {
                const directory = typeof location.directory === "string" ? location.directory.trim() : ""
                if (directory === worktreeRoot) return { ok: true, root: mainRoot, worktree: true }
                return { ok: true, root: directory, worktree: false }
            },
        },
    })
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: worktreeRoot } })
        h.setEngine("tool", () => ({ content: "ok" }))

        // Act
        const result = await h.tool("fleet_add").execute({ title: "worktree command" }, { sessionID: "ses_worktree" })

        // Assert
        assert.equal(result.content, "ok")
        const toolCall = h.engineCalls.findLast((call) => call.method === "tool")
        assert.equal(toolCall?.root, mainRoot)
        assert.deepEqual(toolCall?.params, {
            name: "fleet_add",
            input: { title: "worktree command" },
            session: "ses_worktree",
        })
        assert.equal(
            h.engineCalls.some((call) => call.root === worktreeRoot),
            false,
        )
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: collaboration test between a query tool, the injected root query,
// routing config, and the engine port.
test("worktree status reads main config instead of conflicting local config", async () => {
    // Arrange
    const mainRoot = "/repo"
    const worktreeRoot = "/worktree"
    const conflictingConfig = JSON.stringify({
        agent_models: {
            fleet: "provider-x/local-fleet",
            "fleet-loop": "provider-x/local-loop",
            worker: "provider-x/local-worker",
            verifier: "provider-x/local-verifier",
            scout: "provider-x/local-scout",
        },
    })
    const h = await harness({
        root: mainRoot,
        boardRoot: {
            async resolve(location) {
                const directory = typeof location.directory === "string" ? location.directory.trim() : ""
                if (directory === worktreeRoot) return { ok: true, root: mainRoot, worktree: true }
                return { ok: true, root: directory, worktree: false }
            },
        },
        configByRoot: { [mainRoot]: AGENT_MODEL_CONFIG, [worktreeRoot]: conflictingConfig },
    })
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: worktreeRoot } })

        // Act
        const result = await h.tool("fleet_status").execute({}, { sessionID: "ses_worktree" })

        // Assert
        assert.equal(result.content, "tool output")
        const toolCall = h.engineCalls.findLast((call) => call.method === "tool")
        assert.equal(toolCall?.root, mainRoot)
        assert.equal(toolCall?.params.session, "ses_worktree")
        assert.ok(h.configRoots.length > 0)
        assert.equal(
            h.configRoots.every((root) => root === mainRoot),
            true,
        )
        assert.equal(
            h.overrideRoots.every((root) => root === mainRoot),
            true,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

// Test kind: collaboration test between a tool, session client, the injected
// root query, engine port, and storage.
test("tool execution with an unresolvable session location dispatches no board call", async () => {
    // Arrange
    const mainRoot = "/repo"
    const secretRoot = "/secret/worktree"
    const h = await harness({
        root: mainRoot,
        boardRoot: {
            async resolve(location) {
                const directory = typeof location.directory === "string" ? location.directory.trim() : ""
                if (directory === secretRoot) return { ok: false, reason: "managed_without_linkage" }
                return { ok: true, root: directory, worktree: false }
            },
        },
    })
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: secretRoot } })
        const before = h.engineCalls.length

        // Act
        const result = await h.tool("fleet_show").execute({ id: "T-1" }, { sessionID: "ses_secret" })

        // Assert
        assert.equal(result.content, "fleet error: board root is unavailable (managed_without_linkage)")
        assert.equal(h.engineCalls.length, before)
        assert.equal(result.content.includes(secretRoot), false)
        assert.equal(result.content.includes("ses_secret"), false)
        assert.deepEqual(h.storage.sets, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_pause records the reason and interrupts the loop session", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.setEngine("loop_pause", (params) => ({
            paused: true,
            paused_reason: typeof params.reason === "string" ? params.reason : undefined,
        }))
        h.setEngine("loop_status", () => ({ paused: true, ticks: 2 }))

        // Act
        const result = await h.tool("fleet_pause").execute({ reason: "maintenance" }, { sessionID: "ses_root" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), {
            paused: true,
            session: "ses_loop",
            paused_reason: "maintenance",
        })
        assert.deepEqual(h.sessionCalls.interrupt, ["ses_loop"])
        const pauseCall = h.engineCalls.find((call) => call.method === "loop_pause")
        assert.deepEqual(pauseCall?.params, { reason: "maintenance" })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_pause from the loop session defers an interrupt without creating a session", async () => {
    // Arrange
    const h = await harness()
    try {
        h.storage.values.set(loopSessionKey(ROOT), "ses_loop")
        h.setEngine("loop_pause", () => ({ paused: true, paused_reason: "user requested" }))

        // Act
        await h.tool("fleet_pause").execute({}, { sessionID: "ses_loop" })
        h.runDeferred()
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.interrupt, ["ses_loop"])
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(h.sessionCalls.prompt, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick resolves a paused tick to a single acknowledgement", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_preflight", () => ({
            initialized: true,
            paused: true,
            paused_reason: "maintenance",
        }))

        // Act
        const result = await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), {
            action: "paused",
            paused: true,
            reason: "maintenance",
        })
        assert.equal(
            h.engineCalls.some((call) => call.method === "tool"),
            false,
        )
        assert.deepEqual(h.sessionCalls.prompt, [])
        assert.deepEqual(h.sessionCalls.create, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick acknowledges a paused tick without a reason", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_preflight", () => ({ initialized: true, paused: true, paused_reason: null }))

        // Act
        const result = await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), { action: "paused", paused: true })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick proceeds when preflight has no pause state", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_preflight", () => undefined)

        // Act
        const result = await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), {
            action: "proceed",
            paused: false,
            owners: [],
            dead_owner_requeued: [],
        })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick proceeds on a forced tick while paused", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_preflight", () => ({
            initialized: true,
            paused: true,
            paused_reason: "maintenance",
        }))

        // Act
        const result = await h.tool("fleet_tick").execute({ force: true }, { sessionID: "ses_root" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), {
            action: "proceed",
            paused: true,
            owners: [],
            dead_owner_requeued: [],
            forced: true,
            reason: "maintenance",
        })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick reports an error action when preflight fails", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_preflight", () => {
            throw new Error("engine down")
        })

        // Act
        const result = await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), { action: "error", reason: "engine down" })
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_tick admits normal work after resume", async () => {
    // Arrange
    const h = await harness()
    try {
        h.setEngine("loop_preflight", () => ({ initialized: true, paused: false }))

        // Act
        const result = await h.tool("fleet_tick").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), {
            action: "proceed",
            paused: false,
            owners: [],
            dead_owner_requeued: [],
        })
        assert.equal(
            h.engineCalls.some((call) => call.method === "tool"),
            false,
        )
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_resume clears the engine pause through the tool contract", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const result = await h.tool("fleet_resume").execute({}, { sessionID: "ses_root" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), { paused: false })
        assert.ok(h.engineCalls.some((call) => call.method === "loop_resume"))
    } finally {
        h.runCleanup()
        await flush()
    }
})
