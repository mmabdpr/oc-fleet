import assert from "node:assert/strict"
import test from "node:test"
import {
    applyColumnSort as sharedApply,
    COLUMN_SORT_CHOICES as SHARED_COLUMN_SORT_CHOICES,
    columnSort as sharedColumnSort,
    defaultDirection as sharedDefaultDirection,
    defaultSortState as sharedDefaultSortState,
    directionGlyph as sharedDirectionGlyph,
    flipColumnSort as sharedFlip,
    otherDirection as sharedOtherDirection,
    sortChoiceOptions as sharedSortChoiceOptions,
    sortDirectionOptions as sharedSortDirectionOptions,
    SORT_CHOICES as SHARED_SORT_CHOICES,
    sortKeyLabel as sharedSortKeyLabel,
    sortKeyShort as sharedSortKeyShort,
    sortTasks as sharedSortTasks,
    toggleSortSync as sharedToggleSortSync,
    toggledColumnSorts as sharedToggledColumnSorts,
    withColumnSort as sharedWithColumnSort,
} from "../src/ui-model.ts"
import {
    loadPsychoscript,
    psychoscriptPath,
    type BoardModelModule,
    type BoardSort,
    type BoardState,
    type BoardStatus,
    type BoardTask,
} from "./support/psychoscript.ts"

// State-based unit tests for the pure board read model and sort projection.
// Fixed inputs are passed directly to pure functions and only returned values
// are asserted. Parity cases keep the GUI projection aligned with the shared
// ui-model.ts sorting semantics used by the TUI.

// State-based unit and contract tests for the board read-model projection.
// The parity block keeps sort semantics identical to the shared src/ui-model.ts
// projection used by the TUI and legacy GUI surfaces.
const model = loadPsychoscript<BoardModelModule>(psychoscriptPath("board-model.js"))

function readyState(overrides: Partial<BoardState> = {}): BoardState {
    return {
        ...model.initialBoardState(),
        version: 2,
        phase: "ready",
        directory: "/repo",
        initialized: true,
        loaded: true,
        ...overrides,
    }
}

function task(id: string, overrides: Partial<BoardTask> = {}): BoardTask {
    return {
        id,
        title: `Task ${id}`,
        status: "ready",
        priority: 2,
        size: "M",
        risk: "standard",
        ...overrides,
    }
}

function sortedIds(tasks: BoardTask[], sort?: BoardSort): string[] {
    return model.sortTasks(tasks, sort).map((entry) => entry.id)
}

test("sort key labels and glyph helpers cover known, unknown, and both directions", () => {
    // Arrange
    const inputs = [
        model.sortKeyLabel("priority"),
        model.sortKeyLabel("unknown"),
        model.sortKeyShort("updated"),
        model.sortKeyShort("unknown"),
        model.otherDirection("asc"),
        model.otherDirection("desc"),
        model.directionGlyph("asc"),
        model.directionGlyph("desc"),
    ]

    // Act
    const actual = inputs

    // Assert
    assert.deepEqual(actual, ["Priority", "Default order", "Changed", "Sort", "desc", "asc", "↑", "↓"])
})

test("default sort direction is descending for timestamps and ascending for the rest", () => {
    // Arrange
    const keys = ["created", "updated", "completed", "started", "priority", "title", "size"]

    // Act
    const directions = keys.map((key) => model.defaultDirection(key))

    // Assert
    assert.deepEqual(directions, ["desc", "desc", "desc", "desc", "asc", "asc", "asc"])
})

test("columnSort reads a column or returns undefined for missing state", () => {
    // Arrange
    const sorts = { ready: { key: "priority", direction: "asc" as const } }

    // Act
    const found = model.columnSort(sorts, "ready")
    const missing = model.columnSort(sorts, "doing")
    const absent = model.columnSort(undefined, "ready")

    // Assert
    assert.deepEqual(found, { key: "priority", direction: "asc" })
    assert.equal(missing, undefined)
    assert.equal(absent, undefined)
})

test("sortTasks handles missing values, numeric values, text values, ties, and absent sort", () => {
    // Arrange
    const tasks = [
        task("T-0004", { title: "Bravo", priority: 2, size: "S", updated_at: undefined }),
        task("T-0002", { title: "alpha", priority: Number.NaN, size: "XL", updated_at: "2026-01-02T00:00:00Z" }),
        task("T-0001", { title: "alpha", priority: 1, size: "L", updated_at: "2026-01-02T00:00:00Z" }),
        task("T-0003", { title: "Bravo", priority: 2, size: "XS", updated_at: "2026-01-01T00:00:00Z" }),
    ]

    // Act
    const byPriority = sortedIds(tasks, { key: "priority", direction: "asc" })
    const byTitle = sortedIds(tasks, { key: "title", direction: "asc" })
    const bySize = sortedIds(tasks, { key: "size", direction: "desc" })
    const byUpdated = sortedIds(tasks, { key: "updated", direction: "desc" })
    const defaultOrder = sortedIds(tasks, undefined)

    // Assert
    assert.deepEqual(byPriority, ["T-0001", "T-0003", "T-0004", "T-0002"])
    assert.deepEqual(byTitle, ["T-0001", "T-0002", "T-0003", "T-0004"])
    assert.deepEqual(bySize, ["T-0001", "T-0004", "T-0003", "T-0002"])
    assert.deepEqual(byUpdated, ["T-0001", "T-0002", "T-0003", "T-0004"])
    assert.deepEqual(defaultOrder, ["T-0004", "T-0002", "T-0001", "T-0003"])
    assert.notEqual(model.sortTasks(tasks), tasks)
})

