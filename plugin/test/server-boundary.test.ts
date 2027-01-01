// Contract and collaboration tests for the plugin's RPC/tool read-write
// separation. The RPC surface classifies each method as a query, a command, or
// the generic engine bridge. Tool tests use the boundary harness (fake host and
// injected engine/session/storage ports) to prove query tools mutate neither the
// board, sessions, nor host storage and command tools reach their command path:
// the engine's command dispatch or, for the host-session model tools, owned
// plugin ports. Quota probing is a command: it refreshes and writes the engine
// quota cache and structured diagnostics, so `fleet_quota` is classified with
// the command tools while cached quota reads flow through `fleet_status`, which
// remains a query.
import assert from "node:assert/strict"
import test from "node:test"
import { ENGINE_PROTOCOL, ENGINE_VERSION } from "../src/engine.ts"
import { FleetRpc } from "../src/rpc.ts"
import { LOOP_AGENT, LOOP_TITLE, loopSessionKey } from "../src/loop-session.ts"
import { DEPRECATED_TOOL_ALIASES, PERMANENT_TOOL_ALIASES } from "../src/server.ts"
import {
    AGENT_MODEL_CONFIG,
    PARENT,
    ROOT,
    createSharedHarnessState,
    flush,
    harness,
    loopInfo,
    sessionInfo,
} from "./support/server-boundary.ts"

type Harness = Awaited<ReturnType<typeof harness>>

// The RPC surface separates the dedicated read-only methods from the command
// methods. `call` is the generic bridge onto the engine dispatcher, which owns
// the query/command split for board methods.
const RPC_KINDS = {
    ping: "query",
    loop: "query",
    ensure: "command",
    gui_log: "command",
    tui_log: "command",
    tick: "command",
    pause: "command",
    resume: "command",
    restart_loop: "command",
    call: "bridge",
} as const satisfies Record<keyof typeof FleetRpc.methods, "query" | "command" | "bridge">

// Tools that only read. The query contract asserted here is "no board, session,
// or host-storage mutation". `fleet_models` reads the host loop session
// and the persisted model marker through owned plugin ports, never through the
// engine dispatcher. `fleet_quota` is a command because probing refreshes the
// engine quota cache and emits diagnostics; cached quota reads happen through
// `fleet_status`.
const QUERY_TOOLS = [
    "fleet_board",
    "fleet_status",
    "fleet_models",
    "fleet_context",
    "fleet_list",
    "fleet_show",
    "fleet_rules",
    "fleet_rule_show",
    "fleet_postmortems",
    "fleet_postmortem_show",
    "fleet_glossary",
    "fleet_glossary_show",
    "fleet_rules_review_status",
    "fleet_board_review_status",
    "fleet_hygiene_pass_status",
    "fleet_sync_plan",
    "fleet_sync_status",
    "fleet_attachments",
    "fleet_open_attachment",
    "fleet_doctor",
    "fleet_stats",
    "fleet_export",
] as const

// Tools that can mutate. `fleet_pause` and `fleet_resume` use the engine loop
// commands; `fleet_tick` is a command because it asks the engine to release
// dead-owner tasks through `recover`; `fleet_model_recover` mutates host sessions through owned plugin
// ports; every other command tool goes through the engine tool dispatcher.
// `fleet_assume` is mixed: list mode reads, the default mode records.
const COMMAND_TOOLS = [
    "fleet_init",
    "fleet_pause",
    "fleet_resume",
    "fleet_model_recover",
    "fleet_loop_restart",
    "fleet_tick",
    "fleet_add",
    "fleet_quota",
    "fleet_claim_next",
    "fleet_claim",
    "fleet_checkpoint",
    "fleet_handoff",
    "fleet_submit",
    "fleet_review",
    "fleet_verify",
    "fleet_finish",
    "fleet_deliver",
    "fleet_delivery",
    "fleet_delivery_refresh",
    "fleet_delivery_review",
    "fleet_merge_pr",
    "fleet_integrate",
    "fleet_block",
    "fleet_cancel",
    "fleet_archive",
    "fleet_restore",
    "fleet_assume",
    "fleet_rule_add",
    "fleet_rule_update",
    "fleet_rule_archive",
    "fleet_term_add",
    "fleet_term_update",
    "fleet_term_archive",
    "fleet_postmortem_add",
    "fleet_postmortem_update",
    "fleet_postmortem_close",
    "fleet_rules_review",
    "fleet_rules_review_complete",
    "fleet_board_review",
    "fleet_board_review_complete",
    "fleet_hygiene_pass",
    "fleet_hygiene_pass_complete",
    "fleet_merge_change_request",
    "fleet_sync_enable",
    "fleet_sync_now",
    "fleet_sync_disable",
    "fleet_refine",
    "fleet_dep",
    "fleet_attach",
    "fleet_bind_session",
    "fleet_attach_file",
    "fleet_capture_attachment",
    "fleet_remove_attachment",
    "fleet_heartbeat",
    "fleet_red",
    "fleet_green",
    "fleet_tdd_skip",
    "fleet_tdd_map",
    "fleet_tdd_revert",
    "fleet_quota_wait",
    "fleet_unblock",
    "fleet_retry",
    "fleet_gc",
    "fleet_recover",
    "fleet_recover_leases",
    "fleet_import",
    "fleet_spawn",
] as const

