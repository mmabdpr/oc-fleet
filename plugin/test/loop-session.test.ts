import assert from "node:assert/strict"
import test from "node:test"
import {
    AGENT_MODEL_IDS,
    AGENT_MODEL_ROLES,
    LOOP_AGENT,
    LOOP_TITLE,
    applyAgentModels,
    compareLoopModel,
    createQuotaStopPort,
    deliverQuotaStop,
    describeLoopModel,
    LoopLeaseHeldError,
    ensureLoopSession,
    findLoopSession,
    isLoopParentEligible,
    loopModelMarkerKey,
    loopParentKey,
    loopSessionArchiveFailure,
    loopSessionKey,
    migrateLoopSession,
    parseAgentModel,
    parseAppliedModel,
    pickLoopParent,
    recoverLoopModel,
    refuseParentlessLoopSession,
    clearLoopCandidate,
    settleLoopCandidate,
    settleLoopCandidateLeased,
    replayQuotaStop,
    restartLoopSession,
    rotateLoopSession,
    resolveAgentModels,
    routingFingerprint,
    sameModel,
    selectLoopParent,
    serializeAppliedModel,
    sessionRef,
    scrubSessionIds,
} from "../src/loop-session.ts"
import type {
    AgentModelRouting,
    AgentModelTarget,
    LoopModelRecoveryDeps,
    LoopModelStatusDeps,
    LoopLeasePort,
    LoopCandidateClearReply,
    LoopCandidatePort,
    LoopSessionCreateInput,
    LoopSessionDeps,
    LoopSessionInfo,
    LoopSessionLookupDeps,
    QuotaStopDeps,
    QuotaStopIntent,
    QuotaStopPort,
} from "../src/loop-session.ts"
import { createSessionClient } from "../src/ports.ts"
import type { SessionModel } from "../src/ports.ts"
import { sessionHostFixture } from "./contracts/session-client.ts"

function recorder() {
    const calls: string[] = []
    return {
        calls,
        ops: {
            switchAgent: async ({ sessionID, agent }: { sessionID: string; agent: string }) => {
                calls.push(`agent:${sessionID}:${agent}`)
            },
            update: async ({ sessionID, title }: { sessionID: string; title: string }) => {
                calls.push(`title:${sessionID}:${title}`)
            },
        },
    }
}

test("migrates an existing loop session to the dedicated loop agent", async () => {
    const { calls, ops } = recorder()
    const result = await migrateLoopSession({ id: "ses_loop", agent: "fleet", title: "Fleet loop" }, "ses_parent", ops)

    assert.deepEqual(result, { skipped: false, changedAgent: true, changedTitle: true })
    assert.deepEqual(calls, [`agent:ses_loop:${LOOP_AGENT}`, `title:ses_loop:${LOOP_TITLE}`])
})

test("leaves an already migrated loop session alone", async () => {
    const { calls, ops } = recorder()
    const result = await migrateLoopSession({ id: "ses_loop", agent: LOOP_AGENT, title: LOOP_TITLE }, "ses_parent", ops)

    assert.deepEqual(result, { skipped: false, changedAgent: false, changedTitle: false })
    assert.deepEqual(calls, [])
})

test("never switches the orchestrator session named as the loop parent", async () => {
    const { calls, ops } = recorder()
    const result = await migrateLoopSession(
        { id: "ses_parent", agent: "fleet", title: "Main fleet chat" },
        "ses_parent",
        ops,
    )

    assert.deepEqual(result, { skipped: true, changedAgent: false, changedTitle: false })
    assert.deepEqual(calls, [])
})

test("updates a stale loop title without switching an already correct agent", async () => {
    const { calls, ops } = recorder()
    const result = await migrateLoopSession(
        { id: "ses_loop", agent: LOOP_AGENT, title: "Fleet loop" },
        "ses_parent",
        ops,
    )

    assert.deepEqual(result, { skipped: false, changedAgent: false, changedTitle: true })
    assert.deepEqual(calls, [`title:ses_loop:${LOOP_TITLE}`])
})

test("selects the most recently updated root foreground fleet agent session as the loop parent", () => {
    const parent = selectLoopParent([
        { id: "ses_old", agent: "fleet", time: { updated: 10 } },
        { id: "ses_new", agent: "fleet", time: { updated: 30 } },
        { id: "ses_child", parentID: "ses_new", agent: "fleet", time: { updated: 50 } },
        { id: "ses_loop", agent: LOOP_AGENT, time: { updated: 60 } },
        { id: "ses_archived", agent: "fleet", time: { updated: 70, archived: 70 } },
    ])

    assert.equal(parent, "ses_new")
})

test("returns no parent when only non-fleet root sessions exist", () => {
    const parent = selectLoopParent([
        { id: "ses_build_old", agent: "build", time: { updated: 10 } },
        { id: "ses_build_new", agent: "build", time: { updated: 20 } },
        { id: "ses_fleet_child", parentID: "ses_build_new", agent: "fleet", time: { updated: 30 } },
    ])

    assert.equal(parent, undefined)
})

test("does not select a root loop session or a session without a timestamp over a timestamped one", () => {
    const parent = selectLoopParent([
        { id: "ses_loop", agent: LOOP_AGENT, time: { updated: 100 } },
        { id: "ses_unknown", agent: "fleet" },
    ])

    assert.equal(parent, "ses_unknown")
})

test("returns no parent when every session is a child or archived", () => {
    const parent = selectLoopParent([
        { id: "ses_child", parentID: "ses_other", agent: "fleet" },
        { id: "ses_archived", agent: "fleet", time: { archived: 1 } },
    ])

    assert.equal(parent, undefined)
})

test("skips a session bearing the Fleet loop title in favor of a real root foreground fleet agent session", () => {
    // A loop session created under the fleet agent with the loop title is not
    // a valid parent even before the agent filter or loop ids exclude it.
    const parent = selectLoopParent([
        { id: "ses_titled_loop", agent: "fleet", title: LOOP_TITLE, time: { updated: 100 } },
        { id: "ses_root", agent: "fleet", title: "Main fleet chat", time: { updated: 10 } },
    ])

    assert.equal(parent, "ses_root")
})

test("returns no parent when only a session bearing the Fleet loop title exists", () => {
    const parent = selectLoopParent([
        { id: "ses_titled_loop", agent: "fleet", title: LOOP_TITLE, time: { updated: 100 } },
        { id: "ses_loop_child", parentID: "ses_titled_loop", agent: LOOP_AGENT, time: { updated: 200 } },
    ])

    assert.equal(parent, undefined)
})

test("excludes a tracked loop id from the root orchestrator candidates", () => {
    const parent = selectLoopParent(
        [
            { id: "ses_orphan", agent: "fleet", title: "Main fleet chat", time: { updated: 100 } },
            { id: "ses_root", agent: "fleet", title: "Main fleet chat", time: { updated: 10 } },
        ],
        ["ses_orphan"],
    )

    assert.equal(parent, "ses_root")
})

test("prefers a timestamped root foreground fleet agent session over one without a timestamp", () => {
    const parent = selectLoopParent([
        { id: "ses_untimed", agent: "fleet" },
        { id: "ses_timed", agent: "fleet", time: { updated: 1 } },
    ])

    assert.equal(parent, "ses_timed")
})

test("keeps a timestamped root foreground fleet agent session over an untimed later candidate", () => {
    const parent = selectLoopParent([
        { id: "ses_timed", agent: "fleet", time: { updated: 10 } },
        { id: "ses_untimed", agent: "fleet" },
    ])

    assert.equal(parent, "ses_timed")
})

test("prefixes loop storage keys with the project root", () => {
    // Arrange
    const root = "/repo"

    // Act
    const keys = [loopSessionKey(root), loopParentKey(root)]

    // Assert
    assert.deepEqual(keys, ["fleet-loop-session:/repo", "fleet-loop-parent:/repo"])
})

test("accepts a live root foreground fleet agent session in the project as a loop parent", () => {
    const eligible = isLoopParentEligible(
        {
            id: "ses_root",
            agent: "fleet",
            title: "Main fleet chat",
            location: { directory: "/repo" },
            time: { updated: 10 },
        },
        { projectRoot: "/repo", loopIDs: ["ses_loop"] },
    )

    assert.equal(eligible, true)
})

test("accepts a root foreground fleet agent session when the parent scope is omitted", () => {
    assert.equal(isLoopParentEligible({ id: "ses_root", agent: "fleet" }), true)
})

test("rejects a child session as a loop parent", () => {
    assert.equal(
        isLoopParentEligible({
            id: "ses_worker",
            parentID: "ses_root",
            agent: "fleet",
            title: "Main fleet chat",
            location: { directory: "/repo" },
        }),
        false,
    )
})

test("rejects an archived root session as a loop parent", () => {
    assert.equal(
        isLoopParentEligible({
            id: "ses_root",
            agent: "fleet",
            title: "Main fleet chat",
            location: { directory: "/repo" },
            time: { updated: 10, archived: 20 },
        }),
        false,
    )
})

test("rejects non-fleet and loop-agent sessions as loop parents", () => {
    assert.equal(isLoopParentEligible({ id: "ses_build", agent: "build", location: { directory: "/repo" } }), false)
    assert.equal(isLoopParentEligible({ id: "ses_loop", agent: LOOP_AGENT, location: { directory: "/repo" } }), false)
})

test("rejects a candidate session bearing the Fleet loop title", () => {
    // Arrange
    const candidate = { id: "ses_titled_loop", agent: "fleet", title: LOOP_TITLE, location: { directory: "/repo" } }

    // Act
    const eligible = isLoopParentEligible(candidate)

    // Assert
    assert.equal(eligible, false)
})

test("rejects a known loop session id as a loop parent", () => {
    assert.equal(isLoopParentEligible({ id: "ses_orphan", agent: "fleet" }, { loopIDs: ["ses_orphan"] }), false)
})

test("rejects a root session from another project or without a location", () => {
    assert.equal(
        isLoopParentEligible(
            { id: "ses_root", agent: "fleet", location: { directory: "/repo" } },
            { projectRoot: "/other" },
        ),
        false,
    )
    assert.equal(isLoopParentEligible({ id: "ses_root", agent: "fleet" }, { projectRoot: "/repo" }), false)
})

test("uses the root orchestrator for a Fleet loop tick with no explicit parent", () => {
    assert.equal(pickLoopParent(undefined, "ses_orchestrator"), "ses_orchestrator")
})

test("keeps an explicit validated parent instead of the orchestrator", () => {
    assert.equal(pickLoopParent("ses_explicit", "ses_orchestrator"), "ses_explicit")
})

test("resolves no parent when a tick has neither an explicit parent nor a root orchestrator", () => {
    // ensureLoopSession must fail on this result rather than create a top-level loop.
    assert.equal(pickLoopParent(undefined, undefined), undefined)
})

test("archives a created loop session that comes back without a parent", async () => {
    const archived: string[] = []
    const error = await refuseParentlessLoopSession("ses_new", {
        archive: async ({ sessionID }) => {
            archived.push(sessionID)
        },
    })

    assert.deepEqual(archived, ["ses_new"])
    assert.match(error.message, /ses_new/)
    assert.match(error.message, /OpenCode created the loop session ses_new without a parent/)
    assert.match(error.message, /refusing to run a top-level loop/)
    assert.equal(error.cause, undefined)
})

test("keeps the parentless refusal and reports an archive failure with the session id", async () => {
    const error = await refuseParentlessLoopSession("ses_new", {
        archive: async () => {
            throw new Error("archive denied")
        },
    })

    assert.match(error.message, /ses_new/)
    assert.match(error.message, /without a parent/)
    assert.match(error.message, /archive denied/)
    assert.equal((error.cause as Error).message, "archive denied")
})

test("reports a failed orphan archive with the loop session id", () => {
    const error = loopSessionArchiveFailure("ses_loop", new Error("archive denied"))

    assert.match(error.message, /^Loop session ses_loop cannot be archived/)
    assert.match(error.message, /refusing to replace it/)
    assert.match(error.message, /archive denied/)
    assert.equal((error.cause as Error).message, "archive denied")
})

test("reports a non-error orphan archive failure with the loop session id", () => {
    const error = loopSessionArchiveFailure("ses_loop", "archive denied")

    assert.match(error.message, /ses_loop/)
    assert.match(error.message, /archive denied/)
    assert.equal(error.cause, "archive denied")
})

// State-based unit tests: model configuration parsing and agent routing are
// pure functions over the local settings text and an owned editor port.
test("parses a provider/model reference into a session model", () => {
    // Arrange / Act
    const model = parseAgentModel("worker", "provider-x/worker-model")

    // Assert
    assert.deepEqual(model, { providerID: "provider-x", id: "worker-model" })
})

test("parses a provider/model#variant reference", () => {
    // Arrange / Act
    const model = parseAgentModel("fleet-loop", "provider-x/loop-model#fast")

    // Assert
    assert.deepEqual(model, { providerID: "provider-x", id: "loop-model", variant: "fast" })
})

test("keeps slashes inside the model id", () => {
    // Arrange / Act
    const model = parseAgentModel("scout", "provider-x/group/scout-model")

    // Assert
    assert.deepEqual(model, { providerID: "provider-x", id: "group/scout-model" })
})

test("rejects a non-string model setting", () => {
    // Arrange
    const value = 42

    // Act
    const act = () => parseAgentModel("worker", value)

    // Assert
    assert.throws(act, /is missing agent_models\["worker"\]/)
})

test("rejects an empty model setting", () => {
    // Arrange
    const value = "   "

    // Act
    const act = () => parseAgentModel("worker", value)

    // Assert
    assert.throws(act, /is missing agent_models\["worker"\]/)
})

test("rejects a model setting containing whitespace", () => {
    // Arrange
    const value = "provider-x/worker model"

    // Act
    const act = () => parseAgentModel("worker", value)

    // Assert
    assert.throws(act, /must not contain whitespace/)
})

