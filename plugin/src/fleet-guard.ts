// The Fleet permission hook covers the orchestrator sessions and the worker
// role. Task child roles (reviewer, verifier, architect, scout) rely on their
// own host agent permissions instead: they are restricted to read-only tools
// and are not offered the delegation or shell-write tools. The wrapper still
// rejects task-bound targets named by any Fleet caller.
const FLEET_AGENT_IDS = new Set(["fleet", "fleet-loop", "fleet-worker"])

const SHELL_TOOLS = new Set([
    "bash",
    "shell",
    "execute",
    "exec",
    "terminal",
    "command",
    "powershell",
    "pwsh",
    "cmd",
    "run",
])

const WRAPPERS = new Set([
    "sudo",
    "command",
    "exec",
    "time",
    "nohup",
    "nice",
    "stdbuf",
    "timeout",
    "env",
    "xargs",
    "eval",
])

const PACKAGE_RUNNERS = new Set(["npx", "bunx", "npm", "pnpm", "yarn", "bun"])
const SHELLS = new Set(["sh", "bash", "zsh", "dash", "ksh", "fish", "cmd", "powershell", "pwsh"])
const OPTIONS_WITH_VALUE = new Set(["-u", "-g", "-p", "-C", "-h", "-r", "-t", "-U", "-n", "-o", "-e", "-s", "-S"])

export const MANUAL_SESSION_BAN =
    "Manual session creation and the opencode CLI are forbidden for Fleet sessions. " +
    "Use `fleet_spawn` for task-bound agents and the `subagent` tool only for scouts without a task. " +
    "Top-level sessions bypass Fleet parentage."

export const RAW_SUBAGENT_BAN =
    "Raw subagent calls for task-bound Fleet roles are forbidden. " +
    "Use fleet_spawn to start task agents in their assigned worktree."

export const FLEET_RESUME_BAN =
    "Resuming a Fleet agent, or a session with no named agent, through raw subagent is forbidden. Use Fleet tools."

export interface ToolGuardEvent {
    agent: string
    tool: string
    input: unknown
}

const FLEET_AGENT_TARGETS = new Set([
    "fleet",
    "fleet-loop",
    "fleet-worker",
    "fleet-reviewer",
    "fleet-verifier",
    "fleet-architect",
    "fleet-scout",
    "worker",
    "reviewer",
    "verifier",
    "architect",
    "scout",
])

const TASK_BOUND_TARGETS = new Set([
    "fleet-worker",
    "fleet-reviewer",
    "fleet-verifier",
    "fleet-architect",
    "worker",
    "reviewer",
    "verifier",
    "architect",
])

/** Reject manual OpenCode CLI use and raw task-agent subagents from Fleet agents. */
export function assertFleetToolAllowed(event: ToolGuardEvent): void {
    if (!isFleetAgent(event.agent)) return
    if (event.tool.toLowerCase() === "subagent") {
        assertRawSubagentAllowed(event.input)
        return
    }
    if (!SHELL_TOOLS.has(event.tool.toLowerCase())) return
    const command = commandText(event.input)
    if (command && invokesOpencode(command)) {
        throw new Error(MANUAL_SESSION_BAN)
    }
}

function assertRawSubagentAllowed(input: unknown): void {
    const record = inputObject(input)
    const target = normalizedTarget(subagentTarget(record))
    const resuming = namesSession(record)
    // A resume that names no agent could reopen a task-bound Fleet session.
    if (resuming && (target === undefined || FLEET_AGENT_TARGETS.has(target))) {
        throw new Error(FLEET_RESUME_BAN)
    }
    if (target === undefined) return
    if (TASK_BOUND_TARGETS.has(target)) {
        throw new Error(RAW_SUBAGENT_BAN)
    }
    if ((target === "fleet-scout" || target === "scout") && namesTask(record)) {
        throw new Error(RAW_SUBAGENT_BAN)
    }
}

function inputObject(input: unknown): Record<string, unknown> {
    if (typeof input !== "object" || input === null || Array.isArray(input)) return {}
    return input as Record<string, unknown>
}

function subagentTarget(record: Record<string, unknown>): string | undefined {
    for (const key of ["agent", "role", "subagent_type", "subagent", "target"]) {
        const value = record[key]
        if (typeof value === "string" && value.trim().length > 0) return value
    }
    return undefined
}

function normalizedTarget(target: string | undefined): string | undefined {
    if (target === undefined) return undefined
    const parts = target.trim().toLowerCase().split(/[\\/]/)
    return parts[parts.length - 1]
}

function namesSession(record: Record<string, unknown>): boolean {
    for (const key of ["resume", "session", "sessionID", "session_id", "resume_session"]) {
        const value = record[key]
        if (typeof value === "string" && value.trim().length > 0) return true
        if (value === true) return true
    }
    return false
}

/**
 * Heuristic: a scout call names a task when it has a task or id field, or its
 * free text contains a `T-<digits>` identifier. A task described without its
 * identifier is not detected.
 */
function namesTask(record: Record<string, unknown>): boolean {
    for (const key of ["task", "task_id", "id"]) {
        const value = record[key]
        if (typeof value === "string" && value.trim().length > 0) return true
    }
    for (const key of ["prompt", "description", "brief", "text", "title"]) {
        const value = record[key]
        if (typeof value === "string" && /\bT-\d+\b/i.test(value)) return true
    }
    return false
}

