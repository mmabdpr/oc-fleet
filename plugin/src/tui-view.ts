import type {
    BoardStatus,
    BoardTask,
    ReviewRecord,
    TaskEventRecord,
    TaskLink,
    VerificationRecord,
} from "./tui-types.ts"
import { attachmentSize, type AttachmentMetadata } from "./ui-model.ts"
import { bar, formatWhen, sparkline, taskFlags, truncate, type MarkdownBlock } from "./tui-format.ts"

export type WipFields = {
    doing?: number
    max?: number
    load?: number
    max_load?: number
    mode?: string
}

export type MetricsFields = {
    throughput: string
    cycle: string
    reviewBlockRate: string
    assumptions: number
}

export type LoopFields = {
    phase: string
    ticks: number
    next?: string
    failures: number
    backoffSeconds: number
    pausedReason?: string | null
}

/** Header prefix that advertises a paused board, or nothing when running. */
export function pausedHeader(status: BoardStatus | null): string {
    if (!status?.paused) return ""
    return status.paused_reason ? `PAUSED · ${status.paused_reason}  ` : "PAUSED  "
}

/** East Asian wide/fullwidth and emoji presentation ranges, in code points. */
const WIDE_RANGES: ReadonlyArray<readonly [number, number]> = [
    [0x1100, 0x115f],
    [0x2e80, 0x303e],
    [0x3041, 0x33ff],
    [0x3400, 0x4dbf],
    [0x4e00, 0x9fff],
    [0xa000, 0xa4cf],
    [0xa960, 0xa97f],
    [0xac00, 0xd7a3],
    [0xf900, 0xfaff],
    [0xfe10, 0xfe19],
    [0xfe30, 0xfe6f],
    [0xff00, 0xff60],
    [0xffe0, 0xffe6],
    [0x1f004, 0x1f004],
    [0x1f0cf, 0x1f0cf],
    [0x1f300, 0x1f64f],
    [0x1f680, 0x1f6ff],
    [0x1f900, 0x1f9ff],
    [0x1fa70, 0x1faff],
    [0x20000, 0x3fffd],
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
 * pair is never split.
 */
function truncateDisplay(value: string, width: number): string {
    const size = Math.max(1, Math.floor(width))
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
    return `${result}…`
}

/**
 * Compose a dynamic value into exactly one display line no wider than the
 * pane. Line breaks are flattened to spaces so a multi-line reason cannot add
 * rows the flex layout does not reserve, tabs become single spaces so their
 * terminal width cannot exceed the measured text, and long unbroken values
 * such as workspace paths are truncated by display width so they cannot
 * overprint neighbouring cells. Ordinary spacing is preserved because callers
 * use double spaces as visual separators. Callers fit raw text before styling,
 * so color spans are never measured or cut.
 */
export function fitLine(value: string, width: number): string {
    return truncateDisplay(
        value
            .replace(/\s*[\r\n]+\s*/g, " ")
            .replace(/\t/g, " ")
            .trimEnd(),
        width,
    )
}

/** The board tick state line, including pause suppression and queued reasons. */
export function needsTickLine(status: BoardStatus | null): string {
    const reasons = status?.reasons?.length ? ` — ${status.reasons.join("; ")}` : ""
    if (status?.paused) {
        const pause = status.paused_reason ? `paused: ${status.paused_reason}` : "paused"
        return `needs tick: suppressed (${pause})${status.paused_reason ? "" : reasons}`
    }
    return `needs tick: ${status?.needs_tick ? "yes" : "no"}${reasons}`
}

export type TickTone = "success" | "warning" | "muted"

/** Which theme tone the tick line uses: paused wins over a pending tick. */
export function needsTickTone(status: BoardStatus | null): TickTone {
    if (status?.paused) return "success"
    return status?.needs_tick ? "warning" : "muted"
}

export function wipLine(wip?: WipFields): string {
    return `WIP ${bar(wip?.doing ?? 0, wip?.max ?? 1, 10)} ${wip?.doing ?? 0}/${wip?.max ?? 0}   load ${bar(wip?.load ?? 0, wip?.max_load ?? 1, 10)} ${wip?.load ?? 0}/${wip?.max_load ?? 0} (${wip?.mode ?? "auto"})`
}

export function distributionLine(counts: Record<string, number>): string {
    return `distribution ${sparkline([counts.backlog ?? 0, counts.ready ?? 0, counts.doing ?? 0, counts.review ?? 0, counts.blocked ?? 0, counts.done ?? 0, counts.cancelled ?? 0], 8)}   ready ${counts.ready ?? 0} · review ${counts.review ?? 0} · blocked ${counts.blocked ?? 0}`
}

export function laneRow(title: string, count: number, max: number): string {
    return `  ${title.padEnd(9)} ${bar(count, max, 12)} ${count}`
}

export function throughputLine(metrics: MetricsFields): string {
    return `throughput ${metrics.throughput} · cycle ${metrics.cycle} · block ${metrics.reviewBlockRate} · assumptions ${metrics.assumptions}`
}

export function loopLine(loop: LoopFields): string {
    return `loop ${loop.phase} · ticks ${loop.ticks} · next ${formatWhen(loop.next)} · failures ${loop.failures} · backoff ${loop.backoffSeconds}s${loop.pausedReason ? ` · paused: ${loop.pausedReason}` : ""}`
}

export function blockedRow(reason: string, amount: number, max: number): string {
    return `  ${bar(amount, max, 8)} ${amount}  ${truncate(reason, 80)}`
}

export function popupBoardLine(wip: WipFields | undefined, counts: Record<string, number>): string {
    return `WIP ${wip?.doing ?? 0}/${wip?.max ?? 0} · ready ${counts.ready ?? 0} · review ${counts.review ?? 0} · blocked ${counts.blocked ?? 0} · done ${counts.done ?? 0}`
}

export function capacityLine(status: BoardStatus | null): string {
    return truncate(status?.capacity?.reason ?? "capacity unknown", 100)
}

/** Popup board dimensions clamped to the renderer viewport. */
export function popupSize(width: number, height: number): { width: number; height: number } {
    return {
        width: Math.max(40, Math.min(140, width - 8)),
        height: Math.max(14, Math.min(40, height - 6)),
    }
}

/**
 * Left offset that keeps the focused lane column visible. Returns undefined
 * when the column already fits so the renderer leaves the scrollbox alone.
 */
export function columnScrollLeft(index: number, viewport: number, current: number): number | undefined {
    if (index < 0) return undefined
    const left = index * 35
    if (left < current || left + 34 > current + viewport) return Math.max(0, left - 1)
    return undefined
}

export function taskCardMeta(task: Pick<BoardTask, "priority" | "size" | "risk" | "owner">): string {
    return `P${task.priority} · ${task.size}/${task.risk}${task.owner ? ` · @${task.owner}` : ""}`
}

export function taskFlagLine(task: BoardTask): string {
    return truncate(taskFlags(task).slice(0, 2).join(" · ") || task.status, 32)
}

export type MarkdownTone = "heading" | "code" | "text"

export function markdownBlockView(block: MarkdownBlock): { text: string; tone: MarkdownTone } {
    const tone = block.kind === "heading" ? "heading" : block.kind === "code" ? "code" : "text"
    const text =
        block.kind === "bullet"
            ? `• ${block.text}`
            : block.kind === "code"
              ? `  ${block.text.replace(/\n/g, "\n  ")}`
              : block.text
    return { text, tone }
}

export function detailHeader(task: Pick<BoardTask, "id" | "title">): string {
    return `${task.id} · ${task.title}`
}

export function detailStatusLine(
    task: Pick<BoardTask, "status" | "approvals" | "review_count" | "verified" | "verify_required">,
): string {
    return `${task.status} · review ${task.approvals}/${task.review_count}${task.verified ? " · verified" : ""}${task.verify_required ? " (required)" : ""}`
}

export function metadataRow(label: string, value: string): string {
    return `  ${label.toLowerCase()} ${value}`
}

export function headRow(task: Pick<BoardTask, "head_sha">): string {
    return `  head ${truncate(task.head_sha ?? "—", 16)}`
}

export function touchesRow(task: Pick<BoardTask, "touches">): string {
    return `  touches ${task.touches.join(", ") || "—"}`
}

export function attachmentLine(attachment: AttachmentMetadata): string {
    return `  ${attachment.display_name} · ${attachment.media_type} · ${attachmentSize(attachment.byte_size)}`
}

export function childLine(child: TaskLink): string {
    return `  ${child.id} ${truncate(child.title, 60)} · ${child.status} [ open ]`
}

export function reviewLine(item: ReviewRecord): string {
    return `  ${truncate(item.verdict, 18)} ${item.model_family} ${formatWhen(item.at)} · ${truncate(item.summary, 80)}`
}

export function verificationLine(item: VerificationRecord): string {
    return `  ${item.status.padEnd(4)} ${formatWhen(item.at)} · ${truncate(item.evidence, 90)}`
}

export function eventLine(item: TaskEventRecord): string {
    return `  ${formatWhen(item.at)} ${item.kind}${item.actor ? ` · ${item.actor}` : ""}`
}
