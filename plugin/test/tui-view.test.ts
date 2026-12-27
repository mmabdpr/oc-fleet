import assert from "node:assert/strict"
import { spawnSync } from "node:child_process"
import { dirname, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import test from "node:test"
import { analyzeTuiLayout } from "./e2e/harness/visual-layout.ts"
import type { BoardStatus, BoardTask, ReviewRecord, TaskEventRecord, VerificationRecord } from "../src/tui-types.ts"
import { truncate } from "../src/tui-format.ts"
import { projectGlossary } from "../src/glossary-view.ts"
import {
    attachmentLine,
    blockedRow,
    CARD_CONTENT_WIDTH,
    capacityLine,
    childLine,
    columnScrollLeft,
    cycleIndex,
    detailHeader,
    detailStatusLine,
    displayWidth,
    distributionLine,
    eventLine,
    fieldRow,
    fitLine,
    headRow,
    laneRow,
    loopLine,
    markdownBlockView,
    metadataRow,
    needsTickLine,
    needsTickTone,
    pausedHeader,
    popupBoardLine,
    popupBoardBasis,
    popupSize,
    referenceFor,
    reviewLine,
    scrollViewportHeight,
    sectionHeading,
    selectedCardScrollTop,
    sortLaneFor,
    tagChipLine,
    tagFilterLabel,
    taskCardHeight,
    taskCardMeta,
    taskFlagLine,
    taskPhaseLine,
    throughputLine,
    touchesRow,
    verificationLine,
    wipLine,
    glossaryLines,
} from "../src/tui-view.ts"

function task(overrides: Partial<BoardTask> = {}): BoardTask {
    return {
        id: "T-0001",
        title: "Ship the board",
        status: "ready",
        touches: ["plugin/src/tui.tsx"],
        size: "S",
        risk: "standard",
        priority: 10,
        review_count: 0,
        verify_required: false,
        attempts: 0,
        block_count: 0,
        iteration: 0,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-02T00:00:00Z",
        deps: [],
        dependents: [],
        deps_done: true,
        approvals: 0,
        approving_families: [],
        review_total: 0,
        verified: false,
        lease_expired: false,
        can_finish: false,
        ...overrides,
    }
}

function status(overrides: Partial<BoardStatus> = {}): BoardStatus {
    return {
        root: "/repo",
        counts: {},
        wip: { doing: 0, max: 4, review: 0, load: 0, max_load: 8, mode: "auto" },
        needs_tick: false,
        reasons: [],
        in_flight: [],
        reviews_pending: [],
        delivery_pending: [],
        ready: [],
        blocked: [],
        done_unintegrated: [],
        expired_leases: [],
        generated_at: "2026-01-02T00:00:00Z",
        ...overrides,
    }
}

test("a running board has no paused header", () => {
    const header = pausedHeader(status())

    assert.equal(header, "")
})

test("a paused board shows its pause reason", () => {
    const header = pausedHeader(status({ paused: true, paused_reason: "maintenance" }))

    assert.equal(header, "PAUSED · maintenance  ")
})

test("a pause without a reason still shows a paused header", () => {
    const header = pausedHeader(status({ paused: true, paused_reason: null }))

    assert.equal(header, "PAUSED  ")
})

test("a line that fits the pane width is unchanged", () => {
    // Arrange
    const value = "PAUSED · maintenance"

    // Act
    const line = fitLine(value, 30)

    // Assert
    assert.equal(line, "PAUSED · maintenance")
})

test("a long line is truncated to the pane width with an ellipsis", () => {
    // Arrange
    const value = "Idle tick churn while the atomicity pass runs"

    // Act
    const line = fitLine(value, 20)

    // Assert
    assert.equal(line, "Idle tick churn whi…")
    assert.equal(line.length, 20)
})

test("a multi-line value collapses onto one line", () => {
    // Arrange
    const value = "workers resume\n\tafter the merge  "

    // Act
    const line = fitLine(value, 60)

    // Assert
    assert.equal(line, "workers resume after the merge")
})

test("a multi-line value wider than the pane is flattened then truncated", () => {
    // Arrange
    const value = "first line\nsecond line"

    // Act
    const line = fitLine(value, 12)

    // Assert
    assert.equal(line, "first line …")
})

test("a one-cell pane keeps only an ellipsis", () => {
    // Arrange
    const value = "blocked"

    // Act
    const line = fitLine(value, 1)

    // Assert
    assert.equal(line, "…")
})

test("a wide-character line truncates by terminal columns, not UTF-16 units", () => {
    // Arrange
    const value = "日本語のワークスペース"

    // Act
    const line = fitLine(value, 10)

    // Assert
    assert.equal(line, "日本語の…")
    assert.equal(displayWidth(line), 9)
    assert.ok(displayWidth(line) <= 10)
})

test("a wide-character line that exactly fits is unchanged", () => {
    // Arrange
    const value = "日本語"

    // Act
    const line = fitLine(value, 6)

    // Assert
    assert.equal(line, value)
})

test("wide and emoji presentation code points measure two columns", () => {
    // Arrange
    const glyphs = [
        "\u231a",
        "\u231b",
        "\u23e9",
        "\u23ec",
        "\u25fd",
        "\u25fe",
        "\u2614",
        "\u2615",
        "\u2648",
        "\u2653",
        "\u26a1",
        "\u2705",
        "\u2728",
        "\u274c",
        "\u2b1b",
        "\u2b1c",
        "\u2b50",
        "\u2b55",
        "\u{1f000}",
        "\u{1f02f}",
        "\u{1f100}",
        "\u{1f1ff}",
        "\u{1f200}",
        "\u{1f2ff}",
        "\u{1f7e0}",
        "\u{1f7eb}",
        "\u4dc0",
        "\u4dff",
        "\u{16fe0}",
        "\u{16fe3}",
        "\u{17000}",
        "\u{187ff}",
    ]

    // Act
    const widths = glyphs.map((glyph) => displayWidth(glyph))

    // Assert
    assert.deepEqual(
        widths,
        glyphs.map(() => 2),
    )
})

test("a combining mark inside a wide range still takes no display columns", () => {
    // Arrange
    const value = "\u{16fe4}"

    // Act
    const width = displayWidth(value)

    // Assert
    assert.equal(width, 0)
})

test("truncation never splits a surrogate pair", () => {
    // Arrange
    const value = "🚀🚀"

    // Act
    const line = fitLine(value, 3)

    // Assert
    assert.equal(line, "🚀…")
    assert.deepEqual(Array.from(line), ["🚀", "…"])
    assert.equal(displayWidth(line), 3)
})

test("truncate never splits a surrogate pair at a fixed limit", () => {
    // Arrange
    const value = "ab🚀cd"

    // Act
    const line = truncate(value, 4)

    // Assert
    assert.equal(line, "ab…")
    assert.deepEqual(Array.from(line), ["a", "b", "…"])
})

test("truncate drops a trailing combining mark before the ellipsis", () => {
    // Arrange
    const value = "e\u0301xy"

    // Act
    const line = truncate(value, 2)

    // Assert
    assert.equal(line, "e…")
    assert.equal(displayWidth(line), 2)
})

test("truncate drops a dangling joiner before the ellipsis", () => {
    // Arrange
    const value = "👩\u200d💻"

    // Act
    const line = truncate(value, 3)

    // Assert
    assert.equal(line, "👩…")
    assert.equal(displayWidth(line), 3)
})

test("truncate leaves only the ellipsis when a wide glyph exceeds the budget", () => {
    // Arrange
    const value = "🚀x"

    // Act
    const line = truncate(value, 2)

    // Assert
    assert.equal(line, "…")
})

test("truncation drops a dangling joiner before the ellipsis", () => {
    // Arrange
    const value = "👩\u200d💻"

    // Act
    const line = fitLine(value, 3)

    // Assert
    assert.equal(line, "👩…")
    assert.equal(displayWidth(line), 3)
})

test("a NaN width collapses to one column instead of returning the value", () => {
    // Arrange
    const value = "blocked"

    // Act
    const line = fitLine(value, Number.NaN)

    // Assert
    assert.equal(line, "…")
})

test("an infinite width collapses to one column instead of returning the value", () => {
    // Arrange
    const value = "blocked"

    // Act
    const line = fitLine(value, Number.POSITIVE_INFINITY)

    // Assert
    assert.equal(line, "…")
})

test("combining marks take no display columns", () => {
    // Arrange
    const value = "e\u0301clair"

    // Act
    const line = fitLine(value, 5)

    // Assert
    assert.equal(displayWidth("e\u0301"), 1)
    assert.equal(line, "e\u0301cla…")
    assert.equal(displayWidth(line), 5)
})

test("a zero-width joiner adds no display columns", () => {
    // Arrange
    const value = "👩\u200d💻"

    // Act
    const width = displayWidth(value)

    // Assert
    assert.equal(width, 4)
})

test("tabs become single spaces before width measurement", () => {
    // Arrange
    const value = "a\tb"

    // Act
    const line = fitLine(value, 10)

    // Assert
    assert.equal(line, "a b")
})

test("an empty value has zero display width", () => {
    // Arrange
    const value = ""

    // Act
    const width = displayWidth(value)

    // Assert
    assert.equal(width, 0)
})

test("an empty value fits any pane unchanged", () => {
    // Arrange
    const value = ""

    // Act
    const line = fitLine(value, 4)

    // Assert
    assert.equal(line, "")
})

test("an idle board reports no pending tick", () => {
    const line = needsTickLine(status({ needs_tick: false, reasons: [] }))

    assert.equal(line, "needs tick: no")
})

test("a pending tick lists its queued reasons", () => {
    const line = needsTickLine(status({ needs_tick: true, reasons: ["ready", "review"] }))

    assert.equal(line, "needs tick: yes — ready; review")
})

test("a paused tick names the pause reason and drops queued reasons", () => {
    const line = needsTickLine(
        status({ paused: true, paused_reason: "maintenance", needs_tick: true, reasons: ["queued"] }),
    )

    assert.equal(line, "needs tick: suppressed (paused: maintenance)")
})

test("a paused tick without a reason still lists queued reasons", () => {
    const line = needsTickLine(status({ paused: true, paused_reason: null, needs_tick: true, reasons: ["queued"] }))

    assert.equal(line, "needs tick: suppressed (paused) — queued")
})

test("a paused tick without a reason or queue is suppressed plainly", () => {
    const line = needsTickLine(status({ paused: true, paused_reason: null, needs_tick: false, reasons: [] }))

    assert.equal(line, "needs tick: suppressed (paused)")
})

test("a paused board uses the success tone", () => {
    const tone = needsTickTone(status({ paused: true, needs_tick: true }))

    assert.equal(tone, "success")
})

test("a pending tick uses the warning tone", () => {
    const tone = needsTickTone(status({ needs_tick: true }))

    assert.equal(tone, "warning")
})

test("an idle board uses the muted tone", () => {
    const tone = needsTickTone(status({ needs_tick: false }))

    assert.equal(tone, "muted")
})

test("the WIP line renders load bars and capacity mode", () => {
    const line = wipLine({ doing: 3, max: 10, load: 4, max_load: 8, mode: "auto" })

    assert.equal(line, "WIP ███░░░░░░░ 3/10   load █████░░░░░ 4/8 (auto)")
})

test("the WIP line falls back to empty single-unit bars", () => {
    const line = wipLine()

    assert.equal(line, "WIP ░░░░░░░░░░ 0/0   load ░░░░░░░░░░ 0/0 (auto)")
})

test("the distribution line renders the sparkline and active counts", () => {
    const line = distributionLine({ backlog: 1, ready: 2, doing: 3, review: 4, blocked: 5, done: 6, cancelled: 7 })

    assert.equal(line, "distribution ▁▂▃▅▆▇█   ready 2 · review 4 · blocked 5")
})

test("the distribution line tolerates an empty count record", () => {
    const line = distributionLine({})

    assert.equal(line, "distribution ▄▄▄▄▄▄▄   ready 0 · review 0 · blocked 0")
})

test("a lane row pads its title and draws a proportion bar", () => {
    const line = laneRow("Ready", 2, 4)

    assert.equal(line, "  Ready     ██████░░░░░░ 2")
})

test("the throughput line joins every stats metric", () => {
    const line = throughputLine({
        throughput: "4/7d",
        cycle: "1h 30m",
        reviewBlockRate: "25%",
        assumptions: 2,
    })

    assert.equal(line, "throughput 4/7d · cycle 1h 30m · block 25% · assumptions 2")
})

test("the loop line renders phase, next tick, and backoff", () => {
    const line = loopLine({
        phase: "running",
        ticks: 5,
        next: "2026-01-04T00:00:00Z",
        failures: 1,
        backoffSeconds: 30,
        pausedReason: null,
    })

    assert.equal(line, "loop running · ticks 5 · next 2026-01-04 00:00:00 · failures 1 · backoff 30s")
})

test("the loop line appends the loop pause reason", () => {
    const line = loopLine({
        phase: "paused",
        ticks: 5,
        next: undefined,
        failures: 0,
        backoffSeconds: 0,
        pausedReason: "maintenance",
    })

    assert.equal(line, "loop paused · ticks 5 · next — · failures 0 · backoff 0s · paused: maintenance")
})

test("a blocked reason row draws its bar and truncates the reason", () => {
    const line = blockedRow("dependency", 2, 4)

    assert.equal(line, "  ████░░░░ 2  dependency")
})

test("the popup line shows WIP and count totals", () => {
    const line = popupBoardLine({ doing: 1, max: 3 }, { ready: 2, review: 4, blocked: 5, done: 6 })

    assert.equal(line, "WIP 1/3 · ready 2 · review 4 · blocked 5 · done 6")
})

test("the popup line defaults missing values to zero", () => {
    const line = popupBoardLine(undefined, {})

    assert.equal(line, "WIP 0/0 · ready 0 · review 0 · blocked 0 · done 0")
})

test("the capacity line surfaces the engine capacity reason", () => {
    const line = capacityLine(status({ capacity: { reason: "low memory" } }))

    assert.equal(line, "low memory")
})

test("the capacity line falls back when capacity is absent", () => {
    const line = capacityLine(status())

    assert.equal(line, "capacity unknown")
})

test("the popup size leaves room around the renderer viewport", () => {
    const size = popupSize(100, 30)

    assert.deepEqual(size, { width: 92, height: 24 })
})

test("a popup below the minimum size fills the viewport instead of clipping", () => {
    const size = popupSize(10, 10)

    assert.deepEqual(size, { width: 10, height: 10 })
})

test("a popup just below the minimum keeps the viewport dimensions", () => {
    const size = popupSize(39, 13)

    assert.deepEqual(size, { width: 39, height: 13 })
})

test("a popup at the minimum keeps its borders inside the viewport", () => {
    const size = popupSize(40, 14)

    assert.deepEqual(size, { width: 40, height: 14 })
})

test("a popup between the minimum and preferred size clamps to the minimum", () => {
    const size = popupSize(45, 20)

    assert.deepEqual(size, { width: 40, height: 14 })
})

test("a popup close to the minimum never exceeds the viewport margin", () => {
    const size = popupSize(50, 20)

    assert.deepEqual(size, { width: 42, height: 14 })
})

test("a wide popup clamps to the maximum size", () => {
    const size = popupSize(1000, 100)

    assert.deepEqual(size, { width: 140, height: 40 })
})

test("an unknown lane index leaves the column scroll alone", () => {
    const left = columnScrollLeft(-1, 80, 0)

    assert.equal(left, undefined)
})

test("a visible lane column needs no scroll", () => {
    const left = columnScrollLeft(0, 80, 0)

    assert.equal(left, undefined)
})

test("a lane column beyond the right edge scrolls into view", () => {
    const left = columnScrollLeft(1, 20, 0)

    assert.equal(left, 34)
})

test("a lane column left of the viewport scrolls back", () => {
    const left = columnScrollLeft(1, 80, 100)

    assert.equal(left, 34)
})

test("the card meta line includes priority, size, risk, and owner", () => {
    const meta = taskCardMeta(task({ priority: 10, size: "S", risk: "standard", owner: "worker" }))

    assert.equal(meta, "P10 · S · standard · @worker")
})

test("the card meta line omits an absent owner", () => {
    const meta = taskCardMeta(task({ priority: 10, size: "S", risk: "standard" }))

    assert.equal(meta, "P10 · S · standard")
})

test("the card meta line omits blank size, risk, and owner without dangling separators", () => {
    const meta = taskCardMeta({ priority: 5, size: "  ", risk: undefined as unknown as string, owner: undefined })

    assert.equal(meta, "P5")
})

test("the card meta line omits invisible-only size and risk", () => {
    const meta = taskCardMeta({ priority: 5, size: "\u200b", risk: "\ufeff\u2060", owner: undefined })

    assert.equal(meta, "P5")
})

test("a card with a sync reference or pull request is taller", () => {
    const synced = taskCardHeight(task({ sync_reference: "#7" }))
    const pullRequest = taskCardHeight(task({ delivery: { pull_request_number: 9 } }))
    const plain = taskCardHeight(task())

    assert.deepEqual([synced, pullRequest, plain], [6, 6, 5])
})

test("an empty sync reference falls back to the pull request for the card reference and height", () => {
    // Arrange
    const linked = task({ sync_reference: "", delivery: { pull_request_number: 9 } })

    // Act
    const reference = referenceFor(linked)
    const height = taskCardHeight(linked)

    // Assert
    assert.equal(reference, "PR #9")
    assert.equal(height, 6)
})

test("a whitespace-only sync reference is treated as no reference", () => {
    // Arrange
    const blank = task({ sync_reference: " \t " })

    // Act
    const reference = referenceFor(blank)
    const height = taskCardHeight(blank)

    // Assert
    assert.deepEqual([reference, height], ["", 5])
})

test("a whitespace-only sync reference falls back to the pull request", () => {
    // Arrange
    const linked = task({ sync_reference: " \n ", delivery: { pull_request_number: 12 } })

    // Act
    const reference = referenceFor(linked)
    const height = taskCardHeight(linked)

    // Assert
    assert.deepEqual([reference, height], ["PR #12", 6])
})

test("an unknown selection leaves the card scroll alone", () => {
    const top = selectedCardScrollTop([task()], "T-9999", 10, 0)

    assert.equal(top, undefined)
})

test("a zero-height card viewport leaves the card scroll alone", () => {
    const top = selectedCardScrollTop([task()], "T-0001", 0, 0)

    assert.equal(top, undefined)
})

test("a selected card already inside the viewport needs no vertical scroll", () => {
    const top = selectedCardScrollTop([task({ id: "T-1" }), task({ id: "T-2" })], "T-2", 24, 0)

    assert.equal(top, undefined)
})

test("a selected card below the viewport scrolls just enough to show it", () => {
    const top = selectedCardScrollTop([task({ id: "T-1" }), task({ id: "T-2" })], "T-2", 8, 0)

    assert.equal(top, 4)
})

test("a selected card with a reference scrolls using its taller card height", () => {
    // Arrange
    const items = [task({ id: "T-1" }), task({ id: "T-2", sync_reference: "#7" })]

    // Act
    const top = selectedCardScrollTop(items, "T-2", 8, 0)

    // Assert
    assert.equal(top, 5)
})

test("a selected card above the viewport scrolls to its top edge", () => {
    const top = selectedCardScrollTop([task({ id: "T-1" }), task({ id: "T-2" })], "T-2", 8, 20)

    assert.equal(top, 7)
})

test("a card taller than the viewport scrolls to its top edge", () => {
    const tall = task({ id: "T-1", sync_reference: "#7" })
    const top = selectedCardScrollTop([tall], "T-1", 5, 0)

    assert.equal(top, 2)
})

test("the sort target resolves the all lane through the selected task", () => {
    // Arrange
    const concreteLane = task({ status: "doing" })
    // Act
    const concrete = sortLaneFor("ready", concreteLane)
    const empty = sortLaneFor("all")
    const active = sortLaneFor("all", concreteLane)
    const archived = sortLaneFor("all", task({ status: "done", archived_at: "2026-01-03T00:00:00Z" }))

    // Assert
    assert.deepEqual([concrete, empty, active, archived], ["ready", undefined, "doing", "archived"])
})

test("the board card scroll uses the usable render viewport height", () => {
    // Arrange
    const renderable = { height: 9, viewport: { height: 7 } }

    // Act
    const height = scrollViewportHeight(renderable)

    // Assert
    assert.equal(height, 7)
})

test("the board card scroll falls back to the outer box height without a usable viewport", () => {
    // Arrange
    const renderables = [
        { height: 9 },
        { height: 9, viewport: { height: undefined } },
        { height: 9, viewport: { height: 0 } },
    ]

    // Act
    const heights = renderables.map((renderable) => scrollViewportHeight(renderable))

    // Assert
    assert.deepEqual(heights, [9, 9, 9])
})

test("the board card scroll uses its default height when no renderer geometry exists", () => {
    // Arrange
    const renderables: Array<{ height?: number; viewport?: { height?: number } }> = [{}, { height: 0 }]

    // Act
    const heights = renderables.map((renderable) => scrollViewportHeight(renderable))

    // Assert
    assert.deepEqual(heights, [24, 24])
})

test("wide card metadata fits within the fixed card interior", () => {
    // Arrange
    const meta = taskCardMeta(task({ owner: "coordinator-with-a-long-name" }))

    // Act
    const line = fitLine(meta, CARD_CONTENT_WIDTH)

    // Assert
    assert.ok(displayWidth(line) <= CARD_CONTENT_WIDTH)
    assert.match(line, /…$/)
})

test("cycling an attachment index wraps in both directions", () => {
    const forward = cycleIndex(2, 1, 3)
    const backward = cycleIndex(0, -1, 3)
    const empty = cycleIndex(0, 1, 0)

    assert.deepEqual([forward, backward, empty], [0, 2, 0])
})

test("the card flag line joins the first two flags", () => {
    const line = taskFlagLine(task({ owner: "worker", deps: ["T-0002"] }))

    assert.equal(line, "owner worker · deps 1")
})

test("the card flag line falls back to the task status", () => {
    const line = taskFlagLine(task({ status: "blocked" }))

    assert.equal(line, "blocked")
})

test("the card flag line fits multiple long flags within the fixed card interior", () => {
    // Arrange
    const long = task({ owner: "coordinator-with-a-long-name", deps: ["T-0002", "T-0003"] })

    // Act
    const line = taskFlagLine(long)

    // Assert
    assert.ok(displayWidth(line) <= CARD_CONTENT_WIDTH)
    assert.match(line, /…$/)
})

test("a heading block keeps its text and heading tone", () => {
    const view = markdownBlockView({ kind: "heading", level: 1, text: "Title" })

    assert.deepEqual(view, { text: "Title", tone: "heading" })
})

test("a code block indents every line", () => {
    const view = markdownBlockView({ kind: "code", text: "a\nb" })

    assert.deepEqual(view, { text: "  a\n  b", tone: "code" })
})

test("a bullet block gains a bullet prefix and body tone", () => {
    const view = markdownBlockView({ kind: "bullet", text: "item" })

    assert.deepEqual(view, { text: "• item", tone: "text" })
})

test("a plain block keeps its text and body tone", () => {
    const view = markdownBlockView({ kind: "text", text: "plain" })

    assert.deepEqual(view, { text: "plain", tone: "text" })
})

test("the detail header joins the task id and title", () => {
    const line = detailHeader(task({ id: "T-0100", title: "Populated" }))

    assert.equal(line, "T-0100 · Populated")
})

test("the detail status reports review progress", () => {
    const line = detailStatusLine(task({ status: "review", approvals: 1, review_count: 2 }))

    assert.equal(line, "review · review 1/2")
})

test("the detail status marks verification", () => {
    const line = detailStatusLine(
        task({ status: "review", approvals: 1, review_count: 2, verified: true, verify_required: false }),
    )

    assert.equal(line, "review · review 1/2 · verified")
})

test("the detail status marks a required verification", () => {
    const line = detailStatusLine(
        task({ status: "review", approvals: 1, review_count: 2, verified: false, verify_required: true }),
    )

    assert.equal(line, "review · review 1/2 (required)")
})

test("a field row aligns its label and value", () => {
    const line = fieldRow("Priority", "P10")

    assert.equal(line, "  priority   P10")
})

test("a metadata row lowercases and aligns its label", () => {
    const line = metadataRow("Priority", "P10")

    assert.equal(line, "  priority   P10")
})

test("a section heading marks the start of a detail section", () => {
    const heading = sectionHeading("Metadata")

    assert.equal(heading, "▌ Metadata")
})

test("the head row truncates the head sha", () => {
    const line = headRow({ head_sha: "abcdef1234567890abc" })

    assert.equal(line, "  head       abcdef123456789…")
})

test("the head row shows a dash when no head is recorded", () => {
    const line = headRow({})

    assert.equal(line, "  head       —")
})

test("the touches row joins every touch", () => {
    const line = touchesRow({ touches: ["a.ts", "b.ts"] })

    assert.equal(line, "  touches    a.ts, b.ts")
})

test("the touches row shows a dash when nothing is touched", () => {
    const line = touchesRow({ touches: [] })

    assert.equal(line, "  touches    —")
})

test("an attachment line shows name, media type, and size", () => {
    const line = attachmentLine({
        id: "a-1",
        task_id: "T-0001",
        original_file_name: "pic.png",
        display_name: "pic.png",
        media_type: "image/png",
        byte_size: 1536,
        sha256: "abc",
        created_at: "2026-01-01T00:00:00Z",
        storage_path: "attachments/a-1",
    })

    assert.equal(line, "  pic.png · image/png · 1.5 KiB")
})

test("a selected attachment line gains a pointer marker", () => {
    const line = attachmentLine(
        {
            id: "a-1",
            task_id: "T-0001",
            original_file_name: "pic.png",
            display_name: "pic.png",
            media_type: "image/png",
            byte_size: 1536,
            sha256: "abc",
            created_at: "2026-01-01T00:00:00Z",
            storage_path: "attachments/a-1",
        },
        true,
    )

    assert.equal(line, "  ▸ pic.png · image/png · 1.5 KiB")
})

test("a child line links to the open detail", () => {
    const line = childLine({ id: "T-0002", title: "Child", status: "ready" })

    assert.equal(line, "  T-0002 Child · ready [ open ]")
})

test("a review line shows verdict, family, time, and summary", () => {
    const review: ReviewRecord = {
        id: 1,
        at: "2026-01-03T00:00:00Z",
        model_family: "reviewer",
        verdict: "APPROVE",
        summary: "looks good",
        findings: "",
    }

    const line = reviewLine(review)

    assert.equal(line, "  APPROVE reviewer 2026-01-03 00:00:00 · looks good")
})

test("a verification line shows padded status, time, and evidence", () => {
    const verification: VerificationRecord = {
        id: 1,
        at: "2026-01-03T01:00:00Z",
        status: "PASS",
        evidence: "tests passed",
    }

    const line = verificationLine(verification)

    assert.equal(line, "  PASS 2026-01-03 01:00:00 · tests passed")
})

test("an event line appends the acting actor", () => {
    const event: TaskEventRecord = { id: 1, at: "2026-01-03T02:00:00Z", kind: "checkpoint", actor: "worker" }

    const line = eventLine(event)

    assert.equal(line, "  2026-01-03 02:00:00 checkpoint · worker")
})

test("an event line omits an absent actor", () => {
    const event: TaskEventRecord = { id: 1, at: "2026-01-03T02:00:00Z", kind: "checkpoint" }

    const line = eventLine(event)

    assert.equal(line, "  2026-01-03 02:00:00 checkpoint")
})

test("tag chips fit the row, summarize overflow as +N, and truncate an oversized first tag", () => {
    const cases: Array<[string[], number, string]> = [
        [[], 28, ""],
        [["ui", "core"], 28, "#ui #core"],
        [["ui", "core", "docs"], 12, "#ui #core +1"],
        [["ui", "core", "docs", "x"], 9, "#ui +3"],
        [["averyverylongtagname"], 8, "#averyv…"],
        [["averyverylongtagname", "b"], 10, "#avery… +1"],
    ]
    for (const [tags, width, expected] of cases) {
        assert.equal(tagChipLine(tags, width), expected)
    }
})

test("a tagged card is one row taller", () => {
    const heights = [taskCardHeight(task({ tags: ["ui"] })), taskCardHeight(task({ tags: [] }))]

    assert.deepEqual(heights, [6, 5])
})

test("the tag filter label names the active board tags and is empty when off", () => {
    assert.deepEqual([tagFilterLabel({ board: ["a", "b"] }), tagFilterLabel({ board: [] })], [": #a #b", ""])
})

/**
 * Renders the production popup once through the pinned OpenTUI offscreen
 * renderer under the bundled Bun, with deterministic in-memory board data, and
 * returns the settled character frame. The child process is the only place the
 * Solid-transformed view can load; it prints the frame as JSON on stdout.
 */
const POPUP_FRAME_SCRIPT = `
import { createComponent } from "solid-js"
import { createMutable } from "solid-js/store"
import { testRender } from "@opentui/solid"
import { PluginContextProvider } from "@opencode/plugin/tui"
import plugin from "./src/tui.tsx"
import { createBoardDataPort, boardRpcOutput } from "./test/e2e/harness/board-data.ts"

const [cols, rows, mode, state] = [
    Number(process.argv[1]),
    Number(process.argv[2]),
    process.argv[3],
    process.argv[4] ?? "populated",
]
const port = createBoardDataPort({ state })
const rpc = {
    call: async (input) => boardRpcOutput(port, "call", input),
    ensure: async () => port.ensure(),
    loop: async () => port.loop(),
    tick: async () => port.tick(),
    pause: async () => port.pause(),
    resume: async () => port.resume(),
    restart_loop: async () => undefined,
    tui_log: async (input) => ({ accepted: input.records.length }),
}
const view = createMutable({ mode })
const slots = []
const idle = async () => undefined
const feedback = { info: { base: "#00ffff" }, error: { base: "#ff0000" }, warning: { base: "#ffff00" }, success: { base: "#00ff00" } }
const context = {
    location: { directory: "/repo" },
    data: { location: { default: () => ({ directory: "/repo" }) } },
    client: { rpc: () => rpc, session: { inbox: { list: async () => [], cancel: idle } } },
    storage: {
        store: (key, options) => [
            key === "oc-fleet-tui-view" ? view : createMutable({ ...options.initial }),
            async (mutation) => mutation(view),
        ],
    },
    theme: { background: { base: "#101010" }, text: { base: "#ffffff", muted: "#888888", feedback } },
    renderer: { width: cols, height: rows },
    keymap: { layer: () => {} },
    ui: {
        toast: { show: () => {} },
        dialog: { alert: idle, confirm: idle, prompt: idle, select: idle },
        panel: { open: () => true, close: () => {} },
        router: { current: () => ({ type: "session", sessionID: "s" }), navigate: () => {} },
        tabs: { focus: () => true },
        slot: (claim) => slots.push(claim),
    },
}
await plugin.setup(context)
const setup = await testRender(
    () => createComponent(PluginContextProvider, {
        value: context,
        get children() { return slots[0].render({ name: "oc-fleet.board", focused: true, width: cols, close: () => {} }) },
    }),
    { width: cols, height: rows },
)
for (let round = 0; round < 5; round += 1) {
    await new Promise((settle) => setTimeout(settle, 50))
    await setup.renderOnce()
}
process.stdout.write(JSON.stringify(setup.captureCharFrame()))
setup.renderer.destroy()
process.exit(0)
`

function renderBoardFrame(cols: number, rows: number, mode: "popup" | "panel", state = "populated"): string {
    const root = resolve(dirname(fileURLToPath(import.meta.url)), "..")
    const bun = resolve(root, "node_modules", "bun", "bin", "bun.exe")
    const run = spawnSync(
        bun,
        ["--preload", "@opentui/solid/preload", "--eval", POPUP_FRAME_SCRIPT, String(cols), String(rows), mode, state],
        { cwd: root, encoding: "utf8", timeout: 60_000 },
    )
    assert.equal(run.status, 0, run.stderr)
    return (JSON.parse(run.stdout) as string)
        .split("\n")
        .map((line) => line.trimEnd())
        .join("\n")
        .trimEnd()
}

test("the 150x45 popup keeps its footer above the bottom border with no layout violations", () => {
    const cols = 150
    const rows = 45

    const frame = renderBoardFrame(cols, rows, "popup")

    const lines = frame.split("\n")
    const footerRow = lines.findIndex((line) => line.includes("esc close"))
    const borderRow = lines.findLastIndex((line) => line.includes("└") && line.includes("┘"))
    assert.ok(footerRow >= 0, `the popup footer is missing:\n${frame}`)
    assert.ok(
        borderRow > footerRow,
        `footer row ${footerRow} must be above the bottom border row ${borderRow}:\n${frame}`,
    )
    assert.deepEqual(analyzeTuiLayout(frame, { cols, rows, viewMode: "popup" }), [], frame)
})

test("the board frame gives a crowded card its own test-first phase row while keeping the reason and change request number", () => {
    // Arrange
    const cols = 200
    const rows = 45

    // Act
    const frame = renderBoardFrame(cols, rows, "panel", "phase")

    // Assert
    assert.equal(frame.match(/TDD red/g)?.length, 2, frame)
    assert.match(frame, /blocked: gate · PR #9/)
    assert.ok(frame.includes("Phase blocked"), frame)
    assert.deepEqual(analyzeTuiLayout(frame, { cols, rows, viewMode: "panel", expectCards: true }), [], frame)
})

test("a popup board column basis starts from zero while a panel keeps content sizing", () => {
    const bases = [popupBoardBasis("popup"), popupBoardBasis("panel")]

    assert.deepEqual(bases, [0, undefined])
})

// Kind: state-based unit. Glossary layout at narrow, popup, and panel widths.

test("glossary lines wrap definitions and aliases within every width", () => {
    // Arrange
    const view = projectGlossary([
        {
            term: "alpha",
            definition: "one two three four five six seven eight nine ten",
            aliases: ["aa", "bb", "cc", "dd"],
        },
        { term: "beta", definition: "short" },
    ])

    // Act
    const byWidth = [20, 40, 80].map((width) => glossaryLines(view, width))

    // Assert
    for (const [index, width] of [20, 40, 80].entries()) {
        assert.ok(
            byWidth[index].every((line) => displayWidth(line) <= width),
            `width ${width}`,
        )
    }
    assert.deepEqual(byWidth[2], [
        "alpha",
        "  one two three four five six seven eight nine ten",
        "  avoid: aa, bb, cc, dd",
        "",
        "beta",
        "  short",
    ])
    assert.ok(byWidth[0].length > byWidth[2].length)
})

test("glossary lines cut an overlong unbroken word to the width", () => {
    // Arrange
    const view = projectGlossary([{ term: "alpha", definition: `x${"y".repeat(60)} z` }])

    // Act
    const lines = glossaryLines(view, 20)

    // Assert
    assert.ok(lines.every((line) => displayWidth(line) <= 20))
    assert.equal(lines.at(-1), "  z")
})

test("glossary lines show the empty state", () => {
    // Arrange
    const view = projectGlossary([])

    // Act
    const lines = glossaryLines(view, 40)

    // Assert
    assert.deepEqual(lines, ["No glossary terms recorded."])
})

test("glossary lines show the error state", () => {
    // Arrange
    const view = projectGlossary(undefined, "engine down")

    // Act
    const lines = glossaryLines(view, 40)

    // Assert
    assert.deepEqual(lines, ["Glossary unavailable: engine down"])
})

test("the card flag line shows the tdd phase ahead of the owner", () => {
    // Arrange
    const active = task({ owner: "worker", tdd_phase: "green" })

    // Act
    const line = taskFlagLine(active)

    // Assert
    assert.equal(line, "TDD green · owner worker")
})

test("the card flag line truncates a tdd phase with a long flag within the card interior", () => {
    // Arrange
    const long = task({ owner: "orchestrator-with-a-long-name", tdd_phase: "skipped" })

    // Act
    const line = taskFlagLine(long)

    // Assert
    assert.ok(displayWidth(line) <= CARD_CONTENT_WIDTH)
    assert.ok(line.startsWith("TDD skipped · owner"))
})

test("a crowded blocked card keeps the reason and owner in its flag line", () => {
    // Arrange
    const blocked = task({ owner: "worker", tdd_phase: "red", status: "blocked", blocked_reason: "gate" })

    // Act
    const line = taskFlagLine(blocked)

    // Assert
    assert.equal(line, "blocked: gate · owner worker")
    assert.ok(!line.includes("TDD"))
})

test("a crowded blocked card gives the tdd phase its own row", () => {
    // Arrange
    const blocked = task({ owner: "worker", tdd_phase: "red", status: "blocked", blocked_reason: "gate" })

    // Act
    const phase = taskPhaseLine(blocked)

    // Assert
    assert.equal(phase, "TDD red")
})

test("a crowded blocked card counts its phase row in the card height", () => {
    // Arrange
    const blocked = task({ owner: "worker", tdd_phase: "red", status: "blocked", blocked_reason: "gate" })

    // Act
    const height = taskCardHeight(blocked)

    // Assert
    assert.equal(height, 6)
})

test("a delivered card keeps the change request number in its flag line", () => {
    // Arrange
    const delivered = task({ owner: "worker", tdd_phase: "green", delivery: { pull_request_number: 7 } })

    // Act
    const line = taskFlagLine(delivered)

    // Assert
    assert.equal(line, "PR #7 · owner worker")
    assert.ok(!line.includes("TDD"))
})

test("a delivered card gives the tdd phase its own row", () => {
    // Arrange
    const delivered = task({ owner: "worker", tdd_phase: "green", delivery: { pull_request_number: 7 } })

    // Act
    const phase = taskPhaseLine(delivered)

    // Assert
    assert.equal(phase, "TDD green")
})

test("a delivered card counts its reference and phase rows in the card height", () => {
    // Arrange
    const delivered = task({ owner: "worker", tdd_phase: "green", delivery: { pull_request_number: 7 } })

    // Act
    const height = taskCardHeight(delivered)

    // Assert
    assert.equal(height, 7)
})

test("a card without a blocked reason or change request keeps the phase on its flag line only", () => {
    // Arrange
    const active = task({ owner: "worker", tdd_phase: "green" })

    // Act
    const phase = taskPhaseLine(active)

    // Assert
    assert.equal(phase, "")
})

test("the blocked reason and change request number survive extra flags at the card width", () => {
    // Arrange
    const crowded = task({
        owner: "worker",
        deps: ["T-0002", "T-0003"],
        review_count: 2,
        approvals: 1,
        verify_required: true,
        tdd_phase: "red",
        status: "blocked",
        blocked_reason: "gate",
        delivery: { pull_request_number: 7 },
    })

    // Act
    const line = taskFlagLine(crowded)

    // Assert
    assert.ok(displayWidth(line) <= CARD_CONTENT_WIDTH)
    assert.ok(line.startsWith("blocked: gate · PR #7"))
    assert.ok(!line.includes("TDD"))
})

test("a crowded card counts its reference and phase rows in the card height", () => {
    // Arrange
    const crowded = task({
        owner: "worker",
        tdd_phase: "red",
        status: "blocked",
        blocked_reason: "gate",
        delivery: { pull_request_number: 7 },
    })

    // Act
    const height = taskCardHeight(crowded)

    // Assert
    assert.equal(height, 7)
})

test("a cancelled reason and change request number survive optional flags at the card width", () => {
    // Arrange
    const cancelled = task({
        owner: "worker",
        deps: ["T-0002"],
        review_count: 1,
        approvals: 0,
        tdd_phase: "skipped",
        status: "cancelled",
        blocked_reason: "superseded by a much longer task",
        delivery: { pull_request_number: 42 },
    })

    // Act
    const line = taskFlagLine(cancelled)

    // Assert
    assert.ok(displayWidth(line) <= CARD_CONTENT_WIDTH)
    assert.ok(line.startsWith("cancelled: "))
    assert.ok(line.includes("PR #42"))
    assert.ok(!line.includes("TDD"))
})

test("selection scrolling counts the crowded phase row in the card height", () => {
    // Arrange
    const items = [
        task({ id: "T-0001", status: "blocked", blocked_reason: "gate", tdd_phase: "red" }),
        task({ id: "T-0002" }),
    ]

    // Act
    const top = selectedCardScrollTop(items, "T-0002", 8, 0)

    // Assert
    assert.equal(top, 5)
})
