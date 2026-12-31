import assert from "node:assert/strict"
import test from "node:test"
import type { BoardStatus, Delivery, LoopInfo, LoopState, QuotaPlan, Stats, SyncStatus } from "../src/tui-types.ts"
import {
    COLUMN_SORT_CHOICES,
    DEFAULT_SORT,
    TASK_DETAIL_SECTIONS,
    applyColumnSort,
    columnSort,
    defaultDirection,
    defaultSortState,
    deliveryStack,
    deliveryView,
    detailMeta,
    detailMetaGroups,
    detailSectionIds,
    directionGlyph,
    directionHint,
    flipColumnSort,
    loopView,
    otherDirection,
    quotaView,
    renderTaskDetail,
    sortChoiceOptions,
    sortDialogTitle,
    sortDirectionOptions,
    sortKeyLabel,
    sortKeyShort,
    sortLinkLabel,
    sortTasks,
    statsView,
    statusView,
    syncView,
    toggleSortSync,
    toggledColumnSorts,
    withColumnSort,
    type ColumnSort,
    type ColumnSorts,
    type DetailMetaTask,
    type SortKey,
    type SortState,
    type SortableTask,
    type TaskDetailModel,
} from "../src/ui-model.ts"

function metaTask(overrides: Partial<DetailMetaTask> = {}): DetailMetaTask {
    return {
        priority: 50,
        size: "S",
        risk: "standard",
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-01T00:00:00Z",
        attempts: 0,
        ...overrides,
    }
}

function detailTask(overrides: Partial<TaskDetailModel> = {}): TaskDetailModel {
    return { ...metaTask(), id: "T-0001", title: "Title", status: "ready", deps: [], ...overrides }
}

function syncStatus(overrides: Partial<SyncStatus> = {}): SyncStatus {
    return {
        config_exists: true,
        config: {
            schema: 1,
            enabled: true,
            provider: "github",
            mode: "bidirectional",
            board: { owner: "acme", repo: "widgets", number: 4 },
            mapping: {},
            import_new: true,
            export_new: false,
            close_remote_on_done: false,
            conflict_policy: "skip",
        },
        state: { schema: 1, conflicts: 0 },
        link_count: 0,
        by_status: {},
        ...overrides,
    }
}

function quotaPlan(overrides: Partial<QuotaPlan> = {}): QuotaPlan {
    return {
        generated_at: "2026-01-01T00:00:00Z",
        smart: [],
        healthy: [],
        degraded: false,
        probe_ok: true,
        cached: false,
        ...overrides,
    }
}

function stats(overrides: Partial<Stats> = {}): Stats {
    return {
        total: 0,
        counts: {},
        throughput_7d: 0,
        review_block_rate: 0,
        blocked_reasons: {},
        active_assumptions: 0,
        by_risk: {},
        ...overrides,
    }
}

function boardStatus(overrides: Partial<BoardStatus> = {}): BoardStatus {
    return {
        root: "/tmp/repo",
        counts: {},
        wip: { doing: 0, max: 2, review: 0, load: 0, max_load: 2, mode: "normal" },
        needs_tick: false,
        reasons: [],
        in_flight: [],
        reviews_pending: [],
        delivery_pending: [],
        ready: [],
        blocked: [],
        done_unintegrated: [],
        expired_leases: [],
        generated_at: "2026-01-01T00:00:00Z",
        ...overrides,
    }
}

test("detail metadata fills every row from the task payload", () => {
    // Arrange
    const input = metaTask({
        priority: 25,
        size: "M",
        risk: "risky",
        parent_id: "T-0009",
        owner: "fleet-worker",
        lease_until: "2026-01-02T03:04:05Z",
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-02T00:00:00Z",
        completed_at: "2026-01-03T00:00:00Z",
        integrated_at: "2026-01-04T00:00:00Z",
        head_sha: "abcdef1234567890abcdef",
        branch: "fleet/T-0042",
        touches: ["plugin/src/a.ts", "plugin/src/b.ts"],
        attempts: 3,
        sync_reference: "#24",
    })

    // Act
    const rows = detailMeta(input)

    // Assert
    assert.deepEqual(rows, [
        ["Priority", "P25"],
        ["Size", "M"],
        ["Risk", "risky"],
        ["Parent", "T-0009"],
        ["Owner", "fleet-worker"],
        ["Lease", "2026-01-02 03:04:05"],
        ["Created", "2026-01-01 00:00:00"],
        ["Updated", "2026-01-02 00:00:00"],
        ["Completed", "2026-01-03 00:00:00"],
        ["Integrated", "2026-01-04 00:00:00"],
        ["Head", "abcdef123456789…"],
        ["Branch", "fleet/T-0042"],
        ["Touches", "plugin/src/a.ts, plugin/src/b.ts"],
        ["Attempts", "3"],
        ["Remote reference", "#24"],
    ])
})

test("detail metadata renders dashes for absent optional values", () => {
    // Arrange
    const input = metaTask({ size: "", risk: "" })

    // Act
    const rows = detailMeta(input)

    // Assert
    assert.deepEqual(
        rows.map(([label, value]) => [label, value]),
        [
            ["Priority", "P50"],
            ["Size", "—"],
            ["Risk", "—"],
            ["Parent", "—"],
            ["Owner", "—"],
            ["Lease", "—"],
            ["Created", "2026-01-01 00:00:00"],
            ["Updated", "2026-01-01 00:00:00"],
            ["Completed", "—"],
            ["Integrated", "—"],
            ["Head", "—"],
            ["Branch", "—"],
            ["Touches", "—"],
            ["Attempts", "0"],
            ["Remote reference", "—"],
        ],
    )
})

