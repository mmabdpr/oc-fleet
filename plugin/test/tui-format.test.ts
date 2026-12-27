import assert from "node:assert/strict"
import test from "node:test"
import type { BoardTask, Delivery } from "../src/tui-types.ts"
import {
    LANES,
    bar,
    clamp,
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
    riskTone,
    sparkline,
    statusTone,
    taskFlags,
    tddPhaseLabel,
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
    assert.equal(statusTone("doing"), "#61afef")
    assert.equal(statusTone("review"), "#c678dd")
    assert.equal(statusTone("done"), "#98c379")
    assert.equal(statusTone("blocked"), "#e06c75")
    assert.equal(statusTone("cancelled"), "#777777")
    assert.equal(statusTone("ready"), "#e5c07b")
    assert.equal(statusTone("backlog"), "#d19a66")
})

test("risk and verdict tones map each severity to a colour", () => {
    assert.equal(riskTone("risky"), "#e06c75")
    assert.equal(riskTone("standard"), "#61afef")
    assert.equal(riskTone("trivial"), "#98c379")

    assert.equal(verdictTone("APPROVE"), "#98c379")
    assert.equal(verdictTone("APPROVE_WITH_NOTES"), "#98c379")
    assert.equal(verdictTone("BLOCK"), "#e06c75")
    assert.equal(verdictTone("INSUFFICIENT"), "#d19a66")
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

test("tdd phase label names red, green, and skipped phases", () => {
    // Arrange
    const phases = ["red", "green", "skipped"]

    // Act
    const labels = phases.map((phase) => tddPhaseLabel({ tdd_phase: phase }))

    // Assert
    assert.deepEqual(labels, ["TDD red", "TDD green", "TDD skipped"])
})

test("tdd phase label is empty for none, absent, and unknown phases", () => {
    // Arrange
    const inputs = [{ tdd_phase: "none" }, {}, { tdd_phase: "" }, { tdd_phase: "refactor" }]

    // Act
    const labels = inputs.map((input) => tddPhaseLabel(input))

    // Assert
    assert.deepEqual(labels, ["", "", "", ""])
})

test("tdd phase label reads a frozen task without mutating it", () => {
    // Arrange
    const frozen = Object.freeze(task({ tdd_phase: "red" }))
    const before = JSON.stringify(frozen)

    // Act
    const label = tddPhaseLabel(frozen)

    // Assert
    assert.equal(label, "TDD red")
    assert.equal(JSON.stringify(frozen), before)
})

test("tdd phase label parses the engine task wire shape", () => {
    // Arrange
    const wire = JSON.parse('{"id":"T-1","tdd_phase":"green"}') as { tdd_phase?: string }

    // Act
    const label = tddPhaseLabel(wire)

    // Assert
    assert.equal(label, "TDD green")
})

test("task flags lead with the tdd phase so it survives the two-flag card cut-off", () => {
    // Arrange
    const active = task({ owner: "worker", deps: ["T-2"], tdd_phase: "red", blocked_reason: "waiting" })

    // Act
    const flags = taskFlags(active)

    // Assert
    assert.deepEqual(flags.slice(0, 2), ["TDD red", "owner worker"])
    assert.ok(flags.includes("blocked: waiting"))
})

test("task flags omit the tdd phase when none", () => {
    // Arrange
    const idle = task({ tdd_phase: "none" })

    // Act
    const flags = taskFlags(idle)

    // Assert
    assert.deepEqual(flags, [])
})
