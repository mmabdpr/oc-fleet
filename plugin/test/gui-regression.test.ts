import { readFileSync } from "node:fs"
import assert from "node:assert/strict"
import test from "node:test"
import {
    createFakeTask,
    createFakeUi,
    createFakeView,
    createPsychoscriptHostFixture,
    findUiNode,
    loadPsychoscript,
    psychoscriptPath,
    type BoardModel,
    type BoardModelModule,
    type BoardState,
    type BoardTask,
    type BoardViewHandlers,
    type BoardViewModule,
    type HostModule,
} from "./support/psychoscript.ts"

// Regression coverage for the three reported Psychoscript GUI regressions:
// fixed-width side-by-side columns in a horizontal scroller, task detail as a
// separate host dialog overlay, and the semantic risk/status color palette.
// The model assertions are state-based unit tests; the view and host cases are
// contract tests over the owned @opencode/ui node and host service boundaries.

const modelModule = loadPsychoscript<BoardModelModule>(psychoscriptPath("board-model.js"))
const viewModule = loadPsychoscript<BoardViewModule>(psychoscriptPath("view.js"))
const hostModule = loadPsychoscript<HostModule>(psychoscriptPath("host.js"))

type LayoutMode = { columnWidth: number | string; gap: number; width: number; visibleColumns: number }
type RegressionModel = {
    layout: LayoutMode
    version: string
    detail: { riskColor: string; statusColor?: string } | null
}
type RegressionModelModule = BoardModelModule & {
    boardModel(state: BoardState, signalVersion: number): RegressionModel
    riskColor(risk?: string): string
    detailModel(
        detail: BoardState["detail"],
        tasks: BoardTask[],
    ): {
        riskColor: string
        statusColor?: string
    }
}

const regressionModel = loadPsychoscript<RegressionModelModule>(psychoscriptPath("board-model.js"))

const richTask: BoardTask = {
    id: "T-0001",
    title: "Ready task",
    status: "ready",
    priority: 2,
    size: "M",
    risk: "risky",
}

const standardTask: BoardTask = {
    id: "T-0002",
    title: "Standard task",
    status: "doing",
    priority: 1,
    size: "S",
    risk: "standard",
}

function boardState(overrides: Partial<BoardState> = {}): BoardState {
    return {
        ...modelModule.initialBoardState(),
        version: 5,
        phase: "ready",
        directory: "/repo",
        initialized: true,
        loaded: true,
        sessionId: "ses_child",
        tasks: [richTask, standardTask],
        detail: { ...modelModule.EMPTY_DETAIL, history: [] },
        rules: { open: false, rules: [], loading: false, error: "" },
        ...overrides,
    }
}

test("regression: board model fits two whole columns at the 623px side width", () => {
    // Arrange
    const state = boardState()

    // Act
    const projected = regressionModel.boardModel({ ...state, width: 623, placement: "side" }, 3)

    // Assert
    assert.deepEqual(projected.layout, { columnWidth: 289, gap: 12, width: 623, visibleColumns: 2 })
})

test("regression: board model fits one whole column at the 360px side width", () => {
    // Arrange
    const state = boardState()

    // Act
    const projected = regressionModel.boardModel({ ...state, width: 360, placement: "side" }, 3)

    // Assert
    assert.deepEqual(projected.layout, { columnWidth: 336, gap: 12, width: 360, visibleColumns: 1 })
})

test("regression: board model uses one full-width column when the side width is absent", () => {
    // Arrange
    const state = boardState()

    // Act
    const projected = regressionModel.boardModel({ ...state, width: undefined, placement: "side" }, 3)

    // Assert
    assert.deepEqual(projected.layout, { columnWidth: "full", gap: 12, width: 0, visibleColumns: 1 })
})

test("regression: board model fits one whole column at the 500px mobile width", () => {
    // Arrange
    const state = boardState()

    // Act
    const projected = regressionModel.boardModel({ ...state, width: 500, placement: "mobile" }, 3)

    // Assert
    assert.deepEqual(projected.layout, { columnWidth: 476, gap: 12, width: 500, visibleColumns: 1 })
})

