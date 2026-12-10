import assert from "node:assert/strict"
import test from "node:test"
import { LOOP_AGENT, LOOP_TITLE, migrateLoopSession } from "../src/loop-session.ts"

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
