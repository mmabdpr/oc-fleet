import assert from "node:assert/strict"
import test from "node:test"
import type { SessionClient, SessionMessage } from "../src/ports.ts"
import { createSpawnActivity } from "../src/spawn-activity.ts"
import {
    messageText,
    SPAWN_READBACK_ATTEMPTS,
    SPAWN_READBACK_DELAY_MS,
    spawnTask,
    type SpawnLogRecord,
    type SpawnTaskDeps,
    type SpawnTaskInput,
    type SpawnTargetResult,
} from "../src/task-spawn.ts"
import {
    crashingSessionClient,
    delayedReadbackSessionClient,
    deniedAttach,
    ignoredMoveSessionClient,
    memorySessionClient,
    misreportingSessionClient,
    replyingSessionClient,
    stringAttachFailure,
    type SessionCall,
} from "./contracts/session-client.ts"

// Test kind: collaboration. The broker runs against the contract-backed memory
// session client and its failure doubles; every test has one Act.

const WORKTREE = "/repo/.fleet/worktrees/T-41"
const CALLER = "ses_caller"
const CHILD = "ses_created"

type Options = {
    readonly session?: (base: SessionClient) => SessionClient
    readonly caller?: string
    readonly role?: SpawnTaskInput["role"]
    readonly target?: Partial<SpawnTargetResult>
    readonly spawnTarget?: SpawnTaskDeps["spawnTarget"]
    readonly attachWorker?: SpawnTaskDeps["attachWorker"]
}

function scenario(options: Options = {}) {
    const memory = memorySessionClient()
    const calls: SessionCall[] = memory.calls
    const logs: SpawnLogRecord[] = []
    const sleeps: number[] = []
    const activity = createSpawnActivity({ now: () => 100 })
    const role = options.role ?? "worker"
    const deps: SpawnTaskDeps = {
        caller: { id: CALLER, agent: options.caller ?? "fleet" },
        session: options.session ? options.session(memory.client) : memory.client,
        spawnActivity: activity,
        spawnTarget:
            options.spawnTarget ??
            (async (input) => {
                calls.push({ method: "spawn_target", input })
                return { task: "T-41", role, directory: WORKTREE, branch: "fleet/T-41", ...options.target }
            }),
        attachWorker: async (input) => {
            calls.push({ method: "attach", input })
            await options.attachWorker?.(input)
        },
        sleep: async (milliseconds) => {
            sleeps.push(milliseconds)
        },
        log: (record) => {
            logs.push(record)
        },
    }
    const methods = () => calls.map((call) => call.method)
    const inputsOf = (method: string) => calls.filter((call) => call.method === method).map((call) => call.input)
    return { deps, logs, sleeps, methods, inputsOf, activity }
}

function input(overrides: Partial<SpawnTaskInput> = {}): SpawnTaskInput {
    return { id: "T-41", role: "worker", slot: "slot-1", brief: "implement the slice", ...overrides }
}

for (const [role, agent] of [
    ["worker", "fleet-worker"],
    ["reviewer", "fleet-reviewer"],
    ["verifier", "fleet-verifier"],
    ["architect", "fleet-architect"],
    ["scout", "fleet-scout"],
] as const) {
    test(`${role} spawn creates, moves, reads back, then prompts in the board worktree`, async () => {
        // Arrange
        const s = scenario({ role })

        // Act
        const result = await spawnTask(s.deps, input({ role, model: " provider-x/model-y " }))

        // Assert
        assert.deepEqual(result, { session: CHILD, role, directory: WORKTREE, reply: "working" })
        assert.deepEqual(s.inputsOf("create"), [
            {
                title: `Fleet ${role} slot-1 T-41`,
                agent,
                parentID: CALLER,
                model: { providerID: "provider-x", id: "model-y" },
            },
        ])
        assert.deepEqual(s.inputsOf("move"), [{ sessionID: CHILD, directory: WORKTREE }])
        assert.deepEqual(s.methods(), [
            "spawn_target",
            "create",
            "move",
            "get",
            ...(role === "worker" ? ["attach"] : []),
            "prompt",
            "wait",
            "context",
        ])
        assert.deepEqual(s.inputsOf("prompt"), [{ sessionID: CHILD, text: "implement the slice", delivery: "queue" }])
        assert.deepEqual(s.logs, [{ role, stage: "reply", outcome: "ok" }])
    })
}