test("regression: board model uses one full-width column when the popup width is absent", () => {
    // Arrange
    const state = boardState()

    // Act
    const projected = regressionModel.boardModel({ ...state, width: undefined, placement: "popup" }, 3)

    // Assert
    assert.deepEqual(projected.layout, { columnWidth: "full", gap: 12, width: 0, visibleColumns: 1 })
})

test("regression: board model restores the four semantic risk tones", () => {
    // Arrange
    const risks = ["risky", "standard", "trivial", "high"]

    // Act
    const colors = risks.map((risk) => regressionModel.riskColor(risk))

    // Assert
    assert.deepEqual(colors, [
        "var(--text-danger, #e06c75)",
        "var(--text-link, #4da3ff)",
        "var(--text-success, #98c379)",
        "var(--text-weak, #888)",
    ])
})

test("regression: task detail model exposes semantic risk and status colors", () => {
    // Arrange
    const detail = { ...modelModule.EMPTY_DETAIL, id: "T-0002", task: standardTask, history: [] }

    // Act
    const projected = regressionModel.detailModel(detail, [richTask, standardTask])

    // Assert
    assert.ok(projected)
    assert.equal(projected.riskColor, "var(--text-link, #4da3ff)")
    assert.equal(projected.statusColor, "status-info")
})

test("regression: board view renders side-by-side columns in a horizontal scroller", () => {
    // Arrange
    const ui = createFakeUi()
    const fixture = createFakeView()
    const model = regressionModel.boardModel({ ...boardState(), width: 623, placement: "side" }, 3)
    const handlers = {} as BoardViewHandlers

    // Act
    const node = viewModule.renderBoard(ui, fixture.view, model, handlers)

    // Assert
    const columns = findUiNode(node, "fleet-columns")
    assert.ok(columns)
    assert.equal(columns.props.scrollX, true)
    assert.notEqual(columns.props.wrap, true)
    assert.equal(columns.props.gap, 12)
    for (const id of ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled"]) {
        const column = findUiNode(node, `fleet-column-${id}`)
        assert.ok(column, `missing column ${id}`)
        assert.equal(column.props.w, 289)
        assert.equal(column.props.minW, 289)
        assert.equal(column.props.shrink, false)
    }
})

test("regression: board row scrolls horizontally only and each column list scrolls its own cards", () => {
    // Arrange
    const ui = createFakeUi()
    const fixture = createFakeView()
    const model = regressionModel.boardModel({ ...boardState(), width: 623, placement: "side" }, 3)

    // Act
    const node = viewModule.renderBoard(ui, fixture.view, model, {} as BoardViewHandlers)

    // Assert
    const columns = findUiNode(node, "fleet-columns")
    assert.equal(columns?.props.scrollX, true)
    assert.equal(columns?.props.scrollY, undefined)
    assert.equal(columns?.props.h, "full")
    assert.equal(columns?.props.minH, 0)
    for (const id of ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled"]) {
        const column = findUiNode(node, `fleet-column-${id}`)
        assert.equal(column?.props.h, "full")
        assert.equal(column?.props.minH, 0)
        assert.equal(column?.props.scrollY, undefined)
        const list = findUiNode(node, `fleet-column-cards-${id}`)
        assert.equal(list?.props.scrollY, true)
        assert.equal(list?.props.minH, 0)
        assert.equal(list?.props.w, "full")
        assert.ok(findUiNode(column, `fleet-column-header-${id}`))
        assert.equal(findUiNode(list, `fleet-column-header-${id}`), undefined)
    }
})

test("regression: board view falls back to one full-width column when layout geometry is absent", () => {
    // Arrange
    const ui = createFakeUi()
    const fixture = createFakeView()
    const model = regressionModel.boardModel({ ...boardState(), width: 623, placement: "side" }, 3)
    const layoutless = { ...model, layout: undefined } as unknown as BoardModel

    // Act
    const node = viewModule.renderBoard(ui, fixture.view, layoutless, {} as BoardViewHandlers)

    // Assert
    assert.equal(findUiNode(node, "fleet-columns")?.props.gap, 12)
    for (const id of ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled"]) {
        const column = findUiNode(node, `fleet-column-${id}`)
        assert.equal(column?.props.w, "full")
        assert.equal(column?.props.minW, 0)
        assert.equal(column?.props.shrink, false)
    }
    assert.equal(findUiNode(node, "fleet-scroll-cue")?.text, "Scroll sideways for more columns")
    assert.equal(findUiNode(findUiNode(node, "fleet-columns"), "fleet-scroll-cue"), undefined)
})