test("compareTasks returns zero for identical tasks and breaks ties by id", () => {
    // Arrange
    const first = task("T-0001")
    const second = task("T-0002")
    const sort: BoardSort = { key: "priority", direction: "asc" }

    // Act
    const same = model.compareTasks(first, first, sort)
    const lower = model.compareTasks(first, second, sort)
    const higher = model.compareTasks(second, first, sort)

    // Assert
    assert.equal(same, 0)
    assert.equal(lower, -1)
    assert.equal(higher, 1)
})

test("withColumnSort and toggledColumnSorts update copies without mutating input maps", () => {
    // Arrange
    const original = { ready: { key: "priority" as const, direction: "asc" as const } }

    // Act
    const removed = model.withColumnSort(original, "ready")
    const added = model.withColumnSort(original, "doing", { key: "size", direction: "desc" })
    const flipped = model.toggledColumnSorts(original, "ready")
    const untouched = model.toggledColumnSorts(original, "doing")

    // Assert
    assert.deepEqual(original, { ready: { key: "priority", direction: "asc" } })
    assert.deepEqual(removed, {})
    assert.deepEqual(added, {
        ready: { key: "priority", direction: "asc" },
        doing: { key: "size", direction: "desc" },
    })
    assert.deepEqual(flipped, { ready: { key: "priority", direction: "desc" } })
    assert.equal(untouched, original)
})

test("applyColumnSort covers sync on and off for default and keyed choices", () => {
    // Arrange
    const synced = model.defaultSortState()
    const unsynced: typeof synced = { sync: false, active: synced.active, columns: synced.columns }

    // Act
    const syncedDefault = model.applyColumnSort(synced, "ready", "default")
    const syncedKey = model.applyColumnSort(synced, "ready", "priority")
    const syncedExplicit = model.applyColumnSort(synced, "ready", "created", "asc")
    const unsyncedDefault = model.applyColumnSort(unsynced, "ready", "default")
    const unsyncedKey = model.applyColumnSort(unsynced, "ready", "size")

    // Assert
    assert.deepEqual(syncedDefault, { sync: true, active: undefined, columns: {} })
    assert.deepEqual(syncedKey.columns.ready, { key: "priority", direction: "asc" })
    assert.equal(syncedKey.columns.done?.direction, "asc")
    assert.deepEqual(syncedExplicit.active, { key: "created", direction: "asc" })
    assert.deepEqual(unsyncedDefault.columns.ready, undefined)
    assert.equal(unsyncedDefault.columns.doing?.key, "updated")
    assert.deepEqual(unsyncedKey.columns.ready, { key: "size", direction: "asc" })
    assert.equal(unsyncedKey.columns.doing?.key, "updated")
})

test("flipColumnSort ignores default columns and flips synced or unsynced columns", () => {
    // Arrange
    const synced = model.defaultSortState()
    const unsynced = { ...synced, sync: false }
    const defaulted = { sync: true, active: undefined, columns: {} }

    // Act
    const noColumn = model.flipColumnSort(defaulted, "ready")
    const syncedFlip = model.flipColumnSort(synced, "ready")
    const unsyncedFlip = model.flipColumnSort(unsynced, "ready")

    // Assert
    assert.equal(noColumn, defaulted)
    assert.deepEqual(syncedFlip.active, { key: "updated", direction: "asc" })
    assert.equal(syncedFlip.columns.ready?.direction, "asc")
    assert.equal(unsyncedFlip.columns.ready?.direction, "asc")
    assert.equal(unsyncedFlip.columns.doing?.direction, "desc")
})

test("toggleSortSync disables sync, clears columns without active sort, and reapplies active sort", () => {
    // Arrange
    const synced = model.defaultSortState()
    const unsynced = { ...synced, sync: false }
    const inactive = {
        sync: false,
        active: undefined,
        columns: { ready: { key: "priority" as const, direction: "asc" as const } },
    }

    // Act
    const off = model.toggleSortSync(synced)
    const cleared = model.toggleSortSync(inactive)
    const on = model.toggleSortSync(unsynced)

    // Assert
    assert.equal(off.sync, false)
    assert.deepEqual(cleared, { sync: true, active: undefined, columns: {} })
    assert.equal(on.sync, true)
    assert.equal(on.columns.ready?.key, "updated")
})