// Independent model of the engine dispatcher's classification. This is
// deliberately hardcoded rather than derived from QUERY_TOOLS/COMMAND_TOOLS:
// the fake engine must be a separate source of truth so that a tool moved into
// the wrong table fails the contract instead of moving the goalposts with it.
const ENGINE_QUERY_METHODS = new Set<string>([
    "attachments",
    "board",
    "board_review_status",
    "context",
    "doctor",
    "export",
    "glossary",
    "glossary_show",
    "list",
    "open_attachment",
    "postmortem_show",
    "postmortems",
    "rule_show",
    "rules",
    "rules_review_status",
    "show",
    "spawn_target",
    "stats",
    "status",
    "sync_plan",
    "sync_status",
])

const ENGINE_COMMAND_METHODS = new Set<string>([
    "add",
    "archive",
    "assume",
    "attach",
    "attach_file",
    "block",
    "board_review",
    "board_review_complete",
    "cancel",
    "checkpoint",
    "claim",
    "claim_next",
    "dep",
    "deliver",
    "delivery",
    "delivery_review",
    "finish",
    "gc",
    "handoff",
    "heartbeat",
    "red",
    "green",
    "tdd_skip",
    "tdd_map",
    "tdd_revert",
    "import",
    "init",
    "integrate",
    "merge_pr",
    "postmortem_add",
    "postmortem_close",
    "postmortem_update",
    "quota",
    "quota_wait",
    "recover",
    "refine",
    "remove_attachment",
    "restore",
    "retry",
    "review",
    "rule_add",
    "rule_archive",
    "term_add",
    "term_archive",
    "term_update",
    "rule_update",
    "rules_review",
    "rules_review_complete",
    "submit",
    "sync_disable",
    "sync_enable",
    "sync_now",
    "unblock",
    "verify",
])

// `fleet_capture_attachment` has no new engine method of its own: it attaches
// through the existing `fleet_attach_file` command tool, whose engine method is
// `attach_file`.
const ENGINE_TOOL_METHOD_ALIASES: Record<string, string> = {
    fleet_capture_attachment: "attach_file",
    // Renamed tools share the engine method of the canonical tool they alias.
    fleet_delivery_refresh: "delivery",
    fleet_bind_session: "attach",
    fleet_recover_leases: "recover",
    fleet_hygiene_pass: "board_review",
    fleet_hygiene_pass_status: "board_review_status",
    fleet_hygiene_pass_complete: "board_review_complete",
    fleet_merge_change_request: "merge_pr",
}

/** Engine tool a public tool name resolves to: renamed and neutral names share the older engine name. */
function engineToolName(tool: string): string {
    return (
        (DEPRECATED_TOOL_ALIASES as Record<string, string>)[tool] ??
        (PERMANENT_TOOL_ALIASES as Record<string, string>)[tool] ??
        tool
    )
}

function engineMethod(tool: string): string {
    return ENGINE_TOOL_METHOD_ALIASES[tool] ?? tool.slice("fleet_".length)
}

// Tools reached through the generic tool dispatcher, whose engine method must
// belong to the expected independent set. The loop tools and the host-session
// model tools call dedicated plugin ports instead and are covered by their own
// engineCalls assertions.
const PLUGIN_PATH_TOOLS = new Set([
    "fleet_tick",
    "fleet_pause",
    "fleet_resume",
    "fleet_models",
    "fleet_model_recover",
    "fleet_loop_restart",
    "fleet_spawn",
])

function mismatchedEngineMethods(tools: readonly string[], expected: "query" | "command"): string[] {
    const expectedMethods = expected === "query" ? ENGINE_QUERY_METHODS : ENGINE_COMMAND_METHODS
    return tools
        .filter((name) => !PLUGIN_PATH_TOOLS.has(name))
        .map(engineMethod)
        .filter((method) => !expectedMethods.has(method))
}

type EngineBoard = {
    reads: string[]
    mutations: string[]
    unknown: string[]
    toolCalls: Array<{ name: string; input: Record<string, unknown>; session: string | undefined }>
    dispatch(method: string, input: Record<string, unknown>): unknown
}

function isRecord(value: unknown): value is Record<string, unknown> {
    return typeof value === "object" && value !== null && !Array.isArray(value)
}

/**
 * A faithful model of the engine dispatcher: query methods only read, command
 * methods record a mutation. The classification comes from the independent
 * ENGINE_QUERY_METHODS/ENGINE_COMMAND_METHODS maps above, so moving a tool into
 * the wrong tool table fails the contract instead of moving the fake engine with
 * it. A direct board method call that bypasses the engine's tool dispatcher
 * appears as a non-tool entry in the harness's `engineCalls`; the exact
 * engineCalls assertions in each tool test catch it.
 */