test("rejects a model setting without a provider separator", () => {
    // Arrange
    const value = "worker-model"

    // Act
    const act = () => parseAgentModel("worker", value)

    // Assert
    assert.throws(act, /must be a provider\/model reference/)
})

test("rejects a model setting with a leading separator", () => {
    // Arrange
    const value = "/worker-model"

    // Act
    const act = () => parseAgentModel("worker", value)

    // Assert
    assert.throws(act, /must be a provider\/model reference/)
})

test("rejects a model setting with a trailing separator", () => {
    // Arrange
    const value = "provider-x/"

    // Act
    const act = () => parseAgentModel("worker", value)

    // Assert
    assert.throws(act, /must be a provider\/model reference/)
})

test("rejects an empty model variant", () => {
    // Arrange
    const value = "provider-x/worker-model#"

    // Act
    const act = () => parseAgentModel("worker", value)

    // Assert
    assert.throws(act, /has an empty variant/)
})

test("resolves every configured agent role", () => {
    // Arrange / Act
    const routing = resolveAgentModels(MODEL_CONFIG)

    // Assert
    assert.deepEqual(routing, {
        fleet: { providerID: "provider-x", id: "fleet-model" },
        "fleet-loop": { providerID: "provider-x", id: "loop-model", variant: "fast" },
        worker: { providerID: "provider-x", id: "worker-model" },
        verifier: { providerID: "provider-x", id: "verifier-model" },
        scout: { providerID: "provider-x", id: "scout-model" },
    })
})

test("preserves a byte order mark at the edge of a configured model like the engine", () => {
    // Arrange
    const configText = MODEL_CONFIG.replace("worker-model", "worker-model\\ufeff")

    // Act
    const routing = resolveAgentModels(configText)

    // Assert
    assert.equal(routing.worker.id, "worker-model\ufeff")
})

test("rejects a configured model that begins with a .NET whitespace character", () => {
    // Arrange
    const configText = MODEL_CONFIG.replace("provider-x/worker-model", "\\u0085provider-x/worker-model")

    // Act
    const act = () => resolveAgentModels(configText)

    // Assert
    assert.throws(act, /is not valid JSON or is not accepted by the engine/)
})

test("rejects a missing config file", () => {
    // Arrange
    const configText = undefined

    // Act
    const act = () => resolveAgentModels(configText)

    // Assert
    assert.throws(act, /Fleet config \.fleet\/config\.json is missing/)
})

test("rejects invalid config JSON", () => {
    // Arrange
    const configText = "{ not json"

    // Act
    const act = () => resolveAgentModels(configText)

    // Assert
    assert.throws(act, /is not valid JSON or is not accepted by the engine/)
})

test("rejects a null config document", () => {
    // Arrange
    const configText = "null"

    // Act
    const act = () => resolveAgentModels(configText)

    // Assert
    assert.throws(act, /missing the agent_models section/)
})

test("rejects a non-object config document", () => {
    // Arrange
    const configText = '"text"'

    // Act
    const act = () => resolveAgentModels(configText)

    // Assert
    assert.throws(act, /not accepted by the engine/)
})

test("rejects an array config document", () => {
    // Arrange
    const configText = "[]"

    // Act
    const act = () => resolveAgentModels(configText)

    // Assert
    assert.throws(act, /not accepted by the engine/)
})

test("rejects a config document without an agent_models section", () => {
    // Arrange
    const configText = "{}"

    // Act
    const act = () => resolveAgentModels(configText)

    // Assert
    assert.throws(act, /missing the agent_models section/)
})

test("rejects a null agent_models section", () => {
    // Arrange
    const configText = '{"agent_models":null}'

    // Act
    const act = () => resolveAgentModels(configText)

    // Assert
    assert.throws(act, /missing the agent_models section/)
})

test("rejects an array agent_models section", () => {
    // Arrange
    const configText = '{"agent_models":[]}'

    // Act
    const act = () => resolveAgentModels(configText)

    // Assert
    assert.throws(act, /not accepted by the engine/)
})

test("rejects a config that omits a required agent role", () => {
    // Arrange
    const configText = JSON.stringify({ agent_models: { fleet: "provider-x/fleet-model" } })

    // Act
    const act = () => resolveAgentModels(configText)

    // Assert
    assert.throws(act, /is missing agent_models\["fleet-loop"\]/)
})

test("applies every configured role model to its installed agent", () => {
    // Arrange
    const routing = resolveAgentModels(MODEL_CONFIG)
    const applied = new Map<string, unknown>()
    const editor = {
        update: (id: string, update: (agent: AgentModelTarget) => void) => {
            const agent: AgentModelTarget = {}
            update(agent)
            applied.set(id, agent.model)
        },
    }

    // Act
    applyAgentModels(editor, routing)

    // Assert
    assert.deepEqual(
        Object.fromEntries(applied),
        Object.fromEntries(AGENT_MODEL_ROLES.map((role) => [AGENT_MODEL_IDS[role], routing[role]])),
    )
})

// Collaboration tests: ensureLoopSession is the server boundary that calls
// session create/archive. The fakes implement the narrow LoopSessionDeps port;
// no OpenCode host types are mocked.
const LOOP_ROOT = "/repo"
const LOOP_MODEL = { providerID: "provider-x", id: "model-y" } as const
const MODEL_CONFIG = JSON.stringify({
    agent_models: {
        fleet: "provider-x/fleet-model",
        "fleet-loop": "provider-x/loop-model#fast",
        worker: "provider-x/worker-model",
        verifier: "provider-x/verifier-model",
        scout: "provider-x/scout-model",
    },
})

// In-memory single-owner lease with the engine's compare-and-swap semantics.
function leaseFixture() {
    const state = {
        holder: undefined as number | undefined,
        next: 0,
        acquired: 0,
        released: 0,
        owner: undefined as string | undefined,
    }
    const port: LoopLeasePort = {
        acquire: async () => {
            if (state.holder !== undefined) return undefined
            const token = ++state.next
            const owner = `owner-${token}`
            state.holder = token
            state.owner = owner
            state.acquired += 1
            return {
                owner,
                release: async () => {
                    if (state.holder === token) state.holder = undefined
                    state.released += 1
                },
            }
        },
    }
    return { port, state }
}

function loopSessionFixture(
    overrides: Partial<LoopSessionDeps> = {},
    createResult: (input: LoopSessionCreateInput) => LoopSessionInfo = (input) => ({
        id: "ses_created",
        parentID: input.parentID,
        agent: input.agent,
        title: input.title,
    }),
) {
    const calls: string[] = []
    const created: LoopSessionCreateInput[] = []
    const createOwners: string[] = []
    const archived: string[] = []
    const infos = new Map<string, LoopSessionInfo>()
    const live = new Map<string, string>()
    const stored = new Map<string, string>()
    const lease = leaseFixture()
    const deps: LoopSessionDeps = {
        lease: lease.port,
        resolveParent: async () => "ses_parent",
        liveSession: (projectRoot) => live.get(projectRoot),
        forgetSession: (projectRoot) => {
            calls.push(`forget:${projectRoot}`)
            live.delete(projectRoot)
        },
        sessionInfo: async (sessionID) => infos.get(sessionID),
        targetSession: async (sessionID) => infos.get(sessionID),
        readSessionKey: async (projectRoot) => stored.get(projectRoot),
        rememberSession: async (_projectRoot, sessionID) => {
            calls.push(`remember:${sessionID}`)
        },
        prepareSession: async (_projectRoot, session, parentSessionID) => {
            calls.push(`prepare:${session.id}:${parentSessionID ?? ""}`)
        },
        retireSession: async (_projectRoot, sessionID) => {
            calls.push(`retire:${sessionID}`)
            archived.push(sessionID)
        },
        archiveSession: async (sessionID) => {
            calls.push(`archive:${sessionID}`)
            archived.push(sessionID)
        },
        resolveModel: () => LOOP_MODEL,
        createSession: async (input, _projectRoot, owner) => {
            calls.push(`create:${input.parentID}`)
            created.push(input)
            createOwners.push(owner)
            return createResult(input)
        },
        rememberAppliedModel: async (_projectRoot, model) => {
            calls.push(`model:${serializeAppliedModel(model)}`)
        },
        logError: (message) => {
            calls.push(`error:${message}`)
        },
        ...overrides,
    }
    const track = (sessionID: string, info: Omit<LoopSessionInfo, "id"> = {}) => {
        infos.set(sessionID, { id: sessionID, ...info })
    }
    return { deps, calls, created, createOwners, archived, infos, live, stored, track, lease: lease.state }
}

test("reuses a tracked live loop session that already has a parent", async () => {
    const fixture = loopSessionFixture()
    fixture.live.set(LOOP_ROOT, "ses_live")
    fixture.track("ses_live", { parentID: "ses_parent", location: { directory: LOOP_ROOT } })

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_live")
    assert.deepEqual(fixture.created, [])
    assert.deepEqual(fixture.calls, ["prepare:ses_live:ses_parent"])
})

test("forgets a tracked live loop session that no longer exists", async () => {
    const fixture = loopSessionFixture()
    fixture.live.set(LOOP_ROOT, "ses_gone")

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_created")
    assert.deepEqual(fixture.calls.slice(0, 2), ["forget:/repo", "create:ses_parent"])
    assert.deepEqual(fixture.createOwners, ["owner-1"])
})

test("forgets a tracked live loop session owned by another project", async () => {
    const fixture = loopSessionFixture()
    fixture.live.set(LOOP_ROOT, "ses_other")
    fixture.track("ses_other", { parentID: "ses_parent", location: { directory: "/other" } })

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_created")
    assert.deepEqual(fixture.calls.slice(0, 2), ["forget:/repo", "create:ses_parent"])
    assert.deepEqual(fixture.createOwners, ["owner-1"])
})

test("archives a tracked orphan loop session before creating a replacement", async () => {
    const fixture = loopSessionFixture()
    fixture.live.set(LOOP_ROOT, "ses_live")
    fixture.track("ses_live", { location: { directory: LOOP_ROOT } })

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_created")
    assert.deepEqual(fixture.archived, ["ses_live"])
    assert.deepEqual(fixture.created, [
        { title: LOOP_TITLE, agent: LOOP_AGENT, parentID: "ses_parent", model: LOOP_MODEL },
    ])
    assert.ok(fixture.calls.indexOf("retire:ses_live") < fixture.calls.indexOf("create:ses_parent"))
})

test("refuses to replace a tracked orphan loop session without a parent", async () => {
    const fixture = loopSessionFixture({ resolveParent: async () => undefined })
    fixture.live.set(LOOP_ROOT, "ses_live")
    fixture.track("ses_live", { location: { directory: LOOP_ROOT } })

    await assert.rejects(
        ensureLoopSession(LOOP_ROOT, undefined, fixture.deps),
        /The Fleet loop must be a subagent of a foreground fleet agent session/,
    )
    assert.deepEqual(fixture.archived, [])
    assert.deepEqual(fixture.created, [])
})

test("refuses to create a loop session when no parent resolves", async () => {
    const fixture = loopSessionFixture({ resolveParent: async () => undefined })

    const outcome = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps).then(
        () => "resolved",
        (reason: unknown) => reason,
    )

    assert.deepEqual(fixture.created, [])
    assert.ok(outcome instanceof Error)
    assert.match(outcome.message, /The Fleet loop must be a subagent of a foreground fleet agent session/)
})

test("reuses a persisted loop session that already has a parent", async () => {
    const fixture = loopSessionFixture()
    fixture.stored.set(LOOP_ROOT, "ses_stored")
    fixture.track("ses_stored", { parentID: "ses_parent", location: { directory: LOOP_ROOT } })

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_stored")
    assert.deepEqual(fixture.created, [])
    assert.deepEqual(fixture.calls, ["remember:ses_stored", "prepare:ses_stored:ses_parent"])
})

test("archives an untracked orphan loop session and recreates it with a parent", async () => {
    const fixture = loopSessionFixture()
    fixture.stored.set(LOOP_ROOT, "ses_orphan")
    fixture.track("ses_orphan", { location: { directory: LOOP_ROOT } })

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_created")
    assert.deepEqual(fixture.archived, ["ses_orphan"])
    assert.deepEqual(fixture.created, [
        { title: LOOP_TITLE, agent: LOOP_AGENT, parentID: "ses_parent", model: LOOP_MODEL },
    ])
    assert.ok(fixture.calls.indexOf("retire:ses_orphan") < fixture.calls.indexOf("create:ses_parent"))
})

test("refuses to replace a persisted orphan loop session without a parent", async () => {
    const fixture = loopSessionFixture({ resolveParent: async () => undefined })
    fixture.stored.set(LOOP_ROOT, "ses_orphan")
    fixture.track("ses_orphan", { location: { directory: LOOP_ROOT } })

    await assert.rejects(
        ensureLoopSession(LOOP_ROOT, undefined, fixture.deps),
        /The Fleet loop must be a subagent of a foreground fleet agent session/,
    )
    assert.deepEqual(fixture.archived, [])
    assert.deepEqual(fixture.created, [])
})

test("ignores a persisted loop session owned by another project", async () => {
    const fixture = loopSessionFixture()
    fixture.stored.set(LOOP_ROOT, "ses_other")
    fixture.track("ses_other", { parentID: "ses_parent", location: { directory: "/other" } })

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_created")
    assert.ok(!fixture.calls.includes("remember:ses_other"))
    assert.ok(!fixture.calls.some((call) => call.startsWith("prepare:ses_other:")))
})

test("creates a loop session when tracked session keys are empty", async () => {
    const fixture = loopSessionFixture()
    fixture.stored.set(LOOP_ROOT, "")

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_created")
    assert.deepEqual(fixture.created, [
        { title: LOOP_TITLE, agent: LOOP_AGENT, parentID: "ses_parent", model: LOOP_MODEL },
    ])
})