test("sort menus filter by column and fall back to all choices for unknown columns", () => {
    // Arrange
    const all = SHARED_SORT_CHOICES.map((item) => item.id)

    // Act
    const every = model.sortChoiceOptions()
    const ready = model.sortChoiceOptions("ready")
    const unknown = model.sortChoiceOptions("mystery")
    const directions = model.sortDirectionOptions()

    // Assert
    assert.deepEqual(
        every.map((item) => item.id),
        all,
    )
    assert.deepEqual(
        ready.map((item) => item.id),
        [...SHARED_COLUMN_SORT_CHOICES.ready],
    )
    assert.deepEqual(
        unknown.map((item) => item.id),
        all,
    )
    assert.deepEqual(directions, model.sortDirectionOptions())
    assert.deepEqual(directions, [
        { id: "asc", label: "Ascending ↑" },
        { id: "desc", label: "Descending ↓" },
    ])
})

test("message converts Error objects, message-like objects, and primitives to text", () => {
    // Arrange
    const inputs: unknown[] = [new Error("boom"), { message: "object boom" }, "plain"]

    // Act
    const messages = inputs.map((input) => model.message(input))

    // Assert
    assert.deepEqual(messages, ["boom", "object boom", "plain"])
})

test("visibleTasks filters by status and case-insensitive query across id, title, and owner", () => {
    // Arrange
    const tasks = [
        task("T-0001", { title: "Alpha", owner: "worker" }),
        task("T-0002", { title: "Beta", owner: "reviewer" }),
        task("T-0003", { title: "Gamma", status: "doing" }),
    ]

    // Act
    const ready = model.visibleTasks(tasks, "ready", "")
    const byOwner = model.visibleTasks(tasks, "ready", " WORKER ")
    const byId = model.visibleTasks(tasks, "ready", "0002")
    const byStatus = model.visibleTasks(tasks, "doing", "gamma")

    // Assert
    assert.deepEqual(
        ready.map((item) => item.id),
        ["T-0001", "T-0002"],
    )
    assert.deepEqual(
        byOwner.map((item) => item.id),
        ["T-0001"],
    )
    assert.deepEqual(
        byId.map((item) => item.id),
        ["T-0002"],
    )
    assert.deepEqual(
        byStatus.map((item) => item.id),
        ["T-0003"],
    )
})

test("status, risk, count, and load helpers format display text with defaults", () => {
    // Arrange
    const statuses = ["doing", "review", "done", "blocked", "cancelled", "ready"]
    const risks: Array<string | undefined> = ["high", "low", undefined]
    const paused: BoardStatus = {
        paused: true,
        paused_reason: "maintenance",
        counts: { ready: 2, doing: 1, review: 3, blocked: 4, done: 5 },
    }
    const empty: BoardStatus = {}

    // Act
    const tones = statuses.map((status) => model.statusTone(status))
    const riskColors = risks.map((risk) => model.riskColor(risk))
    const pausedLine = model.countsLine(paused)
    const emptyLine = model.countsLine(empty)
    const pausedLoad = model.loadLine({ wip: { load: 1, max_load: 4, mode: "manual" }, capacity: { reason: "busy" } })
    const emptyLoad = model.loadLine({})

    // Assert
    assert.deepEqual(tones, ["#61afef", "#c678dd", "#98c379", "#e06c75", "#777", "#d19a66"])
    assert.deepEqual(riskColors, ["#e06c75", "#98c379", "#d19a66"])
    assert.equal(pausedLine, "PAUSED · maintenance · 2 ready · 1 doing · 3 review · 4 blocked · 5 done")
    assert.equal(emptyLine, "0 ready · 0 doing · 0 review · 0 blocked · 0 done")
    assert.equal(pausedLoad, "load 1/4 (manual) · busy")
    assert.equal(emptyLoad, "load 0/0 (auto) · ")
})

test("tickLine explains paused, suggested tick, reasons, and loop state", () => {
    // Arrange
    const loop = { session: "ses_loop", running: true }
    const idleLoop = { session: "ses_loop", running: false }

    // Act
    const paused = model.tickLine({ paused: true, paused_reason: "operator" }, null)
    const pausedNoReason = model.tickLine({ paused: true, reasons: ["dirty"] }, loop)
    const suggested = model.tickLine({ needs_tick: true, reasons: ["dirty", "ready"] }, idleLoop)
    const notNeeded = model.tickLine({ needs_tick: false }, null)

    // Assert
    assert.equal(paused, "needs tick: suppressed (paused: operator)")
    assert.equal(pausedNoReason, "needs tick: suppressed (paused) · dirty · loop running")
    assert.equal(suggested, "needs tick: yes · dirty; ready · loop idle")
    assert.equal(notNeeded, "needs tick: no")
})