function createEngineBoard(): EngineBoard {
    const board: EngineBoard = {
        reads: [],
        mutations: [],
        unknown: [],
        toolCalls: [],
        dispatch(method, input) {
            if (method === "assume" && input.list === true) {
                board.reads.push(method)
                return { assumptions: [] }
            }
            if (ENGINE_QUERY_METHODS.has(method)) {
                board.reads.push(method)
                return { read: method }
            }
            if (ENGINE_COMMAND_METHODS.has(method)) {
                board.mutations.push(method)
                return { command: method }
            }
            board.unknown.push(method)
            return { unknown: method }
        },
    }
    return board
}

function installEngine(h: Harness, board: EngineBoard): void {
    h.setEngine("tool", (params) => {
        const name = String(params.name)
        const input = isRecord(params.input) ? params.input : {}
        const session = typeof params.session === "string" ? params.session : undefined
        board.toolCalls.push({ name, input, session })
        if (!name.startsWith("fleet_")) {
            board.unknown.push(name)
            return { content: JSON.stringify({ unknown: name }) }
        }
        return { content: JSON.stringify(board.dispatch(name.slice("fleet_".length), input)) }
    })
    h.setEngine("ping", () => {
        board.reads.push("ping")
        return { ok: true, root: ROOT, initialized: true, version: ENGINE_VERSION, protocol: ENGINE_PROTOCOL }
    })
    h.setEngine("ensure", () => {
        board.mutations.push("ensure")
        return {
            ok: true,
            root: ROOT,
            initialized: true,
            version: ENGINE_VERSION,
            protocol: ENGINE_PROTOCOL,
            restarted: false,
        }
    })
    h.setEngine("loop_restart_plan", () => {
        board.reads.push("loop_restart_plan")
        return { action: "no_session", session: null, paused: false }
    })
    h.setEngine("loop_preflight", () => {
        board.reads.push("loop_preflight")
        return { initialized: true, paused: false }
    })
    h.setEngine("loop_status", () => {
        board.reads.push("loop_status")
        return { paused: false, ticks: 1 }
    })
    h.setEngine("loop_decision", () => {
        board.reads.push("loop_decision")
        return { action: "tick", reason: "ready" }
    })
    h.setEngine("loop_pause", (params) => {
        board.mutations.push("loop_pause")
        return { paused: true, paused_reason: typeof params.reason === "string" ? params.reason : undefined }
    })
    h.setEngine("loop_resume", () => {
        board.mutations.push("loop_resume")
        return {}
    })
    h.setEngine("loop_tick", () => {
        board.mutations.push("loop_tick")
        return { ok: true }
    })
    h.setEngine("loop_reset", () => {
        board.mutations.push("loop_reset")
        return {}
    })
    h.setEngine("status", () => {
        board.reads.push("status")
        return { initialized: true }
    })
    h.setEngine("add", () => {
        board.mutations.push("add")
        return { id: "T-1" }
    })
}

function assertNoBoardMutation(board: EngineBoard): void {
    assert.deepEqual(board.mutations, [])
    assert.deepEqual(board.unknown, [])
}

function assertNoSessionCommands(h: Harness): void {
    assert.deepEqual(h.sessionCalls.switchAgent, [])
    assert.deepEqual(h.sessionCalls.update, [])
    assert.deepEqual(h.sessionCalls.remove, [])
    assert.deepEqual(h.sessionCalls.move, [])
    assert.deepEqual(h.sessionCalls.compact, [])
    assert.deepEqual(h.sessionCalls.wait, [])
    assert.deepEqual(h.sessionCalls.create, [])
    assert.deepEqual(h.sessionCalls.interrupt, [])
    assert.deepEqual(h.sessionCalls.prompt, [])
}

function assertNoStorageWrites(h: Harness): void {
    assert.deepEqual(h.storage.sets, [])
    assert.deepEqual(h.storage.removes, [])
}

function assertNoToolCall(h: Harness): void {
    assert.equal(
        h.engineCalls.some((call) => call.method === "tool"),
        false,
    )
}

// ---------------------------------------------------------------------------
// Surface contracts
// ---------------------------------------------------------------------------

test("the RPC surface classifies every method as a query, command, or bridge", () => {
    // Arrange
    const expected = ["call", "ensure", "gui_log", "loop", "pause", "ping", "restart_loop", "resume", "tick", "tui_log"]
    const query = ["loop", "ping"]
    const command = ["ensure", "gui_log", "pause", "restart_loop", "resume", "tick", "tui_log"]

    // Act
    const methods = Object.keys(FleetRpc.methods).sort()
    const classified = Object.keys(RPC_KINDS).sort()
    const queries = Object.entries(RPC_KINDS)
        .filter(([, kind]) => kind === "query")
        .map(([method]) => method)
        .sort()
    const commands = Object.entries(RPC_KINDS)
        .filter(([, kind]) => kind === "command")
        .map(([method]) => method)
        .sort()

    // Assert
    assert.deepEqual(methods, expected)
    assert.deepEqual(classified, expected)
    assert.deepEqual(queries, query)
    assert.deepEqual(commands, command)
})