test("creates a loop session when tracked session lookups fail", async () => {
    const fixture = loopSessionFixture({
        readSessionKey: async () => {
            throw new Error("storage unavailable")
        },
    })

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_created")
    assert.deepEqual(fixture.created, [
        { title: LOOP_TITLE, agent: LOOP_AGENT, parentID: "ses_parent", model: LOOP_MODEL },
    ])
})

test("passes the exact resolved loop model to session create", async () => {
    // Arrange
    const configured = { providerID: "provider-loop", id: "loop-model", variant: "fast" }
    const fixture = loopSessionFixture({ resolveModel: () => configured })

    // Act
    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(sessionID, "ses_created")
    assert.deepEqual(fixture.created[0]?.model, configured)
})

test("refuses to create a loop session when the loop model is not configured", async () => {
    // Arrange
    const fixture = loopSessionFixture({
        resolveModel: () => {
            throw new Error('Fleet config .fleet/config.json is missing agent_models["fleet-loop"]')
        },
    })

    // Act
    const error = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps).then(
        () => undefined,
        (reason: unknown) => reason,
    )

    // Assert
    assert.ok(error instanceof Error)
    assert.match(error.message, /missing agent_models\["fleet-loop"\]/)
    assert.deepEqual(fixture.created, [])
})

test("passes a resolved parent to session create", async () => {
    const resolved: Array<string | undefined> = []
    const fixture = loopSessionFixture({
        resolveParent: async (_projectRoot, parentSessionID) => {
            resolved.push(parentSessionID)
            return "ses_parent"
        },
    })

    const sessionID = await ensureLoopSession(LOOP_ROOT, "ses_explicit", fixture.deps)

    assert.equal(sessionID, "ses_created")
    assert.deepEqual(resolved, ["ses_explicit"])
    assert.deepEqual(fixture.created, [
        { title: LOOP_TITLE, agent: LOOP_AGENT, parentID: "ses_parent", model: LOOP_MODEL },
    ])
    assert.ok(fixture.calls.includes("remember:ses_created"))
    assert.ok(fixture.calls.includes("prepare:ses_created:ses_parent"))
})

test("archives a created session that comes back without a parent before surfacing the error", async () => {
    const fixture = loopSessionFixture({}, (input) => ({ id: "ses_new", agent: input.agent, title: input.title }))

    const error = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps).then(
        () => undefined,
        (reason: unknown) => reason,
    )

    assert.ok(fixture.calls.includes("archive:ses_new"))
    assert.ok(!fixture.calls.includes("retire:ses_new"))
    assert.ok(error instanceof Error)
    assert.match(error.message, /ses_new/)
    assert.match(error.message, /OpenCode created the loop session ses_new without a parent/)
    assert.match(error.message, /refusing to run a top-level loop/)
    assert.ok(!fixture.calls.includes("remember:ses_new"))
    assert.ok(!fixture.calls.includes("prepare:ses_new:ses_parent"))
    assert.ok(fixture.calls.some((call) => call.startsWith("error:") && !call.includes("ses_new")))
})

test("reports a session create failure with the loop agent requirement", async () => {
    const fixture = loopSessionFixture({
        createSession: async () => {
            throw new Error("agent is unavailable")
        },
    })

    const error = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps).then(
        () => undefined,
        (reason: unknown) => reason,
    )

    assert.ok(error instanceof Error)
    assert.match(error.message, /The Fleet loop requires agent fleet-loop and a parent foreground fleet agent session/)
    assert.match(error.message, /agent is unavailable/)
    assert.match(error.message, /Install agents\/fleet-loop\.md/)
    assert.equal((error.cause as Error).message, "agent is unavailable")
})

test("reports a non-error object message from a session create failure", async () => {
    const cause = { message: "agent is unavailable" }
    const fixture = loopSessionFixture({
        createSession: async () => {
            throw cause
        },
    })

    const error = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps).then(
        () => undefined,
        (reason: unknown) => reason,
    )

    assert.ok(error instanceof Error)
    assert.match(
        error.message,
        /The Fleet loop requires agent fleet-loop and a parent foreground fleet agent session: agent is unavailable/,
    )
    assert.equal(error.cause, cause)
})

// State-based unit tests: model identity, comparison, and marker serialization
// are pure functions with no ports or host state.
const CONFIGURED_LOOP_MODEL: SessionModel = {
    providerID: "provider-x",
    id: "loop-model",
    variant: "fast",
}
const STALE_MODEL: SessionModel = { providerID: "provider-x", id: "stale-model" }

test("compares provider, model id, and variant for model identity", () => {
    // Arrange
    const same = { providerID: "provider-x", id: "loop-model", variant: "fast" }

    // Act
    const equal = sameModel(CONFIGURED_LOOP_MODEL, same)

    // Assert
    assert.equal(equal, true)
})

test("distinguishes models by provider", () => {
    // Arrange
    const differentProvider = { providerID: "provider-y", id: "loop-model", variant: "fast" }

    // Act
    const equal = sameModel(CONFIGURED_LOOP_MODEL, differentProvider)

    // Assert
    assert.equal(equal, false)
})

test("distinguishes models by model id", () => {
    // Arrange
    const differentID = { providerID: "provider-x", id: "other-model", variant: "fast" }

    // Act
    const equal = sameModel(CONFIGURED_LOOP_MODEL, differentID)

    // Assert
    assert.equal(equal, false)
})

test("distinguishes models by variant when both report one", () => {
    // Arrange
    const differentVariant = { providerID: "provider-x", id: "loop-model", variant: "slow" }

    // Act
    const equal = sameModel(CONFIGURED_LOOP_MODEL, differentVariant)

    // Assert
    assert.equal(equal, false)
})

test("treats an absent host variant as compatible with the configured variant", () => {
    // Arrange
    const hostRecord = { providerID: "provider-x", id: "loop-model" }

    // Act
    const equal = sameModel(CONFIGURED_LOOP_MODEL, hostRecord)

    // Assert
    assert.equal(equal, true)
})

test("treats an absent configured variant as compatible with a host variant", () => {
    // Arrange
    const configured = { providerID: "provider-x", id: "loop-model" }

    // Act
    const equal = sameModel(configured, CONFIGURED_LOOP_MODEL)

    // Assert
    assert.equal(equal, true)
})

test("treats a null host variant as compatible with the configured variant", () => {
    // Arrange
    const hostRecord = { providerID: "provider-x", id: "loop-model", variant: null } as unknown as SessionModel

    // Act
    const equal = sameModel(CONFIGURED_LOOP_MODEL, hostRecord)

    // Assert
    assert.equal(equal, true)
})

test("treats a missing first model reference as different", () => {
    // Act
    const equal = sameModel(undefined, CONFIGURED_LOOP_MODEL)

    // Assert
    assert.equal(equal, false)
})

test("treats a null first model reference as different", () => {
    // Act
    const equal = sameModel(null, CONFIGURED_LOOP_MODEL)

    // Assert
    assert.equal(equal, false)
})

test("treats a missing second model reference as different", () => {
    // Act
    const equal = sameModel(CONFIGURED_LOOP_MODEL, undefined)

    // Assert
    assert.equal(equal, false)
})

test("treats a null second model reference as different", () => {
    // Act
    const equal = sameModel(CONFIGURED_LOOP_MODEL, null)

    // Assert
    assert.equal(equal, false)
})

test("reports a mismatch from the live session model", () => {
    // Arrange
    const input = { sessionModel: STALE_MODEL, configuredModel: CONFIGURED_LOOP_MODEL }

    // Act
    const comparison = compareLoopModel(input)

    // Assert
    assert.deepEqual(comparison, { state: "mismatch", source: "session", current: STALE_MODEL })
})

test("reports a match from the live session model even when the marker is stale", () => {
    // Arrange
    const input = {
        sessionModel: CONFIGURED_LOOP_MODEL,
        appliedModel: STALE_MODEL,
        configuredModel: CONFIGURED_LOOP_MODEL,
    }

    // Act
    const comparison = compareLoopModel(input)

    // Assert
    assert.deepEqual(comparison, {
        state: "matches",
        source: "session",
        current: CONFIGURED_LOOP_MODEL,
    })
})

test("reports a config change from the persisted marker when the host reports no model", () => {
    // Arrange
    const input = { appliedModel: STALE_MODEL, configuredModel: CONFIGURED_LOOP_MODEL }

    // Act
    const comparison = compareLoopModel(input)

    // Assert
    assert.deepEqual(comparison, {
        state: "config-changed",
        source: "marker",
        current: STALE_MODEL,
    })
})

test("reports a match from the persisted marker", () => {
    // Arrange
    const input = { appliedModel: CONFIGURED_LOOP_MODEL, configuredModel: CONFIGURED_LOOP_MODEL }

    // Act
    const comparison = compareLoopModel(input)

    // Assert
    assert.deepEqual(comparison, {
        state: "matches",
        source: "marker",
        current: CONFIGURED_LOOP_MODEL,
    })
})

test("reports unknown when neither the session nor the marker names a model", () => {
    // Arrange
    const input = { configuredModel: CONFIGURED_LOOP_MODEL }

    // Act
    const comparison = compareLoopModel(input)

    // Assert
    assert.deepEqual(comparison, { state: "unknown", source: "none" })
})

test("treats an absent marker as unknown", () => {
    // Arrange / Act
    const model = parseAppliedModel(undefined)

    // Assert
    assert.equal(model, undefined)
})

test("treats malformed marker JSON as unknown", () => {
    // Arrange / Act
    const model = parseAppliedModel("{ not json")

    // Assert
    assert.equal(model, undefined)
})

test("rejects non-object marker documents", () => {
    // Arrange / Act
    const models = [parseAppliedModel("null"), parseAppliedModel("[]"), parseAppliedModel('"model"')]

    // Assert
    assert.deepEqual(models, [undefined, undefined, undefined])
})

test("rejects marker documents without a provider or model id", () => {
    // Arrange / Act
    const models = [
        parseAppliedModel('{"id":"loop-model"}'),
        parseAppliedModel('{"providerID":"provider-x"}'),
        parseAppliedModel('{"providerID":"","id":"loop-model"}'),
        parseAppliedModel('{"providerID":"provider-x","id":""}'),
        parseAppliedModel('{"providerID":42,"id":"loop-model"}'),
    ]

    // Assert
    assert.deepEqual(models, [undefined, undefined, undefined, undefined, undefined])
})

test("rejects a marker variant that is not a string", () => {
    // Arrange / Act
    const model = parseAppliedModel('{"providerID":"provider-x","id":"loop-model","variant":7}')

    // Assert
    assert.equal(model, undefined)
})

test("parses a marker with and without a variant", () => {
    // Arrange / Act
    const models = [
        parseAppliedModel('{"providerID":"provider-x","id":"loop-model"}'),
        parseAppliedModel('{"providerID":"provider-x","id":"loop-model","variant":"fast"}'),
    ]

    // Assert
    assert.deepEqual(models, [{ providerID: "provider-x", id: "loop-model" }, CONFIGURED_LOOP_MODEL])
})

test("serializes a marker with and without a variant", () => {
    // Arrange / Act
    const serialized = [serializeAppliedModel(STALE_MODEL), serializeAppliedModel(CONFIGURED_LOOP_MODEL)]

    // Assert
    assert.deepEqual(serialized, [
        '{"providerID":"provider-x","id":"stale-model"}',
        '{"providerID":"provider-x","id":"loop-model","variant":"fast"}',
    ])
})

test("builds the model marker key for a project root", () => {
    // Arrange / Act
    const key = loopModelMarkerKey(LOOP_ROOT)

    // Assert
    assert.equal(key, "fleet-loop-model:/repo")
})

function changedRouting(role: (typeof AGENT_MODEL_ROLES)[number]): AgentModelRouting {
    const base = resolveAgentModels(MODEL_CONFIG)
    return { ...base, [role]: { providerID: "provider-x", id: `changed-${role}-model` } }
}

for (const role of AGENT_MODEL_ROLES) {
    test(`routing fingerprint changes when the ${role} model changes`, () => {
        // Arrange
        const applied = routingFingerprint(resolveAgentModels(MODEL_CONFIG))
        const changed = changedRouting(role)

        // Act
        const fingerprint = routingFingerprint(changed)

        // Assert
        assert.notEqual(fingerprint, applied)
    })
}

// Collaboration tests: model status and recovery call the narrow lookup,
// marker, agent-editor, and session ports. Every session mutation is asserted
// on the recorded port calls; no OpenCode host type is mocked.
function modelStatusFixture(overrides: Partial<LoopModelStatusDeps> = {}) {
    const lookups: string[] = []
    const deps: LoopModelStatusDeps = {
        resolveRouting: () => resolveAgentModels(MODEL_CONFIG),
        liveSession: () => "ses_loop",
        readSessionKey: async () => undefined,
        sessionInfo: async (sessionID) => {
            lookups.push(sessionID)
            return {
                id: sessionID,
                parentID: "ses_parent",
                location: { directory: LOOP_ROOT },
                model: STALE_MODEL,
            }
        },
        readAppliedModel: async () => undefined,
        readRoutingFingerprint: async () => undefined,
        retargetSupported: () => false,
        ...overrides,
    }
    return { deps, lookups }
}

