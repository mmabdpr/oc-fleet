import type { GlossaryView } from "./glossary-view.ts"
import type {
    BoardStatus,
    BoardTask,
    ReviewRecord,
    TaskEventRecord,
    TaskLink,
    VerificationRecord,
} from "./tui-types.ts"
import { publicText } from "./public-copy.ts"
import { attachmentSize, type AttachmentMetadata } from "./ui-model.ts"
import {
    bar,
    displayWidth,
    formatWhen,
    sparkline,
    taskFlags,
    taskTags,
    truncate,
    type LaneId,
    type MarkdownBlock,
    type TagFilters,
    visibleText,
} from "./tui-format.ts"

export { displayWidth }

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
    const reason = publicText(status.paused_reason, "")
    return reason ? `PAUSED · ${reason}  ` : "PAUSED  "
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
    return truncate(
        value
            .replace(/\s*[\r\n]+\s*/g, " ")
            .replace(/\t/g, " ")
            .trimEnd(),
        width,
    )
}

/** The board tick state line, including pause suppression and queued reasons. */
export function needsTickLine(status: BoardStatus | null): string {
    const safeReasons = (status?.reasons ?? []).map((reason) => publicText(reason, "")).filter(Boolean)
    const reasons = safeReasons.length ? ` — ${safeReasons.join("; ")}` : ""
    if (status?.paused) {
        const pauseReason = publicText(status.paused_reason, "")
        const pause = pauseReason ? `paused: ${pauseReason}` : "paused"
        return `needs tick: suppressed (${pause})${pauseReason ? "" : reasons}`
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
    const reason = publicText(loop.pausedReason, "")
    return `loop ${loop.phase} · ticks ${loop.ticks} · next ${formatWhen(loop.next)} · failures ${loop.failures} · backoff ${loop.backoffSeconds}s${reason ? ` · paused: ${reason}` : ""}`
}

export function blockedRow(reason: string, amount: number, max: number): string {
    return `  ${bar(amount, max, 8)} ${amount}  ${truncate(reason, 80)}`
}

export function popupBoardLine(wip: WipFields | undefined, counts: Record<string, number>): string {
    return `WIP ${wip?.doing ?? 0}/${wip?.max ?? 0} · ready ${counts.ready ?? 0} · review ${counts.review ?? 0} · blocked ${counts.blocked ?? 0} · done ${counts.done ?? 0}`
}

export function capacityLine(status: BoardStatus | null): string {
    return truncate(publicText(status?.capacity?.reason, "capacity unknown"), 100)
}

function popupDimension(viewport: number, min: number, max: number, margin: number): number {
    if (viewport < min) return viewport
    return Math.min(viewport, Math.max(min, Math.min(max, viewport - margin)))
}

/**
 * Flex basis for the board columns. The popup has a fixed height, so its
 * columns start from zero and grow into the remaining rows; a content-sized
 * basis refuses to shrink and pushes the footer onto the bottom border.
 * Panels size from their content.
 */
export function popupBoardBasis(mode: "popup" | "panel"): 0 | undefined {
    return mode === "popup" ? 0 : undefined
}

/** Popup board dimensions clamped to the renderer viewport. */
export function popupSize(width: number, height: number): { width: number; height: number } {
    return {
        width: popupDimension(width, 40, 140, 8),
        height: popupDimension(height, 14, 40, 6),
    }
}

/** Whole-lane flat geometry: one inner gap cell between 37-wide lane columns. */
export const LANE_WIDTH = 37
export const LANE_STRIDE = LANE_WIDTH + 1

/**
 * Left offset that keeps the focused lane column visible. Returns undefined
 * when the whole column already fits so the renderer leaves the scrollbox alone.
 */
export function columnScrollLeft(index: number, viewport: number, current: number): number | undefined {
    if (index < 0) return undefined
    const left = index * LANE_STRIDE
    if (left < current || left + LANE_WIDTH > current + viewport) return Math.max(0, left - 1)
    return undefined
}

/**
 * Flat card content width: lane padding leaves 35 cells, and metadata rows sit
 * two cells inside the lane so the selection gutter can mark card titles.
 */
export const CARD_CONTENT_WIDTH = LANE_WIDTH - 2
export const CARD_TEXT_WIDTH = CARD_CONTENT_WIDTH - 2

export function taskCardMeta(task: Pick<BoardTask, "priority" | "size" | "risk" | "owner">): string {
    const parts = [`P${task.priority}`, task.size, task.risk, task.owner ? `@${task.owner}` : ""]
    return parts
        .map(visibleText)
        .filter((part) => part !== "")
        .join(" · ")
}

/** External reference shown on a card: the sync reference, else a pull request. */
export function referenceFor(task: Pick<BoardTask, "sync_reference" | "delivery">): string {
    const syncReference = task.sync_reference?.trim()
    if (syncReference) return syncReference
    return task.delivery?.pull_request_number ? `PR #${task.delivery.pull_request_number}` : ""
}

export function taskFlagLine(task: BoardTask): string {
    return fitLine(taskFlags(task).slice(0, 2).join(" · ") || task.status, CARD_TEXT_WIDTH)
}

export function cardTitleWidth(id: string, width = CARD_CONTENT_WIDTH): number {
    return Math.max(1, width - cardTitleIndent(id))
}

/** Cells before the title text: gutter (2), glyph and space (2), id, and gap (2). */
export function cardTitleIndent(id: string): number {
    return 6 + displayWidth(id)
}

/** Wrap a title into at most two visible card lines after the id prefix. */
export function cardTitleLines(task: Pick<BoardTask, "id" | "title">, width = CARD_CONTENT_WIDTH): string[] {
    return wrapText(task.title, cardTitleWidth(task.id, width), 2)
}

/**
 * Wrap text into display-width lines. Whitespace collapses, overlong words are
 * cut to fit, and lines beyond the visible limit fold into an ellipsis on the
 * last retained line so a tall value cannot push sibling rows out of a card.
 */
export function wrapText(text: string, width: number, maxLines = 2): string[] {
    const limit = Math.max(1, Math.floor(width))
    const words = text.trim().split(/\s+/).filter(Boolean)
    if (words.length === 0) return [""]
    const lines: string[] = []
    let line = ""
    for (const word of words) {
        let rest = word
        while (rest) {
            const separator = line ? " " : ""
            if (displayWidth(line + separator + rest) <= limit) {
                line = line + separator + rest
                break
            }
            if (line) {
                lines.push(line)
                line = ""
                continue
            }
            let chunk = ""
            for (const char of Array.from(rest)) {
                if (displayWidth(chunk + char) > limit) break
                chunk += char
            }
            if (!chunk) chunk = Array.from(rest).slice(0, 1).join("")
            lines.push(chunk)
            rest = rest.slice(chunk.length)
        }
    }
    if (line) lines.push(line)
    if (lines.length > maxLines) {
        const kept = lines.slice(0, maxLines)
        kept[maxLines - 1] = truncate(`${kept[maxLines - 1]}…`, limit)
        return kept
    }
    return lines
}

/** Rows a flat card occupies, including the quiet blank separator below it. */
export function taskCardHeight(task: Pick<BoardTask, "id" | "title" | "sync_reference" | "delivery" | "tags">): number {
    const title = cardTitleLines(task).length
    return title + 2 + (referenceFor(task) ? 1 : 0) + (taskTags(task).length > 0 ? 1 : 0) + 1
}

/**
 * Renderable viewport height available to board cards. Prefers the actual
 * scroll viewport, which excludes the horizontal scrollbar gutter, and falls
 * back to the outer box height for minimal renderer fixtures.
 */
export function scrollViewportHeight(box: { height?: number; viewport?: { height?: number } }, fallback = 24): number {
    const viewport = box.viewport?.height
    if (typeof viewport === "number" && viewport > 0) return viewport
    const outer = box.height
    if (typeof outer === "number" && outer > 0) return outer
    return fallback
}

/**
 * Vertical offset that keeps the selected card visible in its lane column.
 * Returns undefined when the card is already inside the viewport so the
 * renderer can leave scrollTop alone.
 */
export function selectedCardScrollTop(
    items: readonly BoardTask[],
    selectedId: string | null,
    viewport: number,
    current: number,
): number | undefined {
    const index = items.findIndex((item) => item.id === selectedId)
    if (index < 0 || viewport <= 0) return undefined
    let top = 1
    for (let offset = 0; offset < index; offset += 1) top += taskCardHeight(items[offset])
    const height = taskCardHeight(items[index])
    const bottom = top + height - 1
    if (top < current) return top
    if (bottom >= current + viewport) return height >= viewport ? top : Math.max(0, bottom - viewport + 1)
    return undefined
}

/** Lane whose sort a board control acts on, resolving the virtual all lane to the selected task. */
export function sortLaneFor(lane: LaneId, task?: Pick<BoardTask, "status" | "archived_at"> | null): LaneId | undefined {
    if (lane !== "all") return lane
    if (!task) return undefined
    return task.archived_at ? "archived" : (task.status as LaneId)
}

/** Wrap an index around a list in either direction. */
export function cycleIndex(index: number, delta: number, length: number): number {
    if (length <= 0) return 0
    return (((index + delta) % length) + length) % length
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

/** Detail header wrapped into at most three bold lines, mockup-style. */
export function detailHeaderLines(task: Pick<BoardTask, "id" | "title">, width: number): string[] {
    return wrapText(detailHeader(task), width, 3)
}

export function detailStatusLine(
    task: Pick<BoardTask, "status" | "approvals" | "review_count" | "verified" | "verify_required">,
): string {
    return `${task.status} · review ${task.approvals}/${task.review_count}${task.verified ? " · verified" : ""}${task.verify_required ? " (required)" : ""}`
}

export function fieldRow(label: string, value: string): string {
    return `  ${label.toLowerCase().padEnd(10)} ${value}`
}

export function metadataRow(label: string, value: string): string {
    return fieldRow(label, value)
}

export function headRow(task: Pick<BoardTask, "head_sha">): string {
    return fieldRow("head", truncate(task.head_sha ?? "—", 16))
}

export function touchesRow(task: Pick<BoardTask, "touches">): string {
    return fieldRow("touches", task.touches.join(", ") || "—")
}

export function sectionHeading(title: string): string {
    return `▌ ${title}`
}

export function attachmentLine(attachment: AttachmentMetadata, selected = false): string {
    return `  ${selected ? "▸ " : ""}${attachment.display_name} · ${attachment.media_type} · ${attachmentSize(attachment.byte_size)}`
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

/**
 * One card row of tag chips (`#tag`) that fits the width. Tags that do not fit
 * are summarized as `+N`; a first tag wider than the row is truncated.
 */
export function tagChipLine(tags: readonly string[], width: number): string {
    const chips = tags.map((tag) => `#${tag}`)
    let line = ""
    for (const [index, chip] of chips.entries()) {
        const rest = chips.length - index - 1
        const suffix = rest > 0 ? ` +${rest}` : ""
        const next = line ? `${line} ${chip}` : chip
        if (displayWidth(next + suffix) <= width) {
            line = next
            continue
        }
        if (line) return `${line} +${chips.length - index}`
        return truncate(chip, Math.max(1, width - displayWidth(suffix))) + suffix
    }
    return line
}

/** Button suffix naming the active board-wide tag filter, or nothing when it is off. */
export function tagFilterLabel(filters: Pick<TagFilters, "board">): string {
    return filters.board.length > 0 ? `: ${truncate(filters.board.map((tag) => `#${tag}`).join(" "), 24)}` : ""
}

/** Wrap whitespace-separated words into lines no wider than `width`; an overlong word is cut. */
function wrapWords(text: string, width: number): string[] {
    const lines: string[] = []
    let line = ""
    for (const word of text.split(/\s+/).filter(Boolean)) {
        const next = line ? `${line} ${word}` : word
        if (displayWidth(next) <= width) {
            line = next
            continue
        }
        if (line) lines.push(line)
        line = truncate(word, width)
    }
    if (line) lines.push(line)
    return lines
}

/**
 * The glossary as display lines no wider than `width`: each term on its own
 * line, its definition wrapped beneath, then the aliases to avoid.
 */
export function glossaryLines(view: GlossaryView, width: number): string[] {
    if (view.state === "error")
        return [fitLine(`Glossary unavailable: ${publicText(view.error, "Check the Fleet log for details.")}`, width)]
    if (view.state === "empty") return ["No glossary terms recorded."]
    return view.entries.flatMap((entry, index) => [
        ...(index > 0 ? [""] : []),
        fitLine(entry.term, width),
        ...wrapWords(entry.definition, width - 2).map((line) => `  ${line}`),
        ...(entry.aliases.length > 0
            ? wrapWords(`avoid: ${entry.aliases.join(", ")}`, width - 2).map((line) => `  ${line}`)
            : []),
    ])
}