test("coordinator helpers pick the parent session and switch labels for the loop session", () => {
    // Arrange
    const loop = { session: "ses_child", parent: "ses_parent" }

    // Act
    const coordinator = model.coordinatorId(loop, "ses_child")
    const mismatched = model.coordinatorId(loop, "ses_parent")
    const none = model.coordinatorId(null, "ses_child")
    const sameSession = model.coordinatorLabel(loop, "ses_child", "Open coordinator", "Return to coordinator")
    const otherSession = model.coordinatorLabel(loop, "ses_parent", "Open coordinator", "Return to coordinator")

    // Assert
    assert.equal(coordinator, "ses_parent")
    assert.equal(mismatched, "")
    assert.equal(none, "")
    assert.equal(sameSession, "Return to coordinator")
    assert.equal(otherSession, "Open coordinator")
})

test("deliveryStack and detailMetaRows summarize delivery and missing values", () => {
    // Arrange
    const full = task("T-0001", {
        owner: "worker",
        parent_id: "T-0000",
        created_at: "created",
        updated_at: "updated",
        delivery: {
            url: "https://example.test/pr/1",
            checks_passing: 2,
            checks_total: 3,
            checks_pending: 1,
            checks_failing: 4,
            review_state: "approved",
            merged: true,
            stack_parent_id: "T-0000",
            stack_order: 2,
            base_branch: "dev",
        },
    })
    const sparse = task("T-0002", { size: undefined, risk: undefined })
    const stackPartial = task("T-0003", { delivery: { stack_parent_id: "T-0000" } })

    // Act
    const fullMeta = model.detailMetaRows(full)
    const sparseMeta = model.detailMetaRows(sparse)
    const noStack = model.deliveryStack(undefined)
    const fullStack = model.deliveryStack(full.delivery)
    const partialStack = model.deliveryStack(stackPartial.delivery)

    // Assert
    assert.equal(noStack, "")
    assert.equal(fullStack, "base dev · stack T-0000 #2")
    assert.equal(partialStack, "base ? · stack T-0000 #?")
    assert.deepEqual(fullMeta, [
        ["Priority", "P2"],
        ["Size", "M"],
        ["Risk", "standard"],
        ["Parent", "T-0000"],
        ["Owner", "worker"],
        ["Created", "created"],
        ["Updated", "updated"],
        ["PR/MR", "https://example.test/pr/1"],
        ["CI", "2/3 passing · 1 pending · 4 failing"],
        ["PR review", "approved"],
        ["Merged", "merged"],
    ])
    assert.equal(sparseMeta[1]?.[1], "—")
    assert.equal(sparseMeta[2]?.[1], "—")
    assert.equal(sparseMeta[7]?.[1], "—")
    assert.equal(sparseMeta[8]?.[1], "—")
    assert.equal(sparseMeta[10]?.[1], "—")
})

test("cardModel renders flags for ownership, dependencies, reviews, lease, integration, pull requests, and stacks", () => {
    // Arrange
    const full = task("T-0001", {
        owner: "worker",
        deps: ["T-0000"],
        review_count: 2,
        approvals: 1,
        lease_expired: true,
        integrated_at: "2026-01-01",
        blocked_reason: "waiting",
        delivery: {
            pull_request_number: 42,
            checks_state: "passing",
            review_state: "approved",
            stack_parent_id: "T-0000",
            stack_order: 2,
            base_branch: "dev",
        },
    })
    const cancelled = task("T-0002", { status: "cancelled", blocked_reason: "duplicate" })
    const plain = task("T-0003")

    // Act
    const fullCard = model.cardModel(full)
    const cancelledCard = model.cardModel(cancelled)
    const plainCard = model.cardModel(plain)

    // Assert
    assert.equal(
        fullCard.flags,
        "worker · deps 1 · review 1/2 · lease expired · integrated · PR #42 · CI passing · review approved · base dev · stack T-0000 #2",
    )
    assert.equal(fullCard.blocked, "Blocked: waiting")
    assert.equal(cancelledCard.blocked, "Cancelled: duplicate")
    assert.equal(plainCard.flags, "")
    assert.equal(plainCard.blocked, "")
    assert.equal(plainCard.riskColor, "#d19a66")
})

test("rulesModel projects loading, error, empty, and rule rows", () => {
    // Arrange
    const loading = { rules: [], loading: true, error: "" }
    const failed = { rules: [], loading: false, error: "offline" }
    const empty = { rules: [], loading: false, error: "" }
    const populated = {
        rules: [
            { id: "R-0001", title: "Coverage", text: "100%", severity: "must", kind: "requirement" },
            { id: "R-0002", title: "Defaults" },
        ],
        loading: false,
        error: "",
    }

    // Act
    const loadingModel = model.rulesModel(loading)
    const failedModel = model.rulesModel(failed)
    const emptyModel = model.rulesModel(empty)
    const populatedModel = model.rulesModel(populated)

    // Assert
    assert.equal(loadingModel.empty, false)
    assert.equal(failedModel.empty, false)
    assert.equal(emptyModel.empty, true)
    assert.deepEqual(populatedModel.rules, [
        { id: "R-0001", title: "Coverage", meta: "must · requirement", text: "100%" },
        { id: "R-0002", title: "Defaults", meta: "should · requirement", text: "" },
    ])
})

