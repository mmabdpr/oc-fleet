import type { SessionCommand, SessionMessage, SessionModel, SessionQuery, SessionRecord } from "./ports.ts"
import type { SpawnActivity } from "./spawn-activity.ts"

export const SPAWN_READBACK_ATTEMPTS = 20
export const SPAWN_READBACK_DELAY_MS = 100
export const SPAWN_ROLES = ["worker", "reviewer", "verifier", "architect", "scout"] as const
export type SpawnRole = (typeof SPAWN_ROLES)[number]

const ROLE_AGENTS: Readonly<Record<SpawnRole, string>> = {
    worker: "fleet-worker",
    reviewer: "fleet-reviewer",
    verifier: "fleet-verifier",
    architect: "fleet-architect",
    scout: "fleet-scout",
}

const CALLER_AGENTS = new Set(["fleet", "fleet-loop"])

export interface SpawnTaskInput {
    readonly id: string
    readonly role: SpawnRole
    readonly slot: string
    readonly brief: string
    readonly model?: string
}

export interface SpawnTargetResult {
    readonly task: string
    readonly role: SpawnRole
    readonly directory: string
    readonly branch: string
}

export type SpawnStage = "authorize" | "target" | "create" | "move" | "readback" | "attach" | "prompt" | "reply"

/** One broker outcome. It carries no brief, reply, or identifier. */
export interface SpawnLogRecord {
    readonly role: SpawnRole | "unknown"
    readonly stage: SpawnStage
    readonly outcome: "ok" | "error"
}

export interface SpawnTaskDeps {
    readonly caller: { readonly id: string; readonly agent: string }
    readonly session: SessionQuery & SessionCommand
    readonly spawnActivity: SpawnActivity
    readonly spawnTarget: (input: { id: string; role: string }) => Promise<SpawnTargetResult>
    readonly attachWorker: (input: { id: string; session: string }) => Promise<void>
    readonly sleep: (milliseconds: number) => Promise<void>
    readonly log: (record: SpawnLogRecord) => void
}

export interface SpawnTaskResult {
    readonly session: string
    readonly role: SpawnRole
    readonly directory: string
    readonly reply: string
}

function messageOf(error: unknown): string {
    return error instanceof Error ? error.message : String(error)
}

function normalizedAgent(agent: string): string {
    return agent
        .trim()
        .toLowerCase()
        .replace(/^.*[\\/]/, "")
}

function parseModel(value: string): SessionModel {
    const trimmed = value.trim()
    const hash = trimmed.indexOf("#")
    const head = hash >= 0 ? trimmed.slice(0, hash) : trimmed
    const variant = hash >= 0 ? trimmed.slice(hash + 1) : undefined
    const slash = head.indexOf("/")
    if (slash <= 0 || slash === head.length - 1 || (variant !== undefined && variant.length === 0)) {
        throw new Error("fleet_spawn model must be provider/model[#variant]")
    }
    const providerID = head.slice(0, slash)
    const id = head.slice(slash + 1)
    return variant === undefined ? { providerID, id } : { providerID, id, variant }
}

function validateInput(input: SpawnTaskInput): SessionModel | undefined {
    if (input.id.trim().length === 0) throw new Error("fleet_spawn requires a task id")
    if (!SPAWN_ROLES.includes(input.role)) throw new Error(`fleet_spawn role is invalid: ${String(input.role)}`)
    if (input.slot.trim().length === 0) throw new Error("fleet_spawn requires a slot")
    if (input.brief.trim().length === 0) throw new Error("fleet_spawn requires a brief")
    if (input.model === undefined) return undefined
    if (input.model.trim().length === 0) throw new Error("fleet_spawn model is empty")
    return parseModel(input.model)
}

function validateCaller(agent: string): void {
    const normalized = normalizedAgent(agent)
    if (!CALLER_AGENTS.has(normalized)) {
        throw new Error(`fleet_spawn caller must be fleet or fleet-loop, got ${agent}`)
    }
}

type ExpectedChild = {
    readonly id: string
    readonly directory: string
    readonly parentID: string
    readonly agent: string
}

function mismatchReason(record: SessionRecord, { id, directory, parentID, agent }: ExpectedChild): string | undefined {
    if (record.id !== id) return "session mismatch"
    if (record.location?.directory !== directory) return "directory mismatch"
    if ((record.parentID ?? null) !== parentID) return "parent mismatch"
    if (record.agent !== agent) return "role mismatch"
    if (record.time.archived !== undefined) return "session archived"
    return undefined
}

