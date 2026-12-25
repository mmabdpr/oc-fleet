import assert from "node:assert/strict"
import test from "node:test"
import { formatWhen, statusTone as tuiStatusTone } from "../src/tui-format.ts"
import type { SelectOption } from "../src/ui-actions.ts"
import {
    loopRestartToast,
    BOARD_TAB_ID,
    EMPTY_DETAIL_STATE,
    boardPresenceOf,
    clearStaleBoardTabs,
    compact,
    orchestratorId,
    orchestratorLabel,
    countsLine,
    createActionApi,
    createBoardActionsController,
    createDetailController,
    createRefreshController,
    createGlossaryController,
    createRulesController,
    createSetupController,
    detailChildTasks,
    detailDependencyTasks,
    detailTrail,
    loadLine,
    STALE_LOG_REF,
    staleLine,
    message,
    hasText,
    riskColor,
    statusTone,
    taskLinkOf,
    tickLine,
    visibleTasks,
    when,
    type BoardActionsPorts,
    type BoardPresence,
    type BoardTask,
    type DetailState,
    type GuiSession,
    type LoopInfo,
    type LoopRestartReply,
    type ProjectRule,
    type RefreshPorts,
    type RefreshState,
    type StaleSnapshot,
    type RulesPorts,
    type RulesState,
    type SetupPorts,
    type Status,
    type TaskDetail,
    type ToastVariant,
} from "../src/gui-controller.ts"

// State-based unit tests for the pure GUI formatting and selection helpers.

function status(overrides: Partial<Status> = {}): Status {
    return {
        root: "/repo",
        counts: { ready: 1, doing: 2, review: 3, blocked: 4, done: 5 },
        wip: { doing: 2, max: 4, load: 2, max_load: 4, mode: "auto" },
        needs_tick: true,
        reasons: ["alpha", "beta"],
        in_flight: [],
        reviews_pending: [],
        ready: [],
        blocked: [],
        done_unintegrated: [],
        expired_leases: [],
        ...overrides,
    }
}

function boardTask(overrides: Partial<BoardTask> = {}): BoardTask {
    return {
        id: "T-0001",
        title: "Implement the thing",
        status: "ready",
        size: "S",
        risk: "standard",
        priority: 50,
        approvals: 0,
        review_count: 0,
        deps: [],
        lease_expired: false,
        updated_at: "2026-01-02T00:00:00Z",
        ...overrides,
    }
}