test("detailTrail resolves known tasks and falls back for unknown links", () => {
    // Arrange
    const tasks = [task("T-0001", { title: "Known" })]

    // Act
    const trail = model.detailTrail(["T-0000"], "T-0001", tasks)
    const empty = model.detailTrail([], "", tasks)

    // Assert
    assert.deepEqual(trail, [
        { id: "T-0000", title: "T-0000", status: "unknown" },
        { id: "T-0001", title: "Known", status: "ready" },
    ])
    assert.deepEqual(empty, [])
    assert.deepEqual(model.taskLinkOf(tasks, "T-0001"), { id: "T-0001", title: "Known", status: "ready" })
})

test("detailSections renders every optional section and trims activity to the latest ten events", () => {
    // Arrange
    const events = Array.from({ length: 12 }, (_, index) => ({
        at: `t${index}`,
        kind: "event",
        actor: index % 2 === 0 ? "worker" : undefined,
    }))
    const full = task("T-0001", {
        blocked_reason: "waiting",
        acceptance: "line one\nline two",
        checkpoint: { note: "markdown" } as unknown as string,
        body: "body line",
        deps: ["T-0000", "T-0002"],
        children: [{ id: "T-0003", title: "Child", status: "ready" }],
        reviews: [{ verdict: "APPROVE", model_family: "primary", summary: "looks good" }],
        verifications: [{ status: "PASS", evidence: "tests pass" }],
        delivery: { url: "https://example.test/pr/1", checks_state: "passing", review_state: "approved" },
        events,
    })
    const stacked = task("T-0002", {
        delivery: { stack_parent_id: "T-0000", stack_order: 1, base_branch: "dev" },
    })
    const bare = task("T-0003")

    // Act
    const sections = model.detailSections(full)
    const stackedSections = model.detailSections(stacked)
    const bareSections = model.detailSections(bare)
    const byKey = new Map(sections.map((section) => [section.key, section]))

    // Assert
    assert.deepEqual(
        sections.map((section) => section.key),
        [
            "blocked",
            "acceptance",
            "checkpoint",
            "description",
            "dependencies",
            "children",
            "reviews",
            "verification",
            "delivery",
            "events",
        ],
    )
    assert.deepEqual(byKey.get("acceptance")?.lines, ["line one", "line two"])
    assert.deepEqual(byKey.get("dependencies")?.lines, ["T-0000, T-0002"])
    assert.deepEqual(byKey.get("children")?.lines, ["T-0003 · Child (ready)"])
    assert.deepEqual(byKey.get("reviews")?.lines, ["APPROVE primary · looks good"])
    assert.deepEqual(byKey.get("verification")?.lines, ["PASS · tests pass"])
    assert.equal(byKey.get("delivery")?.lines[0], "https://example.test/pr/1 · CI passing · review approved")
    assert.deepEqual(byKey.get("events")?.lines, [
        "t2 event · worker",
        "t3 event",
        "t4 event · worker",
        "t5 event",
        "t6 event · worker",
        "t7 event",
        "t8 event · worker",
        "t9 event",
        "t10 event · worker",
        "t11 event",
    ])
    assert.equal(stackedSections[0]?.lines[0], "base dev · stack T-0000 #1")
    assert.deepEqual(bareSections, [])
})

test("detailModel projects loading, task metadata, and trail state", () => {
    // Arrange
    const tasks = [task("T-0001", { title: "Known", status: "doing" })]
    const loaded = { id: "T-0001", task: tasks[0], history: ["T-0000"], loading: false, error: "" }
    const loading = { id: "T-0002", task: null, history: [], loading: true, error: "" }

    // Act
    const loadedModel = model.detailModel(loaded, tasks)
    const loadingModel = model.detailModel(loading, tasks)

    // Assert
    assert.equal(loadedModel?.title, "Known")
    assert.equal(loadedModel?.statusLine, "doing · P2 · M/standard")
    assert.equal(loadedModel?.canBack, true)
    assert.equal(loadedModel?.trail.length, 2)
    assert.equal(loadingModel?.title, "T-0002")
    assert.equal(loadingModel?.statusLine, "")
    assert.equal(loadingModel?.canBack, false)
})

test("view preference helpers force popup on narrow layouts or missing shell tabs", () => {
    // Arrange
    const normal = { narrow: false, hasShellTab: true }
    const narrow = { narrow: true, hasShellTab: true }
    const inbox = { narrow: false, hasShellTab: false }

    // Act
    const preferredSide = model.preferredView("side", normal)
    const preferredPopup = model.preferredView("popup", normal)
    const forcedNarrow = model.preferredView("side", narrow)
    const forcedInbox = model.preferredView("side", inbox)
    const toggledSide = model.toggledView("side", normal)
    const toggledPopup = model.toggledView("popup", normal)
    const toggledForced = model.toggledView("side", inbox)

    // Assert
    assert.deepEqual(preferredSide, { mode: "side", forced: false })
    assert.deepEqual(preferredPopup, { mode: "popup", forced: false })
    assert.deepEqual(forcedNarrow, { mode: "popup", forced: true })
    assert.deepEqual(forcedInbox, { mode: "popup", forced: true })
    assert.deepEqual(toggledSide, { mode: "popup", forced: false })
    assert.deepEqual(toggledPopup, { mode: "side", forced: false })
    assert.deepEqual(toggledForced, { mode: "popup", forced: true })
})