test("detail metadata groups present one labeled, ordered row set with parent links", () => {
    // Arrange
    const task = metaTask({ parent_id: "T-0009", head_sha: "abcdef1234567890abcdef", touches: ["a.ts"] })

    // Act
    const groups = detailMetaGroups(task, "T-0001")

    // Assert
    assert.deepEqual(
        groups.map((group) => ({ id: group.id, title: group.title })),
        [
            { id: "task", title: "Task" },
            { id: "timeline", title: "Timeline" },
            { id: "code", title: "Code" },
            { id: "tracking", title: "Tracking" },
        ],
    )
    assert.deepEqual(
        groups.map((group) => group.rows.map((row) => row.label)),
        [
            ["Priority", "Size", "Risk", "Parent", "Owner", "Lease"],
            ["Created", "Updated", "Completed", "Integrated"],
            ["Head", "Branch", "Touches"],
            ["Attempts", "Remote reference"],
        ],
    )
    assert.deepEqual(
        groups.flatMap((group) => group.rows).filter((row) => row.linkId !== ""),
        [{ id: "parent", label: "Parent", value: "T-0009", linkId: "T-0009" }],
    )
})

test("detail metadata omits a self-referential parent link and tolerates missing attempts", () => {
    // Arrange
    const task = { ...metaTask(), parent_id: "T-0001" }
    task.attempts = undefined as unknown as number

    // Act
    const rows = detailMetaGroups(task, "T-0001").flatMap((group) => group.rows)

    // Assert
    assert.equal(rows.find((row) => row.id === "parent")?.linkId, "")
    assert.equal(rows.find((row) => row.id === "attempts")?.value, "—")
})

test("only present detail sections are addressable", () => {
    assert.deepEqual(detailSectionIds(detailTask()), ["metadata"])

    const blank = detailTask({ acceptance: "   ", checkpoint: "\n", body: " " })
    assert.deepEqual(detailSectionIds(blank), ["metadata"])

    const emptyCollections = detailTask({ children: [], reviews: [], verifications: [], events: [] })
    assert.deepEqual(detailSectionIds(emptyCollections), ["metadata"])

    const full = detailTask({
        blocked_reason: "Waiting",
        acceptance: "Accept",
        checkpoint: "Check",
        body: "Body",
        deps: ["T-0002"],
        children: [{ id: "T-0003", title: "Child", status: "ready" }],
        reviews: [{ verdict: "APPROVE", model_family: "secondary", summary: "ok", at: "2026-01-02T00:00:00Z" }],
        verifications: [{ status: "PASS", evidence: "npm test", at: "2026-01-02T00:00:00Z" }],
        delivery: { pull_request_number: 7 },
        sync_reference: "#24",
        events: [{ kind: "review", at: "2026-01-02T00:00:00Z" }],
    })
    assert.deepEqual(
        detailSectionIds(full),
        TASK_DETAIL_SECTIONS.map((section) => section.id),
    )
})

test("delivery view summarises checks, review, and merge state", () => {
    assert.equal(deliveryView(), undefined)

    const full = deliveryView({
        pull_request_number: 9,
        url: "https://example.test/pr/9",
        checks_passing: 2,
        checks_total: 3,
        checks_pending: 1,
        checks_failing: 0,
        review_state: "APPROVE",
        merged: true,
        merged_at: "2026-01-02T00:00:00Z",
    })
    assert.deepEqual(full, {
        summary: "#9 · CI 2/3 ? · review APPROVE · merged 2026-01-02 00:00:00",
        bar: "CI ███████░░░ 2/3",
        url: "https://example.test/pr/9",
        checks: "2/3 passing · 1 pending · 0 failing",
        review: "APPROVE",
        merge: "MERGED",
        merged: true,
        baseBranch: undefined,
        stackParentId: undefined,
        stackOrder: undefined,
        stack: undefined,
    })

    const empty = deliveryView({})
    assert.deepEqual(empty, {
        summary: "PR · CI 0/0 ? · review ? · merge ?",
        bar: "CI ░░░░░░░░░░ —",
        url: "",
        checks: "0/0 passing · 0 pending · 0 failing",
        review: "?",
        merge: "?",
        merged: false,
        baseBranch: undefined,
        stackParentId: undefined,
        stackOrder: undefined,
        stack: undefined,
    })

    assert.equal(deliveryView({ mergeable: "CLEAN" })?.merge, "CLEAN")
    assert.equal(deliveryView({ merge_state: "BEHIND" })?.merge, "BEHIND")
})

test("delivery stack view is undefined without a delivery", () => {
    assert.equal(deliveryStack(), undefined)
})

test("delivery stack view is undefined for a single-root delivery", () => {
    const delivery: Delivery = { base_branch: "main" }

    assert.equal(deliveryStack(delivery), undefined)
})

test("delivery stack view renders the base and parent order", () => {
    const delivery: Delivery = { base_branch: "fleet/T-0001", stack_parent_id: "T-0001", stack_order: 2 }

    assert.equal(deliveryStack(delivery), "base fleet/T-0001 · stack T-0001 #2")
})

test("delivery stack view falls back when base or order is missing", () => {
    const delivery: Delivery = { stack_parent_id: "T-0001" }

    assert.equal(deliveryStack(delivery), "base ? · stack T-0001 #?")
})

test("delivery view exposes the base branch and stack position of a stacked delivery", () => {
    const delivery: Delivery = { base_branch: "fleet/T-0001", stack_parent_id: "T-0001", stack_order: 2 }

    const view = deliveryView(delivery)

    assert.equal(view?.baseBranch, "fleet/T-0001")
    assert.equal(view?.stackParentId, "T-0001")
    assert.equal(view?.stackOrder, 2)
    assert.equal(view?.stack, "base fleet/T-0001 · stack T-0001 #2")
})

