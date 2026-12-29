import assert from "node:assert/strict"
import test from "node:test"
import type { SessionClient, SessionMessage, SessionModel, SessionRecord } from "../src/ports.ts"
import {
    SPAWN_READBACK_ATTEMPTS,
    SPAWN_READBACK_DELAY_MS,
    spawnTask,
    type SpawnTaskDeps,
    type SpawnTaskInput,
    type SpawnTargetResult,
} from "../src/task-spawn.ts"

type Scenario = {
    deps: SpawnTaskDeps
    calls: string[]
    creates: Array<{ title: string; agent: string; parentID: string; model?: SessionModel }>
    prompts: Array<{ sessionID: string; text: string; delivery: "queue" }>
    removes: string[]
    moves: Array<{ sessionID: string; directory: string }>
    attaches: Array<{ id: string; session: string }>
    sleeps: number[]
    state: {
        record?: SessionRecord
        targetResult?: SpawnTargetResult
        get?: (sessionID: string) => Promise<SessionRecord>
        create?: (input: {
            title: string
            agent: string
            parentID: string
            model?: SessionModel
        }) => Promise<SessionRecord>
        move?: (sessionID: string, directory: string) => Promise<boolean>
        remove?: (sessionID: string) => Promise<void>
        prompt?: (input: { sessionID: string; text: string; delivery: "queue" }) => Promise<void>
        wait?: (sessionID: string) => Promise<void>
        context?: (sessionID: string) => Promise<readonly SessionMessage[]>
        attach?: (input: { id: string; session: string }) => Promise<void>
        target?: (input: { id: string; role: string }) => Promise<SpawnTargetResult>
    }
}

const ROOT = "/repo"
const WORKTREE = "/repo/.fleet/worktrees/T-41"
const CHILD = "ses_child"
const CALLER = "ses_caller"
const MODEL: SessionModel = { providerID: "provider-x", id: "model-y" }

function scenario(overrides: Partial<Scenario["state"]> = {}): Scenario {
    const calls: string[] = []
    const creates: Scenario["creates"] = []
    const prompts: Scenario["prompts"] = []
    const removes: string[] = []
    const moves: Scenario["moves"] = []
    const attaches: Scenario["attaches"] = []
    const sleeps: number[] = []
    const state: Scenario["state"] = {
        targetResult: {
            task: "T-41",
            role: "worker",
            directory: WORKTREE,
            branch: "fleet/T-41",
        },
        ...overrides,
    }
    if (!state.record) {
        state.record = {
            id: CHILD,
            parentID: CALLER,
            agent: "fleet-worker",
            title: "Fleet worker slot-1 T-41",
            location: { directory: ROOT },
            time: {},
        }
    }
    const session: SessionClient = {
        get: async (sessionID) => {
            calls.push(`get:${sessionID}`)
            if (state.get) return await state.get(sessionID)
            return state.record!
        },
        list: async () => [],
        listPage: async () => ({ records: [] }),
        context: async (sessionID) => {
            calls.push(`context:${sessionID}`)
            if (state.context) return await state.context(sessionID)
            return [
                { type: "assistant", text: "older reply" },
                { type: "user", text: "ignored" },
                { type: "assistant", text: "final reply" },
                { type: "user", text: "trailing user" },
            ]
        },
        forms: async () => [],
        switchAgent: async () => undefined,
        update: async () => undefined,
        remove: async (sessionID) => {
            calls.push(`remove:${sessionID}`)
            removes.push(sessionID)
            if (state.remove) await state.remove(sessionID)
        },
        compact: async () => undefined,
        wait: async (sessionID) => {
            calls.push(`wait:${sessionID}`)
            if (state.wait) await state.wait(sessionID)
        },
        create: async (input) => {
            calls.push("create")
            creates.push(input)
            if (state.create) return await state.create(input)
            state.record = {
                ...state.record!,
                parentID: input.parentID,
                agent: input.agent,
                title: input.title,
                model: input.model,
                location: { directory: ROOT },
            }
            return state.record
        },
        interrupt: async () => undefined,
        prompt: async (input) => {
            calls.push(`prompt:${input.sessionID}`)
            prompts.push(input)
            if (state.prompt) await state.prompt(input)
        },
        move: async (sessionID, directory) => {
            calls.push(`move:${sessionID}:${directory}`)
            moves.push({ sessionID, directory })
            if (state.move) return await state.move(sessionID, directory)
            state.record = { ...state.record!, location: { directory } }
            return true
        },
    }
    const deps: SpawnTaskDeps = {
        caller: { id: CALLER, agent: "fleet" },
        session,
        spawnTarget: async (input) => {
            calls.push(`spawn_target:${input.id}:${input.role}`)
            if (state.target) return await state.target(input)
            if (state.targetResult) return state.targetResult
            throw new Error("missing target")
        },
        attachWorker: async (input) => {
            calls.push(`attach:${input.id}:${input.session}`)
            attaches.push(input)
            if (state.attach) await state.attach(input)
        },
        sleep: async (ms) => {
            sleeps.push(ms)
        },
    }
    return { deps, calls, creates, prompts, removes, moves, attaches, sleeps, state }
}