export function isFleetAgent(agent: string): boolean {
    const normalized = agent.trim().toLowerCase().split(/[\\/]/).pop()
    return normalized !== undefined && FLEET_AGENT_IDS.has(normalized)
}

/** True when a shell command invokes the OpenCode CLI, including absolute paths and wrappers. */
export function invokesOpencode(command: string, depth = 0): boolean {
    if (depth > 5) return false
    // Treat Windows separators like POSIX for command-word matching.
    const source = command.replace(/\\/g, "/")

    // Command substitutions execute even inside double quotes.
    for (const nested of substitutions(source)) {
        if (invokesOpencode(nested, depth + 1)) return true
    }

    for (const segment of segments(source)) {
        const tokens = words(segment)
        if (tokens.length > 0 && segmentInvokes(tokens, depth)) return true
    }
    return false
}

function segmentInvokes(input: string[], depth: number): boolean {
    const tokens = [...input]
    let index = 0

    while (index < tokens.length) {
        const token = tokens[index]
        const base = baseWord(token)

        if (assignment(token)) {
            index += 1
            continue
        }

        if (PACKAGE_RUNNERS.has(base)) {
            index = skipPackageRunner(tokens, index)
            continue
        }

        if (WRAPPERS.has(base)) {
            if (base === "eval" || base === "xargs") {
                return invokesOpencode(tokens.slice(index + 1).join(" "), depth + 1)
            }
            index = skipWrapper(tokens, index, base)
            continue
        }

        if (SHELLS.has(base)) {
            return shellInvokes(tokens, index, depth)
        }

        return isOpencode(base)
    }

    return false
}

function skipPackageRunner(tokens: string[], start: number): number {
    let index = start + 1
    while (index < tokens.length && tokens[index].startsWith("-")) index += 1
    if (index < tokens.length && ["exec", "dlx", "x"].includes(tokens[index])) index += 1
    while (index < tokens.length && tokens[index] === "--") index += 1
    return index
}

function skipWrapper(tokens: string[], start: number, base: string): number {
    let index = start + 1
    if (base === "timeout" && index < tokens.length) {
        index += 1
    }
    while (index < tokens.length && tokens[index].startsWith("-")) {
        const option = tokens[index]
        index += OPTIONS_WITH_VALUE.has(option) ? 2 : 1
    }
    while (index < tokens.length && assignment(tokens[index])) index += 1
    return index
}

function shellInvokes(tokens: string[], index: number, depth: number): boolean {
    const commandIndex = shellCommandIndex(tokens, index + 1)
    if (commandIndex >= 0 && commandIndex + 1 < tokens.length) {
        return invokesOpencode(tokens[commandIndex + 1], depth + 1)
    }
    return false
}

function shellCommandIndex(tokens: string[], start: number): number {
    for (let index = start; index < tokens.length; index += 1) {
        const token = tokens[index].toLowerCase()
        if (token === "-c" || token === "--command" || token === "/c" || token === "-command") {
            return index
        }
        if (/^-[a-z]*c[a-z]*$/.test(token)) return index
    }
    return -1
}

function segments(command: string): string[] {
    const output: string[] = []
    let current = ""
    let quote: string | null = null

    for (const character of command) {
        if (quote) {
            current += character
            if (character === quote) quote = null
            continue
        }
        if (character === "'" || character === '"' || character === "`") {
            quote = character
            current += character
            continue
        }
        if (";\n\r&|()".includes(character)) {
            output.push(current)
            current = ""
            continue
        }
        current += character
    }
    output.push(current)
    return output
}

function words(segment: string): string[] {
    const output: string[] = []
    let current = ""
    let quote: string | null = null

    const push = () => {
        if (current.length > 0) output.push(current)
        current = ""
    }

    for (const character of segment) {
        if (quote) {
            if (character === quote) quote = null
            else current += character
            continue
        }
        if (character === "'" || character === '"' || character === "`") {
            quote = character
            continue
        }
        if (/\s/.test(character)) {
            push()
            continue
        }
        current += character
    }
    push()
    return output
}

function substitutions(command: string): string[] {
    const output: string[] = []
    for (const match of command.matchAll(/\$\(([^()]*)\)/g)) {
        if (match[1]) output.push(match[1])
    }
    for (const match of command.matchAll(/`([^`]*)`/g)) {
        if (match[1]) output.push(match[1])
    }
    return output
}

function assignment(token: string): boolean {
    return /^[A-Za-z_][A-Za-z0-9_]*=/.test(token)
}

function baseWord(token: string): string {
    const parts = token
        .trim()
        .replace(/^[(&]+|[);]+$/g, "")
        .replace(/\\/g, "/")
        .split("/")
    return parts[parts.length - 1].toLowerCase().replace(/\.(exe|cmd|bat|ps1)$/, "")
}

function isOpencode(token: string): boolean {
    return baseWord(token) === "opencode"
}

function commandText(input: unknown): string | undefined {
    if (typeof input === "string") return input
    if (typeof input !== "object" || input === null) return undefined
    const record = input as Record<string, unknown>
    for (const key of ["command", "cmd", "script", "shell"]) {
        const value = record[key]
        if (typeof value === "string" && value.trim().length > 0) return value
        if (Array.isArray(value) && value.every((item) => typeof item === "string")) {
            return value.join(" ")
        }
    }
    if (Array.isArray(record.args) && record.args.every((item) => typeof item === "string")) {
        return record.args.join(" ")
    }
    return undefined
}