test("finds the tracked live loop session among owned sessions", async () => {
    // Arrange
    const fixture = modelStatusFixture()

    // Act
    const found = await findLoopSession(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(found?.id, "ses_loop")
    assert.deepEqual(fixture.lookups, ["ses_loop"])
})

test("falls back to the persisted loop key after skipping another project's session", async () => {
    // Arrange
    const lookups: string[] = []
    const deps: LoopSessionLookupDeps = {
        liveSession: () => "ses_other",
        readSessionKey: async () => "ses_stored",
        sessionInfo: async (sessionID) => {
            lookups.push(sessionID)
            return sessionID === "ses_stored"
                ? { id: sessionID, location: { directory: LOOP_ROOT } }
                : { id: sessionID, location: { directory: "/other" } }
        },
    }

    // Act
    const found = await findLoopSession(LOOP_ROOT, deps)

    // Assert
    assert.equal(found?.id, "ses_stored")
    assert.deepEqual(lookups, ["ses_other", "ses_stored"])
})

test("continues past a failed session lookup and a failed tracking read", async () => {
    // Arrange
    const deps: LoopSessionLookupDeps = {
        liveSession: () => "ses_missing",
        readSessionKey: async () => {
            throw new Error("storage unavailable")
        },
        sessionInfo: async () => {
            throw new Error("session unavailable")
        },
    }

    // Act
    const found = await findLoopSession(LOOP_ROOT, deps)

    // Assert
    assert.equal(found, undefined)
})

test("finds the persisted owned loop after a missing live candidate", async () => {
    // Arrange
    const lookups: string[] = []
    const deps: LoopSessionLookupDeps = {
        liveSession: () => "ses_missing",
        readSessionKey: async () => "ses_stored",
        sessionInfo: async (sessionID) => {
            lookups.push(sessionID)
            return sessionID === "ses_stored" ? { id: sessionID, location: { directory: LOOP_ROOT } } : undefined
        },
    }

    // Act
    const found = await findLoopSession(LOOP_ROOT, deps)

    // Assert
    assert.equal(found?.id, "ses_stored")
    assert.deepEqual(lookups, ["ses_missing", "ses_stored"])
})

test("finds the persisted owned loop after an unreadable live candidate", async () => {
    // Arrange
    const lookups: string[] = []
    const deps: LoopSessionLookupDeps = {
        liveSession: () => "ses_unreadable",
        readSessionKey: async () => "ses_stored",
        sessionInfo: async (sessionID) => {
            lookups.push(sessionID)
            if (sessionID === "ses_unreadable") throw new Error("session unavailable")
            return { id: sessionID, location: { directory: LOOP_ROOT } }
        },
    }

    // Act
    const found = await findLoopSession(LOOP_ROOT, deps)

    // Assert
    assert.equal(found?.id, "ses_stored")
    assert.deepEqual(lookups, ["ses_unreadable", "ses_stored"])
})

test("returns no session when every candidate is empty", async () => {
    // Arrange
    const lookups: string[] = []
    const deps: LoopSessionLookupDeps = {
        liveSession: () => "",
        readSessionKey: async () => "",
        sessionInfo: async (sessionID) => {
            lookups.push(sessionID)
            return { id: sessionID, location: { directory: LOOP_ROOT } }
        },
    }

    // Act
    const found = await findLoopSession(LOOP_ROOT, deps)

    // Assert
    assert.equal(found, undefined)
    assert.deepEqual(lookups, [])
})

test("returns no session when every candidate is unowned", async () => {
    // Arrange
    const deps: LoopSessionLookupDeps = {
        liveSession: () => "ses_live_other",
        readSessionKey: async () => "ses_stored_other",
        sessionInfo: async (sessionID) => ({ id: sessionID, location: { directory: "/other" } }),
    }

    // Act
    const found = await findLoopSession(LOOP_ROOT, deps)

    // Assert
    assert.equal(found, undefined)
})

test("deduplicates the live and persisted loop ids", async () => {
    // Arrange
    const lookups: string[] = []
    const deps: LoopSessionLookupDeps = {
        liveSession: () => "ses_loop",
        readSessionKey: async () => "ses_loop",
        sessionInfo: async (sessionID) => {
            lookups.push(sessionID)
            return undefined
        },
    }

    // Act
    const found = await findLoopSession(LOOP_ROOT, deps)

    // Assert
    assert.equal(found, undefined)
    assert.deepEqual(lookups, ["ses_loop"])
})

test("status reports a mismatch and the replace step when retargeting is unsupported", async () => {
    // Arrange
    const fixture = modelStatusFixture()

    // Act
    const status = await describeLoopModel(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(status.ok, true)
    assert.equal(status.state, "mismatch")
    assert.equal(status.source, "session")
    assert.equal(status.matches, false)
    assert.equal(status.session, "ses_loop")
    assert.deepEqual(status.current_model, STALE_MODEL)
    assert.deepEqual(status.configured_model, CONFIGURED_LOOP_MODEL)
    assert.equal(status.retarget_supported, false)
    assert.match(status.next_step, /replace the live loop session/)
})

test("status prefers the live session model over a stale marker", async () => {
    // Arrange
    const fixture = modelStatusFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            parentID: "ses_parent",
            location: { directory: LOOP_ROOT },
            model: CONFIGURED_LOOP_MODEL,
        }),
        readAppliedModel: async () => STALE_MODEL,
    })

    // Act
    const status = await describeLoopModel(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(status.state, "matches")
    assert.equal(status.source, "session")
    assert.equal(status.matches, true)
    assert.match(status.next_step, /already uses the configured model/)
})

test("status reports a config change and the retarget step when the host reports no model", async () => {
    // Arrange
    const fixture = modelStatusFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            parentID: "ses_parent",
            location: { directory: LOOP_ROOT },
            model: null,
        }),
        readAppliedModel: async () => STALE_MODEL,
        retargetSupported: () => true,
    })

    // Act
    const status = await describeLoopModel(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(status.state, "config-changed")
    assert.equal(status.source, "marker")
    assert.equal(status.matches, false)
    assert.deepEqual(status.current_model, STALE_MODEL)
    assert.match(status.next_step, /retarget the live loop session in place/)
})

test("status reports a marker match when the host reports no model", async () => {
    // Arrange
    const fixture = modelStatusFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            parentID: "ses_parent",
            location: { directory: LOOP_ROOT },
        }),
        readAppliedModel: async () => CONFIGURED_LOOP_MODEL,
    })

    // Act
    const status = await describeLoopModel(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(status.state, "matches")
    assert.equal(status.source, "marker")
    assert.deepEqual(status.current_model, CONFIGURED_LOOP_MODEL)
})

test("status reports unknown when no model is known and asks for recovery", async () => {
    // Arrange
    const fixture = modelStatusFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            parentID: "ses_parent",
            location: { directory: LOOP_ROOT },
        }),
    })

    // Act
    const status = await describeLoopModel(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(status.state, "unknown")
    assert.equal(status.source, "none")
    assert.equal(status.current_model, undefined)
    assert.match(status.next_step, /apply the configured model/)
})

test("status tolerates an unreadable marker and still uses the live model", async () => {
    // Arrange
    const fixture = modelStatusFixture({
        readAppliedModel: async () => {
            throw new Error("storage unavailable")
        },
    })

    // Act
    const status = await describeLoopModel(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(status.state, "mismatch")
    assert.deepEqual(status.current_model, STALE_MODEL)
})

test("status fails closed on invalid config before reading session state", async () => {
    // Arrange
    const fixture = modelStatusFixture({
        resolveRouting: () => {
            throw new Error('Fleet config .fleet/config.json is missing agent_models["fleet-loop"].')
        },
    })

    // Act
    const status = await describeLoopModel(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(status.ok, false)
    assert.equal(status.error?.includes("missing agent_models"), true)
    assert.match(status.next_step, /run fleet_model_recover/)
    assert.deepEqual(fixture.lookups, [])
})

test("status reports no live loop session without inventing a model", async () => {
    // Arrange
    const fixture = modelStatusFixture({
        liveSession: () => undefined,
        readSessionKey: async () => undefined,
    })

    // Act
    const status = await describeLoopModel(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(status.ok, true)
    assert.equal(status.state, "unknown")
    assert.equal(status.matches, false)
    assert.equal(status.routing_matches, undefined)
    assert.equal(status.current_model, undefined)
    assert.deepEqual(status.configured_model, CONFIGURED_LOOP_MODEL)
    assert.match(status.next_step, /run fleet_tick/)
})

for (const role of AGENT_MODEL_ROLES) {
    test(`status reports config-changed when only the ${role} model changed`, async () => {
        // Arrange
        const fixture = modelStatusFixture({
            sessionInfo: async (sessionID) => ({
                id: sessionID,
                parentID: "ses_parent",
                location: { directory: LOOP_ROOT },
                model: CONFIGURED_LOOP_MODEL,
            }),
            readAppliedModel: async () => CONFIGURED_LOOP_MODEL,
            readRoutingFingerprint: async () => routingFingerprint(changedRouting(role)),
        })

        // Act
        const status = await describeLoopModel(LOOP_ROOT, fixture.deps)

        // Assert
        assert.equal(status.state, "config-changed")
        assert.equal(status.source, "routing")
        assert.equal(status.matches, false)
        assert.equal(status.routing_matches, false)
        assert.deepEqual(status.current_model, CONFIGURED_LOOP_MODEL)
        assert.match(status.next_step, /fleet_model_recover/)
    })
}

test("status reports config-changed for a routing change without a live loop session", async () => {
    // Arrange
    const fixture = modelStatusFixture({
        liveSession: () => undefined,
        readSessionKey: async () => undefined,
        readRoutingFingerprint: async () => routingFingerprint(changedRouting("worker")),
    })

    // Act
    const status = await describeLoopModel(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(status.state, "config-changed")
    assert.equal(status.source, "routing")
    assert.equal(status.matches, false)
    assert.equal(status.session, undefined)
    assert.equal(status.routing_matches, false)
    assert.match(status.next_step, /fleet_model_recover/)
})

test("status tolerates an unreadable routing fingerprint and still uses the live model", async () => {
    // Arrange
    const fixture = modelStatusFixture({
        readRoutingFingerprint: async () => {
            throw new Error("storage unavailable")
        },
    })

    // Act
    const status = await describeLoopModel(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(status.state, "mismatch")
    assert.equal(status.routing_matches, undefined)
    assert.deepEqual(status.current_model, STALE_MODEL)
})

test("status reports config-changed from routing when the host reports no model", async () => {
    // Arrange
    const fixture = modelStatusFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            parentID: "ses_parent",
            location: { directory: LOOP_ROOT },
            model: null,
        }),
        readRoutingFingerprint: async () => routingFingerprint(changedRouting("verifier")),
    })

    // Act
    const status = await describeLoopModel(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(status.state, "config-changed")
    assert.equal(status.source, "routing")
    assert.equal(status.routing_matches, false)
    assert.equal(status.current_model, undefined)
    assert.deepEqual(status.configured_model, CONFIGURED_LOOP_MODEL)
})

test("status reports a match when the persisted routing fingerprint matches config", async () => {
    // Arrange
    const fixture = modelStatusFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            parentID: "ses_parent",
            location: { directory: LOOP_ROOT },
            model: CONFIGURED_LOOP_MODEL,
        }),
        readAppliedModel: async () => CONFIGURED_LOOP_MODEL,
        readRoutingFingerprint: async () => routingFingerprint(resolveAgentModels(MODEL_CONFIG)),
    })

    // Act
    const status = await describeLoopModel(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(status.state, "matches")
    assert.equal(status.source, "session")
    assert.equal(status.matches, true)
    assert.equal(status.routing_matches, true)
})

function modelRecoveryFixture(overrides: Partial<LoopModelRecoveryDeps> = {}) {
    const calls: string[] = []
    const created: LoopSessionCreateInput[] = []
    const createOwners: string[] = []
    const markers: SessionModel[] = []
    const fingerprints: string[] = []
    const lease = leaseFixture()
    const status = modelStatusFixture()
    const deps: LoopModelRecoveryDeps = {
        ...status.deps,
        lease: lease.port,
        retargetModel: async (sessionID, model) => {
            calls.push(`retarget:${sessionID}:${serializeAppliedModel(model)}`)
            return true
        },
        applyAgentModels: async (routing) => {
            calls.push(
                `agents:${AGENT_MODEL_ROLES.map(
                    (role) => `${AGENT_MODEL_IDS[role]}=${routing[role].providerID}/${routing[role].id}`,
                ).join(",")}`,
            )
        },
        resolveParent: async () => "ses_parent",
        rememberSession: async (_projectRoot, sessionID) => {
            calls.push(`remember:${sessionID}`)
        },
        prepareSession: async (_projectRoot, session, parentSessionID) => {
            calls.push(`prepare:${session.id}:${parentSessionID ?? ""}`)
        },
        retireSession: async (_projectRoot, sessionID) => {
            calls.push(`retire:${sessionID}`)
        },
        archiveSession: async (sessionID) => {
            calls.push(`archive:${sessionID}`)
        },
        rememberAppliedModel: async (_projectRoot, model) => {
            markers.push(model)
            calls.push(`marker:${serializeAppliedModel(model)}`)
        },
        rememberRoutingFingerprint: async (_projectRoot, fingerprint) => {
            fingerprints.push(fingerprint)
        },
        createSession: async (input, _projectRoot, owner) => {
            created.push(input)
            createOwners.push(owner)
            calls.push(`create:${input.parentID}`)
            return { id: "ses_new", parentID: input.parentID, agent: input.agent, title: input.title }
        },
        logError: (message) => {
            calls.push(`error:${message}`)
        },
        ...overrides,
    }
    return { deps, calls, created, createOwners, markers, fingerprints, lease: lease.state }
}

test("recovery fails closed on invalid config without touching sessions or agents", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        resolveRouting: () => {
            throw new Error("Fleet config .fleet/config.json is missing; create it.")
        },
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.ok, false)
    assert.equal(result.action, "config-error")
    assert.match(result.error ?? "", /is missing/)
    assert.match(result.next_step, /run fleet_model_recover/)
    assert.deepEqual(fixture.calls, [])
})