test("caller identity ignores case, whitespace, and path prefixes", async () => {
    // Arrange
    const s = scenario({ caller: " AGENTS/Fleet-Loop " })

    // Act
    const result = await spawnTask(s.deps, input())

    // Assert
    assert.equal(result.session, CHILD)
})

test("a model variant is forwarded to create", async () => {
    // Arrange
    const s = scenario()

    // Act
    await spawnTask(s.deps, input({ model: "provider-x/model-y#high" }))

    // Assert
    assert.deepEqual((s.inputsOf("create")[0] as { model?: unknown }).model, {
        providerID: "provider-x",
        id: "model-y",
        variant: "high",
    })
})

test("a non-fleet caller is rejected before any port call", async () => {
    // Arrange
    const s = scenario({ caller: "fleet-worker" })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /caller must be fleet/)
    assert.deepEqual(s.methods(), [])
    assert.deepEqual(s.logs, [{ role: "worker", stage: "authorize", outcome: "error" }])
})

const INVALID_INPUTS: ReadonlyArray<readonly [string, Partial<SpawnTaskInput>, RegExp]> = [
    ["a blank task id", { id: " " }, /task id/],
    ["an unknown role", { role: "orchestrator" as SpawnTaskInput["role"] }, /role is invalid/],
    ["a blank slot", { slot: "" }, /slot/],
    ["a blank brief", { brief: " " }, /brief/],
    ["a model without a provider separator", { model: "provider-x" }, /provider\/model/],
    ["a model with an empty provider", { model: "/model-y" }, /provider\/model/],
    ["a model with an empty id", { model: "provider-x/" }, /provider\/model/],
    ["a model with an empty variant", { model: "provider-x/model-y#" }, /provider\/model/],
    ["a blank model", { model: "   " }, /model is empty/],
]

for (const [name, overrides, reason] of INVALID_INPUTS) {
    test(`${name} is rejected before any port call`, async () => {
        // Arrange
        const s = scenario()

        // Act
        const attempt = spawnTask(s.deps, input(overrides))

        // Assert
        await assert.rejects(attempt, reason)
        assert.deepEqual(s.methods(), [])
    })
}

test("an unknown role is logged as unknown", async () => {
    // Arrange
    const s = scenario()

    // Act
    const attempt = spawnTask(s.deps, input({ role: "orchestrator" as SpawnTaskInput["role"] }))

    // Assert
    await assert.rejects(attempt)
    assert.deepEqual(s.logs, [{ role: "unknown", stage: "authorize", outcome: "error" }])
})

test("a host without move is rejected before target lookup or create", async () => {
    // Arrange
    const s = scenario({ session: (base) => ({ ...base, canMove: () => false }) })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /does not support move/)
    assert.deepEqual(s.methods(), [])
})

test("a target rejection reaches no session command", async () => {
    // Arrange
    const s = scenario({
        spawnTarget: async () => {
            throw new Error("target_status_rejected")
        },
    })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /target_status_rejected/)
    assert.deepEqual(s.methods(), [])
    assert.deepEqual(s.logs, [{ role: "worker", stage: "target", outcome: "error" }])
})

const MISMATCHED_TARGETS: ReadonlyArray<readonly [string, Partial<SpawnTargetResult>]> = [
    ["another task", { task: "T-other" }],
    ["another role", { role: "reviewer" }],
    ["a blank directory", { directory: "  " }],
    ["a blank branch", { branch: "  " }],
]

for (const [name, target] of MISMATCHED_TARGETS) {
    test(`a target naming ${name} is rejected before create`, async () => {
        // Arrange
        const s = scenario({ target })

        // Act
        const attempt = spawnTask(s.deps, input())

        // Assert
        await assert.rejects(attempt, /mismatched target/)
        assert.deepEqual(s.methods(), ["spawn_target"])
    })
}

test("a create failure removes and prompts nothing", async () => {
    // Arrange
    const s = scenario({ session: (base) => crashingSessionClient(base, "create") })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /host denied/)
    assert.deepEqual(s.methods(), ["spawn_target"])
    assert.deepEqual(s.logs, [{ role: "worker", stage: "create", outcome: "error" }])
})

