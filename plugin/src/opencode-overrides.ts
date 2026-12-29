import { AGENT_MODEL_IDS, AGENT_MODEL_ROLES, type AgentModelRole, type AgentModelRouting } from "./loop-session.ts"
import type { PluginFilesystem, SessionModel } from "./ports.ts"

/** One agent model pin found in an OpenCode configuration file. */
export interface AgentModelOverride {
    readonly role: AgentModelRole
    readonly model: string
    readonly sourcePath: string
}

/** A configuration file that could not be read or parsed, so it cannot be trusted. */
export interface UnreadableOverrideFile {
    readonly sourcePath: string
    readonly error: string
}

export interface OverrideScan {
    readonly overrides: readonly AgentModelOverride[]
    readonly unreadable: readonly UnreadableOverrideFile[]
}

/** Process facts the scan needs, injected at the composition root. */
export interface OverrideEnvironment {
    readonly env: Readonly<Record<string, string | undefined>>
    readonly home: string
}

export interface ConflictingOverride {
    readonly source_path: string
    readonly model?: string
    readonly error?: string
}

export interface RoleModelStatus {
    readonly role: AgentModelRole
    readonly agent: string
    readonly effective: string
    readonly conflicts: readonly ConflictingOverride[]
}

export interface OverrideReport {
    readonly roles: readonly RoleModelStatus[]
    readonly conflicts: readonly (ConflictingOverride & { readonly role?: AgentModelRole })[]
    readonly clean: boolean
}

const CONFIG_NAMES = ["opencode.jsonc", "opencode.json"] as const

/** Remove `//` and block comments and trailing commas outside of strings. */
export function stripJsonc(text: string): string {
    let out = ""
    let inString = false
    for (let index = 0; index < text.length; index += 1) {
        const char = text[index]
        const next = index + 1 < text.length ? text[index + 1] : undefined
        if (inString) {
            out += char
            if (char === "\\") {
                out += next ?? ""
                index += 1
            } else if (char === '"') {
                inString = false
            }
        } else if (char === '"') {
            inString = true
            out += char
        } else if (char === "/" && next === "/") {
            while (index < text.length && text[index] !== "\n") index += 1
            out += "\n"
        } else if (char === "/" && next === "*") {
            const end = text.indexOf("*/", index + 2)
            index = end === -1 ? text.length : end + 1
        } else {
            out += char
        }
    }
    return out.replace(/,(\s*[}\]])/g, "$1")
}

/** Directories OpenCode reads user-level configuration from, highest precedence last. */
export function globalConfigDirs(environment: OverrideEnvironment, filesystem: PluginFilesystem): string[] {
    const xdg = environment.env.XDG_CONFIG_HOME?.trim()
    let base = filesystem.join(environment.home, ".config")
    if (xdg) base = xdg
    const dirs = [filesystem.join(base, "opencode")]
    const custom = environment.env.OPENCODE_CONFIG_DIR?.trim()
    if (custom) dirs.push(custom)
    return dirs
}

function modelOf(agentSection: unknown): string | undefined {
    if (typeof agentSection !== "object" || agentSection === null) return undefined
    const model = (agentSection as { model?: unknown }).model
    return typeof model === "string" && model.length > 0 ? model : undefined
}

function describe(error: unknown): string {
    return error instanceof Error ? error.message : String(error)
}

/**
 * Query: read every OpenCode user-level and project-level configuration file
 * and return the agent model pins that target fleet agents. Unparseable files
 * are reported, never ignored. This function never writes.
 */
export function readOpenCodeOverrides(
    filesystem: PluginFilesystem,
    projectRoot: string,
    environment: OverrideEnvironment,
): OverrideScan {
    const overrides: AgentModelOverride[] = []
    const unreadable: UnreadableOverrideFile[] = []
    const dirs = [...globalConfigDirs(environment, filesystem), projectRoot]
    for (const dir of dirs) {
        for (const name of CONFIG_NAMES) {
            const sourcePath = filesystem.join(dir, name)
            if (!filesystem.exists(sourcePath)) continue
            let parsed: unknown
            try {
                parsed = JSON.parse(stripJsonc(filesystem.read(sourcePath)))
            } catch (error) {
                unreadable.push({ sourcePath, error: describe(error) })
                continue
            }
            const agents =
                typeof parsed === "object" && parsed !== null ? (parsed as { agent?: unknown }).agent : undefined
            if (typeof agents !== "object" || agents === null) continue
            for (const role of AGENT_MODEL_ROLES) {
                const model = modelOf((agents as Record<string, unknown>)[AGENT_MODEL_IDS[role]])
                if (model !== undefined) overrides.push({ role, model, sourcePath })
            }
        }
    }
    return { overrides, unreadable }
}

/** Render a resolved model in the same `provider/model#variant` form as the config file. */
export function formatSessionModel(model: SessionModel): string {
    const base = `${model.providerID}/${model.id}`
    return model.variant === undefined ? base : `${base}#${model.variant}`
}

/**
 * Pure query: for each role, the effective model is always the one from
 * `.fleet/config.json`; any other pin that targets the same agent is a
 * conflict reported with its source file.
 */
export function detectOverrides(routing: AgentModelRouting, scan: OverrideScan): OverrideReport {
    const roles = AGENT_MODEL_ROLES.map((role): RoleModelStatus => {
        const effective = formatSessionModel(routing[role])
        const conflicts = scan.overrides
            .filter((entry) => entry.role === role && entry.model !== effective)
            .map((entry) => ({ source_path: entry.sourcePath, model: entry.model }))
        return { role, agent: AGENT_MODEL_IDS[role], effective, conflicts }
    })
    const conflicts = [
        ...roles.flatMap((entry) => entry.conflicts.map((conflict) => ({ ...conflict, role: entry.role }))),
        ...scan.unreadable.map((file) => ({ source_path: file.sourcePath, error: file.error })),
    ]
    return { roles, conflicts, clean: conflicts.length === 0 }
}
