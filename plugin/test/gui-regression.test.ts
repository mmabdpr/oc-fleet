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
    type TagFilters,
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
type MockupDesignTokens = {
    palette: {
        dark: Record<string, string>
        light: Record<string, string>
    }
    typography: {
        body: { size: number; lineHeight: number }
        header: { size: number; weight: number }
        detailTitle: { size: number; weight: number }
        columnTitle: { size: number; weight: number }
        cardTitle: { size: number; weight: number }
        meta: { size: number }
        sectionTitle: { size: number; weight: number }
    }
    spacing: Record<string, number>
    radius: Record<string, number>
    border: { hairline: number }
    column: { minWidth: number; gap: number; pad: number; compactPad: number }
}
type RegressionModelModule = BoardModelModule & {
    boardModel(state: BoardState, signalVersion: number): RegressionModel
    riskColor(risk?: string): string
    PANEL_DESIGN_TOKENS: MockupDesignTokens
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

test("mockup: board design tokens carry the dark and light palette, type scale, spacing, and radius", () => {
    // Arrange
    const tokens = regressionModel.PANEL_DESIGN_TOKENS

    // Act
    const contract = {
        dark: {
            bg: tokens.palette.dark.bg,
            panel: tokens.palette.dark.panel,
            raise: tokens.palette.dark.raise,
            text: tokens.palette.dark.text,
            textMuted: tokens.palette.dark.textMuted,
            textWeak: tokens.palette.dark.textWeak,
            run: tokens.palette.dark.run,
            review: tokens.palette.dark.review,
            danger: tokens.palette.dark.danger,
            success: tokens.palette.dark.success,
        },
        light: {
            bg: tokens.palette.light.bg,
            panel: tokens.palette.light.panel,
            raise: tokens.palette.light.raise,
            text: tokens.palette.light.text,
            textMuted: tokens.palette.light.textMuted,
            textWeak: tokens.palette.light.textWeak,
            run: tokens.palette.light.run,
            review: tokens.palette.light.review,
            danger: tokens.palette.light.danger,
            success: tokens.palette.light.success,
        },
        body: tokens.typography.body,
        header: tokens.typography.header,
        detailTitle: tokens.typography.detailTitle,
        cardTitle: tokens.typography.cardTitle,
        meta: tokens.typography.meta,
        spacing: tokens.spacing,
        radius: tokens.radius,
        hairline: tokens.border.hairline,
        column: tokens.column,
    }

    // Assert
    assert.deepEqual(contract, {
        dark: {
            bg: "#0c0c0c",
            panel: "#161616",
            raise: "#1d1d1d",
            text: "#ececec",
            textMuted: "#a3a3a3",
            textWeak: "#737373",
            run: "#d6a04c",
            review: "#829ff2",
            danger: "#e4716c",
            success: "#69b582",
        },
        light: {
            bg: "#e9e9e9",
            panel: "#fcfcfc",
            raise: "#f3f3f3",
            text: "#191919",
            textMuted: "#575757",
            textWeak: "#808080",
            run: "#9a6a12",
            review: "#3b5fc4",
            danger: "#b8433f",
            success: "#2f7d4a",
        },
        body: { size: 13, lineHeight: 1.45 },
        header: { size: 14, weight: 600 },
        detailTitle: { size: 17, weight: 600 },
        cardTitle: { size: 13, weight: 500 },
        meta: { size: 12 },
        spacing: { xs: 6, sm: 8, md: 10, lg: 12, xl: 16 },
        radius: { card: 8, control: 6, chip: 3 },
        hairline: 1,
        column: { minWidth: 272, gap: 12, pad: 16, compactPad: 12 },
    })
})

test("mockup: board view applies the mockup type hierarchy, spacing, and card surface", () => {
    // Arrange
    const ui = createFakeUi()
    const fixture = createFakeView()
    const status = {
        paused: false,
        counts: { ready: 1, doing: 1, review: 0, blocked: 0, done: 0 },
        wip: { load: 0, max_load: 2, mode: "auto" },
        needs_tick: true,
        plugin_version: "0.1.0",
        engine_version: "0.1.0",
        engine_protocol: 1,
    }
    const model = regressionModel.boardModel({ ...boardState({ status }), width: 623, placement: "side" }, 3)

    // Act
    const node = viewModule.renderBoard(ui, fixture.view, model, {} as BoardViewHandlers)

    // Assert
    assert.equal(findUiNode(node, "fleet-title")?.props.size, 14)
    assert.equal(findUiNode(node, "fleet-title")?.props.weight, 600)
    assert.equal(findUiNode(node, "fleet-directory")?.props.size, 12)
    assert.equal(findUiNode(node, "fleet-counts")?.props.size, 12)
    assert.equal(findUiNode(node, "fleet-actions")?.props.gap, 3)
    assert.equal(findUiNode(node, "fleet-diagnostics")?.props.gap, 8)
    assert.equal(findUiNode(node, "fleet-load")?.props.size, 12)
    assert.equal(findUiNode(node, "fleet-tick-line")?.props.size, 12)
    assert.equal(findUiNode(node, "fleet-column-header-ready")?.props.gap, 6)
    assert.equal(findUiNode(node, "fleet-column-cards-ready")?.props.gap, 6)
    assert.equal(findUiNode(node, "fleet-column-cards-ready")?.props.pad, 6)
    assert.equal(findUiNode(node, "fleet-column-ready")?.props.gap, 6)
    const card = findUiNode(node, "fleet-card-T-0001")
    assert.equal(card?.props.gap, 6)
    assert.equal(card?.props.pad, 10)
    assert.equal(card?.props.border, "border-weak")
    assert.equal(card?.props.radius, 8)
    assert.equal(findUiNode(node, "fleet-card-title-T-0001")?.props.size, 13)
    assert.equal(findUiNode(node, "fleet-card-title-T-0001")?.props.weight, 500)
    assert.equal(findUiNode(node, "fleet-card-id-T-0001")?.props.size, 12)
    assert.equal(findUiNode(node, "fleet-card-top-T-0001")?.props.gap, 8)
})

test("regression: board model restores the four semantic risk tones", () => {
    // Arrange
    const risks = ["risky", "standard", "trivial", "high"]

    // Act
    const colors = risks.map((risk) => regressionModel.riskColor(risk))

    // Assert
    assert.deepEqual(colors, [
        "var(--text-danger, #e4716c)",
        "var(--text-link, #829ff2)",
        "var(--text-success, #69b582)",
        "var(--text-weak, #737373)",
    ])
})

test("regression: task detail model exposes semantic risk and status colors", () => {
    // Arrange
    const detail = { ...modelModule.EMPTY_DETAIL, id: "T-0002", task: standardTask, history: [] }

    // Act
    const projected = regressionModel.detailModel(detail, [richTask, standardTask])

    // Assert
    assert.ok(projected)
    assert.equal(projected.riskColor, "var(--text-link, #829ff2)")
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

test("regression: board model keeps the seven board lanes in display order", () => {
    // Arrange
    const columns = modelModule.BOARD_COLUMNS

    // Act
    const ids = columns.map((column) => column.id)
    const doing = columns.find((column) => column.id === "doing")

    // Assert
    assert.deepEqual(ids, ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled"])
    assert.equal(doing?.title, "In progress")
})

function taggedCard(id: string, status: string, tags?: string[]): BoardTask {
    return {
        id,
        title: `Task ${id}`,
        status,
        priority: 1,
        size: "S",
        risk: "standard",
        updated_at: "2026-01-01T00:00:00Z",
        ...(tags ? { tags } : {}),
    }
}

const taggedTasks = [
    taggedCard("T-1", "ready", ["gui", "Bug"]),
    taggedCard("T-2", "ready", ["gui"]),
    taggedCard("T-3", "ready"),
    taggedCard("T-4", "doing", ["gui", "bug"]),
]

const tagFilterCases: Array<{
    name: string
    column: string
    query: string
    filters: TagFilters
    ids: string[]
}> = [
    {
        name: "no filter keeps every card in the column",
        column: "ready",
        query: "",
        filters: modelModule.NO_TAG_FILTERS,
        ids: ["T-1", "T-2", "T-3"],
    },
    {
        name: "board-wide tag filters every column",
        column: "ready",
        query: "",
        filters: { board: ["gui"], lanes: {} },
        ids: ["T-1", "T-2"],
    },
    {
        name: "board-wide tags combine with AND",
        column: "ready",
        query: "",
        filters: { board: ["gui", "bug"], lanes: {} },
        ids: ["T-1"],
    },
    {
        name: "tags compare case-insensitively",
        column: "doing",
        query: "",
        filters: { board: ["BUG"], lanes: {} },
        ids: ["T-4"],
    },
    {
        name: "column tags apply only to their column",
        column: "ready",
        query: "",
        filters: { board: [], lanes: { doing: ["bug"] } },
        ids: ["T-1", "T-2", "T-3"],
    },
    {
        name: "board and column tags combine with AND",
        column: "ready",
        query: "",
        filters: { board: ["gui"], lanes: { ready: ["bug"] } },
        ids: ["T-1"],
    },
    {
        name: "search text still applies",
        column: "ready",
        query: "T-2",
        filters: { board: ["gui"], lanes: {} },
        ids: ["T-2"],
    },
    {
        name: "an unmatched tag yields an empty column",
        column: "ready",
        query: "",
        filters: { board: ["nope"], lanes: {} },
        ids: [],
    },
]

for (const item of tagFilterCases) {
    test(`regression: tag filter ${item.name}`, () => {
        // Arrange
        const input = taggedTasks
        const filters = item.filters

        // Act
        const shown = modelModule.columnTasksFor(input, item.column, item.query, filters)

        // Assert
        assert.deepEqual(
            shown.map((task) => task.id),
            item.ids,
        )
    })
}

test("regression: tag filter returns a new list and leaves the input tasks unchanged", () => {
    // Arrange
    const input = taggedTasks.map((task) => ({ ...task }))
    const snapshot = JSON.stringify(input)

    // Act
    const result = modelModule.columnTasksFor(input, "ready", "", modelModule.NO_TAG_FILTERS)

    // Assert
    assert.notEqual(result, input)
    assert.equal(JSON.stringify(input), snapshot)
})

test("regression: filtering a column then sorting keeps exactly the matching set", () => {
    // Arrange
    const input = [taggedCard("T-2", "ready", ["gui"]), taggedCard("T-1", "ready", ["gui"]), taggedCard("T-3", "ready")]

    // Act
    const sorted = modelModule
        .columnTasksFor(input, "ready", "", { board: ["gui"], lanes: {} })
        .sort((left, right) => left.id.localeCompare(right.id))

    // Assert
    assert.deepEqual(
        sorted.map((task) => task.id),
        ["T-1", "T-2"],
    )
})

test("regression: a column filter ignores tags set for other columns", () => {
    // Arrange
    const filters = { board: [], lanes: { doing: ["nope"] } }

    // Act
    const ready = modelModule.columnTasksFor(taggedTasks, "ready", "", filters)

    // Assert
    assert.equal(ready.length, 3)
})

test("regression: a column filter applies only to its own column", () => {
    // Arrange
    const filters = { board: [], lanes: { doing: ["nope"] } }

    // Act
    const doing = modelModule.columnTasksFor(taggedTasks, "doing", "", filters)

    // Assert
    assert.equal(doing.length, 0)
})

// State-based regression: long tag lists collapse into one bounded row so
// narrow layouts keep card height stable.
test("regression: long tag lists collapse to one bounded row", () => {
    // Arrange
    const task = taggedCard("T-1", "ready", ["gui", "alpha", "beta", "gamma", "delta", "epsilon", "zeta"])

    // Act
    const line = modelModule.cardTagLine(task)

    // Assert
    assert.ok(line.length <= modelModule.CARD_TAG_WIDTH)
    assert.match(line, / \+[0-9]+$/)
})

test("regression: card tag line renders nothing for an untagged card", () => {
    // Arrange
    const untagged = taggedCard("T-8", "ready")

    // Act
    const line = modelModule.cardTagLine(untagged)

    // Assert
    assert.equal(line, "")
})

test("regression: card tag line renders one chip for a single tag", () => {
    // Arrange
    const single = taggedCard("T-7", "ready", ["gui"])

    // Act
    const line = modelModule.cardTagLine(single)

    // Assert
    assert.equal(line, "#gui")
})

test("regression: board tag button label is bare without board filters", () => {
    // Arrange
    const filters = modelModule.NO_TAG_FILTERS

    // Act
    const label = modelModule.boardTagButtonLabel(filters)

    // Assert
    assert.equal(label, "Tags")
})

test("regression: board tag button label names the active board filter", () => {
    // Arrange
    const filters = { board: ["gui"], lanes: { ready: ["bug", "x"] } }

    // Act
    const label = modelModule.boardTagButtonLabel(filters)

    // Assert
    assert.equal(label, "Tags: #gui")
})

test("regression: column tag button label counts the active tags for its column", () => {
    // Arrange
    const filters = { board: ["gui"], lanes: { ready: ["bug", "x"] } }

    // Act
    const label = modelModule.columnTagButtonLabel(filters, "ready")

    // Assert
    assert.equal(label, "#2")
})

test("regression: column tag button label is bare for an unfiltered column", () => {
    // Arrange
    const filters = { board: ["gui"], lanes: { ready: ["bug", "x"] } }

    // Act
    const label = modelModule.columnTagButtonLabel(filters, "doing")

    // Assert
    assert.equal(label, "#")
})

test("regression: withBoardTagInput replaces board tags and keeps column filters", () => {
    // Arrange
    const start = { board: ["gui"], lanes: { ready: ["bug"] } }

    // Act
    const board = modelModule.withBoardTagInput(start, "#A, b")

    // Assert
    assert.deepEqual(board, { board: ["a", "b"], lanes: { ready: ["bug"] } })
})

test("regression: withColumnTagInput clears one column without touching board or other columns", () => {
    // Arrange
    const start = { board: ["gui"], lanes: { ready: ["bug"] } }

    // Act
    const column = modelModule.withColumnTagInput(start, "ready", "")

    // Assert
    assert.deepEqual(column, { board: ["gui"], lanes: {} })
})