test("delivery view omits stack context for a single-root delivery", () => {
    const delivery: Delivery = { base_branch: "main" }

    const view = deliveryView(delivery)

    assert.equal(view?.baseBranch, "main")
    assert.equal(view?.stackParentId, undefined)
    assert.equal(view?.stackOrder, undefined)
    assert.equal(view?.stack, undefined)
})

test("delivery view marks a missing base and order with placeholders", () => {
    const delivery: Delivery = { stack_parent_id: "T-0001" }

    const view = deliveryView(delivery)

    assert.equal(view?.baseBranch, undefined)
    assert.equal(view?.stackOrder, undefined)
    assert.equal(view?.stack, "base ? · stack T-0001 #?")
})

test("sync view reports missing, unconfigured, and configured state", () => {
    assert.deepEqual(syncView(), { summary: "sync —", configured: false, flags: [] })
    assert.deepEqual(syncView(syncStatus({ config_exists: false })), {
        summary: "sync not configured",
        configured: false,
        flags: [],
    })

    const configured = syncView(
        syncStatus({
            config: {
                ...syncStatus().config,
                mapping: { backlog: "Todo", ready: "Ready" },
            },
            link_count: 2,
            state: { schema: 1, conflicts: 1 },
        }),
    )
    assert.deepEqual(configured, {
        summary: "sync github/bidirectional on · 2 links · 1 conflicts",
        configured: true,
        flags: [
            "import_new=true",
            "export_new=false",
            "close_remote_on_done=false",
            "conflict_policy=skip",
            "mapping=backlog:Todo,ready:Ready",
        ],
    })

    const off = syncView(syncStatus({ config: { ...syncStatus().config, enabled: false } }))
    assert.match(off.summary, / off · 0 links · 0 conflicts$/)
    assert.deepEqual(off.flags.slice(-1), ["mapping=—"])

    const missingMapping = syncStatus({
        config: { ...syncStatus().config, mapping: undefined as unknown as Record<string, string> },
    })
    assert.deepEqual(syncView(missingMapping).flags.slice(-1), ["mapping=—"])
})

test("loop view prefers engine state and falls back to loop info", () => {
    assert.deepEqual(loopView(), {
        running: false,
        session: undefined,
        parent: undefined,
        phase: "idle",
        ticks: 0,
        failures: 0,
        pausedReason: undefined,
        next: undefined,
        backoffSeconds: 0,
    })

    const loop: LoopInfo = { paused: false, session: "ses_loop", parent: "ses_parent", running: true, ticks: 4 }
    assert.deepEqual(loopView(loop), {
        running: true,
        session: "ses_loop",
        parent: "ses_parent",
        phase: "running",
        ticks: 4,
        failures: 0,
        pausedReason: undefined,
        next: undefined,
        backoffSeconds: 0,
    })

    const state: LoopState = {
        ticks: 0,
        consecutive_failures: 2,
        context_limit: 100,
        no_progress_backoff_seconds: 30,
        phase: "waiting",
        next_tick_at: "2026-01-02T00:00:00Z",
        paused: false,
    }
    assert.deepEqual(loopView(loop, state), {
        running: true,
        session: "ses_loop",
        parent: "ses_parent",
        phase: "waiting",
        ticks: 0,
        failures: 2,
        pausedReason: undefined,
        next: "2026-01-02T00:00:00Z",
        backoffSeconds: 30,
    })
    assert.equal(loopView(null, state).running, false)
    assert.equal(loopView(null, state).phase, "waiting")
})

test("quota view covers selected, degraded, healthy, and reason states", () => {
    assert.equal(quotaView(), "quota —")
    assert.equal(quotaView(null), "quota —")

    const selected = [
        { family: "primary", model: "model-a", status: "ok" },
        { family: "secondary", model: "model-b", status: "ok" },
    ]
    assert.equal(quotaView(quotaPlan({ selected })), "quota primary+secondary")
    assert.equal(quotaView(quotaPlan({ selected, degraded: true })), "quota primary+secondary degraded")
    assert.equal(
        quotaView(quotaPlan({ selected: [], degraded: false, reason: "all healthy" })),
        "quota healthy · all healthy",
    )
    assert.equal(quotaView(quotaPlan({ selected: [], degraded: false })), "quota healthy")
    assert.equal(quotaView(quotaPlan({ selected: [], degraded: true })), "quota degraded")
    assert.equal(
        quotaView(quotaPlan({ selected: [], degraded: true, reason: "probe failed" })),
        "quota degraded · probe failed",
    )
})

test("quota view hides an internal reason", () => {
    // Arrange
    const plan = quotaPlan({ selected: [], degraded: true, reason: "session ses_abc123 at /repo" })

    // Act
    const actual = quotaView(plan)

    // Assert
    assert.equal(actual, "quota degraded")
})

test("stats view formats throughput, cycle time, and block rate", () => {
    assert.deepEqual(statsView(), {
        throughput: "0/7d",
        cycle: "—",
        reviewBlockRate: "0%",
        assumptions: 0,
        blockedReasons: [],
    })
    assert.deepEqual(statsView(stats()), {
        throughput: "0/7d",
        cycle: "—",
        reviewBlockRate: "0%",
        assumptions: 0,
        blockedReasons: [],
    })
    assert.deepEqual(
        statsView(
            stats({
                throughput_7d: 4,
                cycle_time_median_minutes: 90,
                review_block_rate: 0.333,
                active_assumptions: 2,
                blocked_reasons: { capacity: 1, dependency: 2 },
            }),
        ),
        {
            throughput: "4/7d",
            cycle: "1h 30m",
            reviewBlockRate: "33%",
            assumptions: 2,
            blockedReasons: [
                ["capacity", 1],
                ["dependency", 2],
            ],
        },
    )
})