type PrePromptFailure = {
    readonly name: string
    readonly options: Options
    readonly reason: RegExp
    readonly stage: SpawnLogRecord["stage"]
    readonly attached?: boolean
}

const PRE_PROMPT_FAILURES: readonly PrePromptFailure[] = [
    {
        name: "a move failure",
        options: { session: (base) => crashingSessionClient(base, "move") },
        reason: /host denied/,
        stage: "move",
    },
    {
        name: "a readback read failure",
        options: { session: (base) => crashingSessionClient(base, "get") },
        reason: /host denied/,
        stage: "readback",
    },
    {
        name: "a move the host ignores",
        options: { session: ignoredMoveSessionClient },
        reason: /readback failed: directory mismatch/,
        stage: "readback",
    },
    {
        name: "a readback of another session",
        options: { session: (base) => misreportingSessionClient(base, { id: "ses_other" }) },
        reason: /readback failed: session mismatch/,
        stage: "readback",
    },
    {
        name: "a readback with another parent",
        options: { session: (base) => misreportingSessionClient(base, { parentID: "ses_other" }) },
        reason: /readback failed: parent mismatch/,
        stage: "readback",
    },
    {
        name: "a readback with no parent",
        options: { session: (base) => misreportingSessionClient(base, { parentID: null }) },
        reason: /readback failed: parent mismatch/,
        stage: "readback",
    },
    {
        name: "a readback with another role",
        options: { session: (base) => misreportingSessionClient(base, { agent: "fleet-reviewer" }) },
        reason: /readback failed: role mismatch/,
        stage: "readback",
    },
    {
        name: "an archived child",
        options: { session: (base) => misreportingSessionClient(base, { time: { archived: 1 } }) },
        reason: /readback failed: session archived/,
        stage: "readback",
    },
    {
        name: "a worker bind failure",
        options: { attachWorker: deniedAttach },
        reason: /attach denied/,
        stage: "attach",
        attached: true,
    },
    {
        name: "a prompt failure",
        options: { session: (base) => crashingSessionClient(base, "prompt") },
        reason: /host denied/,
        stage: "prompt",
        attached: true,
    },
]

for (const failure of PRE_PROMPT_FAILURES) {
    test(`${failure.name} removes the child once and sends nothing more`, async () => {
        // Arrange
        const s = scenario(failure.options)

        // Act
        const attempt = spawnTask(s.deps, input())

        // Assert
        await assert.rejects(attempt, failure.reason)
        assert.deepEqual(s.inputsOf("remove"), [{ sessionID: CHILD }])
        assert.equal(s.inputsOf("attach").length, failure.attached ? 1 : 0)
        assert.deepEqual(
            s.methods().filter((method) => ["prompt", "wait", "context"].includes(method)),
            [],
        )
        assert.deepEqual(s.logs, [{ role: "worker", stage: failure.stage, outcome: "error" }])
    })
}

test("a successful spawn releases its hold", async () => {
    // Arrange
    const s = scenario()

    // Act
    const result = await spawnTask(s.deps, input())

    // Assert
    assert.equal(result.session, CHILD)
    assert.deepEqual(s.activity.read(CALLER), { holds: [], lastReleasedAt: 100 })
})

test("a pre-prompt failure releases its hold", async () => {
    // Arrange
    const s = scenario({ attachWorker: deniedAttach })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /attach denied/)
    assert.deepEqual(s.activity.read(CALLER), { holds: [], lastReleasedAt: 100 })
})

test("a post-prompt failure releases its hold", async () => {
    // Arrange
    const s = scenario({ session: (base) => crashingSessionClient(base, "wait") })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /failed after prompt/)
    assert.deepEqual(s.activity.read(CALLER), { holds: [], lastReleasedAt: 100 })
})

test("guardrail: a rejected target records no bind or prompt and no activity", async () => {
    // Arrange
    const s = scenario({ target: { task: "T-other" } })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /mismatched target/)
    assert.deepEqual(s.methods(), ["spawn_target"])
    assert.deepEqual(s.inputsOf("attach"), [])
    assert.deepEqual(s.inputsOf("prompt"), [])
    assert.deepEqual(s.activity.read(CALLER), { holds: [], lastReleasedAt: null })
})

