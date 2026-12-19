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
    ensureLoopSession,
    isLoopParentEligible,
    loopParentKey,
    loopSessionArchiveFailure,
    loopSessionKey,
    migrateLoopSession,
    parseAgentModel,
    pickLoopParent,
    refuseParentlessLoopSession,
    resolveAgentModels,
    selectLoopParent,
} from "../src/loop-session.ts"
import type { AgentModelTarget, LoopSessionCreateInput, LoopSessionDeps, LoopSessionInfo } from "../src/loop-session.ts"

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