test("status view surfaces counts, capacity, and tick state", () => {
    assert.deepEqual(statusView(), {
        counts: {},
        wip: undefined,
        paused: false,
        pausedReason: undefined,
        needsTick: false,
        reasons: [],
        capacity: "capacity unknown",
    })
    assert.deepEqual(statusView(boardStatus({ paused: true, needs_tick: true })), {
        counts: {},
        wip: { doing: 0, max: 2, review: 0, load: 0, max_load: 2, mode: "normal" },
        paused: true,
        pausedReason: undefined,
        needsTick: true,
        reasons: [],
        capacity: "capacity unknown",
    })
    assert.equal(statusView(boardStatus({ capacity: { mode: "normal", reason: "healthy" } })).capacity, "healthy")
    assert.equal(statusView(boardStatus({ capacity: { mode: "normal" } })).capacity, "capacity unknown")
    assert.deepEqual(statusView(boardStatus({ counts: { ready: 2 }, reasons: ["tick"] })), {
        counts: { ready: 2 },
        wip: { doing: 0, max: 2, review: 0, load: 0, max_load: 2, mode: "normal" },
        paused: false,
        pausedReason: undefined,
        needsTick: false,
        reasons: ["tick"],
        capacity: "capacity unknown",
    })
})

test("status view hides internal reasons and capacity details", () => {
    // Arrange
    const status = boardStatus({
        paused: true,
        paused_reason: "session ses_abc123 at /Users/dev/project",
        needs_tick: true,
        reasons: ["sqlite locked /repo", "ready"],
        capacity: { mode: "normal", reason: "session ses_abc123" },
    })

    // Act
    const actual = statusView(status)

    // Assert
    assert.deepEqual(actual, {
        counts: {},
        wip: { doing: 0, max: 2, review: 0, load: 0, max_load: 2, mode: "normal" },
        paused: true,
        pausedReason: undefined,
        needsTick: true,
        reasons: ["ready"],
        capacity: "capacity unknown",
    })
})

test("renderTaskDetail renders metadata only for a sparse task", () => {
    assert.deepEqual(renderTaskDetail(detailTask()), [
        "T-0001 · Title",
        "ready · P50 · S/standard",
        "Priority: P50",
        "Size: S",
        "Risk: standard",
        "Parent: —",
        "Owner: —",
        "Lease: —",
        "Created: 2026-01-01 00:00:00",
        "Updated: 2026-01-01 00:00:00",
        "Completed: —",
        "Integrated: —",
        "Head: —",
        "Branch: —",
        "Touches: —",
        "Attempts: 0",
        "Remote reference: —",
    ])
})

test("renderTaskDetail renders every populated section in board order", () => {
    const lines = renderTaskDetail(
        detailTask({
            status: "review",
            priority: 25,
            size: "M",
            risk: "risky",
            parent_id: "T-0009",
            owner: "fleet-worker",
            lease_until: "2026-01-02T03:04:05Z",
            completed_at: "2026-01-03T00:00:00Z",
            integrated_at: "2026-01-04T00:00:00Z",
            head_sha: "abcdef1234567890abcdef",
            branch: "fleet/T-0042",
            touches: ["plugin/src/tui.tsx"],
            attempts: 2,
            blocked_reason: "Waiting on input",
            acceptance: "Accept\nsecond line",
            checkpoint: "Checkpoint text",
            body: "Body text",
            deps: ["T-0002"],
            children: [{ id: "T-0003", title: "Child", status: "ready" }],
            reviews: [
                { verdict: "APPROVE", model_family: "secondary", summary: "ok", at: "2026-01-02T00:00:00Z" },
                { verdict: "BLOCK", model_family: "primary", summary: "x".repeat(140), at: "2026-01-03T00:00:00Z" },
            ],
            verifications: [
                { status: "PASS", evidence: "npm test", at: "2026-01-02T00:00:00Z" },
                { status: "FAIL", evidence: "y".repeat(140), at: "2026-01-03T00:00:00Z" },
            ],
            delivery: {
                pull_request_number: 7,
                checks_passing: 2,
                checks_total: 2,
                base_branch: "fleet/T-0002",
                stack_parent_id: "T-0002",
                stack_order: 2,
            },
            sync_reference: "#24",
            events: [
                { kind: "created", at: "2026-01-01T00:00:00Z" },
                { kind: "review", actor: "secondary", at: "2026-01-02T00:00:00Z" },
            ],
        }),
    )

    assert.deepEqual(lines.slice(0, 2), ["T-0001 · Title", "review · P25 · M/risky"])
    assert.ok(lines.includes("Lease: 2026-01-02 03:04:05"))
    assert.ok(lines.includes("Completed: 2026-01-03 00:00:00"))
    assert.ok(lines.includes("Integrated: 2026-01-04 00:00:00"))
    assert.ok(lines.includes("Head: abcdef123456789…"))
    assert.ok(lines.includes("Branch: fleet/T-0042"))
    assert.ok(lines.includes("Touches: plugin/src/tui.tsx"))
    assert.ok(lines.includes("Remote reference: #24"))

    const headings = lines.filter((line) => line.startsWith("## "))
    assert.deepEqual(headings, [
        "## Blocked reason",
        "## Acceptance criteria",
        "## Checkpoint",
        "## Description",
        "## Reviews",
        "## Verification",
        "## Delivery",
        "## Remote sync",
        "## Activity",
    ])

    assert.ok(lines.includes("- Waiting on input"))
    assert.ok(lines.includes("Accept"))
    assert.ok(lines.includes("second line"))
    assert.ok(lines.includes("Checkpoint text"))
    assert.ok(lines.includes("Body text"))
    assert.ok(lines.includes("- APPROVE secondary 2026-01-02 00:00:00 · ok"))
    assert.ok(lines.includes(`- BLOCK primary 2026-01-03 00:00:00 · ${"x".repeat(99)}…`))
    assert.ok(lines.includes("- PASS 2026-01-02 00:00:00 · npm test"))
    assert.ok(lines.includes(`- FAIL 2026-01-03 00:00:00 · ${"y".repeat(99)}…`))
    assert.ok(lines.includes("- #7 · CI 2/2 ? · review ? · merge ?"))
    assert.ok(lines.includes("- CI ██████████ 2/2"))
    assert.ok(lines.includes("- base fleet/T-0002 · stack T-0002 #2"))
    assert.ok(lines.includes("- #24"))
    assert.ok(lines.includes("- 2026-01-01 00:00:00 created"))
    assert.ok(lines.includes("- 2026-01-02 00:00:00 review · secondary"))
})