test("every registered fleet tool is classified as a query or a command", async () => {
    // Arrange
    const h = await harness()
    const commandTools: readonly string[] = COMMAND_TOOLS
    try {
        // Act
        const registered = [...h.registrations.tools.keys()].sort()
        const classified = [...QUERY_TOOLS, ...COMMAND_TOOLS].sort()

        // Assert
        assert.deepEqual(classified, registered)
        assert.equal(new Set(classified).size, classified.length)
        assert.deepEqual(
            QUERY_TOOLS.filter((name) => commandTools.includes(name)),
            [],
        )
    } finally {
        h.runCleanup()
    }
})

// Test kind: contract. Clients rely on fleet_deliver accepting base_branch and
// the description documenting how it retargets a stacked child.
test("fleet_deliver accepts and documents the base_branch argument", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const registration = h.registrations.tools.get("fleet_deliver")

        // Assert
        assert.ok(registration)
        assert.deepEqual(registration.input.properties.base_branch, { type: "string" })
        assert.deepEqual(registration.input.required, ["id"])
        assert.match(registration.description, /base_branch/)
        assert.match(registration.description, /cancelled/)
    } finally {
        h.runCleanup()
    }
})

// Test kind: contract. Clients supply only task/role/slot/brief/model; the worktree
// path comes from the engine's spawn_target query and the broker never accepts a path input.
test("fleet_spawn accepts only task, role, slot, brief, and model inputs", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const registration = h.registrations.tools.get("fleet_spawn")

        // Assert
        assert.ok(registration)
        assert.match(registration.description, /blocks until the child finishes/)
        assert.deepEqual(Object.keys(registration.input.properties).sort(), ["brief", "id", "model", "role", "slot"])
        assert.deepEqual(registration.input.required, ["id", "role", "slot", "brief"])
        assert.deepEqual(registration.input.properties.role, {
            type: "string",
            enum: ["worker", "reviewer", "verifier", "architect", "scout"],
        })
        assert.equal("location" in registration.input.properties, false)
        assert.equal("path" in registration.input.properties, false)
        assert.equal("directory" in registration.input.properties, false)
    } finally {
        h.runCleanup()
    }
})

test("every tool's engine method is in the independent engine classification", () => {
    // Arrange
    const overlappingMethods = [...ENGINE_QUERY_METHODS].filter((method) => ENGINE_COMMAND_METHODS.has(method))

    // Act
    const misclassifiedQueries = mismatchedEngineMethods(QUERY_TOOLS, "query")
    const misclassifiedCommands = mismatchedEngineMethods(COMMAND_TOOLS, "command")

    // Assert
    assert.deepEqual(misclassifiedQueries, [])
    assert.deepEqual(misclassifiedCommands, [])
    assert.deepEqual(overlappingMethods, [])
})

test("a tool moved into the wrong table is rejected by the independent engine classification", () => {
    // Arrange: synthetic tables so the probe does not depend on the real ones.
    const queriesWithACommand = ["fleet_board", "fleet_add"]
    const commandsWithAQuery = ["fleet_add", "fleet_board"]

    // Act
    const queryMismatches = mismatchedEngineMethods(queriesWithACommand, "query")
    const commandMismatches = mismatchedEngineMethods(commandsWithAQuery, "command")

    // Assert
    assert.deepEqual(queryMismatches, ["add"])
    assert.deepEqual(commandMismatches, ["board"])
})

// ---------------------------------------------------------------------------
// Query tools do not mutate the board, sessions, or host storage
// ---------------------------------------------------------------------------

for (const name of QUERY_TOOLS) {
    test(`query tool ${name} touches only the query path`, async () => {
        // Arrange
        const h = await harness()
        const board = createEngineBoard()
        installEngine(h, board)
        try {
            // Act
            const result = await h.tool(name).execute({}, { sessionID: "ses_query" })

            // Assert
            assert.equal(result.content.startsWith("fleet error:"), false)
            assertNoBoardMutation(board)
            assertNoSessionCommands(h)
            assertNoStorageWrites(h)
            if (name === "fleet_models") {
                const status = JSON.parse(result.content) as Record<string, unknown>
                assert.deepEqual(
                    h.engineCalls.filter((call) => call.method !== "loop_candidate_read"),
                    [],
                )
                assert.ok(h.engineCalls.some((call) => call.method === "loop_candidate_read"))
                assert.equal(status.state, "unknown")
                assert.equal(status.matches, false)
                assert.match(String(status.next_step), /next eligible automatic tick.*\/fleet run/)
            } else {
                const canonical = engineToolName(name)
                const method = canonical.slice("fleet_".length)
                assert.deepEqual(
                    h.engineCalls.map((call) => call.method),
                    name === "fleet_status" ? ["status", "tool", "loop_candidate_read"] : ["tool"],
                )
                assert.deepEqual(board.reads, name === "fleet_status" ? [method, method] : [method])
                assert.deepEqual(board.toolCalls, [{ name: canonical, input: {}, session: "ses_query" }])
                assert.deepEqual(JSON.parse(result.content), { read: method })
            }
        } finally {
            h.runCleanup()
        }
    })
}