function input(overrides: Partial<SpawnTaskInput> = {}): SpawnTaskInput {
    return {
        id: "T-41",
        role: "worker",
        slot: "slot-1",
        brief: "implement the slice",
        model: "provider-x/model-y",
        ...overrides,
    }
}

// Test kind: collaboration. AAA: one spawnTask Act per role.
for (const [role, agent] of [
    ["worker", "fleet-worker"],
    ["reviewer", "fleet-reviewer"],
    ["verifier", "fleet-verifier"],
    ["architect", "fleet-architect"],
    ["scout", "fleet-scout"],
] as const) {
    test(`${role} spawn creates child on caller, moves to the board worktree, reads it back before bind/prompt`, async () => {
        // Arrange
        const s = scenario({
            targetResult: { task: "T-41", role, directory: WORKTREE, branch: "fleet/T-41" },
        })
        s.state.record = { ...s.state.record!, agent }

        // Act
        const result = await spawnTask(s.deps, input({ role }))

        // Assert
        assert.deepEqual(result, {
            session: CHILD,
            role,
            directory: WORKTREE,
            reply: "final reply",
        })
        assert.deepEqual(s.creates, [
            {
                title: `Fleet ${role} slot-1 T-41`,
                agent,
                parentID: CALLER,
                model: MODEL,
            },
        ])
        assert.equal("location" in s.creates[0], false)
        assert.deepEqual(s.moves, [{ sessionID: CHILD, directory: WORKTREE }])
        const moveIndex = s.calls.indexOf(`move:${CHILD}:${WORKTREE}`)
        const firstGetAfterMove = s.calls.indexOf(`get:${CHILD}`, moveIndex)
        const promptIndex = s.calls.indexOf(`prompt:${CHILD}`)
        assert.ok(moveIndex >= 0 && firstGetAfterMove > moveIndex && promptIndex > firstGetAfterMove)
        assert.deepEqual(s.attaches, role === "worker" ? [{ id: "T-41", session: CHILD }] : [])
        assert.deepEqual(s.prompts, [{ sessionID: CHILD, text: "implement the slice", delivery: "queue" }])
        assert.deepEqual(s.removes, [])
        assert.ok(s.calls.includes(`wait:${CHILD}`))
        assert.ok(s.calls.includes(`context:${CHILD}`))
    })
}

// Test kind: collaboration with crash-free recording ports. Rejections never create, bind, or prompt.
test("non-fleet caller is rejected before any port call", async () => {
    // Arrange
    const s = scenario()
    s.deps = { ...s.deps, caller: { id: CALLER, agent: "fleet-worker" } }

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /caller.*fleet/i)
    assert.deepEqual(s.calls, [])
    assert.deepEqual(s.attaches, [])
    assert.deepEqual(s.prompts, [])
})

test("missing move capability rejects before create", async () => {
    // Arrange
    const s = scenario()
    const withoutMove = { ...s.deps.session } as Partial<SessionClient>
    delete withoutMove.move
    s.deps = { ...s.deps, session: withoutMove as SessionClient }

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /move/i)
    assert.deepEqual(s.creates, [])
    assert.deepEqual(s.attaches, [])
    assert.deepEqual(s.prompts, [])
})