async function readBack(
    session: SessionQuery,
    expected: ExpectedChild,
    sleep: (milliseconds: number) => Promise<void>,
): Promise<void> {
    let last: string | undefined
    for (let attempt = 0; attempt < SPAWN_READBACK_ATTEMPTS; attempt += 1) {
        if (attempt > 0) await sleep(SPAWN_READBACK_DELAY_MS)
        last = mismatchReason(await session.get(expected.id), expected)
        if (last === undefined) return
    }
    throw new Error(`readback failed: ${last}`)
}

/** The ordered text parts of one SDK-shaped assistant message. */
export function messageText(message: SessionMessage): string {
    return (message.content ?? [])
        .flatMap((part) => (part.type === "text" && part.text !== undefined ? [part.text] : []))
        .join("\n")
}

function replyFromContext(messages: readonly SessionMessage[]): string {
    const last = messages.findLast((message) => message.type === "assistant")
    if (last?.error) throw new Error(`the agent ended with an error: ${last.error.message ?? "unknown error"}`)
    const reply = last === undefined ? "" : messageText(last)
    if (reply.length === 0) throw new Error("the agent returned no reply")
    return reply
}

function checkedTarget(target: SpawnTargetResult, input: SpawnTaskInput): SpawnTargetResult {
    if (
        target.task !== input.id ||
        target.role !== input.role ||
        target.directory.trim().length === 0 ||
        target.branch.trim().length === 0
    ) {
        throw new Error(`spawn_target returned a mismatched target for ${input.id}/${input.role}`)
    }
    return target
}

async function removeAfterFailure(session: SessionCommand, childID: string, failure: unknown): Promise<void> {
    try {
        await session.remove(childID)
    } catch (removeError) {
        throw new Error(
            `fleet_spawn failed (${messageOf(failure)}) and failed to remove child ${childID} (${messageOf(removeError)})`,
            { cause: removeError },
        )
    }
}

async function runSpawn(
    deps: SpawnTaskDeps,
    input: SpawnTaskInput,
    enter: (stage: SpawnStage) => void,
): Promise<SpawnTaskResult> {
    validateCaller(deps.caller.agent)
    const model = validateInput(input)
    if (!deps.session.canMove()) {
        throw new Error("session host does not support move")
    }

    enter("target")
    const target = checkedTarget(await deps.spawnTarget({ id: input.id, role: input.role }), input)

    enter("create")
    const agent = ROLE_AGENTS[input.role]
    const child = await deps.session.create({
        title: `Fleet ${input.role} ${input.slot} ${input.id}`,
        agent,
        parentID: deps.caller.id,
        ...(model === undefined ? {} : { model }),
    })

    const release = deps.spawnActivity.hold(deps.caller.id, child.id)
    try {
        // Until the prompt is accepted a failure removes the child, so no agent is
        // left running outside its worktree or without its brief.
        try {
            enter("move")
            await deps.session.move(child.id, target.directory)
            enter("readback")
            const expected = { id: child.id, directory: target.directory, parentID: deps.caller.id, agent }
            await readBack(deps.session, expected, deps.sleep)
            if (input.role === "worker") {
                enter("attach")
                await deps.attachWorker({ id: input.id, session: child.id })
            }
            enter("prompt")
            await deps.session.prompt({ sessionID: child.id, text: input.brief, delivery: "queue" })
        } catch (error) {
            await removeAfterFailure(deps.session, child.id, error)
            throw error
        }

        enter("reply")
        try {
            await deps.session.wait(child.id)
            const reply = replyFromContext(await deps.session.context(child.id))
            return { session: child.id, role: input.role, directory: target.directory, reply }
        } catch (error) {
            throw new Error(`fleet_spawn session ${child.id} failed after prompt: ${messageOf(error)}`, {
                cause: error,
            })
        }
    } finally {
        release()
    }
}

export async function spawnTask(deps: SpawnTaskDeps, input: SpawnTaskInput): Promise<SpawnTaskResult> {
    const role = SPAWN_ROLES.includes(input.role) ? input.role : "unknown"
    let stage: SpawnStage = "authorize"
    try {
        const result = await runSpawn(deps, input, (next) => {
            stage = next
        })
        deps.log({ role, stage, outcome: "ok" })
        return result
    } catch (error) {
        deps.log({ role, stage, outcome: "error" })
        throw error
    }
}