test("recovery applies every agent model and retargets the live loop in place", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        readAppliedModel: async () => STALE_MODEL,
        retargetSupported: () => true,
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.ok, true)
    assert.equal(result.action, "retargeted")
    assert.equal(result.session, "ses_loop")
    assert.deepEqual(result.previous_model, STALE_MODEL)
    assert.deepEqual(result.current_model, CONFIGURED_LOOP_MODEL)
    assert.deepEqual(result.configured_model, CONFIGURED_LOOP_MODEL)
    assert.equal(result.matches, true)
    assert.equal(result.agents_applied, true)
    assert.equal(result.reload_required, false)
    assert.deepEqual(fixture.markers, [CONFIGURED_LOOP_MODEL])
    assert.deepEqual(fixture.fingerprints, [routingFingerprint(resolveAgentModels(MODEL_CONFIG))])
    assert.deepEqual(fixture.created, [])
    assert.ok(fixture.calls.some((call) => call.startsWith("agents:")))
    assert.ok(fixture.calls.includes("retarget:ses_loop:" + serializeAppliedModel(CONFIGURED_LOOP_MODEL)))
})

test("recovery detects a config change from the marker and retargets in place", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            parentID: "ses_parent",
            location: { directory: LOOP_ROOT },
            model: null,
        }),
        readAppliedModel: async () => STALE_MODEL,
        retargetSupported: () => true,
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.state, "config-changed")
    assert.equal(result.action, "retargeted")
    assert.deepEqual(result.previous_model, STALE_MODEL)
    assert.equal(result.matches, true)
})

test("recovery recreates the loop with the configured model when retargeting is unsupported", async () => {
    // Arrange
    const fixture = modelRecoveryFixture()

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.ok, true)
    assert.equal(result.action, "recreated")
    assert.equal(result.session, "ses_new")
    assert.equal(result.matches, true)
    assert.deepEqual(result.previous_model, STALE_MODEL)
    assert.deepEqual(result.current_model, CONFIGURED_LOOP_MODEL)
    assert.deepEqual(fixture.created, [
        {
            title: LOOP_TITLE,
            agent: LOOP_AGENT,
            parentID: "ses_parent",
            model: CONFIGURED_LOOP_MODEL,
        },
    ])
    assert.ok(fixture.calls.indexOf("retire:ses_loop") < fixture.calls.indexOf("create:ses_parent"))
    assert.ok(fixture.calls.indexOf("remember:ses_new") < fixture.calls.indexOf("prepare:ses_new:ses_parent"))
    assert.deepEqual(fixture.markers, [CONFIGURED_LOOP_MODEL])
})

test("recovery replaces the loop after an in-place retarget failure", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        retargetSupported: () => true,
        retargetModel: async () => {
            throw new Error("host refused the model change")
        },
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.action, "recreated")
    assert.equal(result.session, "ses_new")
    assert.ok(fixture.calls.some((call) => call.startsWith("error:") && call.includes("host refused the model change")))
})

test("recovery replaces the loop when the host declines an in-place retarget", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        retargetSupported: () => true,
        retargetModel: async () => false,
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.action, "recreated")
    assert.equal(result.session, "ses_new")
    assert.equal(fixture.created.length, 1)
})

test("recovery recreates an unknown live model instead of assuming the host default", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            parentID: "ses_parent",
            location: { directory: LOOP_ROOT },
        }),
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.state, "unknown")
    assert.equal(result.action, "recreated")
    assert.equal(result.previous_model, undefined)
    assert.deepEqual(fixture.created[0]?.model, CONFIGURED_LOOP_MODEL)
})

test("recovery reports reload_required when agent models cannot be applied", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        readAppliedModel: async () => STALE_MODEL,
        retargetSupported: () => true,
        applyAgentModels: async () => {
            throw new Error("agent editor unavailable")
        },
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.action, "retargeted")
    assert.equal(result.agents_applied, false)
    assert.equal(result.reload_required, true)
    assert.equal(result.ok, false)
    assert.match(result.next_step, /Reload the host/)
    assert.ok(fixture.calls.some((call) => call.startsWith("error:") && call.includes("agent editor unavailable")))
})

test("recovery reports no live session and leaves creation to the next tick", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        liveSession: () => undefined,
        readSessionKey: async () => undefined,
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.ok, true)
    assert.equal(result.action, "no-live-session")
    assert.equal(result.matches, false)
    assert.deepEqual(result.configured_model, CONFIGURED_LOOP_MODEL)
    assert.match(result.next_step, /Run fleet_tick/)
    assert.deepEqual(fixture.created, [])
})

test("recovery is a no-op when the live session already matches", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            parentID: "ses_parent",
            location: { directory: LOOP_ROOT },
            model: CONFIGURED_LOOP_MODEL,
        }),
        readAppliedModel: async () => CONFIGURED_LOOP_MODEL,
        retargetSupported: () => true,
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.ok, true)
    assert.equal(result.action, "noop")
    assert.equal(result.matches, true)
    assert.deepEqual(result.current_model, CONFIGURED_LOOP_MODEL)
    assert.deepEqual(fixture.markers, [])
    assert.deepEqual(fixture.created, [])
    assert.ok(!fixture.calls.some((call) => call.startsWith("retarget:")))
})

test("recovery records the applied model when the live session matches without a marker", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            parentID: "ses_parent",
            location: { directory: LOOP_ROOT },
            model: CONFIGURED_LOOP_MODEL,
        }),
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.action, "noop")
    assert.deepEqual(fixture.markers, [CONFIGURED_LOOP_MODEL])
})

test("recovery is a no-op when the persisted marker already matches without a host model", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            parentID: "ses_parent",
            location: { directory: LOOP_ROOT },
        }),
        readAppliedModel: async () => CONFIGURED_LOOP_MODEL,
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.action, "noop")
    assert.equal(result.state, "matches")
    assert.deepEqual(result.current_model, CONFIGURED_LOOP_MODEL)
    assert.deepEqual(fixture.markers, [])
})

test("recovery refreshes a stale marker when the host reports the configured model", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            parentID: "ses_parent",
            location: { directory: LOOP_ROOT },
            model: CONFIGURED_LOOP_MODEL,
        }),
        readAppliedModel: async () => STALE_MODEL,
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.action, "noop")
    assert.deepEqual(fixture.markers, [CONFIGURED_LOOP_MODEL])
})

// Collaboration test: recovery reports a failed applied-model write through the
// narrow marker port as a structured marker_failed result on the no-op path,
// matching the retarget path.
test("recovery reports marker_failed on the no-op path like the retarget path", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            parentID: "ses_parent",
            location: { directory: LOOP_ROOT },
            model: CONFIGURED_LOOP_MODEL,
        }),
        rememberAppliedModel: async () => {
            throw new Error("storage unavailable")
        },
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.ok, true)
    assert.equal(result.action, "noop")
    assert.equal(result.marker_failed, true)
    assert.match(result.error ?? "", /recording the applied model failed/)
    assert.ok(
        fixture.calls.some(
            (call) =>
                call.startsWith("error:") &&
                call.includes(
                    `loop session ${sessionRef("ses_loop")} already used the configured model but the applied model could not be recorded`,
                ),
        ),
    )
    assert.ok(fixture.calls.some((call) => call.startsWith("error:") && call.includes("storage unavailable")))
})

// State-based unit test: a sparse marker without a variant cannot prove the
// configured variant, so recovery keeps the host record and does not claim a
// variant change it cannot observe.
test("recovery is a no-op when the marker omits the configured variant", async () => {
    // Arrange
    const sparseMarker = { providerID: CONFIGURED_LOOP_MODEL.providerID, id: CONFIGURED_LOOP_MODEL.id }
    const fixture = modelRecoveryFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            parentID: "ses_parent",
            location: { directory: LOOP_ROOT },
        }),
        readAppliedModel: async () => sparseMarker,
        retargetSupported: () => true,
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.action, "noop")
    assert.equal(result.state, "matches")
    assert.deepEqual(fixture.markers, [])
    assert.ok(!fixture.calls.some((call) => call.startsWith("retarget:")))
})

test("recovery leaves the loop unchanged when no replacement parent resolves", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            location: { directory: LOOP_ROOT },
            model: STALE_MODEL,
        }),
        resolveParent: async () => undefined,
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.ok, false)
    assert.equal(result.action, "failed")
    assert.match(result.error ?? "", /no parent foreground fleet agent session/)
    assert.deepEqual(fixture.created, [])
})

test("recovery uses the resolved parent when the live loop has none", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        sessionInfo: async (sessionID) => ({
            id: sessionID,
            location: { directory: LOOP_ROOT },
            model: STALE_MODEL,
        }),
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, "ses_explicit", fixture.deps)

    // Assert
    assert.equal(result.action, "recreated")
    assert.equal(fixture.created[0]?.parentID, "ses_parent")
})

test("recovery catches an in-place retarget marker failure and reports it", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        readAppliedModel: async () => STALE_MODEL,
        retargetSupported: () => true,
        rememberAppliedModel: async () => {
            throw new Error("storage unavailable")
        },
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.action, "retargeted")
    assert.equal(result.ok, true)
    assert.equal(result.matches, true)
    assert.equal(result.marker_failed, true)
    assert.match(result.error ?? "", /could not record|recording the applied model failed/i)
    assert.ok(
        fixture.calls.some(
            (call) =>
                call.startsWith("error:") &&
                call.includes(
                    `loop session ${sessionRef("ses_loop")} was retargeted but the applied model could not be recorded`,
                ),
        ),
    )
})

test("recovery logs a routing fingerprint write failure and continues", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        readAppliedModel: async () => STALE_MODEL,
        retargetSupported: () => true,
        rememberRoutingFingerprint: async () => {
            throw new Error("fingerprint storage unavailable")
        },
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.action, "retargeted")
    assert.equal(result.ok, true)
    assert.ok(fixture.calls.some((call) => call.startsWith("error:") && call.includes("agent routing fingerprint")))
})

test("recovery reports a preparation failure after a successful replacement", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        prepareSession: async () => {
            throw new Error("parent storage unavailable")
        },
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.ok, false)
    assert.equal(result.action, "recreated")
    assert.equal(result.session, "ses_new")
    assert.equal(result.matches, true)
    assert.equal(result.retirement_failed, undefined)
    assert.match(result.error ?? "", /parent storage unavailable/)
    assert.match(result.next_step, /run fleet_tick/)
    assert.ok(fixture.calls.includes("retire:ses_loop"))
    assert.deepEqual(fixture.markers, [CONFIGURED_LOOP_MODEL])
    assert.ok(
        fixture.calls.some(
            (call) =>
                call.startsWith("error:") &&
                call.includes(`could not prepare replacement session ${sessionRef("ses_new")}:`),
        ),
    )
})

// Contract tests: the optional host session model capability behind the owned
// session-client port. The supported, unsupported, and refusal cases below are
// the contract cases that collaboration and server stubs rely on.
test("session model contract [supported host]: forwards the exact model change", async () => {
    // Arrange
    const fixture = sessionHostFixture()
    const calls = fixture.calls
    fixture.host.setModel = async (input) => {
        calls.push({ method: "setModel", input })
    }
    const client = createSessionClient(fixture.host)
    const model = { providerID: "provider-x", id: "loop-model" }

    // Act
    const retargeted = await client.retargetModel!("ses_loop", model)

    // Assert
    assert.equal(retargeted, true)
    assert.deepEqual(calls, [{ method: "setModel", input: { sessionID: "ses_loop", model } }])
})

test("session model contract [host without support]: reports unsupported without a host call", async () => {
    // Arrange
    const fixture = sessionHostFixture()
    const client = createSessionClient(fixture.host)

    // Act
    const retargeted = await client.retargetModel!("ses_loop", CONFIGURED_LOOP_MODEL)

    // Assert
    assert.equal(retargeted, false)
    assert.deepEqual(fixture.calls, [])
})

test("session model contract [host refusal]: propagates the model change failure", async () => {
    // Arrange
    const fixture = sessionHostFixture()
    fixture.host.setModel = async () => {
        throw new Error("host denied the model change")
    }
    const client = createSessionClient(fixture.host)

    // Act
    const attempt = client.retargetModel!("ses_loop", CONFIGURED_LOOP_MODEL)

    // Assert
    await assert.rejects(attempt, /host denied the model change/)
})

test("recovery logs the retarget failure with a session reference, not the raw id", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        retargetSupported: () => true,
        retargetModel: async () => {
            throw new Error("host refused the model change for ses_loop")
        },
    })

    // Act
    await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    const line = fixture.calls.find((call) => call.startsWith("error:") && call.includes("could not retarget"))
    assert.ok(line?.includes(`loop session ${sessionRef("ses_loop")}:`))
    assert.ok(!line?.includes("ses_loop"))
})

test("sessionRef is a deterministic 12-character hex reference that hides the id", () => {
    // Arrange
    const id = "ses_example"

    // Act
    const results = [sessionRef(id), sessionRef(id), sessionRef("ses_other")]

    // Assert
    assert.match(results[0] ?? "", /^[0-9a-f]{12}$/)
    assert.equal(results[0], results[1])
    assert.ok(!(results[0] ?? "").includes(id))
    assert.notEqual(results[0], results[2])
})

test("scrubSessionIds replaces multiple, repeated, and punctuated session ids with references", () => {
    // Arrange
    const text = "first ses_alpha failed; retry ses_beta-1, then ses_alpha (and ses_gamma_2)."

    // Act
    const scrubbed = scrubSessionIds(text)

    // Assert
    const alpha = sessionRef("ses_alpha")
    assert.equal(
        scrubbed,
        `first ${alpha} failed; retry ${sessionRef("ses_beta-1")}, then ${alpha} (and ${sessionRef("ses_gamma_2")}).`,
    )
})

test("scrubSessionIds leaves other text unchanged", () => {
    // Arrange
    const text = "plain text xses_not_a_token SESSION ses_ and symbols [] {}"

    // Act
    const scrubbed = scrubSessionIds(text)

    // Assert
    assert.equal(scrubbed, text)
})

