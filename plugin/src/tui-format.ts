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

export function taskFlags(task: BoardTask): string[] {
    const flags: string[] = []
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

export const SELECTION_GUTTER = "▌"

export const STATUS_GLYPHS = {
    backlog: "◌",
    ready: "○",
    doing: "◐",
    review: "◕",
    blocked: "⊘",
    done: "●",
    cancelled: "✕",
    archived: "◌",
} as const

export function statusGlyph(status: string): string {
    return status in STATUS_GLYPHS ? STATUS_GLYPHS[status as keyof typeof STATUS_GLYPHS] : STATUS_GLYPHS.backlog
}

export type StatusRole = "muted" | "weak" | "running" | "accent" | "danger" | "success"

export function statusRole(status: string): StatusRole {
    switch (status) {
        case "ready":
            return "weak"
        case "doing":
            return "running"
        case "review":
            return "accent"
        case "blocked":
            return "danger"
        case "done":
            return "success"
        default:
            return "muted"
    }
}

export type TuiThemeInput = {
    readonly background?: {
        readonly base?: unknown
        readonly selection?: unknown
        readonly raised?: { readonly base?: unknown; readonly high?: unknown } | null
    } | null
    readonly text?: {
        readonly base?: unknown
        readonly muted?: unknown
        readonly faint?: unknown
        readonly feedback?: {
            readonly info?: { readonly base?: unknown } | null
            readonly warning?: { readonly base?: unknown } | null
            readonly error?: { readonly base?: unknown } | null
            readonly success?: { readonly base?: unknown } | null
        } | null
    } | null
    readonly border?: { readonly base?: unknown } | null
}

type TuiThemePalette = {
    background: string
    panel: string
    raised: string
    selection: string
    line: string
    text: string
    weak: string
    muted: string
    accent: string
    running: string
    danger: string
    success: string
    inverse: string
}

export type TuiThemeTokens = TuiThemePalette & {
    onSelection: Pick<TuiThemePalette, "text" | "weak" | "muted" | "accent" | "running" | "danger" | "success">
}

const DARK_PALETTE: TuiThemePalette = {
    background: "#0a0a0a",
    panel: "#141414",
    raised: "#1e1e1e",
    selection: "#252a36",
    line: "#333333",
    text: "#eeeeee",
    weak: "#a8a8a8",
    muted: "#969696",
    accent: "#829ff2",
    running: "#d6a04c",
    danger: "#e4716c",
    success: "#69b582",
    inverse: "#111111",
}

const LIGHT_PALETTE: TuiThemePalette = {
    background: "#fcfcfc",
    panel: "#f3f3f3",
    raised: "#eef1f5",
    selection: "#edf2fb",
    line: "#cfcfcf",
    text: "#191919",
    weak: "#404040",
    muted: "#555555",
    accent: "#3457b8",
    running: "#7f5208",
    danger: "#ad3a36",
    success: "#276b3d",
    inverse: "#ffffff",
}

type ColorRecord = { toInts?: () => unknown; r?: unknown; g?: unknown; b?: unknown }

function channelToByte(value: unknown, normalized: boolean): number | undefined {
    if (typeof value !== "number" || !Number.isFinite(value)) return undefined
    const scaled = normalized && value >= 0 && value <= 1 ? value * 255 : value
    return Math.max(0, Math.min(255, Math.round(scaled)))
}

function bytesToHex(r: unknown, g: unknown, b: unknown, normalized: boolean): string | undefined {
    const red = channelToByte(r, normalized)
    const green = channelToByte(g, normalized)
    const blue = channelToByte(b, normalized)
    if (red === undefined || green === undefined || blue === undefined) return undefined
    return `#${[red, green, blue].map((value) => value.toString(16).padStart(2, "0")).join("")}`
}

/** Normalize host theme colors (hex strings, RGBA objects, or channels) to lowercase #rrggbb. */
export function colorToHex(value: unknown): string | undefined {
    if (typeof value === "string") {
        const hex = value.trim().replace(/^#/, "")
        if (!/^(?:[0-9a-f]{3}|[0-9a-f]{6}|[0-9a-f]{8})$/i.test(hex)) return undefined
        const expanded = hex.length === 3 ? [...hex].map((digit) => `${digit}${digit}`).join("") : hex.slice(0, 6)
        return `#${expanded.toLowerCase()}`
    }
    if (!value || typeof value !== "object") return undefined
    const color = value as ColorRecord
    if (typeof color.toInts === "function") {
        const ints = color.toInts()
        if (!Array.isArray(ints) || ints.length < 3) return undefined
        return bytesToHex(ints[0], ints[1], ints[2], false)
    }
    return bytesToHex(color.r, color.g, color.b, true)
}

function relativeLuminance(hex: string): number {
    const channels = [0, 2, 4].map((offset) => parseInt(hex.slice(offset + 1, offset + 3), 16) / 255)
    const [red, green, blue] = channels.map((channel) =>
        channel <= 0.03928 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4,
    )
    return 0.2126 * red + 0.7152 * green + 0.0722 * blue
}

/** WCAG contrast ratio between two colors; invalid colors are treated as no contrast. */
export function contrastRatio(foreground: unknown, background: unknown): number {
    const fg = colorToHex(foreground)
    const bg = colorToHex(background)
    if (!fg || !bg) return 1
    const lighter = Math.max(relativeLuminance(fg), relativeLuminance(bg))
    const darker = Math.min(relativeLuminance(fg), relativeLuminance(bg))
    return (lighter + 0.05) / (darker + 0.05)
}

function record(value: unknown): Record<string, unknown> {
    return value && typeof value === "object" ? (value as Record<string, unknown>) : {}
}

function themedColor(value: unknown, fallback: string, surface?: string): string {
    const candidate = colorToHex(value)
    if (!candidate) return fallback
    if (surface !== undefined && contrastRatio(candidate, surface) < 4.5) return fallback
    return candidate
}

/** Resolve quiet TUI tokens from host theme colors with AA contrast fallbacks. */
export function resolveTuiTheme(input?: TuiThemeInput | null): TuiThemeTokens {
    const root = record(input)
    const backgroundRoot = record(root.background)
    const raisedRoot = record(backgroundRoot.raised)
    const textRoot = record(root.text)
    const feedbackRoot = record(textRoot.feedback)
    const borderRoot = record(root.border)
    const background = themedColor(backgroundRoot.base, DARK_PALETTE.background)
    const palette = relativeLuminance(background) > 0.5 ? LIGHT_PALETTE : DARK_PALETTE
    const selection = themedColor(backgroundRoot.selection, palette.selection)
    const raw = {
        text: textRoot.base,
        weak: textRoot.muted,
        muted: textRoot.faint ?? textRoot.muted,
        accent: record(feedbackRoot.info).base,
        running: record(feedbackRoot.warning).base,
        danger: record(feedbackRoot.error).base,
        success: record(feedbackRoot.success).base,
    }
    const accent = themedColor(raw.accent, palette.accent, background)
    return {
        background,
        panel: themedColor(raisedRoot.base, palette.panel),
        raised: themedColor(raisedRoot.high, palette.raised),
        selection,
        line: themedColor(borderRoot.base, palette.line),
        text: themedColor(raw.text, palette.text, background),
        weak: themedColor(raw.weak, palette.weak, background),
        muted: themedColor(raw.muted, palette.muted, background),
        accent,
        running: themedColor(raw.running, palette.running, background),
        danger: themedColor(raw.danger, palette.danger, background),
        success: themedColor(raw.success, palette.success, background),
        inverse: themedColor(backgroundRoot.base, palette.inverse, accent),
        onSelection: {
            text: themedColor(raw.text, palette.text, selection),
            weak: themedColor(raw.weak, palette.weak, selection),
            muted: themedColor(raw.muted, palette.muted, selection),
            accent: themedColor(raw.accent, palette.accent, selection),
            running: themedColor(raw.running, palette.running, selection),
            danger: themedColor(raw.danger, palette.danger, selection),
            success: themedColor(raw.success, palette.success, selection),
        },
    }
}

/**
 * TUI lane palette. The GUI lane palette in ./gui/board-model.js intentionally
 * differs in the `ready` and `cancelled` lanes; see its statusTone helper
 * before consolidating the two helpers.
 */
export function statusTone(status: string): string {
    const role = statusRole(status)
    return role === "running"
        ? "#d6a04c"
        : role === "accent"
          ? "#829ff2"
          : role === "success"
            ? "#69b582"
            : role === "danger"
              ? "#e4716c"
              : role === "weak"
                ? "#a8a8a8"
                : "#969696"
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
    return role === "danger" ? "#e4716c" : role === "info" ? "#829ff2" : "#69b582"
}

export function verdictTone(verdict: string): string {
    return verdict.startsWith("APPROVE") ? "#69b582" : verdict === "BLOCK" ? "#e4716c" : "#d6a04c"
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