test("invalid spawn input is rejected before target lookup or any session command", async () => {
    // Arrange
    const cases: SpawnTaskInput[] = [
        input({ id: " " }),
        input({ role: "orchestrator" as SpawnTaskInput["role"] }),
        input({ slot: "" }),
        input({ brief: " " }),
        input({ model: "provider-x" }),
    ]
    const scenarioResults = cases.map((candidate) => {
        const s = scenario()
        return { s, candidate }
    })

    // Act
    const attempts = scenarioResults.map(({ s, candidate }) => spawnTask(s.deps, candidate))

    // Assert
    for (const attempt of attempts) {
        await assert.rejects(attempt)
    }
    for (const { s } of scenarioResults) {
        assert.deepEqual(s.calls, [])
        assert.deepEqual(s.prompts, [])
    }
})

test("target rejection propagates with no create, bind, or prompt", async () => {
    // Arrange
    const s = scenario({
        target: async () => {
            throw new Error("target_status_rejected")
        },
    })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /target_status_rejected/)
    assert.deepEqual(s.creates, [])
    assert.deepEqual(s.attaches, [])
    assert.deepEqual(s.prompts, [])
    assert.deepEqual(s.removes, [])
})

test("mismatched target echoed by engine is rejected before create", async () => {
    // Arrange
    const s = scenario({
        targetResult: { task: "T-other", role: "worker", directory: WORKTREE, branch: "fleet/T-41" },
    })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /target/i)
    assert.deepEqual(s.creates, [])
    assert.deepEqual(s.attaches, [])
    assert.deepEqual(s.prompts, [])
})

test("create failure reports the error without removing or prompting", async () => {
    // Arrange
    const s = scenario({
        create: async () => {
            throw new Error("create failed")
        },
    })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /create failed/)
    assert.deepEqual(s.removes, [])
    assert.deepEqual(s.attaches, [])
    assert.deepEqual(s.prompts, [])
})

test("move returning false removes the child once and sends nothing more", async () => {
    // Arrange
    const s = scenario({
        move: async () => false,
    })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /move/i)
    assert.deepEqual(s.removes, [CHILD])
    assert.deepEqual(s.attaches, [])
    assert.deepEqual(s.prompts, [])
    assert.equal(
        s.calls.some((call) => call.startsWith("wait:") || call.startsWith("context:")),
        false,
    )
})

test("move failure removes the child once and reports the failure", async () => {
    // Arrange
    const s = scenario({
        move: async () => {
            throw new Error("move rejected")
        },
    })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /move rejected/)
    assert.deepEqual(s.removes, [CHILD])
    assert.deepEqual(s.attaches, [])
    assert.deepEqual(s.prompts, [])
})

test("readback retries mismatch until directory, parent, role, and unarchived match", async () => {
    // Arrange
    const s = scenario()
    let attempts = 0
    s.state.get = async () => {
        attempts += 1
        if (attempts === 1) {
            return {
                id: CHILD,
                parentID: CALLER,
                agent: "fleet-worker",
                location: { directory: ROOT },
                time: {},
            }
        }
        return {
            id: CHILD,
            parentID: CALLER,
            agent: "fleet-worker",
            location: { directory: WORKTREE },
            time: {},
        }
    }

    // Act
    const result = await spawnTask(s.deps, input())

    // Assert
    assert.equal(result.directory, WORKTREE)
    assert.equal(attempts, 2)
    assert.deepEqual(s.sleeps, [SPAWN_READBACK_DELAY_MS])
})

test("readback fails closed after 20 attempts with 100 ms sleeps and removes the child once", async () => {
    // Arrange
    const s = scenario()
    let gets = 0
    s.state.get = async () => {
        gets += 1
        return {
            id: CHILD,
            parentID: CALLER,
            agent: "fleet-worker",
            location: { directory: ROOT },
            time: {},
        }
    }

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /worktree|readback|directory/i)
    assert.equal(gets, SPAWN_READBACK_ATTEMPTS)
    assert.equal(SPAWN_READBACK_ATTEMPTS, 20)
    assert.equal(SPAWN_READBACK_DELAY_MS, 100)
    assert.deepEqual(
        s.sleeps,
        Array.from({ length: 19 }, () => 100),
    )
    assert.deepEqual(s.removes, [CHILD])
    assert.deepEqual(s.attaches, [])
    assert.deepEqual(s.prompts, [])
})

test("archived child fails readback and removes without binding or prompting", async () => {
    // Arrange
    const s = scenario()
    s.state.get = async () => ({
        id: CHILD,
        parentID: CALLER,
        agent: "fleet-worker",
        location: { directory: WORKTREE },
        time: { archived: 1 },
    })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /archived|readback/i)
    assert.deepEqual(s.removes, [CHILD])
    assert.deepEqual(s.attaches, [])
    assert.deepEqual(s.prompts, [])
})

