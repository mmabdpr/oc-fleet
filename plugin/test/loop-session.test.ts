import assert from "node:assert/strict"
import test from "node:test"
import {
    AGENT_MODEL_IDS,
    AGENT_MODEL_ROLES,
    LOOP_AGENT,
    LOOP_PARENT_KEY,
    LOOP_SESSION_KEY,
    LOOP_TITLE,
    applyAgentModels,
    compareLoopModel,
    describeLoopModel,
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
    resolveAgentModels,
    sameModel,
    selectLoopParent,
    serializeAppliedModel,
} from "../src/loop-session.ts"
import type {
    AgentModelTarget,
    LoopModelRecoveryDeps,
    LoopModelStatusDeps,
    LoopSessionCreateInput,
    LoopSessionDeps,
    LoopSessionInfo,
    LoopSessionLookupDeps,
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

test("migrates an existing fleet loop session to the dedicated loop agent", async () => {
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

test("never switches the coordinator session named as the loop parent", async () => {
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

test("selects the most recently updated root fleet session as the loop parent", () => {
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

test("skips an untracked legacy fleet loop in favor of a real root fleet session", () => {
    // Legacy loops were created as the fleet agent with the loop title, so the
    // agent filter alone would pick the orphan and never archive it.
    const parent = selectLoopParent([
        { id: "ses_legacy_loop", agent: "fleet", title: LOOP_TITLE, time: { updated: 100 } },
        { id: "ses_root", agent: "fleet", title: "Main fleet chat", time: { updated: 10 } },
    ])

    assert.equal(parent, "ses_root")
})

test("returns no parent when only an untracked legacy fleet loop exists", () => {
    const parent = selectLoopParent([
        { id: "ses_legacy_loop", agent: "fleet", title: LOOP_TITLE, time: { updated: 100 } },
        { id: "ses_loop_child", parentID: "ses_legacy_loop", agent: LOOP_AGENT, time: { updated: 200 } },
    ])

    assert.equal(parent, undefined)
})

test("excludes a tracked loop id from the root coordinator candidates", () => {
    const parent = selectLoopParent(
        [
            { id: "ses_orphan", agent: "fleet", title: "Main fleet chat", time: { updated: 100 } },
            { id: "ses_root", agent: "fleet", title: "Main fleet chat", time: { updated: 10 } },
        ],
        ["ses_orphan"],
    )

    assert.equal(parent, "ses_root")
})

test("prefers a timestamped root fleet session over one without a timestamp", () => {
    const parent = selectLoopParent([
        { id: "ses_untimed", agent: "fleet" },
        { id: "ses_timed", agent: "fleet", time: { updated: 1 } },
    ])

    assert.equal(parent, "ses_timed")
})

test("keeps a timestamped root fleet session over an untimed later candidate", () => {
    const parent = selectLoopParent([
        { id: "ses_timed", agent: "fleet", time: { updated: 10 } },
        { id: "ses_untimed", agent: "fleet" },
    ])

    assert.equal(parent, "ses_timed")
})

test("prefixes loop storage keys with the project root", () => {
    assert.equal(loopSessionKey("/repo"), `${LOOP_SESSION_KEY}:/repo`)
    assert.equal(loopParentKey("/repo"), `${LOOP_PARENT_KEY}:/repo`)
})

test("accepts a live root fleet session in the project as a loop parent", () => {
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

test("accepts a root fleet session when the parent scope is omitted", () => {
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

test("rejects a legacy fleet loop session by its loop title", () => {
    assert.equal(
        isLoopParentEligible({
            id: "ses_legacy_loop",
            agent: "fleet",
            title: LOOP_TITLE,
            location: { directory: "/repo" },
        }),
        false,
    )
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

test("uses the root coordinator for a background tick with no explicit parent", () => {
    assert.equal(pickLoopParent(undefined, "ses_coordinator"), "ses_coordinator")
})

test("keeps an explicit validated parent instead of the coordinator", () => {
    assert.equal(pickLoopParent("ses_explicit", "ses_coordinator"), "ses_explicit")
})

test("resolves no parent when a tick has neither an explicit parent nor a root coordinator", () => {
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
    assert.match(error.message, /without a parent/)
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

    assert.match(error.message, /ses_loop/)
    assert.match(error.message, /cannot be archived/)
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
    assert.throws(act, /is not valid JSON/)
})

test("rejects a null config document", () => {
    // Arrange
    const configText = "null"

    // Act
    const act = () => resolveAgentModels(configText)

    // Assert
    assert.throws(act, /must contain a JSON object/)
})

test("rejects a non-object config document", () => {
    // Arrange
    const configText = '"text"'

    // Act
    const act = () => resolveAgentModels(configText)

    // Assert
    assert.throws(act, /must contain a JSON object/)
})

test("rejects an array config document", () => {
    // Arrange
    const configText = "[]"

    // Act
    const act = () => resolveAgentModels(configText)

    // Assert
    assert.throws(act, /must contain a JSON object/)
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
    assert.throws(act, /missing the agent_models section/)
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
    const archived: string[] = []
    const infos = new Map<string, LoopSessionInfo>()
    const live = new Map<string, string>()
    const stored = new Map<string, string>()
    const legacy: { value: string | undefined } = { value: undefined }
    const deps: LoopSessionDeps = {
        resolveParent: async () => "ses_parent",
        liveSession: (projectRoot) => live.get(projectRoot),
        forgetSession: (projectRoot) => {
            calls.push(`forget:${projectRoot}`)
            live.delete(projectRoot)
        },
        sessionInfo: async (sessionID) => infos.get(sessionID),
        readSessionKey: async (projectRoot) => stored.get(projectRoot),
        readLegacySessionKey: async () => legacy.value,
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
        createSession: async (input) => {
            calls.push(`create:${input.parentID}`)
            created.push(input)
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
    return { deps, calls, created, archived, infos, live, stored, legacy, track }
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
})

test("forgets a tracked live loop session owned by another project", async () => {
    const fixture = loopSessionFixture()
    fixture.live.set(LOOP_ROOT, "ses_other")
    fixture.track("ses_other", { parentID: "ses_parent", location: { directory: "/other" } })

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_created")
    assert.deepEqual(fixture.calls.slice(0, 2), ["forget:/repo", "create:ses_parent"])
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

    await assert.rejects(ensureLoopSession(LOOP_ROOT, undefined, fixture.deps), /must be a subagent of a fleet session/)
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
    assert.match(outcome.message, /must be a subagent of a fleet session/)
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

    await assert.rejects(ensureLoopSession(LOOP_ROOT, undefined, fixture.deps), /must be a subagent of a fleet session/)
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

test("adopts a legacy loop session that already has a parent", async () => {
    const fixture = loopSessionFixture()
    fixture.legacy.value = "ses_legacy"
    fixture.track("ses_legacy", { parentID: "ses_parent", location: { directory: LOOP_ROOT } })

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_legacy")
    assert.deepEqual(fixture.created, [])
    assert.deepEqual(fixture.calls, ["remember:ses_legacy", "prepare:ses_legacy:ses_parent"])
})

test("archives a legacy orphan loop session before creating a replacement", async () => {
    const fixture = loopSessionFixture()
    fixture.legacy.value = "ses_legacy"
    fixture.track("ses_legacy", { location: { directory: LOOP_ROOT } })

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_created")
    assert.deepEqual(fixture.archived, ["ses_legacy"])
    assert.deepEqual(fixture.created, [
        { title: LOOP_TITLE, agent: LOOP_AGENT, parentID: "ses_parent", model: LOOP_MODEL },
    ])
})

test("refuses to replace a legacy orphan loop session without a parent", async () => {
    const fixture = loopSessionFixture({ resolveParent: async () => undefined })
    fixture.legacy.value = "ses_legacy"
    fixture.track("ses_legacy", { location: { directory: LOOP_ROOT } })

    await assert.rejects(ensureLoopSession(LOOP_ROOT, undefined, fixture.deps), /must be a subagent of a fleet session/)
    assert.deepEqual(fixture.archived, [])
    assert.deepEqual(fixture.created, [])
})

test("ignores a legacy loop session owned by another project", async () => {
    const fixture = loopSessionFixture()
    fixture.legacy.value = "ses_other"
    fixture.track("ses_other", { parentID: "ses_parent", location: { directory: "/other" } })

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_created")
    assert.ok(!fixture.calls.includes("remember:ses_other"))
    assert.ok(!fixture.calls.some((call) => call.startsWith("prepare:ses_other:")))
})

test("creates a loop session when tracked session keys are empty", async () => {
    const fixture = loopSessionFixture()
    fixture.stored.set(LOOP_ROOT, "")
    fixture.legacy.value = ""

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_created")
    assert.deepEqual(fixture.created, [
        { title: LOOP_TITLE, agent: LOOP_AGENT, parentID: "ses_parent", model: LOOP_MODEL },
    ])
})

test("does not treat the legacy key as a separate session when it matches the stored key", async () => {
    const fixture = loopSessionFixture()
    fixture.stored.set(LOOP_ROOT, "ses_gone")
    fixture.legacy.value = "ses_gone"

    const sessionID = await ensureLoopSession(LOOP_ROOT, undefined, fixture.deps)

    assert.equal(sessionID, "ses_created")
    assert.equal(fixture.created.length, 1)
})

test("creates a loop session when tracked session lookups fail", async () => {
    const fixture = loopSessionFixture({
        readSessionKey: async () => {
            throw new Error("storage unavailable")
        },
        readLegacySessionKey: async () => {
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
    assert.match(error.message, /without a parent/)
    assert.match(error.message, /refusing to run a top-level loop/)
    assert.ok(!fixture.calls.includes("remember:ses_new"))
    assert.ok(!fixture.calls.includes("prepare:ses_new:ses_parent"))
    assert.ok(fixture.calls.some((call) => call.startsWith("error:")))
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
    assert.match(error.message, /require agent fleet-loop and a parent fleet session/)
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
    assert.match(error.message, /require agent fleet-loop and a parent fleet session: agent is unavailable/)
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

test("distinguishes models by provider, id, and variant", () => {
    // Arrange
    const differentProvider = { providerID: "provider-y", id: "loop-model", variant: "fast" }
    const differentID = { providerID: "provider-x", id: "other-model", variant: "fast" }
    const differentVariant = { providerID: "provider-x", id: "loop-model", variant: "slow" }
    const noVariant = { providerID: "provider-x", id: "loop-model" }

    // Act
    const comparisons = [
        sameModel(CONFIGURED_LOOP_MODEL, differentProvider),
        sameModel(CONFIGURED_LOOP_MODEL, differentID),
        sameModel(CONFIGURED_LOOP_MODEL, differentVariant),
        sameModel(CONFIGURED_LOOP_MODEL, noVariant),
    ]

    // Assert
    assert.deepEqual(comparisons, [false, false, false, false])
})

test("treats absent or null model references as different", () => {
    // Arrange / Act
    const comparisons = [
        sameModel(undefined, CONFIGURED_LOOP_MODEL),
        sameModel(null, CONFIGURED_LOOP_MODEL),
        sameModel(CONFIGURED_LOOP_MODEL, undefined),
        sameModel(CONFIGURED_LOOP_MODEL, null),
    ]

    // Assert
    assert.deepEqual(comparisons, [false, false, false, false])
})

test("reports a mismatch from the live session model", () => {
    // Arrange / Act
    const comparison = compareLoopModel({
        sessionModel: STALE_MODEL,
        configuredModel: CONFIGURED_LOOP_MODEL,
    })

    // Assert
    assert.deepEqual(comparison, { state: "mismatch", source: "session", current: STALE_MODEL })
})

test("reports a match from the live session model even when the marker is stale", () => {
    // Arrange / Act
    const comparison = compareLoopModel({
        sessionModel: CONFIGURED_LOOP_MODEL,
        appliedModel: STALE_MODEL,
        configuredModel: CONFIGURED_LOOP_MODEL,
    })

    // Assert
    assert.deepEqual(comparison, {
        state: "matches",
        source: "session",
        current: CONFIGURED_LOOP_MODEL,
    })
})

test("reports a config change from the persisted marker when the host reports no model", () => {
    // Arrange / Act
    const comparison = compareLoopModel({
        appliedModel: STALE_MODEL,
        configuredModel: CONFIGURED_LOOP_MODEL,
    })

    // Assert
    assert.deepEqual(comparison, {
        state: "config-changed",
        source: "marker",
        current: STALE_MODEL,
    })
})

test("reports a match from the persisted marker", () => {
    // Arrange / Act
    const comparison = compareLoopModel({
        appliedModel: CONFIGURED_LOOP_MODEL,
        configuredModel: CONFIGURED_LOOP_MODEL,
    })

    // Assert
    assert.deepEqual(comparison, {
        state: "matches",
        source: "marker",
        current: CONFIGURED_LOOP_MODEL,
    })
})

test("reports unknown when neither the session nor the marker names a model", () => {
    // Arrange / Act
    const comparison = compareLoopModel({ configuredModel: CONFIGURED_LOOP_MODEL })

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

// Collaboration tests: model status and recovery call the narrow lookup,
// marker, agent-editor, and session ports. Every session mutation is asserted
// on the recorded port calls; no OpenCode host type is mocked.
function modelStatusFixture(overrides: Partial<LoopModelStatusDeps> = {}) {
    const lookups: string[] = []
    const deps: LoopModelStatusDeps = {
        resolveRouting: () => resolveAgentModels(MODEL_CONFIG),
        liveSession: () => "ses_loop",
        readSessionKey: async () => undefined,
        readLegacySessionKey: async () => undefined,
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
        readLegacySessionKey: async () => undefined,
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
        readLegacySessionKey: async () => {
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

test("returns no session when every candidate is empty or unowned", async () => {
    // Arrange
    const deps: LoopSessionLookupDeps = {
        liveSession: () => "",
        readSessionKey: async () => undefined,
        readLegacySessionKey: async () => "ses_vanished",
        sessionInfo: async () => undefined,
    }

    // Act
    const found = await findLoopSession(LOOP_ROOT, deps)

    // Assert
    assert.equal(found, undefined)
})

test("deduplicates the live, persisted, and legacy loop ids", async () => {
    // Arrange
    const lookups: string[] = []
    const deps: LoopSessionLookupDeps = {
        liveSession: () => "ses_loop",
        readSessionKey: async () => "ses_loop",
        readLegacySessionKey: async () => "ses_loop",
        sessionInfo: async (sessionID) => {
            lookups.push(sessionID)
            return { id: sessionID, location: { directory: LOOP_ROOT } }
        },
    }

    // Act
    const found = await findLoopSession(LOOP_ROOT, deps)

    // Assert
    assert.equal(found?.id, "ses_loop")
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
        readLegacySessionKey: async () => undefined,
    })

    // Act
    const status = await describeLoopModel(LOOP_ROOT, fixture.deps)

    // Assert
    assert.equal(status.ok, true)
    assert.equal(status.state, "unknown")
    assert.equal(status.matches, false)
    assert.equal(status.current_model, undefined)
    assert.deepEqual(status.configured_model, CONFIGURED_LOOP_MODEL)
    assert.match(status.next_step, /run fleet_tick/)
})

function modelRecoveryFixture(overrides: Partial<LoopModelRecoveryDeps> = {}) {
    const calls: string[] = []
    const created: LoopSessionCreateInput[] = []
    const markers: SessionModel[] = []
    const status = modelStatusFixture()
    const deps: LoopModelRecoveryDeps = {
        ...status.deps,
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
        createSession: async (input) => {
            created.push(input)
            calls.push(`create:${input.parentID}`)
            return { id: "ses_new", parentID: input.parentID, agent: input.agent, title: input.title }
        },
        logError: (message) => {
            calls.push(`error:${message}`)
        },
        ...overrides,
    }
    return { deps, calls, created, markers }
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
    assert.ok(fixture.calls.indexOf("remember:ses_new") < fixture.calls.indexOf("retire:ses_loop"))
    assert.ok(fixture.calls.indexOf("retire:ses_loop") < fixture.calls.indexOf("prepare:ses_new:ses_parent"))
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
        readLegacySessionKey: async () => undefined,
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

test("recovery logs a marker write failure but keeps the matching loop", async () => {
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
    assert.ok(fixture.calls.some((call) => call.startsWith("error:") && call.includes("storage unavailable")))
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
    assert.match(result.error ?? "", /no parent fleet session/)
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

test("recovery reports a replacement create failure and keeps the old loop", async () => {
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
    assert.match(result.next_step, /left unchanged/)
    assert.ok(!fixture.calls.includes("remember:ses_new"))
})

test("recovery archives a parentless replacement and keeps the old loop", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        createSession: async (input) => ({ id: "ses_new", agent: input.agent, title: input.title }),
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.ok, false)
    assert.equal(result.action, "failed")
    assert.equal(result.session, "ses_loop")
    assert.match(result.error ?? "", /without a parent/)
    assert.ok(fixture.calls.includes("archive:ses_new"))
    assert.ok(!fixture.calls.includes("remember:ses_new"))
    assert.ok(fixture.calls.some((call) => call.startsWith("error:")))
})

test("recovery reports a retirement failure with the replacement still tracked", async () => {
    // Arrange
    const fixture = modelRecoveryFixture({
        retireSession: async () => {
            throw new Error("archive denied")
        },
    })

    // Act
    const result = await recoverLoopModel(LOOP_ROOT, undefined, fixture.deps)

    // Assert
    assert.equal(result.ok, false)
    assert.equal(result.action, "recreated")
    assert.equal(result.retirement_failed, true)
    assert.equal(result.session, "ses_new")
    assert.equal(result.matches, true)
    assert.match(result.error ?? "", /archive denied/)
    assert.match(result.next_step, /ses_new/)
    assert.match(result.next_step, /ses_loop/)
    assert.ok(fixture.calls.includes("remember:ses_new"))
    assert.ok(!fixture.calls.includes("prepare:ses_new:ses_parent"))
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
