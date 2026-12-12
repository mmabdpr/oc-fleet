import type { BoardTask, Delivery } from "./tui-types"

export const LANES = [
    { id: "all", title: "All" },
    { id: "backlog", title: "Backlog" },
    { id: "ready", title: "Ready" },
    { id: "doing", title: "Doing" },
    { id: "review", title: "Review" },
    { id: "blocked", title: "Blocked" },
    { id: "done", title: "Done" },
    { id: "cancelled", title: "Cancelled" },
    { id: "archived", title: "Archived" },
] as const

export type LaneId = (typeof LANES)[number]["id"]

export function clamp(value: number, min: number, max: number): number {
    return Math.max(min, Math.min(max, value))
}

export function bar(value: number, max: number, width = 10, fill = "█", empty = "░"): string {
    const size = Math.max(1, Math.floor(width))
    const ratio = max <= 0 ? 0 : clamp(value / max, 0, 1)
    const filled = Math.round(ratio * size)
    return `${fill.repeat(filled)}${empty.repeat(size - filled)}`
}

export function sparkline(values: readonly number[], width = 8): string {
    const glyphs = "▁▂▃▄▅▆▇█"
    const data = values.slice(-Math.max(1, Math.floor(width)))
    if (data.length === 0) return ""
    const min = Math.min(...data)
    const max = Math.max(...data)
    if (max === min) return "▄".repeat(data.length)
    return data.map((value) => glyphs[Math.round(((value - min) / (max - min)) * (glyphs.length - 1))]).join("")
}

export function percent(value: number, digits = 0): string {
    return `${(clamp(value, 0, 1) * 100).toFixed(digits)}%`
}

export function formatMinutes(minutes?: number): string {
    if (minutes === undefined || !Number.isFinite(minutes)) return "—"
    if (minutes < 60) return `${Math.round(minutes)}m`
    const hours = Math.floor(minutes / 60)
    const rest = Math.round(minutes % 60)
    return rest === 0 ? `${hours}h` : `${hours}h ${rest}m`
}

export function truncate(value: string, width: number): string {
    const size = Math.max(1, Math.floor(width))
    if (value.length <= size) return value
    if (size <= 1) return "…"
    return `${value.slice(0, size - 1)}…`
}

export function formatWhen(value?: string): string {
    if (!value) return "—"
    return value.replace("T", " ").replace("Z", "")
}

export function laneCounts(tasks: readonly BoardTask[]): Record<LaneId, number> {
    const counts: Record<LaneId, number> = {
        all: 0,
        backlog: 0,
        ready: 0,
        doing: 0,
        review: 0,
        blocked: 0,
        done: 0,
        cancelled: 0,
        archived: 0,
    }
    for (const task of tasks) {
        if (task.archived_at) {
            counts.archived += 1
            continue
        }
        const lane = LANES.find((item) => item.id === task.status)
        if (lane && lane.id !== "all") counts[lane.id] += 1
        counts.all += 1
    }
    return counts
}

export function taskMatches(task: BoardTask, query: string): boolean {
    const needle = query.trim().toLowerCase()
    if (needle.length === 0) return true
    return [task.id, task.title, task.owner ?? "", task.sync_reference ?? "", ...(task.touches ?? [])].some((value) =>
        value.toLowerCase().includes(needle),
    )
}

export function filterTasks(
    tasks: readonly BoardTask[],
    lane: LaneId,
    query: string,
    includeArchived = false,
): BoardTask[] {
    return tasks.filter((task) => {
        if (!includeArchived && lane !== "archived" && task.archived_at) return false
        if (lane === "archived" && !task.archived_at) return false
        if (lane !== "all" && lane !== "archived" && task.status !== lane) return false
        return taskMatches(task, query)
    })
}