test("a fresh reload server adopts the existing tracked loop without creating another", async () => {
    // Arrange
    const shared = createSharedHarnessState()
    const first = await harness({ shared })
    let second: Awaited<ReturnType<typeof harness>> | undefined
    try {
        const started = (await first.handlers().tick({ root: ROOT })) as Record<string, unknown>
        if (started.started !== true) throw new Error("setup: the first server did not start the loop")
        await flush()
        const live = shared.storageValues.get(loopSessionKey(ROOT))
        if (live !== "ses_created") throw new Error("setup: the Fleet loop was not tracked")
        second = await harness({ shared })
        const createsBefore = second.sessionCalls.create.length

        // Act
        const reloaded = (await second.handlers().tick({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(reloaded.started, true)
        assert.equal(first.sessionCalls.create.length, 1)
        assert.equal(second.sessionCalls.create.length, createsBefore)
        assert.equal(shared.storageValues.get(loopSessionKey(ROOT)), "ses_created")
        assert.equal(shared.lifecycleState.placement, "ses_created")
    } finally {
        first.runCleanup()
        second?.runCleanup()
        await flush()
    }
})

test("a fresh reload server reports the existing tracked Fleet loop through the loop query", async () => {
    // Arrange
    const shared = createSharedHarnessState()
    const first = await harness({ shared })
    let second: Awaited<ReturnType<typeof harness>> | undefined
    try {
        const started = (await first.handlers().tick({ root: ROOT })) as Record<string, unknown>
        if (started.started !== true) throw new Error("setup: the first server did not start the loop")
        await flush()
        second = await harness({ shared })

        // Act
        const loop = (await second.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(loop.state, "found")
        assert.equal(loop.session, "ses_created")
    } finally {
        first.runCleanup()
        second?.runCleanup()
        await flush()
    }
})

test("fleet_assume list mode reads assumptions without mutating", async () => {
    // Arrange
    const h = await harness()
    const board = createEngineBoard()
    installEngine(h, board)
    try {
        // Act
        const result = await h.tool("fleet_assume").execute({ list: true }, { sessionID: "ses_read" })

        // Assert
        assert.equal(result.content.startsWith("fleet error:"), false)
        assert.deepEqual(board.mutations, [])
        assert.deepEqual(board.unknown, [])
        assert.deepEqual(board.reads, ["assume"])
        assert.deepEqual(board.toolCalls, [{ name: "fleet_assume", input: { list: true }, session: "ses_read" }])
        assert.deepEqual(JSON.parse(result.content), { assumptions: [] })
        assertNoSessionCommands(h)
        assertNoStorageWrites(h)
    } finally {
        h.runCleanup()
    }
})

// ---------------------------------------------------------------------------
// Command tools use the engine command path
// ---------------------------------------------------------------------------

for (const name of COMMAND_TOOLS) {
    test(`command tool ${name} routes through a command path`, async () => {
        // Arrange
        const h = await harness()
        const board = createEngineBoard()
        installEngine(h, board)
        const capturedBytes = Buffer.from("captured image").toString("base64")
        if (name === "fleet_capture_attachment") {
            h.behavior.context = async () => [
                {
                    type: "user",
                    text: "@pasted-image-1.png",
                    files: [
                        {
                            data: capturedBytes,
                            mime: "image/png",
                            source: { type: "inline" },
                            name: "pasted-image-1.png",
                        },
                    ],
                },
            ]
        }
        const spawnDirectory = "/repo/.fleet/worktrees/T-1"
        let movedDirectory = ROOT
        if (name === "fleet_spawn") {
            h.setEngine("spawn_target", () => ({
                task: "T-1",
                role: "worker",
                directory: spawnDirectory,
                branch: "fleet/T-1",
            }))
            h.behavior.create = async (createInput) => ({
                id: "ses_child",
                parentID: createInput.parentID,
                agent: createInput.agent,
                title: createInput.title,
                model: createInput.model,
                location: { directory: ROOT },
                time: {},
            })
            h.behavior.move = async ({ directory }) => {
                movedDirectory = directory
                return undefined
            }
            h.behavior.get = async (sessionID) => {
                if (sessionID === "ses_child") {
                    return {
                        id: "ses_child",
                        parentID: "ses_command",
                        agent: "fleet-worker",
                        title: "Fleet worker slot-1 T-1",
                        location: { directory: movedDirectory },
                        time: {},
                    }
                }
                return sessionInfo(sessionID)
            }
            h.behavior.context = async () => [{ type: "assistant", content: [{ type: "text", text: "spawn reply" }] }]
        }
        const input =
            name === "fleet_pause"
                ? { reason: "maintenance" }
                : name === "fleet_capture_attachment"
                  ? { id: "T-capture", reference: "@pasted-image-1.png" }
                  : name === "fleet_spawn"
                    ? {
                          id: "T-1",
                          role: "worker",
                          slot: "slot-1",
                          brief: "implement",
                          model: "provider-x/model-y",
                      }
                    : {}
        try {
            // Act
            const result = await h.tool(name).execute(input, { sessionID: "ses_command" })

            // Assert
            assert.equal(result.content.startsWith("fleet error:"), false)
            assert.deepEqual(board.unknown, [])
            if (name !== "fleet_spawn") {
                assertNoSessionCommands(h)
            }
            assertNoStorageWrites(h)
            if (name === "fleet_spawn") {
                assert.deepEqual(h.sessionCalls.create, [
                    {
                        title: "Fleet worker slot-1 T-1",
                        agent: "fleet-worker",
                        parentID: "ses_command",
                        model: { providerID: "provider-x", id: "model-y" },
                    },
                ])
                assert.deepEqual(h.sessionCalls.move, [{ sessionID: "ses_child", directory: spawnDirectory }])
                assert.deepEqual(h.sessionCalls.prompt, [
                    { sessionID: "ses_child", text: "implement", delivery: "queue" },
                ])
                assert.deepEqual(h.sessionCalls.wait, ["ses_child"])
                assert.deepEqual(board.mutations, ["attach"])
                assert.deepEqual(
                    h.engineCalls.filter((call) => call.method === "spawn_target").map((call) => call.params),
                    [{ id: "T-1", role: "worker" }],
                )
                assert.deepEqual(JSON.parse(result.content), {
                    session: "ses_child",
                    role: "worker",
                    directory: spawnDirectory,
                    reply: "spawn reply",
                })
            } else if (name === "fleet_pause") {
                assert.deepEqual(
                    h.engineCalls.map((call) => call.method),
                    ["loop_pause", "loop_candidate_read", "loop_status"],
                )
                assert.deepEqual(board.mutations, ["loop_pause"])
                assert.deepEqual(JSON.parse(result.content), { paused: true, paused_reason: "maintenance" })
            } else if (name === "fleet_resume") {
                assert.deepEqual(
                    h.engineCalls.map((call) => call.method),
                    ["loop_resume"],
                )
                assert.deepEqual(board.mutations, ["loop_resume"])
                assert.deepEqual(JSON.parse(result.content), { paused: false })
            } else if (name === "fleet_capture_attachment") {
                assert.deepEqual(
                    h.engineCalls.map((call) => call.method),
                    ["tool"],
                )
                assert.deepEqual(board.mutations, ["attach_file"])
                assert.deepEqual(board.toolCalls, [
                    {
                        name: "fleet_attach_file",
                        input: {
                            id: "T-capture",
                            file_name: "pasted-image-1.png",
                            media_type: "image/png",
                            content: capturedBytes,
                        },
                        session: "ses_command",
                    },
                ])
                assert.deepEqual(JSON.parse(result.content), { command: "attach_file" })
            } else if (name === "fleet_tick") {
                assert.deepEqual(
                    h.engineCalls.map((call) => call.method),
                    ["loop_preflight", "loop_lease_acquire", "loop_candidate_read", "loop_lease_release", "status"],
                )
                assert.deepEqual(JSON.parse(result.content), {
                    action: "proceed",
                    paused: false,
                    owners: [],
                    dead_owner_requeued: [],
                })
            } else if (name === "fleet_loop_restart") {
                const restart = JSON.parse(result.content) as Record<string, unknown>
                assert.equal(restart.action, "no_session")
                assert.deepEqual(
                    h.engineCalls.map((call) => call.method),
                    [
                        "loop_candidate_read",
                        "loop_lease_acquire",
                        "loop_candidate_read",
                        "loop_candidate_read",
                        "loop_candidate_read",
                        "loop_restart_plan",
                        "loop_lease_release",
                    ],
                )
            } else if (name === "fleet_model_recover") {
                const recovery = JSON.parse(result.content) as Record<string, unknown>
                assert.deepEqual(
                    h.engineCalls.map((call) => call.method),
                    ["loop_lease_acquire", "loop_candidate_read", "loop_lease_release", "status"],
                )
                assert.equal(recovery.action, "no-live-session")
                assert.equal(recovery.agents_applied, true)
                assert.equal(h.agentModels.size, 5)
            } else {
                // Renamed tools reach the engine under their canonical name.
                const canonical: string = engineToolName(name)
                const method = canonical.slice("fleet_".length)
                assert.deepEqual(
                    h.engineCalls.map((call) => call.method),
                    canonical === "fleet_recover" ? ["status", "tool"] : ["tool"],
                )
                assert.deepEqual(board.mutations, [method])
                assert.deepEqual(board.toolCalls, [{ name: canonical, input, session: "ses_command" }])
                assert.deepEqual(JSON.parse(result.content), { command: method })
            }
        } finally {
            h.runCleanup()
        }
    })
}

// ---------------------------------------------------------------------------
// RPC queries do not mutate the board, sessions, or host storage
// ---------------------------------------------------------------------------

test("ping RPC reads engine metadata without mutating", async () => {
    // Arrange
    const h = await harness()
    const board = createEngineBoard()
    installEngine(h, board)
    try {
        // Act
        const result = (await h.handlers().ping({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.engine, "running")
        assert.deepEqual(board.reads, ["ping"])
        assertNoBoardMutation(board)
        assertNoSessionCommands(h)
        assertNoStorageWrites(h)
    } finally {
        h.runCleanup()
    }
})

test("loop RPC reads loop status without mutating", async () => {
    // Arrange
    const h = await harness()
    const board = createEngineBoard()
    installEngine(h, board)
    try {
        // Act
        const result = (await h.handlers().loop({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.paused, false)
        assert.deepEqual(board.reads, ["loop_status"])
        assertNoBoardMutation(board)
        assertNoSessionCommands(h)
        assertNoStorageWrites(h)
    } finally {
        h.runCleanup()
    }
})

// Test kind: contract test for the read-only call bridge response shape.
test("call bridge forwards a query method to the engine dispatch without mutating", async () => {
    // Arrange
    const h = await harness()
    const board = createEngineBoard()
    installEngine(h, board)
    try {
        // Act
        const result = (await h.handlers().call({ root: ROOT, method: "status" })) as {
            result: Record<string, unknown>
        }

        // Assert
        assert.equal(result.result.initialized, true)
        assert.equal(Object.hasOwn(result.result, "loading_log"), false)
        assert.deepEqual(board.reads, ["status"])
        assertNoBoardMutation(board)
        assertNoSessionCommands(h)
        assertNoStorageWrites(h)
    } finally {
        h.runCleanup()
    }
})

// ---------------------------------------------------------------------------
// RPC commands use the engine command path
// ---------------------------------------------------------------------------

test("call bridge forwards a command method to the engine dispatch", async () => {
    // Arrange
    const h = await harness()
    const board = createEngineBoard()
    installEngine(h, board)
    try {
        // Act
        const result = (await h.handlers().call({ root: ROOT, method: "add", params: { title: "t" } })) as {
            result: unknown
        }

        // Assert
        assert.deepEqual(result.result, { id: "T-1" })
        assert.deepEqual(board.mutations, ["add"])
        assert.deepEqual(
            h.engineCalls.map((call) => call.method),
            ["add"],
        )
        assert.deepEqual(h.engineCalls[0]?.params, { title: "t" })
        assertNoToolCall(h)
    } finally {
        h.runCleanup()
    }
})

test("call bridge routes ensure through the engine command", async () => {
    // Arrange
    const h = await harness()
    const board = createEngineBoard()
    installEngine(h, board)
    try {
        // Act
        const result = (await h.handlers().call({ root: ROOT, method: "ensure" })) as {
            result: Record<string, unknown>
        }

        // Assert
        assert.equal(result.result.restarted, false)
        assert.deepEqual(board.mutations, ["ensure"])
        assert.deepEqual(
            h.engineCalls.map((call) => call.method),
            ["ensure"],
        )
        assertNoToolCall(h)
    } finally {
        h.runCleanup()
    }
})

test("ensure RPC routes through the engine ensure command", async () => {
    // Arrange
    const h = await harness()
    const board = createEngineBoard()
    installEngine(h, board)
    try {
        // Act
        const result = (await h.handlers().ensure({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.equal(result.restarted, false)
        assert.deepEqual(board.mutations, ["ensure"])
        assert.deepEqual(
            h.engineCalls.map((call) => call.method),
            ["ensure"],
        )
        assertNoToolCall(h)
    } finally {
        h.runCleanup()
    }
})

test("pause RPC routes through the loop pause command", async () => {
    // Arrange
    const h = await harness()
    const board = createEngineBoard()
    installEngine(h, board)
    try {
        // Act
        const result = (await h.handlers().pause({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(result, { paused: true })
        assert.deepEqual(board.mutations, ["loop_pause"])
        assert.deepEqual(
            h.engineCalls.map((call) => call.method),
            ["loop_pause", "loop_candidate_read", "loop_status"],
        )
        assertNoToolCall(h)
    } finally {
        h.runCleanup()
    }
})

test("resume RPC routes through the loop resume command", async () => {
    // Arrange
    const h = await harness()
    const board = createEngineBoard()
    installEngine(h, board)
    try {
        // Act
        const result = (await h.handlers().resume({ root: ROOT })) as Record<string, unknown>

        // Assert
        assert.deepEqual(result, { paused: false })
        assert.deepEqual(board.mutations, ["loop_resume"])
        assert.deepEqual(
            h.engineCalls.map((call) => call.method),
            ["loop_resume"],
        )
        assertNoToolCall(h)
    } finally {
        h.runCleanup()
    }
})

test("tick RPC drives the engine tick command path and prompts the loop", async () => {
    // Arrange
    const h = await harness()
    const board = createEngineBoard()
    installEngine(h, board)
    try {
        // Act
        const result = (await h.handlers().tick({ root: ROOT })) as Record<string, unknown>
        await flush()

        // Assert
        assert.equal(result.started, true)
        assert.equal(result.session, "ses_created")
        assert.deepEqual(board.mutations, ["loop_tick"])
        assert.deepEqual(board.unknown, [])
        assert.equal(h.sessionCalls.prompt.length, 1)
        assert.equal(h.sessionCalls.prompt[0]?.delivery, "queue")
        assert.equal(h.sessionCalls.create.length, 1)
        assertNoToolCall(h)
    } finally {
        h.runCleanup()
    }
})

test("tick observation reports a user message without text as absent", async () => {
    // Arrange
    const h = await harness()
    const board = createEngineBoard()
    installEngine(h, board)
    h.behavior.context = async () => [{ type: "user" }]
    try {
        // Act
        await h.handlers().tick({ root: ROOT })
        await flush()

        // Assert
        const tick = h.engineCalls.findLast((call) => call.method === "loop_tick")
        const session = tick?.params.session as Record<string, unknown> | undefined
        assert.equal(session?.last_message_type, "user")
        assert.equal(session?.last_message_text, null)
    } finally {
        h.runCleanup()
    }
})

// Out-of-band compression sessions carry the fleet or loop agent and title of
// the session they compress, but they are never Fleet loops or loop parents.
function compressionSession(id: string, overrides: Parameters<typeof sessionInfo>[1] = {}) {
    return sessionInfo(id, { metadata: { dcpOob: true, dcpOobTarget: "ses_compressed" }, ...overrides })
}

const COMPRESSION_LOOPS = [
    compressionSession("ses_compression_agent", { agent: LOOP_AGENT }),
    compressionSession("ses_compression_title", { title: LOOP_TITLE }),
]

function commandTargets(h: Harness): string[] {
    const { update, interrupt, switchAgent, prompt, remove } = h.sessionCalls
    const targets = [...update, ...switchAgent, ...prompt].map((call) => call.sessionID)
    return [...targets, ...interrupt, ...remove].filter((id) => id.startsWith("ses_compression"))
}

test("tick creates exactly one loop beside parentless compression sessions", async () => {
    // Arrange
    const h = await harness()
    h.behavior.list = async () => ({ data: [sessionInfo(PARENT), ...COMPRESSION_LOOPS] })
    try {
        // Act
        await h.handlers().tick({ root: ROOT })
        await flush()

        // Assert
        assert.equal(h.sessionCalls.create.length, 1)
        assert.deepEqual(commandTargets(h), [])
    } finally {
        h.runCleanup()
    }
})

test("restart replaces the live loop beside parentless compression sessions", async () => {
    // Arrange
    const h = await harness({ config: AGENT_MODEL_CONFIG })
    h.storage.values.set(loopSessionKey(ROOT), "ses_live")
    h.behavior.get = async (id) => (id === "ses_live" ? loopInfo(id) : sessionInfo(id))
    h.behavior.list = async () => ({ data: [sessionInfo(PARENT), ...COMPRESSION_LOOPS] })
    h.setEngine("loop_restart_plan", () => ({ action: "needs_session", session: "ses_live", paused: false }))
    try {
        // Act
        const result = await h.tool("fleet_loop_restart").execute({}, { sessionID: PARENT })
        await flush()

        // Assert
        assert.equal((JSON.parse(result.content) as { action: string }).action, "restarted")
        assert.equal(h.sessionCalls.create.length, 1)
        assert.deepEqual(commandTargets(h), [])
    } finally {
        h.runCleanup()
    }
})

test("tick never picks a newer compression session as the automatic loop parent", async () => {
    // Arrange
    const h = await harness()
    h.behavior.list = async () => ({
        data: [
            sessionInfo(PARENT, { time: { updated: 10 } }),
            compressionSession("ses_compression", { time: { updated: 20 } }),
        ],
    })
    try {
        // Act
        await h.handlers().tick({ root: ROOT })
        await flush()

        // Assert
        assert.equal(h.sessionCalls.create[0]?.parentID, PARENT)
        assert.deepEqual(commandTargets(h), [])
    } finally {
        h.runCleanup()
    }
})

test("tick rejects a compression session named as the explicit loop parent", async () => {
    // Arrange
    const h = await harness()
    h.behavior.get = async (id) => (id === "ses_compression" ? compressionSession(id) : sessionInfo(id))
    try {
        // Act
        await h.handlers().tick({ root: ROOT, parent: "ses_compression" })
        await flush()

        // Assert
        assert.equal(h.sessionCalls.create[0]?.parentID, PARENT)
        assert.deepEqual(commandTargets(h), [])
    } finally {
        h.runCleanup()
    }
})

test("tick still adopts an untracked loop listed beside compression sessions", async () => {
    // Arrange
    const h = await harness()
    h.behavior.list = async () => ({ data: [sessionInfo(PARENT), loopInfo("ses_orphan"), ...COMPRESSION_LOOPS] })
    h.behavior.get = async (id) => (id === "ses_orphan" ? loopInfo(id) : sessionInfo(id))
    try {
        // Act
        await h.handlers().tick({ root: ROOT })
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(commandTargets(h), [])
    } finally {
        h.runCleanup()
    }
})

test("tick still reuses a tracked loop listed beside compression sessions", async () => {
    // Arrange
    const h = await harness()
    h.storage.values.set(loopSessionKey(ROOT), "ses_live")
    h.behavior.list = async () => ({ data: [sessionInfo(PARENT), ...COMPRESSION_LOOPS] })
    h.behavior.get = async (id) => (id === "ses_live" ? loopInfo(id) : sessionInfo(id))
    try {
        // Act
        await h.handlers().tick({ root: ROOT })
        await flush()

        // Assert
        assert.deepEqual(h.sessionCalls.create, [])
        assert.deepEqual(commandTargets(h), [])
    } finally {
        h.runCleanup()
    }
})