test("readback retries until the host reports the worktree", async () => {
    // Arrange
    const s = scenario({ session: (base) => delayedReadbackSessionClient(base) })

    // Act
    const result = await spawnTask(s.deps, input())

    // Assert
    assert.equal(result.directory, WORKTREE)
    assert.deepEqual(s.sleeps, [SPAWN_READBACK_DELAY_MS])
})

test("readback gives up after a bounded number of attempts", async () => {
    // Arrange
    const s = scenario({ session: ignoredMoveSessionClient })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /readback failed/)
    assert.equal(s.inputsOf("get").length, SPAWN_READBACK_ATTEMPTS)
    assert.deepEqual(
        s.sleeps,
        Array.from({ length: SPAWN_READBACK_ATTEMPTS - 1 }, () => SPAWN_READBACK_DELAY_MS),
    )
})

test("a failed cleanup reports both failures and the child id", async () => {
    // Arrange
    const s = scenario({ session: (base) => crashingSessionClient(base, "move", "remove") })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /fleet_spawn failed \(host denied\) and failed to remove child ses_created/)
})

for (const point of ["wait", "context"] as const) {
    test(`a ${point} failure keeps the child and reports its id`, async () => {
        // Arrange
        const s = scenario({ session: (base) => crashingSessionClient(base, point) })

        // Act
        const attempt = spawnTask(s.deps, input())

        // Assert
        await assert.rejects(attempt, /session ses_created failed after prompt: host denied/)
        assert.deepEqual(s.inputsOf("remove"), [])
        assert.deepEqual(s.logs, [{ role: "worker", stage: "reply", outcome: "error" }])
    })
}

const assistant = (...texts: string[]): SessionMessage => ({
    type: "assistant",
    content: [{ type: "reasoning", text: "hidden" }, ...texts.map((text) => ({ type: "text", text }))],
})

test("the reply joins the text parts of the last assistant message", async () => {
    // Arrange
    const s = scenario({
        session: (base) =>
            replyingSessionClient(base, [
                assistant("older"),
                assistant("first part", "second part"),
                { type: "user", text: "trailing" },
            ]),
    })

    // Act
    const result = await spawnTask(s.deps, input())

    // Assert
    assert.equal(result.reply, "first part\nsecond part")
})

const UNUSABLE_REPLIES: ReadonlyArray<readonly [string, readonly SessionMessage[], RegExp]> = [
    ["no assistant message", [{ type: "user", text: "only input" }], /ses_created.*no reply/],
    ["no text part", [{ type: "assistant", content: [{ type: "tool" }] }], /ses_created.*no reply/],
    ["no content", [{ type: "assistant" }], /ses_created.*no reply/],
    [
        "a message error",
        [{ type: "assistant", content: [{ type: "text", text: "partial" }], error: { message: "model failed" } }],
        /ses_created.*model failed/,
    ],
    ["an error without a message", [{ type: "assistant", error: {} }], /ses_created.*unknown error/],
]

for (const [name, messages, reason] of UNUSABLE_REPLIES) {
    test(`a child ending with ${name} fails and names the session`, async () => {
        // Arrange
        const s = scenario({ session: (base) => replyingSessionClient(base, messages) })

        // Act
        const attempt = spawnTask(s.deps, input())

        // Assert
        await assert.rejects(attempt, reason)
    })
}

test("message text skips parts without text", () => {
    // Arrange
    const message: SessionMessage = { type: "assistant", content: [{ type: "text" }, { type: "text", text: "kept" }] }

    // Act
    const text = messageText(message)

    // Assert
    assert.equal(text, "kept")
})

test("a non-Error failure keeps its text", async () => {
    // Arrange
    const s = scenario({ attachWorker: stringAttachFailure })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(attempt, /bind string/)
})

test("a non-Error failure during failed cleanup keeps both failure texts", async () => {
    // Arrange
    const s = scenario({
        session: (base) => crashingSessionClient(base, "remove"),
        attachWorker: stringAttachFailure,
    })

    // Act
    const attempt = spawnTask(s.deps, input())

    // Assert
    await assert.rejects(
        attempt,
        /fleet_spawn failed \(bind string\) and failed to remove child ses_created \(host denied\)/,
    )
})