function taskDetail(overrides: Partial<TaskDetail> = {}): TaskDetail {
    return {
        id: "T-0001",
        title: "Implement the thing",
        status: "ready",
        touches: [],
        size: "S",
        risk: "standard",
        priority: 50,
        review_count: 0,
        verify_required: false,
        attempts: 0,
        block_count: 0,
        iteration: 1,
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

function loopInfo(overrides: Partial<LoopInfo> = {}): LoopInfo {
    return { paused: false, ...overrides }
}

function rule(overrides: Partial<ProjectRule> = {}): ProjectRule {
    return {
        id: "R-0001",
        title: "Coverage floor",
        text: "Reach 100%",
        kind: "requirement",
        severity: "must",
        enforcement: "review",
        scope: [],
        source: "user",
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-01T00:00:00Z",
        active: true,
        ...overrides,
    }
}

test("message extracts text from errors, records, and raw values", () => {
    assert.equal(message(new Error("boom")), "boom")
    assert.equal(message({ message: 42 }), "42")
    assert.equal(message({ other: true }), "[object Object]")
    assert.equal(message(null), "null")
    assert.equal(message("plain"), "plain")
})

test("compact bounds strings and serializes structured values", () => {
    assert.equal(compact("short"), "short")
    assert.equal(compact("x".repeat(300)).length, 221)
    assert.equal(compact({ a: 1 }), '{"a":1}')
    assert.equal(compact(undefined), "undefined")
})

test("when replaces the ISO separators without touching other text", () => {
    assert.equal(when("2026-01-02T03:04:05Z"), "2026-01-02 03:04:05")
    assert.equal(when("no timestamp"), "no timestamp")
    // Same output as the TUI formatter for present values; only missing values
    // diverge because the TUI renders a dash and the GUI always has a value.
    assert.equal(when("2026-01-02T03:04:05Z"), formatWhen("2026-01-02T03:04:05Z"))
})

test("GUI and TUI status tones stay intentionally distinct in ready and cancelled", () => {
    // Shared lanes must agree; the GUI palette is not a wholesale copy.
    for (const lane of ["doing", "review", "done", "blocked", "backlog", "archived"]) {
        assert.equal(statusTone(lane), tuiStatusTone(lane), lane)
    }
    // These two lanes diverge on purpose: consolidating the helpers must not
    // silently change GUI rendering to the TUI palette.
    assert.equal(statusTone("cancelled"), "#777")
    assert.equal(tuiStatusTone("cancelled"), "#777777")
    assert.equal(statusTone("ready"), "#d19a66")
    assert.equal(tuiStatusTone("ready"), "#e5c07b")
})

test("visibleTasks filters by status and then id, title, or owner text", () => {
    const tasks = [
        boardTask({ id: "T-1", title: "Ready work", status: "ready", owner: "alice" }),
        boardTask({ id: "T-2", title: "Doing work", status: "doing" }),
        boardTask({ id: "T-3", title: "Other ready", status: "ready" }),
    ]
    assert.deepEqual(
        visibleTasks(tasks, "ready", "").map((item) => item.id),
        ["T-1", "T-3"],
    )
    assert.deepEqual(
        visibleTasks(tasks, "ready", " ALICE ").map((item) => item.id),
        ["T-1"],
    )
    assert.deepEqual(visibleTasks(tasks, "ready", "nothing"), [])
})

test("orchestratorId returns undefined without a loop", () => {
    // Arrange
    const loop = null

    // Act
    const id = orchestratorId(loop, "S-1")

    // Assert
    assert.equal(id, undefined)
})

test("orchestratorId returns undefined when the parent is the current session", () => {
    // Arrange
    const loop = loopInfo({ parent: "S-1" })

    // Act
    const id = orchestratorId(loop, "S-1")

    // Assert
    assert.equal(id, undefined)
})

test("orchestratorId returns the parent for another session", () => {
    // Arrange
    const loop = loopInfo({ parent: "S-2" })

    // Act
    const id = orchestratorId(loop, "S-1")

    // Assert
    assert.equal(id, "S-2")
})

test("orchestratorLabel shows open without a loop", () => {
    // Arrange
    const loop = null

    // Act
    const label = orchestratorLabel(loop, "S-1", "Open orchestrator", "Return to orchestrator")

    // Assert
    assert.equal(label, "Open orchestrator")
})

test("orchestratorLabel shows return when the loop is the current session", () => {
    // Arrange
    const loop = loopInfo({ session: "S-1" })

    // Act
    const label = orchestratorLabel(loop, "S-1", "Open orchestrator", "Return to orchestrator")

    // Assert
    assert.equal(label, "Return to orchestrator")
})

// Boundary kind: state-based unit tests for each pure header-line helper.

test("countsLine renders counts, the paused marker, and zero defaults", () => {
    // Arrange
    const cases: Array<{ status: Status; expected: string }> = [
        { status: status(), expected: "1 ready · 2 in progress · 3 review · 4 blocked · 5 done" },
        {
            status: status({ paused: true }),
            expected: "PAUSED · 1 ready · 2 in progress · 3 review · 4 blocked · 5 done",
        },
        {
            status: { ...status(), counts: {} },
            expected: "0 ready · 0 in progress · 0 review · 0 blocked · 0 done",
        },
    ]

    // Act
    const lines = cases.map((item) => countsLine(item.status))

    // Assert
    assert.deepEqual(
        lines,
        cases.map((item) => item.expected),
    )
})

test("loadLine renders load, mode, and the capacity reason", () => {
    // Arrange
    const partial = {
        ...status(),
        wip: { doing: 0, max: 0 } as Status["wip"],
        capacity: { reason: "all good" },
    } as Status
    const cases: Array<{ status: Status; expected: string }> = [
        { status: status(), expected: "load 2/4 (auto) · " },
        { status: partial, expected: "load 0/0 (auto) · all good" },
    ]

    // Act
    const lines = cases.map((item) => loadLine(item.status))

    // Assert
    assert.deepEqual(
        lines,
        cases.map((item) => item.expected),
    )
})

test("tickLine renders tick state, reasons, and loop status", () => {
    // Arrange
    const cases: Array<{ status: Status; loop: LoopInfo | null; expected: string }> = [
        {
            status: status(),
            loop: loopInfo({ session: "S-1", running: true }),
            expected: "needs tick: yes · alpha; beta · loop running",
        },
        { status: status({ needs_tick: false, reasons: [] }), loop: null, expected: "needs tick: no" },
        {
            status: status({ paused: true }),
            loop: loopInfo({ session: "S-1", running: false }),
            expected: "needs tick: suppressed (paused) · alpha; beta · loop idle",
        },
        {
            status: status({ paused: true, reasons: [] }),
            loop: null,
            expected: "needs tick: suppressed (paused)",
        },
    ]

    // Act
    const lines = cases.map((item) => tickLine(item.status, item.loop))

    // Assert
    assert.deepEqual(
        lines,
        cases.map((item) => item.expected),
    )
})

// Boundary kind: state-based unit test for mapping shared risk roles onto the
// legacy GUI theme tokens.

test("hasText accepts only values with visible text", () => {
    const values = [undefined, null, "", "   ", "\u200b", "\ufeff\u2060", "\u00a0", "L"]

    const results = values.map((value) => hasText(value))

    assert.deepEqual(results, [false, false, false, false, false, false, false, true])
})

test("riskColor maps shared risk roles to GUI theme tones", () => {
    // Arrange
    const cases: Array<{ risk: string | undefined; expected: string }> = [
        { risk: "risky", expected: "var(--text-danger, #e06c75)" },
        { risk: "standard", expected: "var(--text-link, #4da3ff)" },
        { risk: "trivial", expected: "var(--text-success, #98c379)" },
        { risk: "high", expected: "var(--text-weak, #888)" },
        { risk: undefined, expected: "var(--text-weak, #888)" },
    ]

    // Act
    const colors = cases.map((item) => riskColor(item.risk))

    // Assert
    assert.deepEqual(
        colors,
        cases.map((item) => item.expected),
    )
})

test("task link helpers fall back to unknown titles and statuses", () => {
    const tasks = [boardTask({ id: "T-1", title: "Known", status: "doing" })]
    assert.deepEqual(taskLinkOf(tasks, "T-1"), { id: "T-1", title: "Known", status: "doing" })
    assert.deepEqual(taskLinkOf(tasks, "T-9"), { id: "T-9", title: "T-9", status: "unknown" })
    assert.deepEqual(
        detailTrail(["T-1"], null, tasks).map((item) => item.id),
        ["T-1"],
    )
    assert.deepEqual(
        detailTrail([], "T-9", tasks).map((item) => item.id),
        ["T-9"],
    )
    assert.deepEqual(detailTrail([], null, tasks), [])
    assert.deepEqual(detailChildTasks(null, tasks), [])
    assert.deepEqual(
        detailChildTasks(taskDetail({ dependents: ["T-1", "T-9"] }), tasks).map((item) => item.id),
        ["T-1", "T-9"],
    )
    assert.deepEqual(
        detailChildTasks(taskDetail({ children: [{ id: "T-1", title: "Child", status: "ready" }] }), tasks),
        [{ id: "T-1", title: "Child", status: "ready" }],
    )
    assert.deepEqual(detailDependencyTasks(null, tasks), [])
    assert.deepEqual(
        detailDependencyTasks(taskDetail({ deps: ["T-1"] }), tasks).map((item) => item.title),
        ["Known"],
    )
})

// Collaboration tests for the detail navigation controller. The controller is
// driven through its narrow show/onState ports; no Solid or OpenCode host types
// are involved.

type Deferred<T> = {
    promise: Promise<T>
    resolve(value: T): void
    reject(error: unknown): void
}

function deferred<T>(): Deferred<T> {
    let resolve!: (value: T) => void
    let reject!: (error: unknown) => void
    const promise = new Promise<T>((res, rej) => {
        resolve = res
        reject = rej
    })
    return { promise, resolve, reject }
}

function detailHarness() {
    const shows: string[] = []
    const queue: Array<Deferred<TaskDetail>> = []
    const checks: string[] = []
    const states: DetailState[] = []
    const controller = createDetailController({
        show: (id) => {
            shows.push(id)
            const next = queue.shift()
            if (!next) throw new Error(`no show queued for ${id}`)
            return next.promise
        },
        onState: (state) => states.push(state),
    })
    return {
        controller,
        shows,
        checks,
        states,
        next() {
            const item = deferred<TaskDetail>()
            queue.push(item)
            return item
        },
    }
}

test("detail controller opens, links, navigates back, jumps, and refreshes", async () => {
    const h = detailHarness()
    const first = h.next()
    const opened = h.controller.open("T-1")
    assert.equal(h.controller.state().id, "T-1")
    assert.equal(h.controller.state().loading, true)
    first.resolve(taskDetail({ id: "T-1" }))
    await opened
    assert.equal(h.controller.state().task?.id, "T-1")
    assert.equal(h.controller.state().loading, false)

    const linked = h.next()
    const openLinked = h.controller.openLinked("T-2")
    assert.deepEqual(h.controller.state().history, ["T-1"])
    linked.resolve(taskDetail({ id: "T-2" }))
    await openLinked
    assert.equal(h.controller.state().id, "T-2")

    const back = h.next()
    const goingBack = h.controller.back()
    assert.deepEqual(h.controller.state().history, [])
    back.resolve(taskDetail({ id: "T-1" }))
    await goingBack
    assert.equal(h.controller.state().id, "T-1")

    const jumped = h.next()
    const jumping = h.controller.jump("T-2", 0)
    jumped.resolve(taskDetail({ id: "T-2" }))
    await jumping
    assert.equal(h.controller.state().id, "T-2")

    const refreshed = h.next()
    const refreshing = h.controller.refresh()
    refreshed.resolve(taskDetail({ id: "T-2", title: "Refreshed" }))
    await refreshing
    assert.equal(h.controller.state().task?.title, "Refreshed")
    assert.deepEqual(h.shows, ["T-1", "T-2", "T-1", "T-2", "T-2"])
})

test("detail controller ignores same-id links, empty history, and a missing refresh target", async () => {
    const h = detailHarness()
    await h.controller.back()
    await h.controller.refresh()
    assert.deepEqual(h.shows, [])

    const first = h.next()
    const opening = h.controller.open("T-1")
    first.resolve(taskDetail({ id: "T-1" }))
    await opening
    const shows = h.shows.length
    const snapshots = h.states.length
    await h.controller.openLinked("T-1")
    assert.equal(h.shows.length, shows)
    await h.controller.jump("T-1", 0)
    assert.equal(h.shows.length, shows)
    assert.equal(h.states.length, snapshots)
})

test("detail controller records load failures and clears loading", async () => {
    const h = detailHarness()
    const failing = h.next()
    const opening = h.controller.open("T-1")
    failing.reject(new Error("show failed"))
    await opening
    assert.equal(h.controller.state().error, "show failed")
    assert.equal(h.controller.state().loading, false)
})

test("detail controller close invalidates an in-flight success", async () => {
    const h = detailHarness()
    const pending = h.next()
    const opening = h.controller.open("T-1")
    h.controller.close()
    pending.resolve(taskDetail({ id: "T-1" }))
    await opening
    assert.equal(h.controller.state().id, null)
    assert.equal(h.controller.state().task, null)
    assert.deepEqual(h.controller.state(), EMPTY_DETAIL_STATE)
})

test("detail controller close invalidates an in-flight failure", async () => {
    const h = detailHarness()
    const pending = h.next()
    const opening = h.controller.open("T-1")
    h.controller.close()
    pending.reject(new Error("late"))
    await opening
    assert.equal(h.controller.state().error, null)
    assert.equal(h.controller.state().loading, false)
})

test("detail controller links to the first task without a history entry", async () => {
    const h = detailHarness()
    const first = h.next()
    const opening = h.controller.openLinked("T-1")
    first.resolve(taskDetail({ id: "T-1" }))
    await opening
    assert.equal(h.controller.state().id, "T-1")
    assert.deepEqual(h.controller.state().history, [])
})

// Collaboration tests for the refresh controller: a fake state port records
// every transition and fake bridge ports stand in for the OpenCode IPC.

type LogRecord = { root: string; event: string; data: Record<string, unknown> }

function refreshHarness() {
    const calls: Array<{ method: string; root: string; params: Record<string, unknown> }> = []
    const logs: LogRecord[] = []
    const consoleErrors: string[] = []
    const refreshingHistory: boolean[] = []
    const stateValues = {
        refreshing: false,
        loaded: false,
        fleetMissing: false,
        tasks: [] as BoardTask[],
        status: null as Status | null,
        loop: null as LoopInfo | null,
        error: null as string | null,
        stale: null as StaleSnapshot | null,
        loadingStage: "",
    }
    const handlers = new Map<string, (root: string, params: Record<string, unknown>) => unknown>()
    let loopHandler: (root: string) => unknown = () => loopInfo()
    let clock = 100
    const state: RefreshState = {
        refreshing: () => stateValues.refreshing,
        loaded: () => stateValues.loaded,
        fleetMissing: () => stateValues.fleetMissing,
        setRefreshing: (value) => {
            stateValues.refreshing = value
            refreshingHistory.push(value)
        },
        setError: (value) => {
            stateValues.error = value
        },
        setStale: (value) => {
            stateValues.stale = value
        },
        setFleetMissing: (value) => {
            stateValues.fleetMissing = value
        },
        setLoadingStage: (value) => {
            stateValues.loadingStage = value
        },
        setTasks: (value) => {
            stateValues.tasks = value
        },
        setLoaded: (value) => {
            stateValues.loaded = value
        },
        setStatus: (value) => {
            stateValues.status = value
        },
        setLoop: (value) => {
            stateValues.loop = value
        },
    }
    const ports: RefreshPorts = {
        defaultRoot: () => "/default",
        call: (method, root, params) => {
            calls.push({ method, root, params })
            const handler = handlers.get(method)
            if (!handler) throw new Error(`unexpected call ${method}`)
            return Promise.resolve()
                .then(() => handler(root, params))
                .then((result) => ({ result }))
        },
        loop: (root) => Promise.resolve().then(() => loopHandler(root)) as Promise<LoopInfo>,
        t: (key) => `t:${key}`,
        log: (root, event, data) => logs.push({ root, event, data }),
        now: () => {
            clock += 1
            return clock
        },
        error: (text) => consoleErrors.push(text),
    }
    const controller = createRefreshController(state, ports)
    handlers.set("board_tasks", () => [boardTask()])
    handlers.set("status", () => status())
    handlers.set("ensure", () => ({
        ok: true,
        root: "/default",
        initialized: true,
        version: "1.0.0",
        protocol: 1,
        restarted: false,
    }))
    return {
        controller,
        calls,
        logs,
        consoleErrors,
        refreshingHistory,
        stateValues,
        on(method: string, handler: (root: string, params: Record<string, unknown>) => unknown) {
            handlers.set(method, handler)
        },
        onLoop(handler: (root: string) => unknown) {
            loopHandler = handler
        },
        refresh(options?: { root?: string; ensureEngine?: boolean; silent?: boolean }) {
            return controller.refresh(options)
        },
    }
}

test("refresh loads a board, status, and loop with the session trigger", async () => {
    const h = refreshHarness()
    await h.refresh()
    assert.deepEqual(
        h.calls.map((item) => item.method),
        ["board_tasks", "status"],
    )
    assert.equal(h.stateValues.tasks.length, 1)
    assert.equal(h.stateValues.loaded, true)
    assert.equal(h.stateValues.status?.counts.ready, 1)
    assert.equal(h.stateValues.loop?.paused, false)
    assert.equal(h.stateValues.refreshing, false)
    assert.equal(h.stateValues.loadingStage, "")
    assert.deepEqual(h.refreshingHistory, [true, false])
    assert.deepEqual(
        h.logs.map((item) => item.event),
        ["gui_refresh_start", "board_loaded", "loop_loaded", "gui_refresh_end"],
    )
    assert.deepEqual(h.logs[0].data, { trigger: "session", ensure: false })
    assert.equal(h.logs[3].data.ok, true)
    assert.equal(h.logs[3].data.rows, 1)
})

test("refresh uses an explicit root and manual trigger when ensuring the engine", async () => {
    const h = refreshHarness()
    await h.refresh({ root: "/explicit", ensureEngine: true })
    assert.deepEqual(
        h.calls.map((item) => `${item.method}:${item.root}`),
        ["ensure:/explicit", "board_tasks:/explicit", "status:/explicit"],
    )
    assert.ok(h.logs.some((item) => item.event === "ensure_end" && item.data.initialized === true))
    assert.equal(h.logs[0].data.trigger, "manual")
    assert.deepEqual(h.refreshingHistory, [true, false])
    assert.equal(h.stateValues.loadingStage, "")
})

test("refresh marks the board missing when the engine is uninitialized", async () => {
    const h = refreshHarness()
    h.on("ensure", () => ({
        ok: true,
        root: "/default",
        initialized: false,
        version: "1.0.0",
        protocol: 1,
        restarted: false,
    }))
    h.stateValues.loaded = true
    await h.refresh({ ensureEngine: true })
    assert.equal(h.stateValues.fleetMissing, true)
    assert.equal(h.stateValues.loaded, false)
    assert.deepEqual(h.stateValues.tasks, [])
    assert.equal(h.stateValues.status, null)
    assert.equal(h.stateValues.loop, null)
    assert.equal(h.stateValues.refreshing, false)
    assert.equal(h.calls.filter((item) => item.method === "board_tasks").length, 0)
    assert.ok(h.logs.some((item) => item.event === "ensure_end" && item.data.initialized === false))
})

test("refresh reports an engine call that returns no result", async () => {
    const h = refreshHarness()
    h.on("ensure", () => undefined)
    await h.refresh({ ensureEngine: true })
    assert.equal(h.stateValues.error, "engine ensure returned no result")
    assert.equal(h.stateValues.refreshing, false)
    assert.equal(h.stateValues.loadingStage, "")
})

test("refresh reports a not-ready engine with and without version details", async () => {
    const h = refreshHarness()
    h.on("ensure", () => ({
        ok: false,
        root: "/default",
        initialized: true,
        version: undefined,
        protocol: undefined,
        restarted: false,
    }))
    await h.refresh({ ensureEngine: true })
    assert.equal(h.stateValues.error, "oc-fleet engine is not ready (unknown · protocol unknown)")
    h.on("ensure", () => ({
        ok: false,
        root: "/default",
        initialized: true,
        version: "0.9.0",
        protocol: 7,
        restarted: true,
    }))
    await h.refresh({ ensureEngine: true })
    assert.equal(h.stateValues.error, "oc-fleet engine is not ready (0.9.0 · protocol 7)")
})

test("refresh marks the board missing when the engine rejects as missing", async () => {
    const h = refreshHarness()
    h.on("ensure", () => {
        throw new Error("Fleet is not initialized")
    })
    await h.refresh({ ensureEngine: true })
    assert.equal(h.stateValues.fleetMissing, true)
    assert.equal(h.calls.filter((item) => item.method === "board_tasks").length, 0)
    const end = h.logs.find((item) => item.event === "ensure_end")
    assert.equal(end?.data.ok, false)
})

test("refresh surfaces an unexpected engine failure", async () => {
    const h = refreshHarness()
    h.on("ensure", () => {
        throw new Error("engine crashed")
    })
    await h.refresh({ ensureEngine: true })
    assert.equal(h.stateValues.error, "engine crashed")
    assert.equal(h.stateValues.refreshing, false)
})

test("refresh marks the board missing when the task list reports a missing board", async () => {
    const h = refreshHarness()
    h.on("board_tasks", () => {
        throw new Error("no fleet board")
    })
    await h.refresh()
    assert.equal(h.stateValues.fleetMissing, true)
    assert.equal(h.stateValues.loaded, false)
    assert.equal(h.stateValues.error, null)
    assert.equal(h.logs.at(-1)?.data.fleet_missing, true)
})

test("refresh surfaces a task-list failure that is not about a missing board", async () => {
    const h = refreshHarness()
    h.on("board_tasks", () => {
        throw new Error("database busy")
    })
    await h.refresh()
    assert.equal(h.stateValues.error, "database busy")
    assert.equal(h.stateValues.refreshing, false)
})

test("refresh marks the board missing when status reports a missing board", async () => {
    const h = refreshHarness()
    h.on("status", () => {
        throw new Error("No board found")
    })
    await h.refresh()
    assert.equal(h.stateValues.fleetMissing, true)
    assert.equal(h.stateValues.error, null)
})

test("refresh surfaces a status failure that is not about a missing board", async () => {
    const h = refreshHarness()
    h.on("status", () => {
        throw new Error("status failed")
    })
    await h.refresh()
    assert.equal(h.stateValues.error, "status failed")
})

test("refresh marks the board missing when the loop reports a missing board", async () => {
    const h = refreshHarness()
    h.onLoop(() => {
        throw new Error("board is missing")
    })
    await h.refresh()
    assert.equal(h.stateValues.fleetMissing, true)
    assert.equal(h.stateValues.error, null)
})

test("refresh surfaces a loop failure that is not about a missing board", async () => {
    const h = refreshHarness()
    h.onLoop(() => {
        throw new Error("loop failed")
    })
    await h.refresh()
    assert.equal(h.stateValues.error, "loop failed")
})

test("silent polling is quiet, uses the timer trigger, and logs background failures", async () => {
    const quiet = refreshHarness()
    quiet.stateValues.loaded = true
    await quiet.refresh({ silent: true })
    assert.deepEqual(quiet.refreshingHistory, [])
    assert.equal(quiet.logs[0].data.trigger, "timer")
    assert.equal(quiet.stateValues.loaded, true)

    const failing = refreshHarness()
    failing.stateValues.loaded = true
    failing.on("status", () => {
        throw new Error("poll failed")
    })
    await failing.refresh({ silent: true })
    assert.equal(failing.stateValues.error, null)
    assert.deepEqual(failing.consoleErrors, ["[oc-fleet] background refresh failed: poll failed"])
    assert.equal(failing.logs.at(-1)?.data.ok, false)
})

test("silent polling skips missing, busy, and unloaded boards", async () => {
    const missing = refreshHarness()
    missing.stateValues.fleetMissing = true
    await missing.refresh({ silent: true })
    assert.deepEqual(missing.calls, [])
    assert.deepEqual(missing.logs, [])

    const busy = refreshHarness()
    busy.stateValues.refreshing = true
    await busy.refresh({ silent: true })
    assert.deepEqual(busy.calls, [])

    const unloaded = refreshHarness()
    await unloaded.refresh({ silent: true })
    assert.deepEqual(unloaded.calls, [])
})

test("refresh ignores an ensure result from a superseded run", async () => {
    const h = refreshHarness()
    const ensure = deferred<{
        ok: boolean
        root: string
        initialized: boolean
        version: string
        protocol: number
        restarted: boolean
    }>()
    h.on("ensure", () => ensure.promise)
    const first = h.refresh({ ensureEngine: true, root: "/first" })
    const second = h.refresh({ ensureEngine: true, root: "/second" })
    ensure.resolve({
        ok: true,
        root: "/first",
        initialized: true,
        version: "1.0.0",
        protocol: 1,
        restarted: false,
    })
    await Promise.all([first, second])
    assert.equal(h.stateValues.error, null)
    assert.equal(h.stateValues.fleetMissing, false)
    assert.equal(h.stateValues.loaded, true)
})

test("refresh ignores board results from a superseded run", async () => {
    const h = refreshHarness()
    const board = deferred<BoardTask[]>()
    let firstBoard = true
    h.on("board_tasks", () => {
        if (firstBoard) {
            firstBoard = false
            return board.promise
        }
        return [boardTask({ id: "T-new" })]
    })
    const first = h.refresh()
    const second = h.refresh()
    await second
    board.resolve([boardTask({ id: "T-old" })])
    await first
    assert.deepEqual(
        h.stateValues.tasks.map((item) => item.id),
        ["T-new"],
    )
})

// Collaboration tests for the setup command controller: plugin commands are
// driven through fake dialogs, toast, tab, and bridge ports.

function session(overrides: Partial<GuiSession> = {}): GuiSession {
    return { directory: "/repo", id: "S-1", server: { id: "server-1" }, ...overrides }
}

async function settle(): Promise<void> {
    for (let turn = 0; turn < 5; turn += 1) await Promise.resolve()
}

function setupHarness(
    options: {
        session?: GuiSession | null
        view?: "side" | "popup"
        presence?: BoardPresence
        shellTab?: boolean
    } = {},
) {
    const alerts: Array<{ title: string; description: string }> = []
    const toasts: Array<{ description: string; variant: ToastVariant }> = []
    const tabs: Array<{ server: string; id: string }> = []
    const popups: GuiSession[] = []
    const sides: GuiSession[] = []
    const viewModes: string[] = []
    const bridgeCalls: string[] = []
    const prompts: Array<string | undefined> = []
    const board = {
        queries: [] as string[],
        presence: (async () => options.presence ?? "present") as (directory: string) => Promise<BoardPresence>,
        stored: [] as string[],
        closed: [] as GuiSession[],
    }
    let current = options.session === null ? undefined : (options.session ?? session())
    let view = options.view ?? "side"
    const results = {
        tick: { started: true } as { started: boolean; reason?: string },
        loop: loopInfo(),
        restart: { ok: true, action: "restarted", session: "S-new" } as LoopRestartReply,
        add: { result: { id: "T-0002", title: "New", status: "ready" } },
        context: { result: { text: "context text" } } as { result: { text?: string } },
        resume: undefined as unknown,
        error: undefined as unknown,
    }
    const ports: SetupPorts = {
        session: () => current,
        t: (key) => key,
        toast: (description, variant) => toasts.push({ description, variant }),
        dialogs: {
            alert: async (value) => {
                alerts.push(value)
            },
            prompt: async () => prompts.shift(),
        },
        bridge: {
            call: async (input) => {
                bridgeCalls.push(`call:${input.method}`)
                if (results.error) throw results.error
                return input.method === "add" ? results.add : results.context
            },
            tick: async (input) => {
                bridgeCalls.push(`tick:${input.root}:${input.parent}:${input.force}`)
                if (results.error) throw results.error
                return results.tick
            },
            pause: async (input) => {
                bridgeCalls.push(`pause:${input.root}`)
                if (results.error) throw results.error
            },
            resume: async (input) => {
                bridgeCalls.push(`resume:${input.root}`)
                if (results.error) throw results.error
                return results.resume
            },
            loop: async (input) => {
                bridgeCalls.push(`loop:${input.root}`)
                if (results.error) throw results.error
                return results.loop
            },
            restartLoop: async (input) => {
                bridgeCalls.push(`restart:${input.root}:${input.parent}`)
                if (results.error) throw results.error
                return results.restart
            },
        },
        openTab: (server, id) => tabs.push({ server, id }),
        boardPresence: (directory) => {
            board.queries.push(directory)
            return board.presence(directory)
        },
        storedTabs: () => board.stored,
        closeTab: (value) => board.closed.push(value),
        viewMode: () => view,
        setViewMode: (mode) => {
            view = mode
            viewModes.push(mode)
        },
        openPopup: (value) => popups.push(value),
        openSide: (value) => sides.push(value),
        hasShellTab: () => options.shellTab ?? true,
    }
    const controller = createSetupController(ports)
    return {
        controller,
        alerts,
        toasts,
        tabs,
        popups,
        sides,
        viewModes,
        bridgeCalls,
        prompts,
        results,
        board,
        setSession(value: GuiSession | undefined) {
            current = value
        },
    }
}

test("boardPresenceOf maps an engine ensure result to board presence", () => {
    assert.equal(boardPresenceOf({ initialized: true }), "present")
    assert.equal(boardPresenceOf({ initialized: false }), "absent")
    assert.equal(boardPresenceOf({ initialized: "yes" }), "unknown")
    assert.equal(boardPresenceOf(null), "unknown")
    assert.equal(boardPresenceOf(undefined), "unknown")
})

test("clearStaleBoardTabs closes a stored board tab only where no board exists", async () => {
    const sessions = [session({ id: "S-1" }), session({ id: "S-2" }), session({ id: "S-3" }), session({ id: "S-4" })]
    const stored = new Map([
        ["S-1", ["board"]],
        ["S-2", ["board"]],
        ["S-3", ["board"]],
        ["S-4", []],
    ])
    const closed: GuiSession[] = []
    const presence = new Map<string, BoardPresence>([
        ["S-1", "absent"],
        ["S-2", "present"],
        ["S-3", "unknown"],
        ["S-4", "absent"],
    ])
    const ports = {
        boardPresence: async (directory: string) => presence.get(directory.slice("dir-".length)) ?? "unknown",
        storedTabs: (value: GuiSession) => stored.get(value.id) ?? [],
        closeTab: (value: GuiSession) => closed.push(value),
    }

    await clearStaleBoardTabs(
        sessions.map((value) => ({ session: value, directory: `dir-${value.id}` })),
        ports,
    )

    assert.deepEqual(closed, [sessions[0]])
})

test("clearStaleBoardTabs keeps tabs when the presence query fails", async () => {
    const closed: GuiSession[] = []
    const ports = {
        boardPresence: async () => {
            throw new Error("engine unavailable")
        },
        storedTabs: () => [BOARD_TAB_ID],
        closeTab: (value: GuiSession) => closed.push(value),
    }

    await clearStaleBoardTabs([{ session: session(), directory: "/repo" }], ports)

    assert.deepEqual(closed, [])
})

test("setup open alerts without a session", async () => {
    const h = setupHarness({ session: null })

    h.controller.open()
    await settle()

    assert.deepEqual(h.alerts, [{ title: "title", description: "board.noSession" }])
    assert.deepEqual(h.board.queries, [])
})

test("setup open shows the board as a popup when that view is configured", async () => {
    const h = setupHarness({ view: "popup" })

    h.controller.open()
    await settle()

    assert.deepEqual(h.popups, [session()])
    assert.deepEqual(h.sides, [])
})

test("setup open shows the board in the side panel when that view is configured", async () => {
    const h = setupHarness()

    h.controller.open()
    await settle()

    assert.deepEqual(h.sides, [session()])
    assert.deepEqual(h.popups, [])
})

test("setup open shows the board as a popup for a routed session without a shell tab", async () => {
    // Arrange: Inbox routes a session without a shell tab, and the host drops
    // side-region writes for such sessions.
    const h = setupHarness({ shellTab: false })

    // Act
    h.controller.open()
    await settle()

    // Assert
    assert.deepEqual(h.popups, [session()])
    assert.deepEqual(h.sides, [])
})

test("setup switchView keeps the popup for a routed session without a shell tab", async () => {
    // Arrange
    const h = setupHarness({ view: "popup", shellTab: false })

    // Act
    h.controller.switchView()
    await settle()

    // Assert
    assert.deepEqual(h.viewModes, [])
    assert.deepEqual(h.popups, [session()])
    assert.deepEqual(h.sides, [])
    assert.deepEqual(h.toasts, [{ description: "board.popupLayout", variant: "default" }])
})

test("setup open leaves the side panel alone in a workspace without a board", async () => {
    const h = setupHarness({ presence: "absent" })

    h.controller.open()
    await settle()

    assert.deepEqual(h.sides, [])
    assert.deepEqual(h.popups, [])
    assert.deepEqual(h.board.closed, [])
    assert.deepEqual(h.toasts, [{ description: "board.notInitializedDetail", variant: "default" }])
})

test("setup open clears a stale board tab in a workspace without a board", async () => {
    const h = setupHarness({ presence: "absent" })
    h.board.stored = [BOARD_TAB_ID]

    h.controller.open()
    await settle()

    assert.deepEqual(h.board.closed, [session()])
    assert.deepEqual(h.sides, [])
})

test("setup open keeps the board available when its presence is unknown", async () => {
    const h = setupHarness()
    h.board.presence = async () => {
        throw new Error("engine unavailable")
    }

    h.controller.open()
    await settle()

    assert.deepEqual(h.sides, [session()])
    assert.deepEqual(h.toasts, [])
})

test("setup switchView toggles the side panel to a popup and toasts", async () => {
    const h = setupHarness()

    h.controller.switchView()
    await settle()

    assert.deepEqual(h.viewModes, ["popup"])
    assert.deepEqual(h.popups, [session()])
    assert.deepEqual(h.toasts, [{ description: "Fleet board opens as a popup.", variant: "default" }])
})

test("setup switchView toggles a popup back to the side panel and toasts", async () => {
    const h = setupHarness({ view: "popup" })

    h.controller.switchView()
    await settle()

    assert.deepEqual(h.viewModes, ["side"])
    assert.deepEqual(h.sides, [session()])
    assert.deepEqual(h.toasts, [{ description: "Fleet board opens in the side panel.", variant: "default" }])
})

test("setup switchView alerts without a session", async () => {
    const empty = setupHarness({ session: null })

    empty.controller.switchView()
    await settle()

    assert.deepEqual(empty.alerts, [{ title: "title", description: "board.noSession" }])
})

test("setup switchView keeps the current view in a workspace without a board", async () => {
    const h = setupHarness({ presence: "absent" })

    h.controller.switchView()
    await settle()

    assert.deepEqual(h.viewModes, [])
    assert.deepEqual(h.sides, [])
    assert.deepEqual(h.toasts, [{ description: "board.notInitializedDetail", variant: "default" }])
})

test("setup run starts ticks and reports the reason or a generic empty result", async () => {
    const h = setupHarness()
    await h.controller.run()
    assert.deepEqual(h.bridgeCalls, ["tick:/repo:S-1:true"])
    assert.deepEqual(h.toasts, [{ description: "Fleet tick started.", variant: "success" }])

    h.results.tick = { started: false, reason: "nothing ready" }
    await h.controller.run()
    assert.deepEqual(h.toasts.at(-1), { description: "nothing ready", variant: "default" })

    h.results.tick = { started: false }
    await h.controller.run()
    assert.deepEqual(h.toasts.at(-1), { description: "Nothing to do.", variant: "default" })

    const empty = setupHarness()
    empty.setSession(undefined)
    await empty.controller.run()
    assert.deepEqual(empty.bridgeCalls, [])

    h.results.error = new Error("tick failed")
    await h.controller.run()
    assert.deepEqual(h.toasts.at(-1), { description: "tick failed", variant: "error" })
})

test("setup loop opens the loop tab or explains there is no loop", async () => {
    const h = setupHarness()
    h.results.loop = loopInfo({ session: "S-loop" })
    await h.controller.openLoop()
    assert.deepEqual(h.tabs, [{ server: "server-1", id: "S-loop" }])

    h.results.loop = loopInfo()
    await h.controller.openLoop()
    assert.deepEqual(h.toasts.at(-1), { description: "No Fleet loop yet. Run a tick first.", variant: "default" })

    const empty = setupHarness({ session: null })
    await empty.controller.openLoop()
    assert.deepEqual(empty.alerts, [{ title: "title", description: "board.noSession" }])

    h.results.error = new Error("loop failed")
    await h.controller.openLoop()
    assert.deepEqual(h.toasts.at(-1), { description: "loop failed", variant: "error" })
})

test("setup pause and resume toast success and surface failures", async () => {
    const h = setupHarness()
    await h.controller.pause()
    await h.controller.resume()
    assert.deepEqual(h.toasts, [
        { description: "Auto ticks paused.", variant: "success" },
        { description: "Auto ticks resumed.", variant: "success" },
    ])
    assert.deepEqual(h.bridgeCalls, ["pause:/repo", "resume:/repo"])

    const empty = setupHarness()
    empty.setSession(undefined)
    await empty.controller.pause()
    await empty.controller.resume()
    assert.deepEqual(empty.bridgeCalls, [])

    h.results.error = new Error("pause failed")
    await h.controller.pause()
    assert.deepEqual(h.toasts.at(-1), { description: "pause failed", variant: "error" })
    await h.controller.resume()
    assert.deepEqual(h.toasts.at(-1), { description: "pause failed", variant: "error" })
})

test("setup add prompts for titles and passes readiness from acceptance", async () => {
    const h = setupHarness()
    h.prompts.push("Add a task")
    await h.controller.add()
    assert.deepEqual(h.bridgeCalls, ["call:add"])
    assert.deepEqual(h.toasts, [{ description: "T-0002 created.", variant: "success" }])

    const accepted = setupHarness()
    accepted.prompts.push("Add a task", "Acceptance")
    await accepted.controller.add()
    assert.deepEqual(accepted.toasts, [{ description: "T-0002 created.", variant: "success" }])

    const cancelled = setupHarness()
    await cancelled.controller.add()
    assert.deepEqual(cancelled.bridgeCalls, [])
    assert.deepEqual(cancelled.toasts, [])

    const empty = setupHarness()
    empty.setSession(undefined)
    await empty.controller.add()
    assert.deepEqual(empty.prompts, [])

    h.results.error = new Error("add failed")
    h.prompts.push("Add a task")
    await h.controller.add()
    assert.deepEqual(h.toasts.at(-1), { description: "add failed", variant: "error" })
})

test("setup context alerts with the returned text or the fallback", async () => {
    const h = setupHarness()
    await h.controller.context()
    assert.deepEqual(h.alerts, [{ title: "command.context", description: "context text" }])

    h.results.context = { result: {} }
    await h.controller.context()
    assert.deepEqual(h.alerts.at(-1), { title: "command.context", description: "No context." })

    const empty = setupHarness()
    empty.setSession(undefined)
    await empty.controller.context()
    assert.deepEqual(empty.alerts, [{ title: "title", description: "board.noSession" }])

    h.results.error = new Error("context failed")
    await h.controller.context()
    assert.deepEqual(h.toasts.at(-1), { description: "context failed", variant: "error" })
})

// Collaboration tests for the rules controller: rules are loaded and changed
// through fake call/dialog/toast ports while state transitions stay observable.

function rulesHarness() {
    const calls: Array<{ method: string; params: Record<string, unknown> }> = []
    const toasts: Array<{ description: string; variant: ToastVariant }> = []
    const states: RulesState[] = []
    const prompts: Array<string | undefined> = []
    const selects: unknown[] = []
    const selectRecords: Array<{ title: string; values: unknown[] }> = []
    const confirms: Array<boolean | undefined> = []
    const responses = new Map<string, (params: Record<string, unknown>) => unknown>()
    const ports: RulesPorts = {
        call: (method, params) => {
            calls.push({ method, params })
            const handler = responses.get(method)
            if (!handler) throw new Error(`unexpected call ${method}`)
            return Promise.resolve(handler(params)).then((result) => ({ result }))
        },
        dialogs: {
            prompt: async () => prompts.shift(),
            select: async <T>(options: {
                title: string
                options: readonly SelectOption<T>[]
                current?: T
            }): Promise<T | undefined> => {
                selectRecords.push({ title: options.title, values: options.options.map((item) => item.value) })
                return selects.shift() as T | undefined
            },
            confirm: async () => confirms.shift(),
        },
        toast: (description, variant) => toasts.push({ description, variant }),
        onState: (state) => states.push(state),
    }
    responses.set("rules", () => ({ count: 1, rules: [rule()], markdown: "# Rules" }))
    responses.set("rule_add", () => ({ id: "R-0002" }))
    responses.set("rule_archive", () => ({}))
    const controller = createRulesController(ports)
    return {
        controller,
        calls,
        toasts,
        states,
        prompts,
        selects,
        confirms,
        on(method: string, handler: (params: Record<string, unknown>) => unknown) {
            responses.set(method, handler)
        },
        async settle() {
            await new Promise((resolve) => setTimeout(resolve, 0))
        },
    }
}

test("rules controller opens, closes, and refreshes state", async () => {
    const h = rulesHarness()
    h.controller.open()
    assert.equal(h.controller.state().open, true)
    assert.equal(h.controller.state().loading, true)
    await h.settle()
    assert.equal(h.controller.state().loading, false)
    assert.deepEqual(
        h.controller.state().rules.map((item) => item.id),
        ["R-0001"],
    )
    assert.equal(h.states.at(-1)?.loading, false)

    h.controller.close()
    assert.equal(h.controller.state().open, false)

    h.controller.open()
    await h.settle()
    h.controller.close()
})

test("rules refresh falls back to an empty list and records errors", async () => {
    const h = rulesHarness()
    h.on("rules", () => ({ count: 0 }))
    await h.controller.refresh()
    assert.deepEqual(h.controller.state().rules, [])

    h.on("rules", () => {
        throw new Error("rules failed")
    })
    await h.controller.refresh()
    assert.equal(h.controller.state().error, "rules failed")
    assert.equal(h.controller.state().loading, false)
})

test("rules add cancels cleanly at each prompt and select", async () => {
    const h = rulesHarness()
    await h.controller.add()
    h.prompts.push("   ")
    await h.controller.add()
    h.prompts.push("Title")
    await h.controller.add()
    h.prompts.push("Title", "Requirement")
    h.selects.push(undefined)
    await h.controller.add()
    assert.deepEqual(h.calls, [])

    h.prompts.push("Title", "Requirement")
    h.selects.push("must")
    await h.controller.add()
    h.prompts.push("Title", "Requirement")
    h.selects.push("must", undefined)
    await h.controller.add()
    assert.deepEqual(h.calls, [])
})

test("rules add records the rule with scope and check enforcement", async () => {
    const h = rulesHarness()
    h.prompts.push("  Title  ", "  Requirement  ")
    h.selects.push("must", "requirement")
    h.prompts.push("src, test", "  npm test  ")
    await h.controller.add()
    assert.deepEqual(
        h.calls.map((item) => item.method),
        ["rule_add", "rules"],
    )
    assert.deepEqual(h.calls[0].params, {
        title: "Title",
        text: "Requirement",
        severity: "must",
        kind: "requirement",
        scope: "src, test",
        check: "npm test",
        enforcement: "command",
        source: "user",
    })
    assert.deepEqual(h.toasts, [{ description: "R-0002 remembered.", variant: "success" }])

    const minimal = rulesHarness()
    minimal.prompts.push("Title", "Requirement")
    minimal.selects.push("should", "policy")
    await minimal.controller.add()
    assert.equal(minimal.calls[0].params.scope, "")
    assert.equal(minimal.calls[0].params.check, undefined)
    assert.equal(minimal.calls[0].params.enforcement, "review")
})

test("rules add surfaces backend failures", async () => {
    const h = rulesHarness()
    h.on("rule_add", () => {
        throw new Error("add failed")
    })
    h.prompts.push("Title", "Requirement")
    h.selects.push("must", "requirement")
    await h.controller.add()
    assert.deepEqual(h.toasts, [{ description: "add failed", variant: "error" }])
})

test("rules archive requires confirmation and reloads on success or failure", async () => {
    const h = rulesHarness()
    h.confirms.push(false)
    await h.controller.archive(rule())
    assert.equal(h.calls.length, 0)

    h.confirms.push(true)
    await h.controller.archive(rule())
    assert.deepEqual(
        h.calls.map((item) => item.method),
        ["rule_archive", "rules"],
    )
    assert.deepEqual(h.toasts, [{ description: "R-0001 archived.", variant: "success" }])

    h.on("rule_archive", () => {
        throw new Error("archive failed")
    })
    h.confirms.push(true)
    await h.controller.archive(rule())
    assert.deepEqual(h.toasts.at(-1), { description: "archive failed", variant: "error" })
})

// Collaboration tests for the board actions controller: dialogs, bridge drops,
// board calls, and the detail controller are all narrow fakes.

function actionsHarness() {
    const calls: Array<{ method: string; params?: Record<string, unknown> }> = []
    const busy: boolean[] = []
    const filters: string[] = []
    const toasts: Array<{ description: string; variant: ToastVariant }> = []
    const alerts: Array<{ title: string; description: string }> = []
    const prompts: Array<string | undefined> = []
    const selects: unknown[] = []
    const selectRecords: Array<{ title: string; current?: unknown }> = []
    const confirms: Array<boolean | undefined> = []
    const bridgeCalls: string[] = []
    const responses = new Map<string, (params: Record<string, unknown>) => unknown>()
    const detail = {
        taskValue: null as TaskDetail | null,
        idValue: null as string | null,
        opened: [] as string[],
        refreshed: 0,
    }
    let refreshCount = 0
    let paused = false
    const tick = { started: true, reason: undefined as string | undefined }
    let resumeResult: unknown
    let bridgeError: unknown
    let restartReply: LoopRestartReply = { ok: true, action: "restarted", session: "S-new" }
    let loopSession: string | undefined = "S-old"
    const ports: BoardActionsPorts = {
        root: () => "/repo",
        sessionId: () => "S-1",
        paused: () => paused,
        setBusy: (value) => busy.push(value),
        setFilter: (value) => filters.push(value),
        call: (method, params) => {
            calls.push({ method, params })
            const handler = responses.get(method)
            if (!handler) throw new Error(`unexpected call ${method}`)
            return Promise.resolve(handler(params)).then((result) => ({ result }))
        },
        bridge: {
            tick: async (input) => {
                bridgeCalls.push(`tick:${input.root}:${input.parent}:${input.force}`)
                if (bridgeError) throw bridgeError
                return tick
            },
            pause: async (input) => {
                bridgeCalls.push(`pause:${input.root}`)
                if (bridgeError) throw bridgeError
            },
            resume: async (input) => {
                bridgeCalls.push(`resume:${input.root}`)
                if (bridgeError) throw bridgeError
                return resumeResult
            },
            restartLoop: async (input) => {
                bridgeCalls.push(`restart:${input.root}:${input.expectedSession ?? "-"}:${input.parent}`)
                if (bridgeError) throw bridgeError
                return restartReply
            },
        },
        loopSession: () => loopSession,
        dialogs: {
            alert: async (options) => {
                alerts.push(options)
            },
            confirm: async () => confirms.shift(),
            prompt: async () => prompts.shift(),
            select: async <T>(options: {
                title: string
                options: readonly SelectOption<T>[]
                current?: T
            }): Promise<T | undefined> => {
                selectRecords.push({ title: options.title, current: options.current })
                return selects.shift() as T | undefined
            },
        },
        toast: (description, variant) => toasts.push({ description, variant }),
        t: (key) => key,
        refresh: async () => {
            refreshCount += 1
        },
        detail: {
            task: () => detail.taskValue,
            id: () => detail.idValue,
            open: async (id) => {
                detail.opened.push(id)
            },
            refresh: async () => {
                detail.refreshed += 1
            },
        },
    }
    responses.set("list", () => [boardTask({ id: "T-1" })])
    responses.set("show", () => taskDetail({ id: "T-1" }))
    responses.set("add", () => ({ id: "T-0002", title: "New", status: "ready" }))
    responses.set("unblock", () => ({}))
    responses.set("cancel", () => ({}))
    responses.set("block", () => ({}))
    const controller = createBoardActionsController(ports)
    return {
        controller,
        calls,
        busy,
        filters,
        toasts,
        alerts,
        prompts,
        selects,
        confirms,
        bridgeCalls,
        detail,
        tick,
        on(method: string, handler: (params: Record<string, unknown>) => unknown) {
            responses.set(method, handler)
        },
        setResumeResult(value: unknown) {
            resumeResult = value
        },
        setPaused(value: boolean) {
            paused = value
        },
        setBridgeError(value: unknown) {
            bridgeError = value
        },
        setRestartReply(value: LoopRestartReply) {
            restartReply = value
        },
        setLoopSession(value: string | undefined) {
            loopSession = value
        },
        refreshCount: () => refreshCount,
    }
}

test("board run toggles busy, toasts the tick outcome, and refreshes", async () => {
    const h = actionsHarness()
    await h.controller.run()
    assert.deepEqual(h.bridgeCalls, ["tick:/repo:S-1:true"])
    assert.deepEqual(h.busy, [true, false])
    assert.deepEqual(h.toasts, [{ description: "Fleet tick started.", variant: "success" }])
    assert.equal(h.refreshCount(), 1)

    h.tick.started = false
    h.tick.reason = "nothing ready"
    await h.controller.run()
    assert.deepEqual(h.toasts.at(-1), { description: "nothing ready", variant: "default" })

    h.tick.reason = undefined
    await h.controller.run()
    assert.deepEqual(h.toasts.at(-1), { description: "Nothing to do.", variant: "default" })

    h.setBridgeError(new Error("tick failed"))
    await h.controller.run()
    assert.deepEqual(h.toasts.at(-1), { description: "tick failed", variant: "error" })
    assert.deepEqual(h.busy.slice(-2), [true, false])
})

test("board togglePause resumes or pauses according to status and refreshes", async () => {
    const h = actionsHarness()
    h.setPaused(true)
    await h.controller.togglePause()
    assert.deepEqual(h.bridgeCalls, ["resume:/repo"])
    assert.deepEqual(h.toasts, [{ description: "Auto ticks resumed.", variant: "success" }])

    h.setPaused(false)
    await h.controller.togglePause()
    assert.deepEqual(h.bridgeCalls, ["resume:/repo", "pause:/repo"])
    assert.deepEqual(h.toasts.at(-1), { description: "Auto ticks paused.", variant: "success" })
    assert.equal(h.refreshCount(), 2)

    h.setBridgeError(new Error("pause failed"))
    await h.controller.togglePause()
    assert.deepEqual(h.toasts.at(-1), { description: "pause failed", variant: "error" })
    assert.deepEqual(h.busy.slice(-2), [true, false])
})

test("board add prompts, calls the backend, and refreshes", async () => {
    const h = actionsHarness()
    h.prompts.push("New task")
    await h.controller.add()
    assert.deepEqual(h.calls, [{ method: "add", params: { title: "New task", acceptance: "", ready: false } }])
    assert.deepEqual(h.toasts, [{ description: "T-0002 created.", variant: "success" }])
    assert.equal(h.refreshCount(), 1)

    h.prompts.push("Accepted", "Has acceptance")
    await h.controller.add()
    assert.deepEqual(h.calls.at(-1)?.params, { title: "Accepted", acceptance: "Has acceptance", ready: true })

    const cancelled = actionsHarness()
    await cancelled.controller.add()
    assert.deepEqual(cancelled.calls, [])

    h.on("add", () => {
        throw new Error("add failed")
    })
    h.prompts.push("New task")
    await h.controller.add()
    assert.deepEqual(h.toasts.at(-1), { description: "add failed", variant: "error" })
})

test("board search only updates the filter when a query is returned", async () => {
    const h = actionsHarness()
    await h.controller.search()
    assert.deepEqual(h.filters, [])
    h.prompts.push("owner alice")
    await h.controller.search()
    assert.deepEqual(h.filters, ["owner alice"])
})

test("board task action opens a detail when the queue already has an id", async () => {
    const h = actionsHarness()
    h.selects.push("show")
    await h.controller.task("T-1")
    assert.deepEqual(h.detail.opened, ["T-1"])
    assert.deepEqual(
        h.calls.map((item) => item.method),
        ["show"],
    )
})

test("board task action lists tasks, selects an id, and opens the chosen detail", async () => {
    const h = actionsHarness()
    h.selects.push("T-1", "show")
    await h.controller.task()
    assert.deepEqual(
        h.calls.map((item) => item.method),
        ["list", "show"],
    )
    assert.deepEqual(h.detail.opened, ["T-1"])

    const cancelled = actionsHarness()
    await cancelled.controller.task()
    assert.deepEqual(
        cancelled.calls.map((item) => item.method),
        ["list"],
    )

    const empty = actionsHarness()
    empty.on("list", () => [])
    await empty.controller.task()
    assert.deepEqual(empty.toasts, [{ description: "board.empty", variant: "default" }])

    const failing = actionsHarness()
    failing.on("list", () => {
        throw new Error("list failed")
    })
    await failing.controller.task()
    assert.deepEqual(failing.toasts, [{ description: "list failed", variant: "error" }])
})

test("board task action runs a selected command and reloads the board and detail", async () => {
    const h = actionsHarness()
    h.detail.idValue = "T-1"
    h.selects.push("unblock")
    h.confirms.push(true)
    await h.controller.task("T-1")
    assert.deepEqual(
        h.calls.map((item) => item.method),
        ["show", "unblock"],
    )
    assert.equal(h.refreshCount(), 1)
    assert.equal(h.detail.refreshed, 1)
    assert.deepEqual(h.toasts.at(-1), { description: "T-1 unblocked", variant: "success" })
})

test("board task action cancels an action and surfaces show failures", async () => {
    const h = actionsHarness()
    await h.controller.task("T-1")
    assert.deepEqual(h.detail.opened, [])
    assert.deepEqual(h.toasts, [])

    const failing = actionsHarness()
    failing.on("show", () => {
        throw new Error("show failed")
    })
    await failing.controller.task("T-1")
    assert.deepEqual(failing.toasts, [{ description: "show failed", variant: "error" }])
})

test("board task action maps warning toasts and reloads without a detail id", async () => {
    const h = actionsHarness()
    h.selects.push("block")
    h.prompts.push("because")
    h.confirms.push(true)
    await h.controller.task("T-1")
    assert.deepEqual(
        h.calls.map((item) => item.method),
        ["show", "block"],
    )
    assert.deepEqual(h.toasts.at(-1), { description: "T-1 blocked", variant: "default" })
    assert.equal(h.detail.refreshed, 0)

    const cancelling = actionsHarness()
    cancelling.selects.push("cancel")
    cancelling.prompts.push("because")
    cancelling.confirms.push(true)
    await cancelling.controller.task("T-1")
    assert.deepEqual(cancelling.toasts.at(-1), { description: "T-1 cancelled", variant: "default" })
})

test("board fleet actions reuse the open detail or fetch it by id", async () => {
    const h = actionsHarness()
    h.detail.taskValue = taskDetail({ id: "T-1" })
    h.selects.push("task", "show")
    await h.controller.fleetActions()
    assert.deepEqual(h.calls, [])
    assert.deepEqual(h.detail.opened, [])

    const fetched = actionsHarness()
    fetched.detail.idValue = "T-1"
    fetched.selects.push("task", "show")
    await fetched.controller.fleetActions()
    assert.deepEqual(
        fetched.calls.map((item) => item.method),
        ["show"],
    )
    assert.deepEqual(fetched.detail.opened, [])
})

test("board fleet actions alert when no task is selected and surface failures", async () => {
    const h = actionsHarness()
    h.selects.push("task")
    await h.controller.fleetActions()
    assert.deepEqual(h.alerts, [{ title: "Fleet actions", description: "Select a task first." }])

    const failing = actionsHarness()
    failing.on("show", () => {
        throw new Error("show failed")
    })
    failing.detail.idValue = "T-1"
    await failing.controller.fleetActions()
    assert.deepEqual(failing.toasts, [{ description: "show failed", variant: "error" }])
})

// State-based unit tests for the ActionApi adapter: the ui-actions client sees
// the exact promise/string signatures it already relies on.

test("createActionApi adapts call, dialogs, select, and toast variants", async () => {
    const calls: string[] = []
    const alerts: Array<{ title: string; description: string }> = []
    const confirms: Array<{ title: string; description: string; confirm?: string; cancel?: string }> = []
    const prompts: Array<{ title: string; description?: string; placeholder?: string; value?: string }> = []
    const selects: Array<{ title: string; values: unknown[]; current?: unknown }> = []
    const toasts: Array<{ text: string; variant: ToastVariant }> = []
    const api = createActionApi({
        root: "/repo",
        call: async (method, params) => {
            calls.push(`${method}:${JSON.stringify(params ?? {})}`)
            return { result: { method } }
        },
        alert: async (title, text) => {
            alerts.push({ title, description: text })
        },
        confirm: async (title, text, options) => {
            confirms.push({ title, description: text, confirm: options?.yes, cancel: options?.no })
            return true
        },
        prompt: async (title, options) => {
            prompts.push({
                title,
                description: options?.description,
                placeholder: options?.placeholder,
                value: options?.value,
            })
            return "value"
        },
        select: async (title, options, current) => {
            selects.push({ title, values: options.map((item) => item.value), current })
            return options[0]?.value
        },
        toast: (text, variant) => toasts.push({ text, variant }),
    })

    assert.equal(api.root, "/repo")
    assert.deepEqual(await api.call("list"), { method: "list" })
    assert.deepEqual(await api.call("show", { id: "T-1" }), { method: "show" })
    assert.deepEqual(calls, ["list:{}", 'show:{"id":"T-1"}'])

    await api.alert("Title", "Body")
    assert.deepEqual(alerts, [{ title: "Title", description: "Body" }])
    assert.equal(await api.confirm("Confirm", "Text", { yes: "Yes", no: "No" }), true)
    assert.deepEqual(confirms, [{ title: "Confirm", description: "Text", confirm: "Yes", cancel: "No" }])
    await api.confirm("Confirm", "Text")
    assert.deepEqual(confirms.at(-1), {
        title: "Confirm",
        description: "Text",
        confirm: undefined,
        cancel: undefined,
    })
    await api.prompt("Prompt", { description: "Description", placeholder: "Value", value: "Current" })
    assert.deepEqual(prompts, [{ title: "Prompt", description: "Description", placeholder: "Value", value: "Current" }])
    await api.prompt("Prompt")
    assert.deepEqual(prompts.at(-1), {
        title: "Prompt",
        description: undefined,
        placeholder: undefined,
        value: undefined,
    })
    assert.equal(await api.select("Pick", [{ title: "One", value: "one" }], "one"), "one")
    assert.deepEqual(selects, [{ title: "Pick", values: ["one"], current: "one" }])
    await api.select("Pick", [{ title: "Two", value: "two" }])
    assert.deepEqual(selects.at(-1), { title: "Pick", values: ["two"], current: undefined })

    api.toast("info")
    api.toast("warning", "warning")
    api.toast("success", "success")
    api.toast("error", "error")
    assert.deepEqual(toasts, [
        { text: "info", variant: "default" },
        { text: "warning", variant: "default" },
        { text: "success", variant: "success" },
        { text: "error", variant: "error" },
    ])
})

test("counts line shows the pause reason", () => {
    // Arrange
    const paused = status({ paused: true, paused_reason: "maintenance" })

    // Act
    const line = countsLine(paused)

    // Assert
    assert.equal(line, "PAUSED · maintenance · 1 ready · 2 in progress · 3 review · 4 blocked · 5 done")
})

test("tick line shows the pause reason instead of hidden reasons", () => {
    // Arrange
    const paused = status({ paused: true, paused_reason: "maintenance", reasons: ["queued tick"] })

    // Act
    const line = tickLine(paused, loopInfo({ session: "S-1", running: false }))

    // Assert
    assert.equal(line, "needs tick: suppressed (paused: maintenance) · loop idle")
})

// Boundary kind (R-0003): state-based unit tests of the pure restart-result formatter.
const toastCases: ReadonlyArray<readonly [string, LoopRestartReply, ToastVariant, string]> = [
    ["restarted", { ok: true, action: "restarted", session: "S-new" }, "success", "Loop restarted. New session S-new."],
    [
        "restarted without a session id",
        { ok: true, action: "restarted" },
        "success",
        "Loop restarted. New session unknown.",
    ],
    [
        "restarted with a failed retirement",
        { ok: true, action: "restarted", session: "S-new", retirement_failed: true, next_step: "Archive it." },
        "default",
        "Loop restarted. New session S-new. The old session could not be retired. Archive it.",
    ],
    [
        "already replaced",
        { ok: true, action: "already_replaced", session: "S-live" },
        "default",
        "Loop already replaced. Live session S-live.",
    ],
    [
        "already replaced without a session id",
        { ok: true, action: "already_replaced" },
        "default",
        "Loop already replaced. Live session unknown.",
    ],
    [
        "busy",
        { ok: false, action: "busy", next_step: "Retry." },
        "default",
        "Another loop operation is running. Retry.",
    ],
    [
        "no session",
        { ok: true, action: "no_session", next_step: "Run a tick." },
        "default",
        "No live loop session. Run a tick.",
    ],
    [
        "failed",
        { ok: false, action: "failed", error: "boom", next_step: "Retry." },
        "error",
        "Loop restart failed: boom. Retry.",
    ],
    [
        "config error",
        { ok: false, action: "config-error", next_step: "Fix config." },
        "error",
        "Loop restart failed: config-error. Fix config.",
    ],
    ["empty reply", {}, "error", "Loop restart failed: unknown error."],
]

for (const [name, reply, variant, text] of toastCases) {
    test(`loopRestartToast maps ${name}`, () => {
        // Arrange
        const input = reply

        // Act
        const toast = loopRestartToast(input)

        // Assert
        assert.deepEqual(toast, { text, variant })
    })
}

test("board restartLoop passes the expected session and toasts the new session", async () => {
    // Arrange
    const h = actionsHarness()

    // Act
    await h.controller.restartLoop()

    // Assert
    assert.deepEqual(h.bridgeCalls, ["restart:/repo:S-old:S-1"])
    assert.deepEqual(h.toasts, [{ description: "Loop restarted. New session S-new.", variant: "success" }])
    assert.deepEqual(h.busy, [true, false])
    assert.equal(h.refreshCount(), 1)
})

test("board restartLoop omits the expected session when none is known", async () => {
    // Arrange
    const h = actionsHarness()
    h.setLoopSession(undefined)

    // Act
    await h.controller.restartLoop()

    // Assert
    assert.deepEqual(h.bridgeCalls, ["restart:/repo:-:S-1"])
})

test("board restartLoop reports an already replaced loop", async () => {
    // Arrange
    const h = actionsHarness()
    h.setRestartReply({ ok: true, action: "already_replaced", session: "S-live" })

    // Act
    await h.controller.restartLoop()

    // Assert
    assert.deepEqual(h.toasts, [{ description: "Loop already replaced. Live session S-live.", variant: "default" }])
})

test("board restartLoop surfaces a bridge failure and clears busy", async () => {
    // Arrange
    const h = actionsHarness()
    h.setBridgeError(new Error("server down"))

    // Act
    await h.controller.restartLoop()

    // Assert
    assert.deepEqual(h.toasts, [{ description: "server down", variant: "error" }])
    assert.deepEqual(h.busy, [true, false])
    assert.equal(h.refreshCount(), 0)
})

test("setup restartLoop toasts the restart result for the current session", async () => {
    // Arrange
    const h = setupHarness()

    // Act
    await h.controller.restartLoop()

    // Assert
    assert.deepEqual(h.bridgeCalls, [`restart:/repo:${session().id}`])
    assert.deepEqual(h.toasts, [{ description: "Loop restarted. New session S-new.", variant: "success" }])
})

test("setup restartLoop does nothing without a session", async () => {
    // Arrange
    const h = setupHarness()
    h.setSession(undefined)

    // Act
    await h.controller.restartLoop()

    // Assert
    assert.deepEqual(h.bridgeCalls, [])
})

test("setup restartLoop surfaces a bridge failure", async () => {
    // Arrange
    const h = setupHarness()
    h.results.error = new Error("restart failed")

    // Act
    await h.controller.restartLoop()

    // Assert
    assert.deepEqual(h.toasts, [{ description: "restart failed", variant: "error" }])
})

test("setup resume warns when the peak-hour schedule keeps auto ticks paused", async () => {
    // Arrange
    const h = setupHarness()
    h.results.resume = { paused: true, paused_reason: "peak hours (01:00-04:00 UTC); auto-ticks resume at 04:00 UTC" }

    // Act
    await h.controller.resume()

    // Assert
    assert.deepEqual(h.toasts, [
        {
            description:
                "Manual pause cleared. Auto-ticks remain paused: peak hours (01:00-04:00 UTC); auto-ticks resume at 04:00 UTC",
            variant: "default",
        },
    ])
})

test("board togglePause warns when the schedule still pauses auto ticks", async () => {
    // Arrange
    const h = actionsHarness()
    h.setPaused(true)
    h.setResumeResult({ paused: true })

    // Act
    await h.controller.togglePause()

    // Assert
    assert.deepEqual(h.toasts, [{ description: "Manual pause cleared. Auto-ticks remain paused.", variant: "default" }])
})

// Stale snapshot behavior. Kind: collaboration test of the refresh controller
// against fake query and state ports.
test("a failed refresh after a good one keeps the board and reports a stale snapshot", async () => {
    // Arrange
    const h = refreshHarness()
    await h.refresh()
    h.on("board_tasks", () => {
        throw new Error("engine busy with deliver (42s)")
    })

    // Act
    await h.refresh()

    // Assert
    assert.equal(h.stateValues.tasks.length, 1)
    assert.equal(h.stateValues.loaded, true)
    assert.equal(h.stateValues.error, null)
    assert.equal(h.stateValues.stale?.reason, "engine busy with deliver (42s)")
    assert.equal(h.stateValues.stale?.logRef, STALE_LOG_REF)
})

test("the next successful refresh clears the stale snapshot without user action", async () => {
    // Arrange
    const h = refreshHarness()
    await h.refresh()
    h.on("board_tasks", () => {
        throw new Error("timeout")
    })
    await h.refresh()
    h.on("board_tasks", () => [boardTask(), boardTask()])

    // Act
    await h.refresh({ silent: true })

    // Assert
    assert.equal(h.stateValues.stale, null)
    assert.equal(h.stateValues.tasks.length, 2)
})

test("a background refresh failure marks the loaded board stale and logs to the console", async () => {
    // Arrange
    const h = refreshHarness()
    await h.refresh()
    h.on("board_tasks", () => {
        throw new Error("socket closed")
    })

    // Act
    await h.refresh({ silent: true })

    // Assert
    assert.equal(h.stateValues.stale?.reason, "socket closed")
    assert.deepEqual(h.consoleErrors, ["[oc-fleet] background refresh failed: socket closed"])
    assert.equal(h.stateValues.tasks.length, 1)
})

test("a first load failure shows the error because there is no snapshot to keep", async () => {
    // Arrange
    const h = refreshHarness()
    h.on("board_tasks", () => {
        throw new Error("engine timeout with quota")
    })

    // Act
    await h.refresh()

    // Assert
    assert.equal(h.stateValues.error, "engine timeout with quota")
    assert.equal(h.stateValues.stale, null)
})

test("staleLine states the age and the log reference", () => {
    // Arrange
    const stale = { reason: "engine busy with deliver", since: 1_000, logRef: STALE_LOG_REF }

    // Act
    const lines = [staleLine(stale, 43_000), staleLine(stale, 601_000), staleLine(stale, 0)]

    // Assert
    assert.deepEqual(lines, [
        "stale 42s: engine busy with deliver (see plugin.engine.rpc_failed)",
        "stale 10m: engine busy with deliver (see plugin.engine.rpc_failed)",
        "stale 0s: engine busy with deliver (see plugin.engine.rpc_failed)",
    ])
})

// Collaboration tests for the glossary controller: a recording query port proves
// that opening and refreshing only ever call the list query.

function glossaryHarness(respond: () => unknown) {
    const calls: Array<{ method: string; params: Record<string, unknown> }> = []
    const states: Array<{ open: boolean; loading: boolean }> = []
    let loading = false
    let resolveSettled!: () => void
    const settled = new Promise<void>((resolve) => {
        resolveSettled = resolve
    })
    const controller = createGlossaryController({
        call: (method, params) => {
            calls.push({ method, params })
            return Promise.resolve(respond()).then((result) => ({ result }))
        },
        onState: (state) => {
            states.push({ open: state.open, loading: state.loading })
            if (state.loading) loading = true
            else if (state.open && loading) resolveSettled()
        },
    })
    return { controller, calls, states, settled }
}

test("glossary open loads active terms through the list query only", async () => {
    // Arrange
    const h = glossaryHarness(() => ({
        terms: [
            { term: "b", definition: "B.", aliases: ["bb"] },
            { term: "a", definition: "A.", status: "archived" },
        ],
    }))

    // Act
    h.controller.open()
    await h.settled

    // Assert
    assert.deepEqual(
        h.calls.map((call) => call.method),
        ["glossary"],
    )
    assert.equal(h.controller.state().open, true)
    assert.equal(h.controller.state().loading, false)
    assert.deepEqual(
        h.controller.state().view.entries.map((entry) => entry.term),
        ["b"],
    )
})

test("glossary refresh reloads terms through the list query only", async () => {
    // Arrange
    let name = "alpha"
    const h = glossaryHarness(() => ({ terms: [{ term: name, definition: "Placeholder." }] }))
    h.controller.open()
    await h.settled
    name = "gamma"

    // Act
    await h.controller.refresh()

    // Assert
    assert.deepEqual(
        h.controller.state().view.entries.map((entry) => entry.term),
        ["gamma"],
    )
})

test("glossary close hides the view and keeps loaded terms", async () => {
    // Arrange
    const h = glossaryHarness(() => ({ terms: [{ term: "a", definition: "A." }] }))
    h.controller.open()
    await h.settled

    // Act
    h.controller.close()

    // Assert
    assert.equal(h.controller.state().open, false)
    assert.equal(h.controller.state().view.entries.length, 1)
})

test("glossary refresh records a failed query as an error view", async () => {
    // Arrange
    const h = glossaryHarness(() => {
        throw new Error("glossary failed")
    })

    // Act
    await h.controller.refresh()

    // Assert
    assert.equal(h.controller.state().view.state, "error")
    assert.equal(h.controller.state().view.error, "glossary failed")
    assert.equal(h.controller.state().loading, false)
})
