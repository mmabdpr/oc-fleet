import assert from "node:assert/strict"
import test from "node:test"
import {
    LOOP_AGENT,
    LOOP_PARENT_KEY,
    LOOP_SESSION_KEY,
    LOOP_TITLE,
    isLoopParentEligible,
    loopParentKey,
    loopSessionArchiveFailure,
    loopSessionKey,
    migrateLoopSession,
    pickLoopParent,
    refuseParentlessLoopSession,
    selectLoopParent,
} from "../src/loop-session.ts"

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