test("regression: board rendering keeps task detail out of the board region", () => {
    // Arrange
    const ui = createFakeUi()
    const boardFixture = createFakeView()
    const state = boardState({
        detail: {
            id: "T-0001",
            task: richTask,
            history: [],
            loading: false,
            error: "",
        },
    })
    const model = regressionModel.boardModel(state, 3)
    const handlers = {} as BoardViewHandlers

    // Act
    const board = viewModule.renderBoard(ui, boardFixture.view, model, handlers)

    // Assert
    assert.ok(findUiNode(board, "fleet-columns"))
    assert.equal(findUiNode(board, "fleet-detail"), undefined)
})

test("regression: task detail rendering produces a separate overlay without board columns", () => {
    // Arrange
    const ui = createFakeUi()
    const detailFixture = createFakeView()
    const state = boardState({
        detail: {
            id: "T-0001",
            task: richTask,
            history: [],
            loading: false,
            error: "",
        },
    })
    const model = regressionModel.boardModel(state, 3)
    const handlers = {} as BoardViewHandlers

    // Act
    const detail = viewModule.renderTaskDetail(ui, detailFixture.view, model, handlers)

    // Assert
    assert.ok(findUiNode(detail, "fleet-detail"))
    assert.equal(findUiNode(detail, "fleet-columns"), undefined)
})

test("regression: task detail keeps its header pinned outside the scrolling body", () => {
    // Arrange
    const ui = createFakeUi()
    const fixture = createFakeView()
    const state = boardState({
        detail: { id: "T-0001", task: richTask, history: [], loading: false, error: "" },
    })
    const model = regressionModel.boardModel(state, 3)

    // Act
    const detail = viewModule.renderTaskDetail(ui, fixture.view, model, {} as BoardViewHandlers)

    // Assert
    const body = findUiNode(detail, "fleet-detail-body")
    assert.ok(body)
    assert.equal(findUiNode(body, "fleet-detail-header"), undefined)
    assert.ok(findUiNode(body, "fleet-detail-status") ?? findUiNode(body, "fleet-detail-line-description-0"))
    assert.ok(findUiNode(detail, "fleet-detail-header"))
})

test("regression: host adapter opens an owned task detail dialog", () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const ui = createFakeUi()
    const host = hostModule.createPsychoscriptHost(fixture.ctx, ui, createFakeTask().task)

    // Act
    host.taskDialog.open({ sessionId: "ses_child", directory: "/repo" })

    // Assert
    assert.equal(hostModule.TASK_DIALOG_ID, "task")
    assert.deepEqual(fixture.dialogCalls, [
        { kind: "open", id: "task", data: { sessionId: "ses_child", directory: "/repo" } },
    ])
})

test("regression: host adapter closes an owned task detail dialog", () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const ui = createFakeUi()
    const host = hostModule.createPsychoscriptHost(fixture.ctx, ui, createFakeTask().task)
    host.taskDialog.open({ sessionId: "ses_child", directory: "/repo" })
    fixture.dialogCalls.length = 0

    // Act
    host.taskDialog.close()

    // Assert
    assert.deepEqual(fixture.dialogCalls, [{ kind: "close" }])
})

test("regression: host adapter renders task detail through the view adapter", () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const ui = createFakeUi()
    const host = hostModule.createPsychoscriptHost(fixture.ctx, ui, createFakeTask().task)
    const state = boardState({
        detail: {
            id: "T-0001",
            task: richTask,
            history: [],
            loading: false,
            error: "",
        },
    })
    const model = regressionModel.boardModel(state, 3)
    const viewFixture = createFakeView()

    // Act
    const detail = host.renderTaskDetail(viewFixture.view, model, {} as BoardViewHandlers)

    // Assert
    assert.ok(findUiNode(detail, "fleet-detail"))
})

// Dialog scrolling: every dialog page is built through the shared dialog body,
// a single focusable vertical scroller. Collaboration tests over the owned
// view adapter with a recording ui fake.