test("renderTaskDetail keeps only the last ten activity events", () => {
    const events = Array.from({ length: 12 }, (_, index) => ({
        kind: `event-${index}`,
        at: "2026-01-01T00:00:00Z",
    }))
    const lines = renderTaskDetail(detailTask({ events }))
    assert.equal(
        lines.some((line) => line.endsWith(" event-0")),
        false,
    )
    assert.equal(
        lines.some((line) => line.endsWith(" event-1")),
        false,
    )
    assert.equal(lines.includes("- 2026-01-01 00:00:00 event-2"), true)
    assert.equal(lines.includes("- 2026-01-01 00:00:00 event-11"), true)
})

// Guard against accidental metadata drift: deliveryView consumes the same
// Delivery shape the render model uses.
test("delivery view accepts a board delivery payload", () => {
    const delivery: Delivery = { checks_passing: 1, checks_total: 2, review_state: "BLOCK", mergeable: "DIRTY" }
    assert.equal(deliveryView(delivery)?.checks, "1/2 passing · 0 pending · 0 failing")
})

test("status view surfaces the pause reason", () => {
    // Arrange
    const status = boardStatus({ paused: true, paused_reason: "maintenance" })

    // Act
    const view = statusView(status)

    // Assert
    assert.equal(view.pausedReason, "maintenance")
})

test("status view hides internal pause reasons", () => {
    // Arrange
    const status = boardStatus({ paused: true, paused_reason: "session ses_abc123 at /repo" })

    // Act
    const actual = statusView(status)

    // Assert
    assert.equal(actual.pausedReason, undefined)
})

test("loop view surfaces the loop pause reason", () => {
    // Arrange
    const loop: LoopInfo = { paused: true, paused_reason: "maintenance" }

    // Act
    const view = loopView(loop)

    // Assert
    assert.equal(view.pausedReason, "maintenance")
})

test("loop view prefers the observed pause reason", () => {
    // Arrange
    const loop: LoopInfo = { paused: true, paused_reason: "maintenance" }
    const state: LoopState = {
        ticks: 0,
        consecutive_failures: 0,
        context_limit: 100,
        no_progress_backoff_seconds: 30,
        paused: true,
        paused_reason: "deploy",
    }

    // Act
    const view = loopView(loop, state)

    // Assert
    assert.equal(view.pausedReason, "deploy")
})

test("loop view hides internal pause reasons", () => {
    // Arrange
    const loop: LoopInfo = { paused: true, paused_reason: "session ses_abc123 at /repo" }

    // Act
    const actual = loopView(loop)

    // Assert
    assert.equal(actual.pausedReason, undefined)
})

function sortableTask(overrides: Partial<SortableTask> = {}): SortableTask {
    return {
        id: "T-0001",
        title: "Alpha",
        priority: 50,
        size: "S",
        ...overrides,
    }
}

const SORT_FIXTURE: SortableTask[] = [
    sortableTask({
        id: "T-a",
        title: "beta",
        priority: 20,
        size: "M",
        created_at: "2026-01-02T00:00:00Z",
        updated_at: "2026-01-05T00:00:00Z",
        completed_at: "2026-01-09T00:00:00Z",
        started_at: "2026-01-03T00:00:00Z",
    }),
    sortableTask({
        id: "T-b",
        title: "Alpha",
        priority: 10,
        size: "S",
        created_at: "2026-01-03T00:00:00Z",
        updated_at: "2026-01-04T00:00:00Z",
    }),
    sortableTask({
        id: "T-c",
        title: "gamma",
        priority: 30,
        size: "L",
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-06T00:00:00Z",
        completed_at: "2026-01-07T00:00:00Z",
        started_at: "2026-01-02T00:00:00Z",
    }),
    sortableTask({
        id: "T-d",
        title: "delta",
        priority: 20,
        size: "XS",
        created_at: "2026-01-04T00:00:00Z",
        updated_at: "2026-01-05T00:00:00Z",
    }),
]

const SORT_EXPECTATIONS: Record<SortKey, { asc: string[]; desc: string[] }> = {
    priority: { asc: ["T-b", "T-a", "T-d", "T-c"], desc: ["T-c", "T-a", "T-d", "T-b"] },
    created: { asc: ["T-c", "T-a", "T-b", "T-d"], desc: ["T-d", "T-b", "T-a", "T-c"] },
    updated: { asc: ["T-b", "T-a", "T-d", "T-c"], desc: ["T-c", "T-a", "T-d", "T-b"] },
    completed: { asc: ["T-c", "T-a", "T-b", "T-d"], desc: ["T-a", "T-c", "T-b", "T-d"] },
    started: { asc: ["T-c", "T-a", "T-b", "T-d"], desc: ["T-a", "T-c", "T-b", "T-d"] },
    title: { asc: ["T-b", "T-a", "T-d", "T-c"], desc: ["T-c", "T-d", "T-a", "T-b"] },
    size: { asc: ["T-d", "T-b", "T-a", "T-c"], desc: ["T-c", "T-a", "T-b", "T-d"] },
    topological: { asc: ["T-c", "T-a", "T-d", "T-b"], desc: ["T-c", "T-a", "T-d", "T-b"] },
}