test("initialBoardState and boardModel project loading, loaded, missing, detail, rules, and mobile state", () => {
    // Arrange
    const initial = model.initialBoardState()
    const status: BoardStatus = {
        paused: true,
        paused_reason: "operator",
        counts: { ready: 1 },
        wip: { load: 1, max_load: 2, mode: "auto" },
        capacity: { reason: "ok" },
        needs_tick: true,
        reasons: ["dirty"],
    }
    const loaded = readyState({
        tasks: [
            task("T-0001", { status: "ready", priority: 1, title: "First" }),
            task("T-0002", { status: "ready", priority: 2, title: "Second", owner: "worker" }),
        ],
        status,
        loop: { session: "ses_child", running: true, parent: "ses_parent", ticks: 4 },
        filter: "worker",
        viewMode: "popup",
        sessionId: "ses_child",
        placement: "mobile",
        detail: { id: "T-0001", task: task("T-0001", { acceptance: "ok" }), history: [], loading: false, error: "" },
        rules: { open: true, rules: [{ id: "R-0001", title: "Rule" }], loading: false, error: "" },
    })
    const missing = readyState({ fleetMissing: true, loaded: false })
    const loadedNoFilter = readyState({ viewMode: "side", sessionId: "ses_main", loop: null })
    const loadingPhase = readyState({ fleetMissing: true, phase: "loading", loaded: false })

    // Act
    const initialModel = model.boardModel({ ...initial, version: 0 }, 0)
    const loadedModel = model.boardModel(loaded, 5)
    const missingModel = model.boardModel(missing, 1)
    const sideModel = model.boardModel(loadedNoFilter, 2)
    const loadingModel = model.boardModel(loadingPhase, 3)

    // Assert
    assert.equal(initialModel.version, "0:0")
    assert.equal(initialModel.canAct, false)
    assert.equal(initialModel.loadingText, "loading…")
    assert.equal(initialModel.columns.length, 7)
    assert.equal(initialModel.columns[0]?.loading, true)
    assert.equal(initialModel.columns[0]?.countText, "…")
    assert.equal(initialModel.columns[0]?.loading, true)
    assert.equal(initialModel.detail, null)
    assert.equal(initialModel.rules, null)
    assert.equal(initialModel.missing, false)
    assert.equal(loadedModel.version, "2:5")
    assert.equal(loadedModel.compact, true)
    assert.equal(loadedModel.placement, "mobile")
    assert.equal(loadedModel.canAct, true)
    assert.equal(loadedModel.paused, true)
    assert.equal(loadedModel.filterActive, true)
    assert.equal(loadedModel.coordinator, "ses_parent")
    assert.equal(loadedModel.coordinatorLabel, "Return to coordinator")
    assert.equal(loadedModel.hasLoop, true)
    assert.equal(loadedModel.viewLabel, "Side panel")
    assert.equal(loadedModel.tick.includes("paused: operator"), true)
    assert.equal(loadedModel.columns[1]?.empty, false)
    assert.equal(loadedModel.columns[1]?.items.length, 1)
    assert.equal(loadedModel.columns[1]?.items[0]?.id, "T-0002")
    assert.equal(loadedModel.detail?.title, "Task T-0001")
    assert.equal(loadedModel.rules?.rules[0]?.id, "R-0001")
    assert.equal(missingModel.missing, true)
    assert.equal(missingModel.canAct, false)
    assert.equal(sideModel.viewLabel, "Popup")
    assert.equal(sideModel.columns[1]?.items.length, 0)
    assert.equal(sideModel.columns[1]?.empty, true)
    assert.equal(loadingModel.missing, false)
})

test("boardModel labels the coordinator link for the coordinator's own session", () => {
    // Arrange
    const state = readyState({
        sessionId: "ses_coordinator",
        loop: { session: "ses_coordinator", parent: "ses_outer" },
    })

    // Act
    const projected = model.boardModel(state, 0)

    // Assert
    assert.equal(projected.coordinatorLabel, "Return to coordinator")
})

test("sortTasks treats absent created timestamps as missing values", () => {
    // Arrange
    const withoutCreated = task("T-0002", { created_at: undefined })
    const withCreated = task("T-0001", { created_at: "2026-01-01T00:00:00Z" })

    // Act
    const sorted = model.sortTasks([withoutCreated, withCreated], { key: "created", direction: "asc" })

    // Assert
    assert.deepEqual(
        sorted.map((item) => item.id),
        ["T-0001", "T-0002"],
    )
})