type UiNodeLike = ReturnType<typeof createFakeUi>["col"] extends (...args: never[]) => infer R ? R : never
type TextDialogView = {
    renderTextDialog(
        ui: ReturnType<typeof createFakeUi>,
        view: ReturnType<typeof createFakeView>["view"],
        data: { title?: string; body?: string },
        handlers: { close: () => void },
    ): UiNodeLike | null
}
const textView = viewModule as unknown as TextDialogView

function scrollers(node: UiNodeLike | null | undefined): UiNodeLike[] {
    if (!node) return []
    const own = node.props.scrollY === true ? [node] : []
    return [...own, ...(node.children ?? []).flatMap((child) => scrollers(child))]
}

function descendantScrollers(node: UiNodeLike): UiNodeLike[] {
    return (node.children ?? []).flatMap((child) => scrollers(child))
}

test("dialog scrolling: the task detail body is focusable so the keyboard scrolls it", () => {
    // Arrange
    const ui = createFakeUi()
    const fixture = createFakeView()
    const state = boardState({ detail: { id: "T-0001", task: richTask, history: [], loading: false, error: "" } })
    const model = regressionModel.boardModel(state, 3)

    // Act
    const detail = viewModule.renderTaskDetail(ui, fixture.view, model, {} as BoardViewHandlers)

    // Assert
    assert.equal(findUiNode(detail, "fleet-detail-body")?.props.focusable, true)
})

test("dialog scrolling: the board panel is focusable so the keyboard scrolls it", () => {
    // Arrange
    const ui = createFakeUi()
    const fixture = createFakeView()
    const model = regressionModel.boardModel(boardState(), 3)

    // Act
    const board = viewModule.renderBoard(ui, fixture.view, model, {} as BoardViewHandlers)

    // Assert
    assert.equal(findUiNode(board, "fleet-panel")?.props.focusable, true)
})

test("dialog scrolling: a long text page keeps its title and close action outside one scroller", () => {
    // Arrange
    const ui = createFakeUi()
    const fixture = createFakeView()
    const body = Array.from({ length: 120 }, (_, index) => `line ${index}`).join("\n")

    // Act
    const page = textView.renderTextDialog(ui, fixture.view, { title: "Sync plan", body }, { close: () => {} })

    // Assert
    assert.ok(page)
    const pageScrollers = scrollers(page)
    assert.equal(pageScrollers.length, 1)
    assert.equal(pageScrollers[0]?.props.clip, true)
    assert.equal(pageScrollers[0]?.props.focusable, true)
    assert.equal(descendantScrollers(pageScrollers[0]).length, 0)
    assert.equal(findUiNode(pageScrollers[0], "fleet-text-title"), undefined)
    assert.equal(findUiNode(pageScrollers[0], "fleet-text-close"), undefined)
    assert.ok(findUiNode(page, "fleet-text-title"))
    assert.ok(findUiNode(page, "fleet-text-close"))
    assert.ok(findUiNode(pageScrollers[0], "fleet-text-line-119"))
})

test("dialog scrolling: closing a text page runs the close handler", () => {
    // Arrange
    const ui = createFakeUi()
    const fixture = createFakeView()
    let closed = 0
    const page = textView.renderTextDialog(ui, fixture.view, { title: "T", body: "b" }, { close: () => (closed += 1) })
    const close = findUiNode(page, "fleet-text-close")

    // Act
    ;(close?.props.onPress as (() => void) | undefined)?.()

    // Assert
    assert.equal(closed, 1)
})

test("dialog scrolling: a text page without a title or body still renders", () => {
    // Arrange
    const ui = createFakeUi()
    const fixture = createFakeView()

    // Act
    const page = textView.renderTextDialog(ui, fixture.view, {}, { close: () => {} })

    // Assert
    assert.equal(scrollers(page).length, 1)
})

