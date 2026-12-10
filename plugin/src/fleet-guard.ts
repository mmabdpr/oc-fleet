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
    "Use Fleet tools and the `subagent` tool. Top-level sessions bypass Fleet parentage."

export type ToolGuardEvent = {
    agent: string
    tool: string
    input: unknown
}

/** Reject manual OpenCode CLI use from Fleet agents at tool-execution time. */
export function assertFleetToolAllowed(event: ToolGuardEvent): void {
    if (!isFleetAgent(event.agent)) return
    if (!SHELL_TOOLS.has(event.tool.toLowerCase())) return
    const command = commandText(event.input)
    if (command && invokesOpencode(command)) {
        throw new Error(MANUAL_SESSION_BAN)
    }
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
            index += 1
            while (index < tokens.length && tokens[index].startsWith("-")) index += 1
            if (index < tokens.length && ["exec", "dlx", "x"].includes(tokens[index])) index += 1
            while (index < tokens.length && tokens[index] === "--") index += 1
            continue
        }

        if (WRAPPERS.has(base)) {
            if (base === "eval" || base === "xargs") {
                return invokesOpencode(tokens.slice(index + 1).join(" "), depth + 1)
            }
            index += 1
            if (base === "timeout" && index < tokens.length) {
                index += 1
            }
            while (index < tokens.length && tokens[index].startsWith("-")) {
                const option = tokens[index]
                index += OPTIONS_WITH_VALUE.has(option) ? 2 : 1
            }
            while (index < tokens.length && assignment(tokens[index])) index += 1
            continue
        }

        if (SHELLS.has(base)) {
            const commandIndex = shellCommandIndex(tokens, index + 1)
            if (commandIndex >= 0 && commandIndex + 1 < tokens.length) {
                return invokesOpencode(tokens[commandIndex + 1], depth + 1)
            }
            return false
        }

        return isOpencode(base)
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
    let escape = false

    for (const character of command) {
        if (escape) {
            current += character
            escape = false
            continue
        }
        if (character === "\\" && quote !== "'") {
            current += character
            escape = true
            continue
        }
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
    let escape = false

    const push = () => {
        if (current.length > 0) output.push(current)
        current = ""
    }

    for (const character of segment) {
        if (escape) {
            current += character
            escape = false
            continue
        }
        if (character === "\\" && quote !== "'") {
            escape = true
            continue
        }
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
    return token
        .trim()
        .replace(/^[(&]+|[);]+$/g, "")
        .replace(/\\/g, "/")
        .split("/")
        .pop()!
        .toLowerCase()
        .replace(/\.(exe|cmd|bat|ps1)$/, "")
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