test("wrong parent or role in readback fails closed", async () => {
    // Arrange
    const s = scenario()
    s.state.get = async () => ({
        id: CHILD,
        parentID: "ses_other",
        agent: "fleet-worker",
        location: { directory: WORKTREE },
        time: {},
    })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /parent|readback/i)
    assert.deepEqual(s.removes, [CHILD])
    assert.deepEqual(s.prompts, [])
})

test("worker attach failure removes the child once and never prompts", async () => {
    // Arrange
    const s = scenario({
        attach: async () => {
            throw new Error("attach failed")
        },
    })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /attach failed/)
    assert.deepEqual(s.attaches, [{ id: "T-41", session: CHILD }])
    assert.deepEqual(s.removes, [CHILD])
    assert.deepEqual(s.prompts, [])
})

test("prompt failure removes the child once and sends no wait or context", async () => {
    // Arrange
    const s = scenario({
        prompt: async () => {
            throw new Error("prompt failed")
        },
    })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /prompt failed/)
    assert.deepEqual(s.removes, [CHILD])
    assert.equal(
        s.calls.some((call) => call.startsWith("wait:") || call.startsWith("context:")),
        false,
    )
})

test("failed cleanup reports both failures and the child id", async () => {
    // Arrange
    const s = scenario({
        move: async () => {
            throw new Error("move rejected")
        },
        remove: async () => {
            throw new Error("remove denied")
        },
    })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, (error: unknown) => {
        assert.ok(error instanceof Error)
        assert.match(error.message, /move rejected/)
        assert.match(error.message, /remove denied/)
        assert.match(error.message, new RegExp(CHILD))
        return true
    })
    assert.deepEqual(s.removes, [CHILD])
    assert.deepEqual(s.prompts, [])
})

test("wait failure keeps the child and reports its id without removing", async () => {
    // Arrange
    const s = scenario({
        wait: async () => {
            throw new Error("wait failed")
        },
    })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, (error: unknown) => {
        assert.ok(error instanceof Error)
        assert.match(error.message, /wait failed/)
        assert.match(error.message, new RegExp(CHILD))
        return true
    })
    assert.deepEqual(s.removes, [])
})

test("context failure keeps the child and reports its id without removing", async () => {
    // Arrange
    const s = scenario({
        context: async () => {
            throw new Error("context failed")
        },
    })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, (error: unknown) => {
        assert.ok(error instanceof Error)
        assert.match(error.message, /context failed/)
        assert.match(error.message, new RegExp(CHILD))
        return true
    })
    assert.deepEqual(s.removes, [])
})

test("reply uses the last assistant message from context", async () => {
    // Arrange
    const s = scenario({
        context: async () => [
            { type: "assistant", text: "first" },
            { type: "assistant", text: "second" },
            { type: "user", text: "tail" },
        ],
    })

    // Act
    const result = await spawnTask(s.deps, input())

    // Assert
    assert.equal(result.reply, "second")
})

test("worker attaches only after readback and before prompt", async () => {
    // Arrange
    const s = scenario()

    // Act
    const result = await spawnTask(s.deps, input())

    // Assert
    assert.equal(result.session, CHILD)
    const readIndex = s.calls.indexOf(`get:${CHILD}`)
    const attachIndex = s.calls.indexOf(`attach:T-41:${CHILD}`)
    const promptIndex = s.calls.indexOf(`prompt:${CHILD}`)
    assert.ok(readIndex >= 0 && attachIndex > readIndex && promptIndex > attachIndex)
})

test("caller identity ignores case, whitespace, and path prefixes", async () => {
    // Arrange
    const s = scenario()
    s.deps = { ...s.deps, caller: { id: CALLER, agent: " AGENTS/Fleet-Loop " } }

    // Act
    const result = await spawnTask(s.deps, input())

    // Assert
    assert.equal(result.session, CHILD)
    assert.equal(s.creates[0]?.parentID, CALLER)
})

test("model variant is parsed and forwarded", async () => {
    // Arrange
    const s = scenario()

    // Act
    const result = await spawnTask(s.deps, input({ model: " provider-x/model-y#high " }))

    // Assert
    assert.equal(result.session, CHILD)
    assert.deepEqual(s.creates[0]?.model, { providerID: "provider-x", id: "model-y", variant: "high" })
})

