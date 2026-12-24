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

type LayoutMode = { columnWidth: number; gap: number; width: number }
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

test("regression: board model keeps fixed-width columns for a horizontal column row", () => {
    // Arrange
    const state = boardState()
    const inputs: Array<{ width?: number; placement: "side" | "mobile" | "popup"; expectedWidth: number }> = [
        { width: 623, placement: "side", expectedWidth: 623 },
        { width: 360, placement: "side", expectedWidth: 360 },
        { width: undefined, placement: "side", expectedWidth: 0 },
        { width: 500, placement: "mobile", expectedWidth: 500 },
        { width: 623, placement: "popup", expectedWidth: 623 },
    ]

    // Act
    const layouts = inputs.map(
        ({ width, placement }) => regressionModel.boardModel({ ...state, width, placement }, 3).layout,
    )

    // Assert
    for (let index = 0; index < inputs.length; index += 1) {
        assert.equal(layouts[index].columnWidth, 230)
        assert.equal(layouts[index].gap, 8)
        assert.equal(layouts[index].width, inputs[index].expectedWidth)
    }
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
    assert.equal(projected.statusColor, "#61afef")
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
    assert.equal(columns.props.gap, 8)
    for (const id of ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled"]) {
        const column = findUiNode(node, `fleet-column-${id}`)
        assert.ok(column, `missing column ${id}`)
        assert.equal(column.props.w, 230)
        assert.equal(column.props.minW, 230)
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

test("regression: board view falls back to fixed columns when layout geometry is absent", () => {
    // Arrange
    const ui = createFakeUi()
    const fixture = createFakeView()
    const model = regressionModel.boardModel({ ...boardState(), width: 623, placement: "side" }, 3)
    const layoutless = { ...model, layout: undefined } as unknown as BoardModel

    // Act
    const node = viewModule.renderBoard(ui, fixture.view, layoutless, {} as BoardViewHandlers)

    // Assert
    assert.equal(findUiNode(node, "fleet-columns")?.props.gap, 8)
    assert.equal(findUiNode(node, "fleet-column-backlog")?.props.w, 230)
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
