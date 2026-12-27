import type { BoardTask, Delivery } from "./tui-types"

export const LANES = [
    { id: "all", title: "All" },
    { id: "backlog", title: "Backlog" },
    { id: "ready", title: "Ready" },
    { id: "doing", title: "In progress" },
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

/**
 * Code points that occupy two terminal cells. Generated from the Unicode
 * 17.0.0 EastAsianWidth.txt W/F ranges and emoji-data.txt Emoji_Presentation
 * ranges, plus the emoji and symbol blocks terminals commonly paint
 * double-width where East_Asian_Width is Neutral or Ambiguous. The table is
 * checked in so width measurement never touches the network; regenerate it
 * from the UCD when the Unicode version changes.
 */
const WIDE_RANGES: ReadonlyArray<readonly [number, number]> = [
    [0x1100, 0x115f],
    [0x231a, 0x231b],
    [0x2329, 0x232a],
    [0x23e9, 0x23ec],
    [0x23f0, 0x23f0],
    [0x23f3, 0x23f3],
    [0x25fd, 0x25fe],
    [0x2614, 0x2615],
    [0x2630, 0x2637],
    [0x2648, 0x2653],
    [0x267f, 0x267f],
    [0x268a, 0x268f],
    [0x2693, 0x2693],
    [0x26a1, 0x26a1],
    [0x26aa, 0x26ab],
    [0x26bd, 0x26be],
    [0x26c4, 0x26c5],
    [0x26ce, 0x26ce],
    [0x26d4, 0x26d4],
    [0x26ea, 0x26ea],
    [0x26f2, 0x26f3],
    [0x26f5, 0x26f5],
    [0x26fa, 0x26fa],
    [0x26fd, 0x26fd],
    [0x2705, 0x2705],
    [0x270a, 0x270b],
    [0x2728, 0x2728],
    [0x274c, 0x274c],
    [0x274e, 0x274e],
    [0x2753, 0x2755],
    [0x2757, 0x2757],
    [0x2795, 0x2797],
    [0x27b0, 0x27b0],
    [0x27bf, 0x27bf],
    [0x2b1b, 0x2b1c],
    [0x2b50, 0x2b50],
    [0x2b55, 0x2b55],
    [0x2e80, 0x2e99],
    [0x2e9b, 0x2ef3],
    [0x2f00, 0x2fd5],
    [0x2ff0, 0x303e],
    [0x3041, 0x3096],
    [0x3099, 0x30ff],
    [0x3105, 0x312f],
    [0x3131, 0x318e],
    [0x3190, 0x31e5],
    [0x31ef, 0x321e],
    [0x3220, 0x3247],
    [0x3250, 0xa48c],
    [0xa490, 0xa4c6],
    [0xa960, 0xa97c],
    [0xac00, 0xd7a3],
    [0xf900, 0xfaff],
    [0xfe10, 0xfe19],
    [0xfe30, 0xfe52],
    [0xfe54, 0xfe66],
    [0xfe68, 0xfe6b],
    [0xff01, 0xff60],
    [0xffe0, 0xffe6],
    [0x16fe0, 0x16fe4],
    [0x16ff0, 0x16ff6],
    [0x17000, 0x18cd5],
    [0x18cff, 0x18d1e],
    [0x18d80, 0x18df2],
    [0x1aff0, 0x1aff3],
    [0x1aff5, 0x1affb],
    [0x1affd, 0x1affe],
    [0x1b000, 0x1b122],
    [0x1b132, 0x1b132],
    [0x1b150, 0x1b152],
    [0x1b155, 0x1b155],
    [0x1b164, 0x1b167],
    [0x1b170, 0x1b2fb],
    [0x1d300, 0x1d356],
    [0x1d360, 0x1d376],
    [0x1f000, 0x1f64f],
    [0x1f680, 0x1f6ff],
    [0x1f7e0, 0x1f7eb],
    [0x1f7f0, 0x1f7f0],
    [0x1f900, 0x1f9ff],
    [0x1fa70, 0x1faff],
    [0x20000, 0x2fffd],
    [0x30000, 0x3fffd],
]

/** Combining marks and format characters (joiners, variation selectors) take no cell. */
const ZERO_WIDTH = /[\p{M}\p{Cf}]/u

function isWide(codePoint: number): boolean {
    return WIDE_RANGES.some(([start, end]) => codePoint >= start && codePoint <= end)
}

function charWidth(char: string): number {
    if (ZERO_WIDTH.test(char)) return 0
    return isWide(char.codePointAt(0)!) ? 2 : 1
}

/**
 * Terminal display columns occupied by a string. Iterating with `for…of`
 * walks code points, so surrogate pairs count as one wide glyph instead of
 * two UTF-16 units; combining marks and joiners add no columns.
 */
export function displayWidth(value: string): number {
    let width = 0
    for (const char of value) width += charWidth(char)
    return width
}

/**
 * Truncate to a display-column budget. The ellipsis occupies one column, so a
 * wide glyph that would cross the budget is dropped whole and a surrogate
 * pair is never split. A trailing zero-width mark or joiner is dropped too,
 * because an ellipsis directly after a dangling joiner paints a broken glyph
 * in some terminals. Non-finite widths collapse to one column instead of
 * letting NaN comparisons return the untruncated value.
 */
export function truncate(value: string, width: number): string {
    const size = Number.isFinite(width) ? Math.max(1, Math.floor(width)) : 1
    if (displayWidth(value) <= size) return value
    if (size <= 1) return "…"
    let result = ""
    let used = 0
    for (const char of value) {
        const next = charWidth(char)
        if (used + next > size - 1) break
        result += char
        used += next
    }
    const kept = Array.from(result)
    while (kept.length > 0 && charWidth(kept[kept.length - 1]) === 0) kept.pop()
    return `${kept.join("")}…`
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
    return [
        task.id,
        task.title,
        task.owner ?? "",
        task.sync_reference ?? "",
        ...(task.touches ?? []),
        ...taskTags(task),
    ].some((value) => value.toLowerCase().includes(needle))
}

export function filterTasks(
    tasks: readonly BoardTask[],
    lane: LaneId,
    query: string,
    includeArchived = false,
    tags: readonly string[] = [],
): BoardTask[] {
    return tasks.filter((task) => {
        if (!includeArchived && lane !== "archived" && task.archived_at) return false
        if (lane === "archived" && !task.archived_at) return false
        if (lane !== "all" && lane !== "archived" && task.status !== lane) return false
        return tagsMatch(task, tags) && taskMatches(task, query)
    })
}

/**
 * Card label for a task's test-first phase. Pure display: empty for no phase,
 * an absent field (older engines), or a phase this plugin does not know.
 */
export function tddPhaseLabel(task: { readonly tdd_phase?: string }): string {
    switch (task.tdd_phase) {
        case "red":
        case "green":
        case "skipped":
            return `TDD ${task.tdd_phase}`
        default:
            return ""
    }
}

export function taskFlags(task: BoardTask): string[] {
    const flags: string[] = []
    const phase = tddPhaseLabel(task)
    if (phase) flags.push(phase)
    if (task.owner) flags.push(`owner ${task.owner}`)
    if (task.deps.length > 0) flags.push(`deps ${task.deps.length}`)
    if (task.review_count > 0) flags.push(`review ${task.approvals}/${task.review_count}`)
    if (task.verify_required) flags.push(task.verified ? "verified" : "verify required")
    if (task.lease_expired) flags.push("lease expired")
    if (task.quota_wait) flags.push("waiting for quota")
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

/** Semantic risk tone shared by the TUI theme tokens and the GUI host tokens. */
export type RiskTone = "danger" | "info" | "success" | "neutral"

// Zero-width, format, and control characters (for example U+200B, U+FEFF, and
// U+2060) have no glyph, so a chip holding only them is an empty rectangle.
const INVISIBLE_CHARACTERS = /[\p{Cf}\p{Cc}]/gu

/** The trimmed text a reader can see, or an empty string when none is visible. */
export function visibleText(value: unknown): string {
    return typeof value === "string" ? value.replace(INVISIBLE_CHARACTERS, "").trim() : ""
}

export function riskRole(risk: string | undefined): RiskTone {
    if (risk === "risky") return "danger"
    if (risk === "standard") return "info"
    if (risk === "trivial") return "success"
    return "neutral"
}

/** Resolve a semantic risk tone against theme feedback tokens, falling back to text tones. */
export function riskToneColor<T>(risk: string | undefined, palette: Readonly<Record<RiskTone, T>>): T {
    return palette[riskRole(risk)]
}

export function riskTone(risk: string): string {
    const role = riskRole(risk)
    return role === "danger" ? "#e06c75" : role === "info" ? "#61afef" : "#98c379"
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

/**
 * Tag filters for the board. `board` applies to every lane; `lanes` holds an
 * extra filter per lane. A card must carry every tag of both applicable
 * filters, so the two combine with AND. Filters are view state only.
 */
export type TagFilters = {
    board: readonly string[]
    lanes: Partial<Record<LaneId, readonly string[]>>
}

export const NO_TAG_FILTERS: TagFilters = { board: [], lanes: {} }

/** The tags on a card; payloads from older engines carry none. */
export function taskTags(task: Pick<BoardTask, "tags">): string[] {
    return task.tags ?? []
}

/** Normalize a typed tag list: split on commas or spaces, drop `#`, lowercase, de-duplicate. */
export function parseTagInput(value: string): string[] {
    const tags = value
        .split(/[\s,]+/)
        .map((part) => part.replace(/^#+/, "").toLowerCase())
        .filter((part) => part.length > 0)
    return [...new Set(tags)]
}

/** True when the card carries every wanted tag, compared case-insensitively. An empty filter matches all cards. */
export function tagsMatch(task: Pick<BoardTask, "tags">, wanted: readonly string[]): boolean {
    if (wanted.length === 0) return true
    const have = new Set(taskTags(task).map((tag) => tag.toLowerCase()))
    return wanted.every((tag) => have.has(tag.toLowerCase()))
}

/** The board-wide filter followed by the lane filter for one lane. */
export function effectiveTags(filters: TagFilters | undefined, lane: LaneId): readonly string[] {
    if (!filters) return []
    return [...filters.board, ...(filters.lanes[lane] ?? [])]
}

/** A new filter set with the lane filter replaced; an empty list removes the entry. */
export function withLaneTags(filters: TagFilters, lane: LaneId, tags: readonly string[]): TagFilters {
    const lanes: Partial<Record<LaneId, readonly string[]>> = { ...filters.lanes }
    if (tags.length > 0) lanes[lane] = tags
    else delete lanes[lane]
    return { board: filters.board, lanes }
}