test("sortTasks falls back to id order for an unknown sort key", () => {
    // Arrange
    const tasks = [task("T-0002"), task("T-0001")]

    // Act
    const sorted = model.sortTasks(tasks, { key: "unknown", direction: "asc" })

    // Assert
    assert.deepEqual(
        sorted.map((item) => item.id),
        ["T-0001", "T-0002"],
    )
})

test("compareValues treats two missing values as equal and breaks the tie by id", () => {
    // Arrange
    const first = task("T-0002", { updated_at: undefined })
    const second = task("T-0001", { updated_at: undefined })

    // Act
    const sorted = model.sortTasks([first, second], { key: "updated", direction: "desc" })

    // Assert
    assert.deepEqual(
        sorted.map((item) => item.id),
        ["T-0001", "T-0002"],
    )
})

test("countsLine renders a paused status without a reason", () => {
    // Arrange
    const status: BoardStatus = { paused: true, counts: {} }

    // Act
    const line = model.countsLine(status)

    // Assert
    assert.equal(line, "PAUSED · 0 ready · 0 doing · 0 review · 0 blocked · 0 done")
})

test("detailMetaRows renders zero delivery checks for an empty delivery payload", () => {
    // Arrange
    const item = task("T-0001", { delivery: {} })

    // Act
    const rows = model.detailMetaRows(item)

    // Assert
    assert.equal(rows[8]?.[1], "0/0 passing · 0 pending · 0 failing")
})

test("detailSections falls back for delivery placeholders and events without metadata", () => {
    // Arrange
    const item = task("T-0001", {
        delivery: {},
        events: [{ kind: "created" }],
    })

    // Act
    const sections = model.detailSections(item)
    const delivery = sections.find((section) => section.key === "delivery")
    const events = sections.find((section) => section.key === "events")

    // Assert
    assert.deepEqual(delivery?.lines, ["delivery · CI ? · review ?"])
    assert.deepEqual(events?.lines, ["created"])
})

test("cardModel handles a PR without review state and a review count without approvals", () => {
    // Arrange
    const item = task("T-0001", {
        review_count: 1,
        delivery: { pull_request_number: 7 },
    })

    // Act
    const card = model.cardModel(item)

    // Assert
    assert.equal(card.flags, "review 0/1 · PR #7 · CI ? · review ?")
})

test("detailModel renders placeholder size and risk for a sparse task", () => {
    // Arrange
    const sparse = task("T-0001", { size: undefined, risk: undefined })
    const detail = { id: "T-0001", task: sparse, history: [], loading: false, error: "" }

    // Act
    const projected = model.detailModel(detail, [sparse])

    // Assert
    assert.equal(projected?.statusLine, "ready · P2 · ?/?")
})

test("boardModel supplies defaults for missing tasks, sort, placement, view mode, and detail tasks", () => {
    // Arrange
    const detail = { id: "T-0001", task: null, history: [], loading: false, error: "" }
    const state = {
        ...model.initialBoardState(),
        version: 1,
        loaded: true,
        tasks: undefined,
        sort: undefined,
        placement: "",
        viewMode: "",
        detail,
    } as unknown as BoardState

    // Act
    const projected = model.boardModel(state, 0)

    // Assert
    assert.equal(projected.placement, "side")
    assert.equal(projected.viewMode, "side")
    assert.equal(
        projected.columns.every((column) => column.items.length === 0),
        true,
    )
    assert.deepEqual(projected.detail?.trail, [{ id: "T-0001", title: "T-0001", status: "unknown" }])
})

test("boardModel labels unsorted columns when the sort table has no entries", () => {
    // Arrange
    const state = readyState({ sort: { sync: false, columns: {} } })

    // Act
    const projected = model.boardModel(state, 0)

    // Assert
    assert.equal(
        projected.columns.every((column) => column.hasSort === false),
        true,
    )
    assert.equal(projected.columns[0]?.sortLabel, "Sort")
    assert.equal(projected.columns[0]?.direction, "")
})

