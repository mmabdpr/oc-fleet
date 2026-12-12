import assert from "node:assert/strict"
import test from "node:test"
import type { BoardStatus, Delivery, LoopInfo, LoopState, QuotaPlan, Stats, SyncStatus } from "../src/tui-types.ts"
import {
    TASK_DETAIL_SECTIONS,
    deliveryStack,
    deliveryView,
    detailMeta,
    detailSectionIds,
    loopView,
    quotaView,
    renderTaskDetail,
    statsView,
    statusView,
    syncView,
    type DetailMetaTask,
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
    const rows = detailMeta(
        metaTask({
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
            branch: "fleet/T-0042",
            attempts: 3,
            sync_reference: "#24",
        }),
    )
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
        ["Sync", "#24"],
        ["Branch", "fleet/T-0042"],
        ["Attempts", "3"],
    ])
})

test("detail metadata renders dashes for absent optional values", () => {
    const rows = detailMeta(metaTask())
    assert.deepEqual(
        rows.map(([label, value]) => [label, value]),
        [
            ["Priority", "P50"],
            ["Size", "S"],
            ["Risk", "standard"],
            ["Parent", "—"],
            ["Owner", "—"],
            ["Lease", "—"],
            ["Created", "2026-01-01 00:00:00"],
            ["Updated", "2026-01-01 00:00:00"],
            ["Completed", "—"],
            ["Integrated", "—"],
            ["Sync", "—"],
            ["Branch", "—"],
            ["Attempts", "0"],
        ],
    )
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
        "Sync: —",
        "Branch: —",
        "Attempts: 0",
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
            branch: "fleet/T-0042",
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
    assert.ok(lines.includes("Sync: #24"))
    assert.ok(lines.includes("Branch: fleet/T-0042"))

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