for (const key of Object.keys(SORT_EXPECTATIONS) as SortKey[]) {
    test(`sortTasks orders a column by ${key} ascending`, () => {
        // Arrange
        const sort: ColumnSort = { key, direction: "asc" }

        // Act
        const sorted = sortTasks(SORT_FIXTURE, sort)

        // Assert
        assert.deepEqual(
            sorted.map((task) => task.id),
            SORT_EXPECTATIONS[key].asc,
        )
    })

    test(`sortTasks orders a column by ${key} descending`, () => {
        // Arrange
        const sort: ColumnSort = { key, direction: "desc" }

        // Act
        const sorted = sortTasks(SORT_FIXTURE, sort)

        // Assert
        assert.deepEqual(
            sorted.map((task) => task.id),
            SORT_EXPECTATIONS[key].desc,
        )
    })
}

test("sortTasks keeps the engine order until a column is sorted", () => {
    // Arrange
    const tasks = SORT_FIXTURE

    // Act
    const sorted = sortTasks(tasks)

    // Assert
    assert.deepEqual(
        sorted.map((task) => task.id),
        tasks.map((task) => task.id),
    )
    assert.notEqual(sorted, tasks)
})

test("sortTasks does not mutate the input order", () => {
    // Arrange
    const tasks = [...SORT_FIXTURE]
    const ids = tasks.map((task) => task.id)

    // Act
    sortTasks(tasks, { key: "priority", direction: "desc" })

    // Assert
    assert.deepEqual(
        tasks.map((task) => task.id),
        ids,
    )
})

test("withColumnSort adds a column sort", () => {
    // Arrange
    const sorts: ColumnSorts = {}

    // Act
    const next = withColumnSort(sorts, "ready", { key: "priority", direction: "asc" })

    // Assert
    assert.deepEqual(next.ready, { key: "priority", direction: "asc" })
    assert.deepEqual(sorts, {})
})

test("withColumnSort clears a column back to the default order", () => {
    // Arrange
    const sorts: ColumnSorts = { ready: { key: "priority", direction: "asc" } }

    // Act
    const next = withColumnSort(sorts, "ready")

    // Assert
    assert.equal(next.ready, undefined)
    assert.equal("ready" in next, false)
})

test("toggledColumnSorts flips a column direction", () => {
    // Arrange
    const sorts: ColumnSorts = { done: { key: "completed", direction: "desc" } }

    // Act
    const next = toggledColumnSorts(sorts, "done")

    // Assert
    assert.deepEqual(next.done, { key: "completed", direction: "asc" })
    assert.deepEqual(sorts.done, { key: "completed", direction: "desc" })
})

test("toggledColumnSorts leaves a default column unchanged", () => {
    // Arrange
    const sorts: ColumnSorts = {}

    // Act
    const next = toggledColumnSorts(sorts, "done")

    // Assert
    assert.equal(next, sorts)
})

test("defaultDirection sorts priority and time keys descending and the rest ascending", () => {
    // Arrange
    const descendingKeys: SortKey[] = ["priority", "created", "updated", "completed", "started"]
    const ascendingKeys: SortKey[] = ["title", "size", "topological"]

    // Act
    const descendingDirections = descendingKeys.map(defaultDirection)
    const ascendingDirections = ascendingKeys.map(defaultDirection)

    // Assert
    assert.deepEqual(descendingDirections, ["desc", "desc", "desc", "desc", "desc"])
    assert.deepEqual(ascendingDirections, ["asc", "asc", "asc"])
})

test("sort control labels and options are shared", () => {
    // Arrange
    const sort: ColumnSort = { key: "completed", direction: "asc" }

    // Act
    const labels = {
        defaultLabel: sortKeyLabel("default"),
        completedLabel: sortKeyLabel("completed"),
        completedShort: sortKeyShort("completed"),
        flipped: otherDirection(sort.direction),
        glyph: directionGlyph(sort.direction),
        descendingGlyph: directionGlyph("desc"),
        column: columnSort({ done: sort }, "done"),
        missingColumn: columnSort(undefined, "done"),
        choices: sortChoiceOptions(),
        directions: sortDirectionOptions(),
    }

    // Assert
    assert.equal(labels.defaultLabel, "Default order")
    assert.equal(labels.completedLabel, "Completed")
    assert.equal(labels.completedShort, "Done")
    assert.equal(labels.flipped, "desc")
    assert.equal(labels.glyph, "↑")
    assert.equal(labels.descendingGlyph, "↓")
    assert.deepEqual(labels.column, sort)
    assert.equal(labels.missingColumn, undefined)
    assert.deepEqual(
        labels.choices.map((choice) => choice.id),
        ["default", "priority", "created", "updated", "completed", "started", "title", "size", "topological"],
    )
    assert.deepEqual(
        labels.choices.map((choice) => choice.label),
        [
            "Default order",
            "Priority",
            "Created",
            "Last changed",
            "Completed",
            "Started",
            "Title",
            "Size",
            "Topological sort",
        ],
    )
    assert.deepEqual(
        labels.directions.map((direction) => direction.id),
        ["asc", "desc"],
    )
    assert.deepEqual(
        labels.directions.map((direction) => direction.label),
        ["Ascending ↑", "Descending ↓"],
    )
})

test("sort direction hints pair labels with direction glyphs", () => {
    // Arrange
    const directions: Array<"asc" | "desc"> = ["asc", "desc"]

    // Act
    const hints = directions.map((direction) => directionHint(direction))

    // Assert
    assert.deepEqual(hints, ["Asc ↑", "Desc ↓"])
})