test("dialog scrolling guardrail: every exported page renderer is built through the shared body", () => {
    // Arrange
    const ui = createFakeUi()
    const fixture = createFakeView()
    const detailState = boardState({ detail: { id: "T-0001", task: richTask, history: [], loading: false, error: "" } })
    const pages: Record<string, () => UiNodeLike | null> = {
        renderBoard: () =>
            viewModule.renderBoard(
                ui,
                fixture.view,
                regressionModel.boardModel(boardState(), 3),
                {} as BoardViewHandlers,
            ),
        renderTaskDetail: () =>
            viewModule.renderTaskDetail(
                ui,
                fixture.view,
                regressionModel.boardModel(detailState, 3),
                {} as BoardViewHandlers,
            ),
        renderTextDialog: () =>
            textView.renderTextDialog(ui, fixture.view, { title: "T", body: "b" }, { close: () => {} }),
    }

    // Act
    const rendered = Object.fromEntries(Object.entries(pages).map(([name, render]) => [name, render()]))
    const exported = Object.keys(viewModule).sort()

    // Assert
    assert.deepEqual(exported, Object.keys(pages).sort())
    for (const name of exported) {
        const roots = scrollers(rendered[name])
        assert.ok(
            roots.some((node) => node.props.clip === true && node.props.focusable === true),
            `${name} must render a clipped, focusable scroller`,
        )
    }
})

test("dialog scrolling: closing a long alert page restores the previous dialog", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const host = hostModule.createPsychoscriptHost(fixture.ctx, createFakeUi(), createFakeTask().task)
    host.taskDialog.open({ sessionId: "ses_child", directory: "/repo" })
    fixture.dialogCalls.length = 0
    const body = Array.from({ length: 40 }, (_, index) => `line ${index}`).join("\n")
    const pending = (host.dialogs as { alert(o: { title: string; body: string }): Promise<void> }).alert({
        title: "Sync plan",
        body,
    })

    // Act
    ;(host as unknown as { textDialog: { close(): void } }).textDialog.close()
    await pending

    // Assert
    assert.deepEqual(fixture.dialogCalls, [
        { kind: "open", id: "text", data: { title: "Sync plan", body } },
        { kind: "open", id: "task", data: { sessionId: "ses_child", directory: "/repo" } },
    ])
})

test("dialog scrolling: a long alert with no dialog open closes the text page and resolves", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const host = hostModule.createPsychoscriptHost(fixture.ctx, createFakeUi(), createFakeTask().task)
    const body = "x".repeat(2000)
    const pending = host.dialogs.alert({ title: "Context", body })

    // Act
    ;(host as unknown as { textDialog: { close(): void } }).textDialog.close()
    await pending

    // Assert
    assert.deepEqual(
        fixture.dialogCalls.map((call) => call.kind),
        ["open", "close"],
    )
})

test("dialog scrolling: a host dismissal of the text page resolves the alert without closing again", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const host = hostModule.createPsychoscriptHost(fixture.ctx, createFakeUi(), createFakeTask().task)
    const pending = host.dialogs.alert({ title: "Context", body: "x".repeat(2000) })

    // Act
    ;(host as unknown as { textDialog: { dismiss(): void } }).textDialog.dismiss()
    await pending

    // Assert
    assert.deepEqual(
        fixture.dialogCalls.map((call) => call.kind),
        ["open"],
    )
})

test("dialog scrolling: a second long alert settles the first before it opens", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const host = hostModule.createPsychoscriptHost(fixture.ctx, createFakeUi(), createFakeTask().task)
    const first = host.dialogs.alert({ title: "First", body: "x".repeat(2000) })

    // Act
    const second = host.dialogs.alert({ title: "Second", body: "y".repeat(2000) })
    await first

    // Assert
    assert.ok(second instanceof Promise)
    assert.deepEqual(
        fixture.dialogCalls.map((call) =>
            call.kind === "open" ? `open:${(call.data as { title: string }).title}` : call.kind,
        ),
        ["open:First", "open:Second"],
    )
})

test("dialog scrolling: closing with no text page open does nothing", () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const host = hostModule.createPsychoscriptHost(fixture.ctx, createFakeUi(), createFakeTask().task)
    const text = (host as unknown as { textDialog: { close(): void } }).textDialog

    // Act
    text.close()

    // Assert
    assert.deepEqual(fixture.dialogCalls, [])
})

test("dialog scrolling: dismissing with no text page open does nothing", () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const host = hostModule.createPsychoscriptHost(fixture.ctx, createFakeUi(), createFakeTask().task)
    const text = (host as unknown as { textDialog: { dismiss(): void } }).textDialog

    // Act
    text.dismiss()

    // Assert
    assert.deepEqual(fixture.dialogCalls, [])
})

