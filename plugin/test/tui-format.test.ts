import assert from "node:assert/strict"
import test from "node:test"
import type { BoardTask, Delivery } from "../src/tui-types.ts"
import {
    LANES,
    SELECTION_GUTTER,
    STATUS_GLYPHS,
    bar,
    clamp,
    colorToHex,
    contrastRatio,
    deliveryBar,
    deliverySummary,
    effectiveTags,
    filterTasks,
    formatMinutes,
    formatWhen,
    laneCounts,
    parseMarkdown,
    parseTagInput,
    percent,
    resolveTuiTheme,
    riskTone,
    sparkline,
    statusGlyph,
    statusRole,
    statusTone,
    taskFlags,
    taskMatches,
    tagsMatch,
    truncate,
    verdictTone,
    withLaneTags,
    type TagFilters,
} from "../src/tui-format.ts"

function task(overrides: Partial<BoardTask> = {}): BoardTask {
    return {
        id: "T-0001",
        title: "Implement the thing",
        status: "ready",
        touches: ["src/app.ts"],
        size: "S",
        risk: "standard",
        priority: 50,
        review_count: 0,
        verify_required: false,
        attempts: 0,
        block_count: 0,
        iteration: 0,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-01T00:00:00Z",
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

test("clamp keeps values inside the given range", () => {
    assert.equal(clamp(5, 0, 10), 5)
    assert.equal(clamp(-1, 0, 10), 0)
    assert.equal(clamp(11, 0, 10), 10)
})

test("bars handle zero, empty, and custom-width ranges", () => {
    assert.equal(bar(5, 10, 4), "██░░")
    assert.equal(bar(5, 0, 4), "░░░░")
    assert.equal(bar(0, 5, 0), "░")
    assert.equal(bar(5, 5, 3.9, "=", "-"), "===")
    assert.equal(bar(-5, 10, 2), "░░")
    assert.equal(bar(10, 10, 2), "██")
})

test("sparklines map values onto the glyph ramp and preserve the window", () => {
    assert.equal(sparkline([]), "")
    assert.equal(sparkline([3, 3]), "▄▄")
    assert.equal(sparkline([0, 0.5, 1]), "▁▅█")
    assert.equal(sparkline([1, 2, 3, 4], 2), "▁█")
    assert.equal(sparkline([1, 2, 3], 0), "▄")
})

test("percent clamps and formats with an optional precision", () => {
    assert.equal(percent(0.5), "50%")
    assert.equal(percent(1.25), "100%")
    assert.equal(percent(-0.5), "0%")
    assert.equal(percent(0.456, 1), "45.6%")
})

test("minutes render as compact durations and reject empty values", () => {
    assert.equal(formatMinutes(), "—")
    assert.equal(formatMinutes(Number.NaN), "—")
    assert.equal(formatMinutes(Number.POSITIVE_INFINITY), "—")
    assert.equal(formatMinutes(0), "0m")
    assert.equal(formatMinutes(59.4), "59m")
    assert.equal(formatMinutes(60), "1h")
    assert.equal(formatMinutes(90), "1h 30m")
    assert.equal(formatMinutes(125), "2h 5m")
})

test("truncate keeps short values and ellipsizes long ones", () => {
    assert.equal(truncate("abc", 4), "abc")
    assert.equal(truncate("abcdef", 4), "abc…")
    assert.equal(truncate("abcdef", 0), "…")
    assert.equal(truncate("abcdef", 2.9), "a…")
})

test("timestamps lose the ISO separators and empty values become a dash", () => {
    assert.equal(formatWhen(), "—")
    assert.equal(formatWhen(""), "—")
    assert.equal(formatWhen("2026-01-02T03:04:05Z"), "2026-01-02 03:04:05")
})

test("lane counts separate active, archived, and unknown statuses", () => {
    const counts = laneCounts([
        task({ id: "T-1", status: "ready" }),
        task({ id: "T-2", status: "doing" }),
        task({ id: "T-3", status: "all" }),
        task({ id: "T-4", status: "mystery" }),
        task({ id: "T-5", status: "done", archived_at: "2026-01-02T00:00:00Z" }),
    ])
    assert.deepEqual(counts, {
        all: 4,
        backlog: 0,
        ready: 1,
        doing: 1,
        review: 0,
        blocked: 0,
        done: 0,
        cancelled: 0,
        archived: 1,
    })
})

test("task text matching searches id, title, owner, sync reference, and touches", () => {
    const item = task({
        id: "T-0042",
        title: "Wire the TUI",
        owner: "fleet-worker",
        sync_reference: "#24",
        touches: ["plugin/src/tui.tsx"],
    })
    assert.equal(taskMatches(item, ""), true)
    assert.equal(taskMatches(item, "   "), true)
    assert.equal(taskMatches(item, "t-0042"), true)
    assert.equal(taskMatches(item, "wire"), true)
    assert.equal(taskMatches(item, "FLEET-WORKER"), true)
    assert.equal(taskMatches(item, "#24"), true)
    assert.equal(taskMatches(item, "tui.tsx"), true)
    assert.equal(taskMatches(item, "missing"), false)
    assert.equal(taskMatches(task({ touches: undefined }), "nothing"), false)
})

test("filtering combines lane, archived, and text constraints", () => {
    const tasks = [
        task({ id: "T-1", status: "ready", title: "Ready work" }),
        task({ id: "T-2", status: "done", title: "Done work", archived_at: "2026-01-02T00:00:00Z" }),
        task({ id: "T-3", status: "blocked", title: "Blocked work" }),
    ]
    assert.deepEqual(
        filterTasks(tasks, "all", "").map((item) => item.id),
        ["T-1", "T-3"],
    )
    assert.deepEqual(
        filterTasks(tasks, "all", "", true).map((item) => item.id),
        ["T-1", "T-2", "T-3"],
    )
    assert.deepEqual(
        filterTasks(tasks, "archived", "").map((item) => item.id),
        ["T-2"],
    )
    assert.deepEqual(
        filterTasks(tasks, "ready", "").map((item) => item.id),
        ["T-1"],
    )
    assert.deepEqual(
        filterTasks(tasks, "ready", "missing").map((item) => item.id),
        [],
    )
})

test("task flags describe every lane of task state", () => {
    assert.deepEqual(taskFlags(task()), [])

    const full = taskFlags(
        task({
            owner: "fleet-worker",
            deps: ["T-2", "T-3"],
            review_count: 2,
            approvals: 1,
            verify_required: true,
            verified: false,
            lease_expired: true,
            integrated_at: "2026-01-03T00:00:00Z",
            sync_reference: "#24",
            blocked_reason: "waiting on input",
        }),
    )
    assert.deepEqual(full, [
        "owner fleet-worker",
        "deps 2",
        "review 1/2",
        "verify required",
        "lease expired",
        "integrated",
        "sync #24",
        "blocked: waiting on input",
    ])

    const verified = taskFlags(
        task({
            verify_required: true,
            verified: true,
            status: "review",
            delivery: { pull_request_number: 7 },
        }),
    )
    assert.ok(verified.includes("verified"))
    assert.ok(verified.includes("PR #7"))

    const merged = taskFlags(task({ delivery: { pull_request_number: 7, merged: true } }))
    assert.ok(merged.includes("merged"))
    assert.equal(merged.includes("PR #7"), false)

    const cancelled = taskFlags(task({ status: "cancelled", blocked_reason: "superseded" }))
    assert.ok(cancelled.includes("cancelled: superseded"))
})

test("task flags show a quota wait without a blocked reason", () => {
    // Arrange
    const waiting = task({
        status: "review",
        quota_wait: { role: "reviewer", stage: "review", since: "2026-01-01T00:00:00Z", reason: "exhausted" },
    })

    // Act
    const flags = taskFlags(waiting)

    // Assert
    assert.deepEqual(flags, ["waiting for quota"])
})

test("delivery summaries combine pull request, checks, review, and merge state", () => {
    assert.equal(deliverySummary(), "no delivery")

    const full: Delivery = {
        pull_request_number: 12,
        checks_passing: 3,
        checks_total: 3,
        checks_state: "passing",
        review_state: "APPROVE",
        merged_at: "2026-01-02T03:04:05Z",
    }
    assert.equal(deliverySummary(full), "#12 · CI 3/3 passing · review APPROVE · merged 2026-01-02 03:04:05")

    assert.equal(deliverySummary({ mergeable: "MERGEABLE" }), "PR · CI 0/0 ? · review ? · MERGEABLE")
    assert.equal(deliverySummary({ merge_state: "behind" }), "PR · CI 0/0 ? · review ? · behind")
    assert.equal(deliverySummary({ merged: false }), "PR · CI 0/0 ? · review ? · merge ?")
})

test("delivery bars cover missing, empty, and partial checks", () => {
    assert.equal(deliveryBar(), `CI ${bar(0, 1, 8)} —`)
    assert.equal(deliveryBar({ checks_total: 0 }, 4), `CI ${bar(0, 1, 4)} —`)
    assert.equal(deliveryBar({ checks_passing: 2, checks_total: 4 }, 4), "CI ██░░ 2/4")
    assert.equal(deliveryBar({ checks_total: 2 }, 2), "CI ░░ 0/2")
})

test("LANES labels the doing lane In progress while keeping its wire id", () => {
    // Arrange
    const lane = LANES.find((item) => item.id === "doing")

    // Act
    const title = lane?.title

    // Assert
    assert.equal(lane?.id, "doing")
    assert.equal(title, "In progress")
})

test("status tones cover every lane and the default", () => {
    assert.equal(statusTone("doing"), "#d6a04c")
    assert.equal(statusTone("review"), "#829ff2")
    assert.equal(statusTone("done"), "#69b582")
    assert.equal(statusTone("blocked"), "#e4716c")
    assert.equal(statusTone("cancelled"), "#969696")
    assert.equal(statusTone("ready"), "#a8a8a8")
    assert.equal(statusTone("backlog"), "#969696")
})

test("status glyphs and roles cover every lane and fall back safely", () => {
    assert.equal(SELECTION_GUTTER, "▌")
    assert.deepEqual(Object.values(STATUS_GLYPHS), ["◌", "○", "◐", "◕", "⊘", "●", "✕", "◌"])
    assert.equal(statusGlyph("backlog"), "◌")
    assert.equal(statusGlyph("ready"), "○")
    assert.equal(statusGlyph("doing"), "◐")
    assert.equal(statusGlyph("review"), "◕")
    assert.equal(statusGlyph("blocked"), "⊘")
    assert.equal(statusGlyph("done"), "●")
    assert.equal(statusGlyph("cancelled"), "✕")
    assert.equal(statusGlyph("archived"), "◌")
    assert.equal(statusGlyph("mystery"), "◌")

    assert.equal(statusRole("backlog"), "muted")
    assert.equal(statusRole("archived"), "muted")
    assert.equal(statusRole("cancelled"), "muted")
    assert.equal(statusRole("mystery"), "muted")
    assert.equal(statusRole("ready"), "weak")
    assert.equal(statusRole("doing"), "running")
    assert.equal(statusRole("review"), "accent")
    assert.equal(statusRole("blocked"), "danger")
    assert.equal(statusRole("done"), "success")
})

test("color values normalize hex strings, RGBA objects, and channel objects", () => {
    assert.equal(colorToHex(" #ABC "), "#aabbcc")
    assert.equal(colorToHex("#a1B2c3dd"), "#a1b2c3")
    assert.equal(colorToHex({ toInts: () => [10, 20, 30, 255] }), "#0a141e")
    assert.equal(colorToHex({ r: 1, g: 0.5, b: 0 }), "#ff8000")
    assert.equal(colorToHex({ r: 300, g: -5, b: 16 }), "#ff0010")
    assert.equal(colorToHex("#12"), undefined)
    assert.equal(colorToHex("red"), undefined)
    assert.equal(colorToHex(undefined), undefined)
    assert.equal(colorToHex(null), undefined)
    assert.equal(colorToHex({}), undefined)
    assert.equal(colorToHex({ toInts: () => [1, 2] }), undefined)
    assert.equal(colorToHex({ toInts: () => ["x", 2, 3] }), undefined)
    assert.equal(colorToHex({ r: Number.NaN, g: 1, b: 2 }), undefined)
})

test("contrast ratios measure WCAG luminance and are neutral for invalid colors", () => {
    assert.equal(contrastRatio("#ffffff", "#000000"), 21)
    assert.equal(contrastRatio("invalid", "#000000"), 1)
    assert.equal(contrastRatio("#000000", "invalid"), 1)
    assert.ok(contrastRatio("#969696", "#252a36") >= 4.5)
    assert.ok(contrastRatio("#829ff2", "#0a0a0a") >= 4.5)
})

test("the default TUI theme resolves quiet dark tokens with AA contrast", () => {
    const tokens = resolveTuiTheme()

    assert.deepEqual(tokens, {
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
        onSelection: {
            text: "#eeeeee",
            weak: "#a8a8a8",
            muted: "#969696",
            accent: "#829ff2",
            running: "#d6a04c",
            danger: "#e4716c",
            success: "#69b582",
        },
    })
})

test("host theme tokens are used when readable and fall back when contrast fails", () => {
    const tokens = resolveTuiTheme({
        background: {
            base: "#101010",
            selection: "#252a36",
            raised: { base: "#141414", high: "#1e1e1e" },
        },
        border: { base: "#333333" },
        text: {
            base: "#ffffff",
            muted: "#888888",
            faint: "#666666",
            feedback: {
                info: { base: "#00ffff" },
                warning: { base: "#ffff00" },
                error: { base: "#ff0000" },
                success: { base: "#00ff00" },
            },
        },
    })

    assert.deepEqual(tokens, {
        background: "#101010",
        panel: "#141414",
        raised: "#1e1e1e",
        selection: "#252a36",
        line: "#333333",
        text: "#ffffff",
        weak: "#888888",
        muted: "#969696",
        accent: "#00ffff",
        running: "#ffff00",
        danger: "#ff0000",
        success: "#00ff00",
        inverse: "#101010",
        onSelection: {
            text: "#ffffff",
            weak: "#a8a8a8",
            muted: "#969696",
            accent: "#00ffff",
            running: "#ffff00",
            danger: "#e4716c",
            success: "#00ff00",
        },
    })
})

test("host RGBA theme objects resolve and a light background selects the light palette", () => {
    const rgba = (r: number, g: number, b: number) => ({ toInts: () => [r, g, b, 255] })
    const light = resolveTuiTheme({
        background: { base: rgba(252, 252, 252), raised: { base: rgba(243, 243, 243) } },
        text: { base: rgba(25, 25, 25), muted: rgba(64, 64, 64), faint: rgba(85, 85, 85) },
    })
    assert.equal(light.background, "#fcfcfc")
    assert.equal(light.panel, "#f3f3f3")
    assert.equal(light.raised, "#eef1f5")
    assert.equal(light.selection, "#edf2fb")
    assert.equal(light.line, "#cfcfcf")
    assert.equal(light.text, "#191919")
    assert.equal(light.weak, "#404040")
    assert.equal(light.muted, "#555555")
    assert.equal(light.accent, "#3457b8")
    assert.equal(light.running, "#7f5208")
    assert.equal(light.danger, "#ad3a36")
    assert.equal(light.success, "#276b3d")
    assert.equal(light.inverse, "#fcfcfc")
    assert.equal(light.onSelection.text, "#191919")

    const dark = resolveTuiTheme({ background: { base: rgba(10, 10, 10) } })
    assert.equal(dark.background, "#0a0a0a")
    assert.equal(dark.text, "#eeeeee")
    assert.equal(dark.inverse, "#0a0a0a")

    const invalid = resolveTuiTheme({
        background: { base: "bogus", selection: "bogus" },
        text: { base: "bogus", muted: "bogus", faint: undefined },
    })
    assert.equal(invalid.background, "#0a0a0a")
    assert.equal(invalid.selection, "#252a36")
    assert.equal(invalid.text, "#eeeeee")
    assert.equal(invalid.weak, "#a8a8a8")
    assert.equal(invalid.muted, "#969696")
})

test("risk and verdict tones map each severity to a colour", () => {
    assert.equal(riskTone("risky"), "#e4716c")
    assert.equal(riskTone("standard"), "#829ff2")
    assert.equal(riskTone("trivial"), "#69b582")
    assert.equal(riskTone("unclassified"), "#69b582")

    assert.equal(verdictTone("APPROVE"), "#69b582")
    assert.equal(verdictTone("APPROVE_WITH_NOTES"), "#69b582")
    assert.equal(verdictTone("BLOCK"), "#e4716c")
    assert.equal(verdictTone("INSUFFICIENT"), "#d6a04c")
})

test("markdown parsing handles heading levels, bullets, fences, and text", () => {
    assert.deepEqual(parseMarkdown(""), [])
    assert.deepEqual(parseMarkdown("   \n\t\n"), [])
    assert.deepEqual(parseMarkdown("## Two\n### Three\n#### Four\n##### Five\n* star\n- dash\ntext   "), [
        { kind: "heading", level: 2, text: "Two" },
        { kind: "heading", level: 3, text: "Three" },
        { kind: "heading", level: 4, text: "Four" },
        { kind: "text", text: "##### Five" },
        { kind: "bullet", text: "star" },
        { kind: "bullet", text: "dash" },
        { kind: "text", text: "text" },
    ])
})

test("markdown headings and bullets tolerate long whitespace runs", () => {
    const spaces = " ".repeat(1000)
    const tabs = "\t".repeat(1000)

    const blocks = parseMarkdown(`#${spaces}Title\n-${tabs}Bullet`)

    assert.deepEqual(blocks, [
        { kind: "heading", level: 1, text: "Title" },
        { kind: "bullet", text: "Bullet" },
    ])
})

test("markdown headings and bullets keep text after multi-space runs", () => {
    const blocks = parseMarkdown("##   Spaced heading\n* \t Padded bullet\n###\tTabbed heading")

    assert.deepEqual(blocks, [
        { kind: "heading", level: 2, text: "Spaced heading" },
        { kind: "bullet", text: "Padded bullet" },
        { kind: "heading", level: 3, text: "Tabbed heading" },
    ])
})

test("markdown markers without a separator stay text", () => {
    const blocks = parseMarkdown("##\n-\n*star")

    assert.deepEqual(blocks, [
        { kind: "text", text: "##" },
        { kind: "text", text: "-" },
        { kind: "text", text: "*star" },
    ])
})

test("markdown fences keep inner content and close correctly", () => {
    assert.deepEqual(parseMarkdown("```ts\n# not a heading\n\n- not a bullet\n```\nafter"), [
        { kind: "code", text: "# not a heading\n\n- not a bullet" },
        { kind: "text", text: "after" },
    ])
    assert.deepEqual(parseMarkdown("  ```\ncode at eof"), [{ kind: "code", text: "code at eof" }])
    assert.deepEqual(parseMarkdown("```\n```"), [{ kind: "code", text: "" }])
    assert.deepEqual(parseMarkdown("```"), [])
})

test("tag matching requires every wanted tag, ignores case, and treats a missing tag list as untagged", () => {
    const cases: Array<[string, Partial<BoardTask>, string[], boolean]> = [
        ["empty filter matches untagged", {}, [], true],
        ["non-empty filter rejects untagged", {}, ["ui"], false],
        ["single tag present", { tags: ["UI", "core"] }, ["ui"], true],
        ["all tags present", { tags: ["ui", "core"] }, ["core", "ui"], true],
        ["one tag missing", { tags: ["ui"] }, ["ui", "core"], false],
    ]
    for (const [name, overrides, wanted, expected] of cases) {
        assert.equal(tagsMatch(task(overrides), wanted), expected, name)
    }
})

test("tag input is split on commas and spaces, stripped of hashes, lowercased, and de-duplicated", () => {
    const parsed = parseTagInput(" #UI, core  ui,, ##x ")

    assert.deepEqual(parsed, ["ui", "core", "x"])
})

test("effective tags join the board filter and the lane filter and tolerate no filters", () => {
    const filters: TagFilters = { board: ["a"], lanes: { ready: ["b"] } }

    assert.deepEqual(
        [effectiveTags(filters, "ready"), effectiveTags(filters, "doing"), effectiveTags(undefined, "ready")],
        [["a", "b"], ["a"], []],
    )
})

test("replacing a lane tag filter sets, overwrites, and removes the entry", () => {
    const start: TagFilters = { board: ["a"], lanes: { ready: ["x"] } }

    const set = withLaneTags(start, "doing", ["d"])
    const overwritten = withLaneTags(set, "ready", ["y"])
    const cleared = withLaneTags(overwritten, "ready", [])

    assert.deepEqual(cleared, { board: ["a"], lanes: { doing: ["d"] } })
    assert.deepEqual(start, { board: ["a"], lanes: { ready: ["x"] } })
})

test("filterTasks applies the tag filter together with the query and finds cards by tag text", () => {
    const tasks = [task({ id: "T-1", tags: ["ui"] }), task({ id: "T-2", tags: ["ui", "core"] }), task({ id: "T-3" })]

    const tagged = filterTasks(tasks, "all", "", false, ["ui", "core"]).map((item) => item.id)
    const byQuery = filterTasks(tasks, "all", "core", false).map((item) => item.id)
    const both = filterTasks(tasks, "all", "T-1", false, ["core"]).map((item) => item.id)

    assert.deepEqual([tagged, byQuery, both], [["T-2"], ["T-2"], []])
})

test("tui-format stays free of host and RPC imports", async () => {
    const { readFile } = await import("node:fs/promises")

    const source = await readFile(new URL("../src/tui-format.ts", import.meta.url), "utf8")

    assert.deepEqual(source.match(/^import .*$/gm), ['import type { BoardTask, Delivery } from "./tui-types"'])
})