test("sort dialog titles use canonical column names", () => {
    // Arrange
    const columns = ["backlog", "doing", "done", "custom"]

    // Act
    const titles = columns.map((column) => sortDialogTitle(column))

    // Assert
    assert.deepEqual(titles, ["Sort Backlog", "Sort In progress", "Sort Done", "Sort Custom"])
})

test("sort link labels name the sort linkage explicitly", () => {
    // Arrange
    const states = [true, false]

    // Act
    const labels = states.map((sync) => sortLinkLabel(sync))

    // Assert
    assert.deepEqual(labels, ["Link sorts: on", "Link sorts: off"])
})

test("sortTasks places non-finite priorities last", () => {
    // Arrange
    const tasks = [sortableTask({ id: "T-1", priority: 5 }), sortableTask({ id: "T-2", priority: Number.NaN })]

    // Act
    const sorted = sortTasks(tasks, { key: "priority", direction: "asc" })

    // Assert
    assert.deepEqual(
        sorted.map((task) => task.id),
        ["T-1", "T-2"],
    )
})

test("sortTasks treats an empty created time as missing", () => {
    // Arrange
    const tasks = [
        sortableTask({ id: "T-1", created_at: "" }),
        sortableTask({ id: "T-2", created_at: "2026-01-01T00:00:00Z" }),
    ]

    // Act
    const sorted = sortTasks(tasks, { key: "created", direction: "asc" })

    // Assert
    assert.deepEqual(
        sorted.map((task) => task.id),
        ["T-2", "T-1"],
    )
})

test("sortTasks treats an empty updated time as missing", () => {
    // Arrange
    const tasks = [
        sortableTask({ id: "T-1", updated_at: "" }),
        sortableTask({ id: "T-2", updated_at: "2026-01-01T00:00:00Z" }),
    ]

    // Act
    const sorted = sortTasks(tasks, { key: "updated", direction: "asc" })

    // Assert
    assert.deepEqual(
        sorted.map((task) => task.id),
        ["T-2", "T-1"],
    )
})

test("sortTasks breaks equal keys by ascending id", () => {
    // Arrange
    const tasks = [sortableTask({ id: "T-b", priority: 1 }), sortableTask({ id: "T-a", priority: 1 })]

    // Act
    const sorted = sortTasks(tasks, { key: "priority", direction: "asc" })

    // Assert
    assert.deepEqual(
        sorted.map((task) => task.id),
        ["T-a", "T-b"],
    )
})

test("sortTasks keeps duplicate ids in a stable order", () => {
    // Arrange
    const tasks = [sortableTask({ id: "T-a", priority: 1 }), sortableTask({ id: "T-a", priority: 1 })]

    // Act
    const sorted = sortTasks(tasks, { key: "priority", direction: "asc" })

    // Assert
    assert.equal(sorted.length, 2)
    assert.equal(sorted[0]?.id, "T-a")
    assert.equal(sorted[1]?.id, "T-a")
})

test("column sort options filter to choices that make sense for each board column", () => {
    // Arrange
    const expected: Record<string, string[]> = {
        backlog: ["default", "priority", "created", "updated", "title", "size", "topological"],
        ready: ["default", "priority", "created", "updated", "title", "size", "topological"],
        doing: ["default", "priority", "created", "updated", "started", "title", "size", "topological"],
        review: ["default", "priority", "created", "updated", "started", "title", "size", "topological"],
        blocked: ["default", "priority", "created", "updated", "started", "title", "size", "topological"],
        done: ["default", "priority", "created", "updated", "completed", "started", "title", "size", "topological"],
        cancelled: ["default", "priority", "created", "updated", "started", "title", "size", "topological"],
        archived: ["default", "priority", "created", "updated", "completed", "started", "title", "size", "topological"],
    }

    // Act
    const actual = Object.fromEntries(
        Object.keys(COLUMN_SORT_CHOICES).map((column) => [
            column,
            sortChoiceOptions(column).map((option) => option.id),
        ]),
    )

    // Assert
    assert.deepEqual(actual, expected)
    assert.equal(
        sortChoiceOptions("backlog").some((option) => option.id === "completed"),
        false,
    )
    assert.equal(
        sortChoiceOptions("backlog").some((option) => option.id === "started"),
        false,
    )
})

test("column sort options allow every choice for an unknown column", () => {
    // Arrange
    const expected = [
        "default",
        "priority",
        "created",
        "updated",
        "completed",
        "started",
        "title",
        "size",
        "topological",
    ]

    // Act
    const options = sortChoiceOptions("custom-view")

    // Assert
    assert.deepEqual(
        options.map((option) => option.id),
        expected,
    )
})

test("default sort state enables sync and applies latest-change-first to every column", () => {
    // Arrange
    const columns = ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled", "archived"]
    const expectedSort: ColumnSort = { key: "updated", direction: "desc" }
    const expectedColumns = Object.fromEntries(columns.map((column) => [column, expectedSort]))

    // Act
    const state = defaultSortState()

    // Assert
    assert.equal(state.sync, true)
    assert.deepEqual(state.active, expectedSort)
    assert.deepEqual(state.columns, expectedColumns)
    assert.deepEqual(DEFAULT_SORT, expectedSort)
})

test("applying a key and direction while synced sorts every column the same way", () => {
    // Arrange
    const state = defaultSortState()
    const expected: ColumnSort = { key: "priority", direction: "desc" }
    const columns = ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled", "archived"]
    const expectedColumns = Object.fromEntries(columns.map((column) => [column, expected]))

    // Act
    const next = applyColumnSort(state, "ready", "priority", "desc")

    // Assert
    assert.equal(next.sync, true)
    assert.deepEqual(next.active, expected)
    assert.deepEqual(next.columns, expectedColumns)
    assert.deepEqual(state.active, DEFAULT_SORT)
})