test("a parentless refusal for an empty session id logs the message unchanged", async () => {
    // Arrange
    const fixture = loopSessionFixture({}, (input) => ({ id: "", agent: input.agent, title: input.title }))

    // Act
    const error = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps).then(
        () => undefined,
        (reason: unknown) => reason,
    )

    // Assert
    assert.ok(error instanceof Error)
    assert.ok(fixture.calls.includes(`error:[oc-fleet] ${error.message}`))
})

// Collaboration tests: the engine-owned single-owner lease keeps two loop
// sessions from running at once. The lease fake has the engine's
// compare-and-swap semantics; session creation is gated so callers overlap.
function gatedCreate() {
    let open: () => void = () => undefined
    const gate = new Promise<void>((resolve) => {
        open = resolve
    })
    return { gate, open }
}

test("two concurrent ticks create exactly one loop session", async () => {
    // Arrange
    const { gate, open } = gatedCreate()
    const fixture = loopSessionFixture({
        createSession: async (input) => {
            fixture.calls.push(`create:${input.parentID}`)
            await gate
            return { id: "ses_created", parentID: input.parentID, agent: input.agent, title: input.title }
        },
    })

    // Act
    const first = ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)
    const second = ensureLoopSession(LOOP_ROOT, undefined, fixture.deps).then(
        () => undefined,
        (reason: unknown) => reason,
    )
    const rejected = await second
    open()
    const sessionID = await first

    // Assert
    assert.equal(sessionID, "ses_created")
    assert.ok(rejected instanceof LoopLeaseHeldError)
    assert.equal(fixture.calls.filter((call) => call.startsWith("create:")).length, 1)
})

test("a held lease blocks session creation entirely", async () => {
    // Arrange
    const fixture = loopSessionFixture({ lease: { acquire: async () => undefined } })

    // Act
    const error = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps).then(
        () => undefined,
        (reason: unknown) => reason,
    )

    // Assert
    assert.ok(error instanceof LoopLeaseHeldError)
    assert.deepEqual(fixture.created, [])
})

test("the lease is released when session creation fails", async () => {
    // Arrange
    const fixture = loopSessionFixture({
        createSession: async () => {
            throw new Error("host refused")
        },
    })

    // Act
    await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps).catch(() => undefined)

    // Assert
    assert.equal(fixture.lease.holder, undefined)
    assert.equal(fixture.lease.released, 1)
})

test("a stale release never clears a successor's lease", async () => {
    // Arrange
    const lease = leaseFixture()
    const stale = await lease.port.acquire(LOOP_ROOT)
    lease.state.holder = undefined
    const successor = await lease.port.acquire(LOOP_ROOT)

    // Act
    await stale?.release()

    // Assert
    assert.ok(successor)
    assert.notEqual(lease.state.holder, undefined)
})

test("model recovery reports busy and creates nothing while the lease is held", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({ lease: { acquire: async () => undefined } })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.action, "busy")
    assert.deepEqual(fixture.created, [])
})

test("a restart reports busy and creates nothing while the lease is held", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({ lease: { acquire: async () => undefined } })

    // Act
    const result = await restartLoopSession(LOOP_ROOT, undefined, undefined, {
        ...fixture.deps,
        planRestart: async () => ({ action: "needs_session" }),
        candidates: candidateStore().port,
    })

    // Assert
    assert.equal(result.action, "busy")
    assert.deepEqual(fixture.created, [])
})

// Retire-first ordering: the old loop session is archived under the lease
// before any replacement is created, so a failed retirement can never leave
// two live loop sessions. Test kind: collaboration (fake host ports).
function restartDeps(
    fixture: ReturnType<typeof modelRecoveryFixture>,
    candidates: LoopCandidatePort = candidateStore().port,
) {
    return { ...fixture.deps, candidates, planRestart: async () => ({ action: "needs_session" as const }) }
}

// In-memory double of the engine lifecycle record: a generation-fenced clear
// that replies stale when the caller's generation is not the live one.
function candidateStore(initial: { candidate?: string | null; placement?: string | null; generation?: number } = {}) {
    const state = {
        candidate: initial.candidate ?? null,
        placement: initial.placement ?? null,
        generation: initial.generation ?? 1,
    }
    const clears: number[] = []
    const hooks: { beforeClear?: () => void; readFails?: boolean } = {}
    const port: LoopCandidatePort = {
        readCandidate: async () => {
            if (hooks.readFails) throw new Error("engine unavailable")
            return {
                candidate: state.candidate,
                placement: state.placement,
                generation: state.generation,
            }
        },
        clearCandidate: async (_projectRoot, generation): Promise<LoopCandidateClearReply> => {
            clears.push(generation)
            hooks.beforeClear?.()
            if (generation !== state.generation) return { action: "stale", generation: state.generation }
            if (!state.candidate) return { action: "none", generation: state.generation }
            state.candidate = null
            state.generation += 1
            return { action: "cleared", generation: state.generation }
        },
    }
    return { state, clears, hooks, port }
}

// Create as the fenced create does: the candidate is recorded before the host reply is used.
function recordingCreate(fixture: ReturnType<typeof modelRecoveryFixture>, store: ReturnType<typeof candidateStore>) {
    const create = fixture.deps.createSession
    return async (input: LoopSessionCreateInput, projectRoot: string, owner: string) => {
        const created = await create(input, projectRoot, owner)
        store.state.candidate = created.id
        store.state.generation += 1
        return created
    }
}

function settleDeps(
    store: ReturnType<typeof candidateStore>,
    overrides: { tracked?: string; sessions?: string[]; archive?: (id: string) => Promise<void> } = {},
) {
    const calls: string[] = []
    const sessions = new Set(overrides.sessions ?? [])
    return {
        calls,
        deps: {
            candidates: store.port,
            liveSession: () => overrides.tracked,
            readSessionKey: async () => undefined,
            sessionInfo: async (id: string) =>
                sessions.has(id) || id === overrides.tracked
                    ? { id, parentID: "ses_parent", location: { directory: LOOP_ROOT } }
                    : undefined,
            archiveSession:
                overrides.archive ??
                (async (id: string) => {
                    calls.push(`archive:${id}`)
                }),
            logError: (message: string) => {
                calls.push(`error:${message}`)
            },
        },
    }
}

test("a restart retires the old session before creating the replacement", async () => {
    // Arrange
    const fixture = modelRecoveryFixture()

    // Act
    await restartLoopSession(LOOP_ROOT, undefined, undefined, restartDeps(fixture))

    // Assert
    assert.ok(fixture.calls.indexOf("retire:ses_loop") >= 0)
    assert.ok(fixture.calls.indexOf("retire:ses_loop") < fixture.calls.indexOf("create:ses_parent"))
    assert.deepEqual(fixture.createOwners, ["owner-1"])
})

test("a restart whose retirement fails creates nothing and keeps the old session", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        retireSession: async () => {
            throw new Error("archive denied")
        },
    })

    // Act
    const result = await restartLoopSession(LOOP_ROOT, undefined, undefined, restartDeps(fixture))

    // Assert
    assert.equal(result.ok, false)
    assert.equal(result.retirement_failed, true)
    assert.deepEqual(fixture.created, [])
})

test("model recovery retires the old session before creating the replacement", async () => {
    // Arrange
    const fixture = modelRecoveryFixture()

    // Act
    await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.ok(fixture.calls.indexOf("retire:ses_loop") >= 0)
    assert.ok(fixture.calls.indexOf("retire:ses_loop") < fixture.calls.indexOf("create:ses_parent"))
    assert.deepEqual(fixture.createOwners, ["owner-1"])
})

test("model recovery whose retirement fails creates nothing", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        retireSession: async () => {
            throw new Error("archive denied")
        },
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.retirement_failed, true)
    assert.deepEqual(fixture.created, [])
})

test("a rotation retires the exhausted session under the lease before creating the next", async () => {
    // Arrange
    const fixture = loopSessionFixture()

    // Act
    await rotateLoopSession(LOOP_ROOT, undefined, async () => void fixture.calls.push("retire:ses_old"), fixture.deps)

    // Assert
    assert.ok(fixture.calls.indexOf("retire:ses_old") < fixture.calls.indexOf("create:ses_parent"))
    assert.deepEqual(fixture.createOwners, ["owner-1"])
    assert.equal(fixture.lease.holder, undefined)
})

test("a rotation does not retire anything while another operation holds the lease", async () => {
    // Arrange
    const fixture = loopSessionFixture({ lease: { acquire: async () => undefined } })

    // Act
    const error = await rotateLoopSession(
        LOOP_ROOT,
        undefined,
        async () => void fixture.calls.push("retire:ses_old"),
        fixture.deps,
    ).catch((reason: unknown) => reason)

    // Assert
    assert.ok(error instanceof LoopLeaseHeldError)
    assert.deepEqual(fixture.calls, [])
})

test("a tick that overlaps a lease holder reuses the live session without touching it", async () => {
    // Arrange
    const fixture = loopSessionFixture({ lease: { acquire: async () => undefined } })
    fixture.live.set(LOOP_ROOT, "ses_live")
    fixture.track("ses_live", { parentID: "ses_parent", location: { directory: LOOP_ROOT } })

    // Act
    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(sessionID, "ses_live")
    assert.deepEqual(fixture.calls, [])
})

// Recovery after the old loop was retired: no replacement may be left live
// unless it is tracked, and the next tick starts a loop when none is live.
test("recovery reports no live loop when the replacement cannot be created after retirement", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        createSession: async () => {
            throw new Error("agent is unavailable")
        },
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.ok, false)
    assert.equal(result.action, "failed")
    assert.equal(result.error, "agent is unavailable")
    assert.match(result.next_step, /no replacement is live/)
})

test("recovery archives a parentless replacement after retiring the old loop", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        createSession: async (input) => ({ id: "ses_new", agent: input.agent, title: input.title }),
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.action, "failed")
    assert.match(result.error ?? "", /without a parent/)
    assert.ok(fixture.calls.includes("archive:ses_new"))
    assert.ok(!fixture.calls.includes("remember:ses_new"))
    assert.ok(fixture.calls.some((call) => call.startsWith("error:") && !call.includes("ses_new")))
})

test("recovery archives a replacement whose tracking write fails", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        rememberSession: async () => {
            throw new Error("storage unavailable")
        },
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.action, "failed")
    assert.equal(result.tracking_failed, true)
    assert.match(result.error ?? "", /storage unavailable/)
    assert.ok(fixture.calls.includes("archive:ses_new"))
})

test("recovery keeps a live replacement tracked when archiving it fails after a tracking failure", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        rememberAppliedModel: async () => {
            throw new Error("marker storage unavailable")
        },
        archiveSession: async () => {
            throw new Error("archive denied")
        },
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.action, "recreated")
    assert.equal(result.tracking_failed, true)
    assert.equal(result.session, "ses_new")
    assert.match(result.error ?? "", /archive denied/)
    assert.match(result.next_step, /Archive session ses_new manually/)
})

// Candidate decision table. Test kind: state-based unit with in-memory ports.
test("settling finds no candidate and writes nothing", async () => {
    // Arrange
    const store = candidateStore()
    const { deps, calls } = settleDeps(store)

    // Act
    const outcome = await settleLoopCandidate(LOOP_ROOT, deps)

    // Assert
    assert.deepEqual(outcome, { action: "none" })
    assert.deepEqual([store.clears, calls], [[], []])
})

test("settling archives an untracked candidate and clears it only after the archive", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_cand" })
    const { deps, calls } = settleDeps(store, { sessions: ["ses_cand"] })

    // Act
    const outcome = await settleLoopCandidate(LOOP_ROOT, deps)

    // Assert
    assert.deepEqual(outcome, { action: "archived", candidate: "ses_cand" })
    assert.deepEqual(calls, ["archive:ses_cand"])
    assert.equal(store.state.candidate, null)
})

test("settling clears a candidate whose session no longer exists without archiving", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_gone" })
    const { deps, calls } = settleDeps(store)

    // Act
    const outcome = await settleLoopCandidate(LOOP_ROOT, deps)

    // Assert
    assert.equal(outcome.action, "archived")
    assert.deepEqual(calls, [])
    assert.equal(store.state.candidate, null)
})

test("settling commits a candidate that is the tracked loop session without archiving it", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_live" })
    const { deps, calls } = settleDeps(store, { tracked: "ses_live" })

    // Act
    const outcome = await settleLoopCandidate(LOOP_ROOT, deps)

    // Assert
    assert.deepEqual(outcome, { action: "committed", candidate: "ses_live" })
    assert.deepEqual(calls, [])
    assert.equal(store.state.candidate, null)
})

test("settling commits a candidate that is the engine placement without archiving it", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_placed", placement: "ses_placed" })
    const { deps, calls } = settleDeps(store, { sessions: ["ses_placed"] })

    // Act
    const outcome = await settleLoopCandidate(LOOP_ROOT, deps)

    // Assert
    assert.deepEqual(outcome, { action: "committed", candidate: "ses_placed" })
    assert.deepEqual(calls, [])
    assert.equal(store.state.candidate, null)
    assert.equal(store.state.placement, "ses_placed")
})

test("settling archives a candidate that is not the engine placement", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_cand", placement: "ses_live" })
    const { deps, calls } = settleDeps(store, { sessions: ["ses_cand"] })

    // Act
    const outcome = await settleLoopCandidate(LOOP_ROOT, deps)

    // Assert
    assert.deepEqual(outcome, { action: "archived", candidate: "ses_cand" })
    assert.deepEqual(calls, ["archive:ses_cand"])
    assert.equal(store.state.candidate, null)
    assert.equal(store.state.placement, "ses_live")
})