test("parity: sorting, choices, and sort state transitions match the shared ui-model semantics", () => {
    // Arrange
    const tasks = [
        task("T-0004", {
            title: "Bravo",
            priority: 2,
            size: "S",
            updated_at: "2026-01-03",
            created_at: "2026-01-01",
            started_at: "2026-01-02",
            completed_at: "2026-01-04",
        }),
        task("T-0002", {
            title: "alpha",
            priority: 1,
            size: "M",
            updated_at: undefined,
            created_at: "2026-01-02",
            started_at: undefined,
            completed_at: undefined,
        }),
        task("T-0001", {
            title: "Alpha",
            priority: 2,
            size: "L",
            updated_at: "2026-01-01",
            created_at: "2026-01-03",
            started_at: "2026-01-01",
            completed_at: "2026-01-02",
        }),
        task("T-0003", {
            title: "charlie",
            priority: 3,
            size: "XS",
            updated_at: "2026-01-02",
            created_at: "2026-01-04",
            started_at: "2026-01-03",
            completed_at: "2026-01-01",
        }),
    ]
    const keys = ["priority", "created", "updated", "completed", "started", "title", "size"] as const
    const sharedTasks = tasks.map((entry) => ({
        ...entry,
        size: entry.size ?? "",
        created_at: entry.created_at ?? null,
        updated_at: entry.updated_at ?? null,
        completed_at: entry.completed_at ?? null,
        started_at: entry.started_at ?? null,
    }))

    // Act
    const sortParity = keys.flatMap((key) =>
        (["asc", "desc"] as const).map((direction) => ({
            gui: sortedIds(tasks, { key, direction }),
            shared: sharedSortTasks(sharedTasks, { key, direction }).map((entry) => entry.id),
        })),
    )
    const menuParity = {
        labels: [
            SHARED_SORT_CHOICES.map((item) => model.sortKeyLabel(item.id)),
            SHARED_SORT_CHOICES.map((item) => sharedSortKeyLabel(item.id)),
        ],
        shorts: [
            SHARED_SORT_CHOICES.map((item) => model.sortKeyShort(item.id)),
            SHARED_SORT_CHOICES.map((item) => sharedSortKeyShort(item.id)),
        ],
        directions: [keys.map((key) => model.defaultDirection(key)), keys.map((key) => sharedDefaultDirection(key))],
        options: [model.sortChoiceOptions("doing"), sharedSortChoiceOptions("doing")],
        allOptions: [model.sortChoiceOptions(), sharedSortChoiceOptions()],
        directionOptions: [model.sortDirectionOptions(), sharedSortDirectionOptions()],
        glyphs: [
            [
                model.otherDirection("asc"),
                model.otherDirection("desc"),
                model.directionGlyph("asc"),
                model.directionGlyph("desc"),
            ],
            [
                sharedOtherDirection("asc"),
                sharedOtherDirection("desc"),
                sharedDirectionGlyph("asc"),
                sharedDirectionGlyph("desc"),
            ],
        ],
    }
    const baseGui = model.defaultSortState()
    const baseShared = sharedDefaultSortState()
    const transitionParity = {
        defaultState: [baseGui.columns, baseShared.columns],
        applyDefaultSync: [
            model.applyColumnSort(baseGui, "ready", "default"),
            sharedApply(baseShared, "ready", "default"),
        ],
        applyPrioritySync: [
            model.applyColumnSort(baseGui, "ready", "priority"),
            sharedApply(baseShared, "ready", "priority"),
        ],
        applySizeUnsynced: [
            model.applyColumnSort({ ...baseGui, sync: false }, "ready", "size"),
            sharedApply({ ...baseShared, sync: false }, "ready", "size"),
        ],
        flipSync: [model.flipColumnSort(baseGui, "ready"), sharedFlip(baseShared, "ready")],
        flipUnsynced: [
            model.flipColumnSort({ ...baseGui, sync: false }, "ready"),
            sharedFlip({ ...baseShared, sync: false }, "ready"),
        ],
        toggleOff: [model.toggleSortSync(baseGui), sharedToggleSortSync(baseShared)],
        toggleOn: [
            model.toggleSortSync({ ...baseShared, sync: false } as typeof baseGui),
            sharedToggleSortSync({ ...baseShared, sync: false }),
        ],
        withColumn: [
            model.withColumnSort(baseGui.columns, "ready", { key: "priority", direction: "asc" }),
            sharedWithColumnSort(baseShared.columns, "ready", { key: "priority", direction: "asc" }),
        ],
        toggledColumn: [
            model.toggledColumnSorts(baseGui.columns, "ready"),
            sharedToggledColumnSorts(baseShared.columns, "ready"),
        ],
        columnSort: [model.columnSort(baseGui.columns, "ready"), sharedColumnSort(baseShared.columns, "ready")],
    }

    // Assert
    assert.equal(
        sortParity.every((entry) => JSON.stringify(entry.gui) === JSON.stringify(entry.shared)),
        true,
    )
    assert.deepEqual(menuParity.labels[0], menuParity.labels[1])
    assert.deepEqual(menuParity.shorts[0], menuParity.shorts[1])
    assert.deepEqual(menuParity.directions[0], menuParity.directions[1])
    assert.deepEqual(menuParity.options[0], menuParity.options[1])
    assert.deepEqual(menuParity.allOptions[0], menuParity.allOptions[1])
    assert.deepEqual(menuParity.directionOptions[0], menuParity.directionOptions[1])
    assert.deepEqual(menuParity.glyphs[0], menuParity.glyphs[1])
    assert.equal(transitionParity.defaultState[0]?.ready?.key, transitionParity.defaultState[1]?.ready?.key)
    for (const [pairKey, pair] of Object.entries(transitionParity).filter(([key]) => key !== "defaultState")) {
        assert.deepEqual(pair[0], pair[1], pairKey)
    }
})