test("dialog scrolling: a short alert with body still uses the host alert", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const host = hostModule.createPsychoscriptHost(fixture.ctx, createFakeUi(), createFakeTask().task)

    // Act
    await host.dialogs.alert({ title: "Not due", body: "Not due" })

    // Assert
    assert.deepEqual(
        fixture.dialogCalls.map((call) => call.kind),
        ["alert"],
    )
})

test("dialog scrolling: a short alert without body still uses the host alert", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const host = hostModule.createPsychoscriptHost(fixture.ctx, createFakeUi(), createFakeTask().task)

    // Act
    await host.dialogs.alert({ title: "No body" })

    // Assert
    assert.deepEqual(
        fixture.dialogCalls.map((call) => call.kind),
        ["alert"],
    )
})

// Documentation contract: the public scrolling audit must list every dialog
// page kind the plugin opens, so a new page cannot ship undocumented.
test("the dialog scrolling audit table lists every dialog page", () => {
    // Arrange
    const docPath = new URL("../../docs/dialog-scrolling.md", import.meta.url)
    const pages = [
        "Board (side panel)",
        "Board popup",
        "Board in the Inbox",
        "Task detail",
        "Text page",
        "Prompt",
        "Select",
        "Confirm",
        "Alert (short text)",
    ]

    // Act
    const rows = readFileSync(docPath, "utf8")
        .split("\n")
        .filter((line) => line.startsWith("| "))

    // Assert
    for (const page of pages) {
        const row = rows.find((line) => line.startsWith(`| ${page}`))
        assert.ok(row, `audit table is missing the ${page} page`)
        assert.equal(row.split("|").length - 2, 4, `${page} needs owner, wheel result and key result`)
    }
})

test("dialog scrolling: a host dismissal of the text page reopens the dialog it replaced", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const host = hostModule.createPsychoscriptHost(fixture.ctx, createFakeUi(), createFakeTask().task)
    host.taskDialog.open({ sessionId: "ses_main", directory: "/repo" })
    const pending = host.dialogs.alert({ title: "Context", body: "x".repeat(2000) })

    // Act
    ;(host as unknown as { textDialog: { dismiss(): void } }).textDialog.dismiss()
    await pending

    // Assert
    assert.deepEqual(
        fixture.dialogCalls.map((call) => `${call.kind}:${call.id}`),
        ["open:task", "open:text", "open:task"],
    )
})

// State-based regression: the tag filter must hide non-matching cards in every
// layout (sidebar, popup, Inbox), because all layouts share one board component.
test("regression: tag filter hides non-matching cards", async () => {
    // Arrange
    const { columnTasksFor } = await import("../src/gui-board.ts")
    const base = {
        size: "S",
        risk: "standard",
        priority: 1,
        approvals: 0,
        review_count: 0,
        deps: [],
        lease_expired: false,
        updated_at: "x",
    }
    const tasks = [
        { ...base, id: "T-1", title: "a", status: "ready", tags: ["gui"] },
        { ...base, id: "T-2", title: "b", status: "ready" },
    ]

    // Act
    const shown = columnTasksFor(tasks, "ready", "", { board: ["gui"], lanes: {} })

    // Assert
    assert.deepEqual(
        shown.map((task) => task.id),
        ["T-1"],
    )
})

// State-based regression: long tag lists collapse into one bounded row so
// narrow layouts keep card height stable.
test("regression: long tag lists collapse to one bounded row", async () => {
    // Arrange
    const { cardTagLine, CARD_TAG_WIDTH } = await import("../src/gui-board.ts")
    const task = {
        size: "S",
        risk: "standard",
        priority: 1,
        approvals: 0,
        review_count: 0,
        deps: [],
        lease_expired: false,
        updated_at: "x",
        id: "T-1",
        title: "a",
        status: "ready",
        tags: ["gui", "alpha", "beta", "gamma", "delta", "epsilon", "zeta"],
    }

    // Act
    const line = cardTagLine(task)

    // Assert
    assert.ok(line.length <= CARD_TAG_WIDTH)
    assert.match(line, / \+[0-9]+$/)
})