test("settling keeps the candidate and does not clear when the archive fails", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_cand" })
    const { deps, calls } = settleDeps(store, {
        sessions: ["ses_cand"],
        archive: async () => {
            throw new Error("archive denied")
        },
    })

    // Act
    const outcome = await settleLoopCandidate(LOOP_ROOT, deps)

    // Assert
    assert.equal(outcome.action, "retained")
    assert.match(outcome.error ?? "", /archive denied/)
    assert.equal(store.state.candidate, "ses_cand")
    assert.deepEqual(store.clears, [])
    assert.ok(calls.some((call) => call.startsWith("error:") && !call.includes("ses_cand")))
})

test("settling reports a retained record when the candidate cannot be read", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_cand" })
    store.hooks.readFails = true
    const { deps, calls } = settleDeps(store)

    // Act
    const outcome = await settleLoopCandidate(LOOP_ROOT, deps)

    // Assert
    assert.deepEqual([outcome.action, outcome.candidate], ["retained", undefined])
    assert.ok(calls.some((call) => call.includes("record is still pending cleanup")))
})

test("a stale clear is re-read once and retried at the new generation", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_cand", generation: 3 })
    let bumped = false
    store.hooks.beforeClear = () => {
        if (!bumped) {
            bumped = true
            store.state.generation += 1
        }
    }
    const { deps } = settleDeps(store)

    // Act
    const result = await clearLoopCandidate(LOOP_ROOT, "ses_cand", deps)

    // Assert
    assert.equal(result, "cleared")
    assert.deepEqual(store.clears, [3, 4])
})

test("a clear that stays stale is never forced and the candidate is kept", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_cand", generation: 3 })
    store.hooks.beforeClear = () => {
        store.state.generation += 1
    }
    const { deps } = settleDeps(store, { sessions: ["ses_cand"] })

    // Act
    const outcome = await settleLoopCandidate(LOOP_ROOT, deps)

    // Assert
    assert.deepEqual(outcome, { action: "stale", candidate: "ses_cand" })
    assert.equal(store.state.candidate, "ses_cand")
    assert.equal(store.clears.length, 2)
})

test("a clear leaves a newer candidate alone after a stale reply", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_cand", generation: 3 })
    store.hooks.beforeClear = () => {
        store.state.candidate = "ses_newer"
        store.state.generation += 1
    }
    const { deps } = settleDeps(store)

    // Act
    const result = await clearLoopCandidate(LOOP_ROOT, "ses_cand", deps)

    // Assert
    assert.equal(result, "none")
    assert.equal(store.state.candidate, "ses_newer")
})

test("a clear reports none when the engine finds nothing to clear", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_cand" })
    store.port.clearCandidate = async () => ({ action: "none", generation: 1 })
    const { deps } = settleDeps(store)

    // Act
    const result = await clearLoopCandidate(LOOP_ROOT, "ses_cand", deps)

    // Assert
    assert.equal(result, "none")
})

test("settling under the lease reports busy and touches nothing while the lease is held", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_cand" })
    const { deps, calls } = settleDeps(store, { sessions: ["ses_cand"] })

    // Act
    const outcome = await settleLoopCandidateLeased(LOOP_ROOT, { ...deps, lease: { acquire: async () => undefined } })

    // Assert
    assert.equal(outcome.action, "busy")
    assert.deepEqual(calls, [])
    assert.equal(store.state.candidate, "ses_cand")
})

test("settling under the lease archives the candidate and releases the lease", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_cand" })
    const { deps, calls } = settleDeps(store, { sessions: ["ses_cand"] })
    const lease = leaseFixture()

    // Act
    const outcome = await settleLoopCandidateLeased(LOOP_ROOT, { ...deps, lease: lease.port })

    // Assert
    assert.equal(outcome.action, "archived")
    assert.deepEqual(calls, ["archive:ses_cand"])
    assert.equal(lease.state.holder, undefined)
})

// Restart staging and rollback. Test kind: collaboration (in-memory lifecycle and host doubles).
test("a restart that commits the replacement clears the candidate", async () => {
    // Arrange
    const store = candidateStore()
    const fixture = modelRecoveryFixture()
    fixture.deps.createSession = recordingCreate(fixture, store)

    // Act
    const result = await restartLoopSession(LOOP_ROOT, undefined, undefined, restartDeps(fixture, store.port))

    // Assert
    assert.equal(result.action, "restarted")
    assert.equal(store.state.candidate, null)
    assert.equal(store.clears.length, 1)
})

test("a restart whose commit cannot clear the candidate still restarts and logs the failure", async () => {
    // Arrange
    const store = candidateStore()
    const fixture = modelRecoveryFixture()
    fixture.deps.createSession = recordingCreate(fixture, store)
    store.port.clearCandidate = async () => {
        throw new Error("engine unavailable")
    }

    // Act
    const result = await restartLoopSession(LOOP_ROOT, undefined, undefined, restartDeps(fixture, store.port))

    // Assert
    assert.equal(result.action, "restarted")
    assert.equal(store.state.candidate, "ses_new")
    assert.ok(fixture.calls.some((call) => call.startsWith("error:") && call.includes("could not clear")))
})

test("a restart whose staging fails and rollback archive succeeds clears the candidate", async () => {
    // Arrange
    const store = candidateStore()
    const fixture = modelRecoveryFixture({
        rememberSession: async () => {
            throw new Error("storage unavailable")
        },
    })
    fixture.deps.createSession = recordingCreate(fixture, store)

    // Act
    const result = await restartLoopSession(LOOP_ROOT, undefined, undefined, restartDeps(fixture, store.port))

    // Assert
    assert.equal(result.action, "failed")
    assert.ok(fixture.calls.includes("archive:ses_new"))
    assert.equal(store.state.candidate, null)
})

test("a restart whose staging and rollback archive both fail keeps the candidate persisted", async () => {
    // Arrange
    const store = candidateStore()
    const fixture = modelRecoveryFixture({
        rememberSession: async () => {
            throw new Error("storage unavailable")
        },
        archiveSession: async () => {
            throw new Error("archive denied")
        },
    })
    fixture.deps.createSession = recordingCreate(fixture, store)

    // Act
    const result = await restartLoopSession(LOOP_ROOT, undefined, undefined, restartDeps(fixture, store.port))

    // Assert
    assert.equal(result.action, "failed")
    assert.equal(result.session, "ses_new")
    assert.equal(store.state.candidate, "ses_new")
    assert.deepEqual(store.clears, [])
})

test("a restart that archives a parentless replacement clears the candidate", async () => {
    // Arrange
    const store = candidateStore()
    const fixture = modelRecoveryFixture()
    fixture.deps.createSession = recordingCreate(fixture, store)
    const create = fixture.deps.createSession
    fixture.deps.createSession = async (input, projectRoot, owner) => ({
        ...(await create(input, projectRoot, owner)),
        parentID: undefined,
    })

    // Act
    const result = await restartLoopSession(LOOP_ROOT, undefined, undefined, restartDeps(fixture, store.port))

    // Assert
    assert.equal(result.action, "failed")
    assert.equal(store.state.candidate, null)
})

test("a restart whose parentless replacement cannot be archived keeps the candidate", async () => {
    // Arrange
    const store = candidateStore()
    const fixture = modelRecoveryFixture({
        archiveSession: async () => {
            throw new Error("archive denied")
        },
    })
    const create = recordingCreate(fixture, store)
    fixture.deps.createSession = async (input, projectRoot, owner) => ({
        ...(await create(input, projectRoot, owner)),
        parentID: undefined,
    })

    // Act
    const result = await restartLoopSession(LOOP_ROOT, undefined, undefined, restartDeps(fixture, store.port))

    // Assert
    assert.equal(result.action, "failed")
    assert.equal(store.state.candidate, "ses_new")
})

test("a restart settles a retained candidate before it retires the old session", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_old_cand" })
    const fixture = modelRecoveryFixture()
    const info = fixture.deps.sessionInfo
    fixture.deps.sessionInfo = async (id) =>
        id === "ses_old_cand" ? { id, parentID: "ses_parent", location: { directory: LOOP_ROOT } } : info(id)

    // Act
    await restartLoopSession(LOOP_ROOT, undefined, undefined, restartDeps(fixture, store.port))

    // Assert
    assert.ok(fixture.calls.indexOf("archive:ses_old_cand") >= 0)
    assert.ok(fixture.calls.indexOf("archive:ses_old_cand") < fixture.calls.indexOf("retire:ses_loop"))
})

test("a restart leaves the old session usable while a retained candidate cannot be archived", async () => {
    // Arrange
    const store = candidateStore({ candidate: "ses_old_cand" })
    const fixture = modelRecoveryFixture({
        archiveSession: async () => {
            throw new Error("archive denied")
        },
    })
    const info = fixture.deps.sessionInfo
    fixture.deps.sessionInfo = async (id) =>
        id === "ses_old_cand" ? { id, parentID: "ses_parent", location: { directory: LOOP_ROOT } } : info(id)

    // Act
    const result = await restartLoopSession(LOOP_ROOT, undefined, undefined, restartDeps(fixture, store.port))

    // Assert
    assert.equal(result.action, "failed")
    assert.match(result.error ?? "", /still pending cleanup/)
    assert.ok(!fixture.calls.includes("retire:ses_loop"))
    assert.deepEqual(fixture.created, [])
})

test("a restart refuses to continue when the retained candidate record cannot be read", async () => {
    // Arrange
    const store = candidateStore()
    store.hooks.readFails = true
    const fixture = modelRecoveryFixture()

    // Act
    const result = await restartLoopSession(LOOP_ROOT, undefined, undefined, restartDeps(fixture, store.port))

    // Assert
    assert.equal(result.action, "failed")
    assert.match(result.error ?? "", /record from an earlier restart/)
    assert.deepEqual(fixture.created, [])
})

// ---- quota stop journal -------------------------------------------------

// Fake engine with the journal's semantics: record and ack are generation
// compare-and-swap, ack of an unknown id is the idempotent "none", and the
// lifecycle fence and place commands each advance the generation (fence also
// clears a matching placement). Contract cases below pin the same replies the
// C# engine tests assert.
function quotaJournalFixture(initial?: QuotaStopIntent) {
    const state = {
        generation: initial ? 1 : 0,
        intent: initial,
        ids: 0,
        calls: [] as string[],
        ackFailures: 0,
        loseAckReply: false,
        readFails: false,
        recordFails: false,
        placement: undefined as string | undefined,
        fenced: new Set<string>(),
    }
    const port: QuotaStopPort = {
        newId: () => `stop_${++state.ids}`,
        read: async () => {
            state.calls.push("read")
            if (state.readFails) throw new Error("engine down")
            return { generation: state.generation, intent: state.intent }
        },
        record: async (_root, input) => {
            state.calls.push(`record:${input.id}:${input.session}`)
            if (state.recordFails) throw new Error("engine down")
            if (input.generation !== state.generation) return { action: "stale" }
            if (state.intent) return { action: "pending" }
            state.intent = { id: input.id, session: input.session }
            state.generation += 1
            return { action: "recorded" }
        },
        ack: async (_root, input) => {
            state.calls.push(`ack:${input.id}`)
            if (state.ackFailures > 0) {
                state.ackFailures -= 1
                throw new Error("engine down")
            }
            if (input.generation !== state.generation) return { action: "stale" }
            if (state.intent?.id !== input.id) return { action: "none" }
            state.intent = undefined
            state.generation += 1
            if (state.loseAckReply) throw new Error("reply lost")
            return { action: "acked" }
        },
    }
    const fence = (sessionID: string) => {
        if (state.fenced.has(sessionID)) return
        state.fenced.add(sessionID)
        if (state.placement === sessionID) state.placement = undefined
        state.generation += 1
    }
    const place = (sessionID: string) => {
        state.placement = sessionID
        state.generation += 1
    }
    return { port, state, fence, place }
}

// The fake engine reports no placement until a test places one, as a fresh
// lifecycle does.
function quotaStopFixture(initial?: QuotaStopIntent, liveSession: string | null = "ses_stale") {
    const journal = quotaJournalFixture(initial)
    const lease = leaseFixture()
    const sessions = new Map<string, LoopSessionInfo>()
    const host: { live: string | undefined; retired: string[]; retireFails: boolean; lookupFails: boolean } = {
        live: liveSession ?? undefined,
        retired: [],
        retireFails: false,
        lookupFails: false,
    }
    const track = (sessionID: string, directory = LOOP_ROOT) => {
        sessions.set(sessionID, { id: sessionID, parentID: "ses_parent", location: { directory } })
    }
    if (host.live) track(host.live)
    const deps: QuotaStopDeps = {
        lease: lease.port,
        quotaStop: journal.port,
        liveSession: () => host.live,
        readSessionKey: async () => undefined,
        sessionInfo: async (sessionID) => sessions.get(sessionID),
        targetSession: async (sessionID) => {
            if (host.lookupFails) throw new Error("host down")
            return sessions.get(sessionID)
        },
        retireSession: async (_root, sessionID) => {
            journal.state.calls.push(`retire:${sessionID}`)
            journal.fence(sessionID)
            if (host.retireFails) throw new Error("archive denied")
            host.retired.push(sessionID)
            sessions.delete(sessionID)
            if (host.live === sessionID) host.live = undefined
        },
        logError: (message) => {
            journal.state.calls.push(`error:${message}`)
        },
    }
    return { deps, journal: journal.state, host, sessions, track, place: journal.place, lease: lease.state }
}

// Test kind: collaboration test (call order on recording ports). The fake
// engine advances the generation on retirement, so the acknowledgement only
// succeeds at the generation read after the fence.
test("the quota stop is journaled before the host session is retired", async () => {
    // Arrange
    const fixture = quotaStopFixture()

    // Act
    const result = await deliverQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "retired")
    assert.deepEqual(fixture.journal.calls, [
        "read",
        "record:stop_1:ses_stale",
        "read",
        "retire:ses_stale",
        "read",
        "ack:stop_1",
    ])
    assert.equal(fixture.journal.intent, undefined)
})

