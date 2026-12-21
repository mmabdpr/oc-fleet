import assert from "node:assert/strict"
import test from "node:test"
import { uiActionRecord, uiErrorRecord, uiViewRecord, type BoardTask } from "../src/tui-types.ts"
import { validatePluginLogRecord } from "../src/plugin-log.ts"
import {
    bar,
    deliveryBar,
    filterTasks,
    laneCounts,
    parseMarkdown,
    riskRole,
    riskTone,
    riskToneColor,
    sparkline,
    taskFlags,
    truncate,
} from "../src/tui-format.ts"
import { availableTaskActions } from "../src/tui-actions.ts"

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

test("bars clamp and keep a fixed width", () => {
    assert.equal(bar(0, 10, 4), "░░░░")
    assert.equal(bar(5, 10, 4), "██░░")
    assert.equal(bar(50, 10, 4), "████")
    assert.equal(bar(-1, 10, 3), "░░░")
})

test("sparklines preserve window and avoid flat all-empty output", () => {
    assert.equal(sparkline([1, 2, 3], 8).length, 3)
    assert.equal(sparkline([1, 1, 1], 8), "▄▄▄")
    assert.equal(sparkline([], 8), "")
})

test("filters by lane, archived state, and task text", () => {
    const tasks = [
        task({ id: "T-1", status: "ready", title: "Ready work" }),
        task({
            id: "T-2",
            status: "done",
            title: "Done work",
            archived_at: "2026-01-02T00:00:00Z",
        }),
        task({
            id: "T-3",
            status: "blocked",
            title: "Blocked work",
            touches: ["plugin/src/tui.tsx"],
        }),
    ]
    assert.deepEqual(
        filterTasks(tasks, "all", "").map((item) => item.id),
        ["T-1", "T-3"],
    )
    assert.deepEqual(
        filterTasks(tasks, "archived", "").map((item) => item.id),
        ["T-2"],
    )
    assert.deepEqual(
        filterTasks(tasks, "all", "tui.tsx").map((item) => item.id),
        ["T-3"],
    )
    assert.deepEqual(filterTasks(tasks, "done", ""), [])
})

test("lane counts separate active and archived work", () => {
    const counts = laneCounts([
        task({ status: "ready" }),
        task({ status: "done" }),
        task({ status: "done", archived_at: "2026-01-02T00:00:00Z" }),
    ])
    assert.equal(counts.all, 2)
    assert.equal(counts.ready, 1)
    assert.equal(counts.done, 1)
    assert.equal(counts.archived, 1)
})

test("task flags expose review, delivery, sync, and blocked state", () => {
    const flags = taskFlags(
        task({
            status: "review",
            review_count: 2,
            approvals: 1,
            sync_reference: "#24",
            delivery: { pull_request_number: 8, checks_passing: 2, checks_total: 3 },
            blocked_reason: undefined,
        }),
    )
    assert.ok(flags.includes("review 1/2"))
    assert.ok(flags.includes("sync #24"))
    assert.ok(flags.includes("PR #8"))
    assert.equal(
        flags.some((flag) => flag.startsWith("blocked:")),
        false,
    )
})

test("risk roles map supplied risks to semantic tones", () => {
    // Arrange
    const risks = ["risky", "standard", "trivial", "unknown", undefined]

    // Act
    const roles = risks.map((risk) => riskRole(risk))

    // Assert
    assert.deepEqual(roles, ["danger", "info", "success", "neutral", "neutral"])
})

test("risk tone colors resolve semantic roles through a theme palette", () => {
    // Arrange
    const palette = { danger: "error", info: "info", success: "success", neutral: "muted" }
    const risks = ["risky", "standard", "trivial", "unknown", undefined]

    // Act
    const colors = risks.map((risk) => riskToneColor(risk, palette))

    // Assert
    assert.deepEqual(colors, ["error", "info", "success", "muted", "muted"])
})

test("legacy risk tone hex mapping covers the semantic roles", () => {
    // Arrange
    const risks = ["risky", "standard", "trivial", "unknown"]

    // Act
    const tones = risks.map((risk) => riskTone(risk))

    // Assert
    assert.deepEqual(tones, ["#e06c75", "#61afef", "#98c379", "#98c379"])
})

test("delivery bars handle missing and partial checks", () => {
    assert.match(deliveryBar(undefined), /CI/)
    assert.equal(deliveryBar({ checks_passing: 2, checks_total: 4 }, 4), "CI ██░░ 2/4")
})

test("markdown parsing handles headings, bullets, and code", () => {
    const blocks = parseMarkdown("# Title\n- one\nbody\n```\ncode\n```")
    assert.deepEqual(blocks, [
        { kind: "heading", level: 1, text: "Title" },
        { kind: "bullet", text: "one" },
        { kind: "text", text: "body" },
        { kind: "code", text: "code" },
    ])
    assert.equal(truncate("abcdef", 4), "abc…")
})

test("task actions are conditional and never expose dead transitions", () => {
    const backlog = availableTaskActions(task({ status: "backlog" }))
    assert.ok(backlog.includes("claim"))
    assert.equal(backlog.includes("submit"), false)
    assert.equal(backlog.includes("merge"), false)

    const doing = availableTaskActions(task({ status: "doing" }))
    assert.ok(doing.includes("checkpoint"))
    assert.ok(doing.includes("handoff"))
    assert.ok(doing.includes("submit"))
    assert.equal(doing.includes("claim"), false)

    const review = availableTaskActions(
        task({
            status: "review",
            delivery: { pull_request_number: 9, merged: false },
        }),
    )
    assert.ok(review.includes("review"))
    assert.ok(review.includes("deliver"))
    assert.ok(review.includes("delivery"))
    assert.ok(review.includes("merge"))
    assert.equal(review.includes("claim"), false)

    const archived = availableTaskActions(task({ status: "done", archived_at: "2026-01-02T00:00:00Z" }))
    assert.deepEqual(archived, ["show", "restore", "rules"])
})

// Test kind: contract test pinning that both UI surfaces emit catalog-valid log records.
test("UI log records produced by both surfaces are valid catalog records", () => {
    // Arrange
    const records = [uiActionRecord("refresh"), uiViewRecord("board"), uiErrorRecord("refresh", "failed")]

    // Act
    const validated = records.map((record) => validatePluginLogRecord(record))

    // Assert
    assert.equal(
        validated.every((entry) => entry !== null),
        true,
    )
    assert.deepEqual(
        records.map((record) => record.event),
        ["ui.action.invoke", "ui.view.open", "ui.error"],
    )
})
