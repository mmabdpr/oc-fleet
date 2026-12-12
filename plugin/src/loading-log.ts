import type { PluginFilesystem } from "./ports.ts"

export const LOADING_LOG_MAX_BYTES = 5 * 1024 * 1024
export const LOADING_LOG_RELATIVE = ".fleet/logs/loading.jsonl"

const SECRET_KEY = /(pass(word)?|secret|token|authorization|cookie|credential|api[-_]?key|private[-_]?key)/i
const PROMPT_KEY = /(prompt|body|content|message|input|command|cmd|script|args|env)/i
const SECRET_VALUE =
    /\b(gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{10,}|sk-[A-Za-z0-9_-]{20,}|Bearer\s+[A-Za-z0-9._~+/=-]{8,})\b/g
const SECRET_PAIR = /\b(token|secret|password|passwd|api[_-]?key|authorization)\s*[:=]\s*("[^"]*"|'[^']*'|\S+)/gi

export type LoadingLogData = Record<string, unknown>
export type LoadingLogOptions = {
    maxBytes?: number
    now?: Date
}

/** Narrow loading diagnostics writer and path resolver. */
export type LoadingLog = {
    path(root: string): string
    append(root: string, event: string, data?: LoadingLogData, options?: LoadingLogOptions): string
}

/** Build the loading diagnostics adapter over an injected filesystem port. */
export function createLoadingLog(filesystem: PluginFilesystem): LoadingLog {
    const path = (root: string): string => filesystem.resolve(root, LOADING_LOG_RELATIVE)
    return {
        path,
        append: (root, event, data = {}, options = {}) => {
            const target = path(root)
            try {
                filesystem.mkdir(filesystem.dirname(target))
                const entry: LoadingLogData = {
                    ...sanitizeRecord(data),
                    ts: (options.now ?? new Date()).toISOString(),
                    event: sanitizeString(event, 120),
                    root: filesystem.resolve(root),
                }
                const line = `${JSON.stringify(entry)}\n`
                const maxBytes = options.maxBytes ?? LOADING_LOG_MAX_BYTES
                if (filesystem.exists(target) && filesystem.stat(target).size + Buffer.byteLength(line) > maxBytes) {
                    const rotated = `${target}.1`
                    filesystem.remove(rotated)
                    // Rename is atomic; the next append creates a fresh active file.
                    filesystem.rename(target, rotated)
                }
                filesystem.append(target, line)
            } catch {
                // Diagnostics must never affect the board, engine, or UI.
            }
            return target
        },
    }
}

function sanitizeRecord(value: LoadingLogData): LoadingLogData {
    const output: LoadingLogData = {}
    for (const [key, item] of Object.entries(value)) {
        if (item === undefined) continue
        if (SECRET_KEY.test(key)) {
            output[key] = "[redacted]"
            continue
        }
        if (PROMPT_KEY.test(key)) {
            output[key] = "[redacted]"
            continue
        }
        output[key] = sanitizeValue(item)
    }
    return output
}

function sanitizeValue(value: unknown, depth = 0): unknown {
    if (depth > 3) return "[truncated]"
    if (typeof value === "string") return sanitizeString(value, 400)
    if (typeof value === "number" || typeof value === "boolean" || value === null) return value
    if (Array.isArray(value)) return value.slice(0, 20).map((item) => sanitizeValue(item, depth + 1))
    if (typeof value === "object") return sanitizeRecord(value as LoadingLogData)
    if (typeof value === "bigint") return value.toString()
    if (typeof value === "symbol") return value.description ?? "symbol"
    return "[unserializable]"
}

function sanitizeString(value: string, limit: number): string {
    const redacted = value
        .replace(SECRET_VALUE, "[redacted]")
        .replace(SECRET_PAIR, (_match, key: string) => `${key}=[redacted]`)
    return redacted.length > limit ? `${redacted.slice(0, limit)}…` : redacted
}
