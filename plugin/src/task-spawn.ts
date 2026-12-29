import type { SessionCommand, SessionMessage, SessionModel, SessionQuery, SessionRecord } from "./ports.ts"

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

export interface SpawnTaskDeps {
    readonly caller: { readonly id: string; readonly agent: string }
    readonly session: SessionQuery & SessionCommand
    readonly spawnTarget: (input: { id: string; role: string }) => Promise<SpawnTargetResult>
    readonly attachWorker: (input: { id: string; session: string }) => Promise<void>
    readonly sleep: (milliseconds: number) => Promise<void>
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

function mismatchReason(record: SessionRecord, directory: string, callerID: string, agent: string): string | undefined {
    if (record.location?.directory !== directory) return "directory mismatch"
    if ((record.parentID ?? null) !== callerID) return "parent mismatch"
    if (record.agent !== agent) return "role mismatch"
    if (record.time.archived !== undefined) return "session archived"
    return undefined
}

async function readBack(
    session: SessionQuery,
    childID: string,
    directory: string,
    callerID: string,
    agent: string,
    sleep: (milliseconds: number) => Promise<void>,
): Promise<SessionRecord> {
    let last = "no readback"
    for (let attempt = 0; attempt < SPAWN_READBACK_ATTEMPTS; attempt += 1) {
        const record = await session.get(childID)
        const reason = mismatchReason(record, directory, callerID, agent)
        if (reason === undefined) return record
        last = reason
        if (attempt < SPAWN_READBACK_ATTEMPTS - 1) {
            await sleep(SPAWN_READBACK_DELAY_MS)
        }
    }
    throw new Error(`readback failed: ${last}`)
}

function replyFromContext(messages: readonly SessionMessage[]): string {
    for (let index = messages.length - 1; index >= 0; index -= 1) {
        const message = messages[index]
        if (message?.type === "assistant") return message.text
    }
    return ""
}

export async function spawnTask(deps: SpawnTaskDeps, input: SpawnTaskInput): Promise<SpawnTaskResult> {
    validateCaller(deps.caller.agent)
    const model = validateInput(input)
    if (typeof deps.session.move !== "function") {
        throw new Error("session host does not support move")
    }

    const target = await deps.spawnTarget({ id: input.id, role: input.role })
    if (
        target.task !== input.id ||
        target.role !== input.role ||
        target.directory.trim().length === 0 ||
        target.branch.trim().length === 0
    ) {
        throw new Error(`spawn_target returned a mismatched target for ${input.id}/${input.role}`)
    }

    const agent = ROLE_AGENTS[input.role]
    const createInput = {
        title: `Fleet ${input.role} ${input.slot} ${input.id}`,
        agent,
        parentID: deps.caller.id,
        ...(model === undefined ? {} : { model }),
    }
    const child = await deps.session.create(createInput)
    const childID = child.id

    let failure: unknown
    try {
        const moved = await deps.session.move(childID, target.directory)
        if (!moved) throw new Error(`session move was rejected for ${childID}`)
        await readBack(deps.session, childID, target.directory, deps.caller.id, agent, deps.sleep)
        if (input.role === "worker") {
            await deps.attachWorker({ id: input.id, session: childID })
        }
        await deps.session.prompt({ sessionID: childID, text: input.brief, delivery: "queue" })
    } catch (error) {
        failure = error
    }
    if (failure !== undefined) {
        try {
            await deps.session.remove(childID)
        } catch (removeError) {
            throw new Error(
                `fleet_spawn failed (${messageOf(failure)}) and failed to remove child ${childID} (${messageOf(removeError)})`,
                { cause: removeError },
            )
        }
        throw failure instanceof Error ? failure : new Error(messageOf(failure))
    }

    try {
        await deps.session.wait(childID)
        const messages = await deps.session.context(childID)
        return {
            session: childID,
            role: input.role,
            directory: target.directory,
            reply: replyFromContext(messages),
        }
    } catch (error) {
        throw new Error(`fleet_spawn session ${childID} failed after prompt: ${messageOf(error)}`, {
            cause: error,
        })
    }
}