// Test kind: contract test with a fake host and fake engine.
test("an engine outage on the first acknowledgement leaves the quota stop pending", async () => {
    // Arrange
    const fixture = quotaStopFixture()
    fixture.journal.ackFailures = 1

    // Act
    const result = await deliverQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "ack_pending")
    assert.deepEqual(fixture.host.retired, ["ses_stale"])
    assert.deepEqual(fixture.journal.intent, { id: "stop_1", session: "ses_stale" })
})

// Test kind: contract test with a fake host and fake engine. The seeded state is
// what an acknowledgement outage leaves behind: pending intent, stale session
// gone, and the replacement tracked and placed.
test("a replay after an acknowledgement outage clears the intent and never retires the replacement", async () => {
    // Arrange
    const fixture = quotaStopFixture({ id: "stop_1", session: "ses_stale" }, "ses_replacement")
    fixture.place("ses_replacement")

    // Act
    const result = await replayQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "dropped")
    assert.deepEqual(fixture.host.retired, [])
    assert.deepEqual(fixture.sessions.has("ses_replacement"), true)
    assert.equal(fixture.journal.placement, "ses_replacement")
    assert.equal(fixture.journal.intent, undefined)
})

// Test kind: contract test with a fake host and fake engine.
test("a lost reply to the first acknowledgement is reported as pending", async () => {
    // Arrange
    const fixture = quotaStopFixture()
    fixture.journal.loseAckReply = true

    // Act
    const result = await deliverQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "ack_pending")
    assert.deepEqual(fixture.host.retired, ["ses_stale"])
})

// Test kind: contract test with a fake host and fake engine. The seeded state is
// what a lost reply leaves behind: the engine already cleared the intent.
test("a replay after a lost acknowledgement reply does nothing to the host", async () => {
    // Arrange
    const fixture = quotaStopFixture(undefined, "ses_replacement")

    // Act
    const result = await replayQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "none")
    assert.deepEqual(fixture.host.retired, [])
})

// Test kind: contract test with a fake host and fake engine. The stale session
// is retired even while the engine placement names a different, live replacement.
test("a replay retires the named stale session once and leaves the placed replacement", async () => {
    // Arrange
    const fixture = quotaStopFixture({ id: "stop_1", session: "ses_stale" }, "ses_replacement")
    fixture.track("ses_stale")
    fixture.place("ses_replacement")

    // Act
    const result = await replayQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "retired")
    assert.deepEqual(fixture.host.retired, ["ses_stale"])
    assert.equal(fixture.sessions.has("ses_replacement"), true)
    assert.equal(fixture.journal.placement, "ses_replacement")
    assert.equal(fixture.journal.intent, undefined)
})

// Test kind: collaboration test (the re-read settles an intent another path cleared).
test("a replay does not acknowledge an intent cleared while the session was retired", async () => {
    // Arrange
    const fixture = quotaStopFixture({ id: "stop_1", session: "ses_stale" })
    const read = fixture.deps.quotaStop.read
    let reads = 0
    fixture.deps.quotaStop.read = async (root) => {
        const view = await read(root)
        reads += 1
        return reads === 1 ? view : { ...view, intent: undefined }
    }

    // Act
    const result = await replayQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "retired")
    assert.deepEqual(fixture.host.retired, ["ses_stale"])
    assert.equal(
        fixture.journal.calls.some((call) => call.startsWith("ack:")),
        false,
    )
})

// Test kind: contract test with a fake host and fake engine.
test("a replay never retires a session of another project", async () => {
    // Arrange
    const fixture = quotaStopFixture({ id: "stop_1", session: "ses_stale" })
    fixture.track("ses_stale", "/elsewhere")

    // Act
    const result = await replayQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "dropped")
    assert.deepEqual(fixture.host.retired, [])
    assert.equal(fixture.journal.intent, undefined)
})

// Test kind: collaboration test (a failed lookup must not reach the acknowledgement).
test("a replay whose session lookup fails keeps the intent pending", async () => {
    // Arrange
    const fixture = quotaStopFixture({ id: "stop_1", session: "ses_stale" })
    fixture.host.lookupFails = true

    // Act
    const result = await replayQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "lookup_failed")
    assert.deepEqual(fixture.journal.calls, ["read"])
})

test("a failed host retirement keeps the intent pending", async () => {
    // Arrange
    const fixture = quotaStopFixture({ id: "stop_1", session: "ses_stale" })
    fixture.host.retireFails = true

    // Act
    const result = await replayQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "retire_failed")
    assert.match(result.error ?? "", /archive denied/)
    assert.deepEqual(fixture.journal.intent, { id: "stop_1", session: "ses_stale" })
})

test("a stale acknowledgement leaves the intent pending for the next replay", async () => {
    // Arrange
    const fixture = quotaStopFixture({ id: "stop_1", session: "ses_stale" })
    const read = fixture.deps.quotaStop.read
    fixture.deps.quotaStop.read = async (root) => {
        const view = await read(root)
        return { ...view, generation: view.generation - 1 }
    }

    // Act
    const result = await replayQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "ack_pending")
    assert.deepEqual(fixture.journal.intent, { id: "stop_1", session: "ses_stale" })
})

test("a replay over an unreadable journal reports unavailable and touches no host session", async () => {
    // Arrange
    const fixture = quotaStopFixture()
    fixture.journal.readFails = true

    // Act
    const replay = await replayQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(replay.action, "journal_unavailable")
    assert.deepEqual(fixture.host.retired, [])
})

test("a delivery over an unreadable journal reports unavailable and touches no host session", async () => {
    // Arrange
    const fixture = quotaStopFixture()
    fixture.journal.readFails = true

    // Act
    const delivery = await deliverQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(delivery.action, "journal_unavailable")
    assert.deepEqual(fixture.host.retired, [])
})

test("a journal write outage delivers nothing to the host", async () => {
    // Arrange
    const fixture = quotaStopFixture()
    fixture.journal.recordFails = true

    // Act
    const result = await deliverQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "journal_unavailable")
    assert.deepEqual(fixture.host.retired, [])
})

test("a refused journal write delivers nothing to the host", async () => {
    // Arrange
    const fixture = quotaStopFixture()
    const record = fixture.deps.quotaStop.record
    fixture.deps.quotaStop.record = async (root, input) => record(root, { ...input, generation: 99 })

    // Act
    const result = await deliverQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "journal_unavailable")
    assert.deepEqual(fixture.host.retired, [])
})

test("delivering with no live loop session records nothing", async () => {
    // Arrange
    const fixture = quotaStopFixture(undefined, null)

    // Act
    const result = await deliverQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "none")
    assert.equal(fixture.journal.intent, undefined)
})

test("delivering while an intent is pending replays it instead of recording a second", async () => {
    // Arrange
    const fixture = quotaStopFixture({ id: "stop_old", session: "ses_stale" })

    // Act
    const result = await deliverQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.id, "stop_old")
    assert.equal(
        fixture.journal.calls.some((call) => call.startsWith("record:")),
        false,
    )
})

test("a replay with nothing journaled does nothing", async () => {
    // Arrange
    const fixture = quotaStopFixture()

    // Act
    const result = await replayQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(result.action, "none")
    assert.deepEqual(fixture.host.retired, [])
})

test("a quota stop replay reports busy while another operation holds the lease", async () => {
    // Arrange
    const fixture = quotaStopFixture({ id: "stop_1", session: "ses_stale" })
    await fixture.deps.lease.acquire(LOOP_ROOT)

    // Act
    const replay = await replayQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(replay.action, "busy")
    assert.deepEqual(fixture.host.retired, [])
})

test("a quota stop delivery reports busy while another operation holds the lease", async () => {
    // Arrange
    const fixture = quotaStopFixture({ id: "stop_1", session: "ses_stale" })
    await fixture.deps.lease.acquire(LOOP_ROOT)

    // Act
    const delivery = await deliverQuotaStop(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(delivery.action, "busy")
    assert.deepEqual(fixture.host.retired, [])
})

// Test kind: collaboration test (start path drives the replay).
test("ensureLoopSession replays a journaled quota stop before choosing a session", async () => {
    // Arrange
    const stop = quotaStopFixture({ id: "stop_1", session: "ses_live" }, "ses_live")
    const fixture = loopSessionFixture({
        quotaStop: stop.deps.quotaStop,
        retireSession: async (_root, sessionID) => {
            stop.journal.calls.push(`retire:${sessionID}`)
            fixture.live.delete(LOOP_ROOT)
            fixture.infos.delete(sessionID)
        },
    })
    fixture.live.set(LOOP_ROOT, "ses_live")
    fixture.track("ses_live", { parentID: "ses_parent", location: { directory: LOOP_ROOT } })

    // Act
    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(sessionID, "ses_created")
    assert.deepEqual(
        stop.journal.calls.filter((call) => call.startsWith("retire:")),
        ["retire:ses_live"],
    )
    assert.equal(stop.journal.intent, undefined)
})

test("a start-path replay that stays pending is logged and does not abort the start", async () => {
    // Arrange
    const stop = quotaStopFixture({ id: "stop_1", session: "ses_live" })
    stop.journal.readFails = true
    const fixture = loopSessionFixture({ quotaStop: stop.deps.quotaStop })
    fixture.live.set(LOOP_ROOT, "ses_other")
    fixture.track("ses_other", { parentID: "ses_parent", location: { directory: LOOP_ROOT } })

    // Act
    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(sessionID, "ses_other")
    assert.ok(
        fixture.calls.some((call) =>
            call.startsWith("error:[oc-fleet] quota stop replay journal_unavailable: engine down"),
        ),
    )
})

test("a start-path replay without an error detail is logged by action", async () => {
    // Arrange
    const stop = quotaStopFixture({ id: "stop_1", session: "ses_live" }, "ses_live")
    const fixture = loopSessionFixture({ quotaStop: stop.deps.quotaStop })
    fixture.live.set(LOOP_ROOT, "ses_live")
    fixture.track("ses_live", { parentID: "ses_parent", location: { directory: LOOP_ROOT } })
    fixture.deps.quotaStop!.ack = async () => ({ action: "stale" })

    // Act
    await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.ok(fixture.calls.includes("error:[oc-fleet] quota stop replay ack_pending"))
})

// Test kind: collaboration test (restart settles the moot intent).
test("a restart that retires the stale session acknowledges its journaled intent", async () => {
    // Arrange
    const fixture = modelRecoveryFixture()
    const journal = quotaJournalFixture({ id: "stop_1", session: "ses_loop" })

    // Act
    await restartLoopSession(LOOP_ROOT, undefined, undefined, { ...restartDeps(fixture), quotaStop: journal.port })

    // Assert
    assert.equal(journal.state.intent, undefined)
    assert.deepEqual(journal.state.calls, ["read", "ack:stop_1"])
})

test("a restart leaves an intent journaled for another session", async () => {
    // Arrange
    const other = quotaJournalFixture({ id: "stop_1", session: "ses_elsewhere" })
    const fixture = modelRecoveryFixture()

    // Act
    await restartLoopSession(LOOP_ROOT, undefined, undefined, { ...restartDeps(fixture), quotaStop: other.port })

    // Assert
    assert.deepEqual(other.state.intent, { id: "stop_1", session: "ses_elsewhere" })
})

test("a restart survives a journal outage and logs that the settle failed", async () => {
    // Arrange
    const down = quotaJournalFixture()
    down.state.readFails = true
    const fixture = modelRecoveryFixture()

    // Act
    const result = await restartLoopSession(LOOP_ROOT, undefined, undefined, {
        ...restartDeps(fixture),
        quotaStop: down.port,
    })

    // Assert
    assert.equal(result.action, "restarted")
    assert.ok(fixture.calls.some((call) => call.startsWith("error:[oc-fleet] could not settle the quota stop")))
})

// Test kind: contract test for the engine RPC names and shapes the C# engine serves.
function relayedQuotaStopPort() {
    const calls: string[] = []
    const port = createQuotaStopPort(
        (async (method: string, params: Record<string, unknown>, root: string) => {
            calls.push(`${method}:${root}:${JSON.stringify(params)}`)
            return { generation: 3, placement: "ses_a", quota_stop: { id: "stop_1", session: "ses_a" }, action: "ok" }
        }) as never,
        () => "stop_9",
    )
    return { port, calls }
}

// Test kind: contract test over a recording engine relay.
test("the quota stop port projects the read reply from the candidate read", async () => {
    // Arrange
    const { port, calls } = relayedQuotaStopPort()

    // Act
    const view = await port.read(LOOP_ROOT)

    // Assert
    assert.deepEqual(view, { generation: 3, intent: { id: "stop_1", session: "ses_a" } })
    assert.deepEqual(calls, [`loop_candidate_read:/repo:{}`])
})

test("the quota stop port relays the record RPC with the root", async () => {
    // Arrange
    const { port, calls } = relayedQuotaStopPort()

    // Act
    await port.record(LOOP_ROOT, { generation: 3, id: "stop_1", session: "ses_a" })

    // Assert
    assert.deepEqual(calls, [`loop_quota_stop_record:/repo:{"generation":3,"id":"stop_1","session":"ses_a"}`])
})

test("the quota stop port relays the ack RPC with the root", async () => {
    // Arrange
    const { port, calls } = relayedQuotaStopPort()

    // Act
    await port.ack(LOOP_ROOT, { generation: 3, id: "stop_1" })

    // Assert
    assert.deepEqual(calls, [`loop_quota_stop_ack:/repo:{"generation":3,"id":"stop_1"}`])
})

test("the quota stop port hands out the injected ids", () => {
    // Arrange
    const { port } = relayedQuotaStopPort()

    // Act
    const id = port.newId()

    // Assert
    assert.equal(id, "stop_9")
})