export function taskFlags(task: BoardTask): string[] {
    const flags: string[] = []
    if (task.owner) flags.push(`owner ${task.owner}`)
    if (task.deps.length > 0) flags.push(`deps ${task.deps.length}`)
    if (task.review_count > 0) flags.push(`review ${task.approvals}/${task.review_count}`)
    if (task.verify_required) flags.push(task.verified ? "verified" : "verify required")
    if (task.lease_expired) flags.push("lease expired")
    if (task.integrated_at) flags.push("integrated")
    if (task.delivery?.merged) flags.push("merged")
    else if (task.delivery?.pull_request_number) flags.push(`PR #${task.delivery.pull_request_number}`)
    if (task.sync_reference) flags.push(`sync ${task.sync_reference}`)
    if (task.blocked_reason)
        flags.push(`${task.status === "cancelled" ? "cancelled" : "blocked"}: ${task.blocked_reason}`)
    return flags
}

export function deliverySummary(delivery?: Delivery): string {
    if (!delivery) return "no delivery"
    const pr = delivery.pull_request_number ? `#${delivery.pull_request_number}` : "PR"
    const checks = `${delivery.checks_passing ?? 0}/${delivery.checks_total ?? 0} ${delivery.checks_state ?? "?"}`
    const review = delivery.review_state ?? "?"
    const merge = delivery.merged_at
        ? `merged ${formatWhen(delivery.merged_at)}`
        : (delivery.mergeable ?? delivery.merge_state ?? "merge ?")
    return `${pr} · CI ${checks} · review ${review} · ${merge}`
}

export function deliveryBar(delivery?: Delivery, width = 8): string {
    const total = delivery?.checks_total ?? 0
    if (!delivery || total === 0) return `CI ${bar(0, 1, width)} —`
    const passing = delivery.checks_passing ?? 0
    return `CI ${bar(passing, total, width)} ${passing}/${total}`
}

/**
 * TUI lane palette. The GUI palette in ./gui-controller.ts intentionally
 * differs in the `ready` and `cancelled` lanes; see that statusTone comment
 * before consolidating the two helpers.
 */
export function statusTone(status: string): string {
    switch (status) {
        case "doing":
            return "#61afef"
        case "review":
            return "#c678dd"
        case "done":
            return "#98c379"
        case "blocked":
            return "#e06c75"
        case "cancelled":
            return "#777777"
        case "ready":
            return "#e5c07b"
        default:
            return "#d19a66"
    }
}

export function riskTone(risk: string): string {
    return risk === "risky" ? "#e06c75" : risk === "standard" ? "#61afef" : "#98c379"
}

export function verdictTone(verdict: string): string {
    return verdict.startsWith("APPROVE") ? "#98c379" : verdict === "BLOCK" ? "#e06c75" : "#d19a66"
}

export type MarkdownBlock = {
    kind: "heading" | "text" | "bullet" | "code"
    level?: number
    text: string
}

function isWhitespace(char: string): boolean {
    return char.trim().length === 0
}

function skipWhitespace(line: string, start: number): number {
    let index = start
    while (index < line.length && isWhitespace(line[index])) index += 1
    return index
}

export function parseMarkdown(text: string): MarkdownBlock[] {
    const blocks: MarkdownBlock[] = []
    let code: string[] | null = null
    for (const raw of text.split("\n")) {
        if (raw.trimStart().startsWith("```")) {
            if (code) {
                blocks.push({ kind: "code", text: code.join("\n") })
                code = null
            } else {
                code = []
            }
            continue
        }
        if (code) {
            code.push(raw)
            continue
        }
        const line = raw.trimEnd()
        if (line.trim().length === 0) continue
        let level = 0
        while (level < 4 && line[level] === "#") level += 1
        if (level > 0 && level < line.length && isWhitespace(line[level])) {
            blocks.push({ kind: "heading", level, text: line.slice(skipWhitespace(line, level)) })
            continue
        }
        const marker = line[0]
        if ((marker === "-" || marker === "*") && line.length > 1 && isWhitespace(line[1])) {
            blocks.push({ kind: "bullet", text: line.slice(skipWhitespace(line, 1)) })
            continue
        }
        blocks.push({ kind: "text", text: line })
    }
    if (code && code.length > 0) blocks.push({ kind: "code", text: code.join("\n") })
    return blocks
}