test("choosing a key while synced uses its sensible default direction on every column", () => {
    // Arrange
    const state = defaultSortState()
    const expected: ColumnSort = { key: "priority", direction: "desc" }

    // Act
    const next = applyColumnSort(state, "blocked", "priority")

    // Assert
    assert.deepEqual(next.active, expected)
    assert.deepEqual(next.columns.backlog, expected)
    assert.deepEqual(next.columns.blocked, expected)
    assert.deepEqual(next.columns.done, expected)
})

test("changing one column sort while unsynced leaves the other columns alone", () => {
    // Arrange
    const state: SortState = {
        sync: false,
        active: { key: "updated", direction: "desc" },
        columns: {
            ready: { key: "updated", direction: "desc" },
            done: { key: "completed", direction: "desc" },
        },
    }
    const chosen: ColumnSort = { key: "priority", direction: "desc" }

    // Act
    const next = applyColumnSort(state, "ready", "priority", "desc")

    // Assert
    assert.equal(next.sync, false)
    assert.deepEqual(next.active, chosen)
    assert.deepEqual(next.columns.ready, chosen)
    assert.deepEqual(next.columns.done, { key: "completed", direction: "desc" })
    assert.deepEqual(state.columns.ready, { key: "updated", direction: "desc" })
})

test("choosing default order while synced clears every column", () => {
    // Arrange
    const state = defaultSortState()

    // Act
    const next = applyColumnSort(state, "ready", "default")

    // Assert
    assert.equal(next.sync, true)
    assert.equal(next.active, undefined)
    assert.deepEqual(next.columns, {})
    assert.deepEqual(state.columns.ready, DEFAULT_SORT)
})

test("choosing default order while unsynced clears only that column", () => {
    // Arrange
    const state: SortState = {
        sync: false,
        active: { key: "priority", direction: "asc" },
        columns: {
            ready: { key: "priority", direction: "asc" },
            done: { key: "completed", direction: "desc" },
        },
    }

    // Act
    const next = applyColumnSort(state, "ready", "default")

    // Assert
    assert.equal(next.sync, false)
    assert.equal(next.active, undefined)
    assert.equal("ready" in next.columns, false)
    assert.deepEqual(next.columns.done, { key: "completed", direction: "desc" })
    assert.deepEqual(state.columns.ready, { key: "priority", direction: "asc" })
})

test("flipping a column direction while synced flips every column", () => {
    // Arrange
    const state = defaultSortState()
    const columns = ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled", "archived"]
    const expected: ColumnSort = { key: "updated", direction: "asc" }
    const expectedColumns = Object.fromEntries(columns.map((column) => [column, expected]))

    // Act
    const next = flipColumnSort(state, "ready")

    // Assert
    assert.equal(next.sync, true)
    assert.deepEqual(next.active, expected)
    assert.deepEqual(next.columns, expectedColumns)
    assert.deepEqual(state.columns.ready, DEFAULT_SORT)
})

test("flipping a column direction while unsynced changes only that column", () => {
    // Arrange
    const state: SortState = {
        sync: false,
        active: { key: "priority", direction: "asc" },
        columns: {
            ready: { key: "priority", direction: "asc" },
            done: { key: "completed", direction: "desc" },
        },
    }

    // Act
    const next = flipColumnSort(state, "ready")

    // Assert
    assert.equal(next.sync, false)
    assert.deepEqual(next.active, { key: "priority", direction: "desc" })
    assert.deepEqual(next.columns.ready, { key: "priority", direction: "desc" })
    assert.deepEqual(next.columns.done, { key: "completed", direction: "desc" })
    assert.deepEqual(state.columns.ready, { key: "priority", direction: "asc" })
})

test("flipping an unsorted column leaves the sort state unchanged", () => {
    // Arrange
    const state: SortState = { sync: false, active: undefined, columns: {} }

    // Act
    const next = flipColumnSort(state, "done")

    // Assert
    assert.equal(next, state)
})

test("toggling sync off preserves every column sort and the active sort", () => {
    // Arrange
    const state = defaultSortState()

    // Act
    const next = toggleSortSync(state)

    // Assert
    assert.equal(next.sync, false)
    assert.deepEqual(next.active, state.active)
    assert.deepEqual(next.columns, state.columns)
    assert.equal(state.sync, true)
})

test("toggling sync on applies the active sort to every column", () => {
    // Arrange
    const active: ColumnSort = { key: "priority", direction: "desc" }
    const state: SortState = {
        sync: false,
        active,
        columns: {
            backlog: { key: "updated", direction: "desc" },
            ready: { key: "priority", direction: "asc" },
            done: { key: "completed", direction: "desc" },
            custom: { key: "title", direction: "asc" },
        },
    }
    const columns = ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled", "archived", "custom"]
    const expectedColumns = Object.fromEntries(columns.map((column) => [column, active]))

    // Act
    const next = toggleSortSync(state)

    // Assert
    assert.equal(next.sync, true)
    assert.deepEqual(next.active, active)
    assert.deepEqual(next.columns, expectedColumns)
    assert.deepEqual(state.columns.ready, { key: "priority", direction: "asc" })
})

test("toggling sync on without an active sort clears every column", () => {
    // Arrange
    const state: SortState = {
        sync: false,
        active: undefined,
        columns: { ready: { key: "priority", direction: "asc" } },
    }

    // Act
    const next = toggleSortSync(state)

    // Assert
    assert.equal(next.sync, true)
    assert.equal(next.active, undefined)
    assert.deepEqual(next.columns, {})
})