test("omitting model creates the child without a model field", async () => {
    // Arrange
    const s = scenario()
    const withoutModel: SpawnTaskInput = {
        id: "T-41",
        role: "worker",
        slot: "slot-1",
        brief: "implement the slice",
    }

    // Act
    const result = await spawnTask(s.deps, withoutModel)

    // Assert
    assert.equal(result.session, CHILD)
    assert.equal("model" in s.creates[0], false)
})

test("malformed model references and invalid inputs reject before create", async () => {
    // Arrange
    const cases: SpawnTaskInput[] = [
        input({ model: "provider-x" }),
        input({ model: "/model-y" }),
        input({ model: "provider-x/" }),
        input({ model: "provider-x/model-y#" }),
        input({ model: "   " }),
    ]
    const scenarios = cases.map((candidate) => ({ s: scenario(), candidate }))

    // Act
    const attempts = scenarios.map(({ s, candidate }) => spawnTask(s.deps, candidate))

    // Assert
    for (const attempt of attempts) {
        await assert.rejects(attempt, /model/i)
    }
    for (const { s } of scenarios) {
        assert.deepEqual(s.creates, [])
        assert.deepEqual(s.prompts, [])
    }
})

test("target with wrong role, empty directory, or empty branch rejects before create", async () => {
    // Arrange
    const targets: SpawnTargetResult[] = [
        { task: "T-41", role: "reviewer", directory: WORKTREE, branch: "fleet/T-41" },
        { task: "T-41", role: "worker", directory: "  ", branch: "fleet/T-41" },
        { task: "T-41", role: "worker", directory: WORKTREE, branch: "  " },
    ]
    const scenarios = targets.map((targetResult) => ({ s: scenario({ targetResult }), targetResult }))

    // Act
    const attempts = scenarios.map(({ s }) => spawnTask(s.deps, input()))

    // Assert
    for (const attempt of attempts) {
        await assert.rejects(attempt, /target/i)
    }
    for (const { s } of scenarios) {
        assert.deepEqual(s.creates, [])
        assert.deepEqual(s.prompts, [])
    }
})

test("readback rejects a null parent and a wrong role", async () => {
    // Arrange
    const parentScenario = scenario()
    parentScenario.state.get = async () => ({
        id: CHILD,
        parentID: null,
        agent: "fleet-worker",
        location: { directory: WORKTREE },
        time: {},
    })
    const roleScenario = scenario()
    roleScenario.state.get = async () => ({
        id: CHILD,
        parentID: CALLER,
        agent: "fleet-reviewer",
        location: { directory: WORKTREE },
        time: {},
    })

    // Act
    const attempts = [spawnTask(parentScenario.deps, input()), spawnTask(roleScenario.deps, input())]

    // Assert
    await assert.rejects(attempts[0], /parent|readback/i)
    await assert.rejects(attempts[1], /role|readback/i)
    assert.deepEqual(parentScenario.removes, [CHILD])
    assert.deepEqual(roleScenario.removes, [CHILD])
    assert.deepEqual(parentScenario.prompts, [])
    assert.deepEqual(roleScenario.prompts, [])
})

test("context without an assistant message returns an empty reply", async () => {
    // Arrange
    const s = scenario({ context: async () => [{ type: "user", text: "only input" }] })

    // Act
    const result = await spawnTask(s.deps, input())

    // Assert
    assert.equal(result.reply, "")
})

test("non-Error failures are wrapped with their text and cleanup reports the string", async () => {
    // Arrange
    const moveScenario = scenario({
        move: async () => {
            throw "move string"
        },
    })
    const waitScenario = scenario({
        wait: async () => {
            throw "wait string"
        },
    })

    // Act
    const moveAttempt = spawnTask(moveScenario.deps, input())
    const waitAttempt = spawnTask(waitScenario.deps, input())

    // Assert
    await assert.rejects(moveAttempt, /move string/)
    await assert.rejects(waitAttempt, (error: unknown) => {
        assert.ok(error instanceof Error)
        assert.match(error.message, /wait string/)
        assert.match(error.message, new RegExp(CHILD))
        return true
    })
    assert.deepEqual(moveScenario.removes, [CHILD])
    assert.deepEqual(moveScenario.prompts, [])
    assert.deepEqual(waitScenario.removes, [])
})
