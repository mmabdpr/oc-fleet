import assert from "node:assert/strict"
import test from "node:test"
import { defineBoardUiContracts } from "./contracts/board-ui.ts"
import {
    BoardUiNodeUnavailableError,
    createFakeTask,
    createFakeUi,
    createFakeView,
    createPsychoscriptHostFixture,
    findUiNode,
    loadPsychoscript,
    psychoscriptPath,
    type BoardModel,
    type BoardModelModule,
    type BoardViewHandlers,
    type BoardViewModule,
    type HostModule,
} from "./support/psychoscript.ts"

// Boundary kind (R-0003): contract tests for the @opencode/ui adapter
// boundary. The shared suite runs semantic node and event cases against the
// owned view module and the real host adapter. The failure-double cases pin
// that UI node failures surface unchanged through both paths.

defineBoardUiContracts()

const modelModule = loadPsychoscript<BoardModelModule>(psychoscriptPath("board-model.js"))
const viewModule = loadPsychoscript<BoardViewModule>(psychoscriptPath("view.js"))
const hostModule = loadPsychoscript<HostModule>(psychoscriptPath("host.js"))

function emptyHandlers(): BoardViewHandlers {
    const noop = () => {}
    return {
        refresh: noop,
        tick: noop,
        pause: noop,
        resume: noop,
        restartLoop: noop,
        add: noop,
        search: noop,
        clearFilter: noop,
        chooseBoardTags: noop,
        chooseColumnTags: noop,
        toggleSync: noop,
        chooseSort: noop,
        flipSort: noop,
        switchView: noop,
        openTask: noop,
        openLinkedTask: noop,
        taskActions: noop,
        fleetActions: noop,
        openRules: noop,
        closeRules: noop,
        refreshRules: noop,
        closeGlossary: noop,
        refreshGlossary: noop,
        addRule: noop,
        updateRule: noop,
        archiveRule: noop,
        reviewRules: noop,
        closeDetail: noop,
        refreshDetail: noop,
        addAttachment: noop,
        openAttachment: noop,
        removeAttachment: noop,
        backDetail: noop,
        jumpDetail: noop,
        openLoop: noop,
        openOrchestrator: noop,
    }
}

function modelWithTasks(): BoardModel {
    const base = modelModule.initialBoardState()
    return modelModule.boardModel(
        {
            ...base,
            version: 1,
            phase: "ready",
            directory: "/repo",
            initialized: true,
            loaded: true,
            tasks: [
                {
                    id: "T-0001",
                    title: "Ready",
                    status: "ready",
                    priority: 2,
                    size: "S",
                    risk: "standard",
                },
            ],
        },
        0,
    )
}

function failingUi(): ReturnType<typeof createFakeUi> {
    return {
        ...createFakeUi(),
        button() {
            throw new BoardUiNodeUnavailableError("@opencode/ui button node unavailable")
        },
    }
}

test("@opencode/ui node failures surface unchanged through the view adapter boundary", () => {
    // Arrange
    const view = createFakeView().view
    const model = modelWithTasks()
    const handlers = emptyHandlers()

    // Act
    let failure: unknown
    try {
        viewModule.createView(modelModule.PANEL_DESIGN_TOKENS).renderBoard(failingUi(), view, model, handlers)
    } catch (error) {
        failure = error
    }

    // Assert
    assert.ok(failure instanceof BoardUiNodeUnavailableError)
    assert.equal(failure.message, "@opencode/ui button node unavailable")
})

test("@opencode/ui node failures surface unchanged through the host adapter boundary", () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const host = hostModule.createPsychoscriptHost(
        fixture.ctx,
        failingUi(),
        createFakeTask().task,
        modelModule.PANEL_DESIGN_TOKENS,
    )
    const view = createFakeView().view
    const model = modelWithTasks()
    const handlers = emptyHandlers()

    // Act
    let failure: unknown
    try {
        host.renderBoard(view, model, handlers)
    } catch (error) {
        failure = error
    }

    // Assert
    assert.ok(failure instanceof BoardUiNodeUnavailableError)
    assert.equal(failure.message, "@opencode/ui button node unavailable")
})

function redHandlers(): BoardViewHandlers {
    return emptyHandlers()
}

function reviewState(overrides: Record<string, unknown> = {}) {
    const base = modelModule.initialBoardState()
    return {
        ...base,
        version: 1,
        phase: "ready",
        directory: "/repo",
        initialized: true,
        loaded: true,
        tasks: [
            {
                id: "T-0001",
                title: "Ready task",
                status: "ready",
                priority: 2,
                size: "M",
                risk: "risky",
                tags: ["ui"],
                blocked_reason: "waiting on review",
                deps: ["T-0000"],
            },
            {
                id: "T-0002",
                title: "Doing task",
                status: "doing",
                priority: 1,
                size: "S",
                risk: "standard",
                owner: "worker",
            },
            { id: "T-0003", title: "Done task", status: "done", priority: 3, size: "L", risk: "trivial" },
        ],
        status: {
            paused: false,
            counts: { ready: 1, doing: 1, review: 0, blocked: 0, done: 1 },
            wip: { load: 1, max_load: 4, mode: "auto" },
            capacity: { reason: "ok" },
            needs_tick: true,
            plugin_version: "0.8.23",
            engine_version: "0.8.1",
            engine_protocol: 12,
        },
        loop: { session: "ses_child", running: true, parent: "ses_parent" },
        ...overrides,
    }
}

function modelForState(overrides: Record<string, unknown> = {}) {
    return modelModule.boardModel(reviewState(overrides) as never, 0)
}

test("red: reviewed side panel header has loop chip, load bars, ready notice, and no old action row", () => {
    const rendered = viewModule
        .createView(modelModule.PANEL_DESIGN_TOKENS)
        .renderBoard(createFakeUi(), createFakeView().view, modelForState(), redHandlers())
    assert.ok(findUiNode(rendered, "fleet-loop"))
    assert.match(String(findUiNode(rendered, "fleet-loop")?.props.text), /Fleet loop running/)
    assert.match(String(findUiNode(rendered, "fleet-load")?.props.text), /1\/4/)
    assert.equal(findUiNode(rendered, "fleet-notice-title")?.text, "1 ready task")
    assert.equal(findUiNode(rendered, "fleet-notice-text")?.text, "can start now")
    assert.equal(findUiNode(rendered, "fleet-run")?.props.text, "Run tick")
    assert.equal(findUiNode(rendered, "fleet-actions"), undefined)
    assert.equal(findUiNode(rendered, "fleet-loop-status"), undefined)
})

test("red: list default collapses done and shows reviewed row fields", () => {
    const rendered = viewModule
        .createView(modelModule.PANEL_DESIGN_TOKENS)
        .renderBoard(createFakeUi(), createFakeView().view, modelForState(), redHandlers())
    assert.ok(findUiNode(rendered, "fleet-group-toggle-done"))
    assert.equal(findUiNode(rendered, "fleet-card-T-0003"), undefined)
    assert.ok(findUiNode(rendered, "fleet-card-glyph-T-0001"))
    assert.ok(findUiNode(rendered, "fleet-card-rail-T-0001-work"))
    assert.ok(findUiNode(rendered, "fleet-card-rail-T-0001-merge"))
    assert.ok(findUiNode(rendered, "fleet-card-reason-T-0001"))
    assert.ok(findUiNode(rendered, "fleet-filter"))
    assert.ok(findUiNode(rendered, "fleet-sort"))
    assert.equal(findUiNode(rendered, "fleet-view-list")?.props.pressed, true)
    assert.equal(findUiNode(rendered, "fleet-view-board")?.props.pressed, false)
    const lanes = findUiNode(rendered, "fleet-lanes")
    const archived = findUiNode(rendered, "fleet-lane-archived")
    assert.equal(archived?.type, "row")
    assert.equal(findUiNode(rendered, "fleet-lane-archived-label")?.text, "Archived")
    assert.equal(lanes?.props.scrollX, true)
})

test("red: detail shows stage cards, next action, interactive tabs, and two-column properties", () => {
    const rendered = viewModule.createView(modelModule.PANEL_DESIGN_TOKENS).renderTaskDetail(
        createFakeUi(),
        createFakeView().view,
        modelForState({
            detail: { id: "T-0001", task: reviewState().tasks[0], history: [], loading: false, error: "" },
        }),
        redHandlers(),
    )
    assert.ok(findUiNode(rendered, "fleet-detail-stage-card-work"))
    assert.ok(findUiNode(rendered, "fleet-detail-stage-card-ci"))
    assert.ok(findUiNode(rendered, "fleet-detail-next-title"))
    assert.equal(findUiNode(rendered, "fleet-detail-next-action")?.props.text, "Task actions")
    assert.ok(findUiNode(rendered, "fleet-detail-tab-reviews"))
    assert.ok(findUiNode(rendered, "fleet-detail-properties"))
    assert.ok(findUiNode(rendered, "fleet-detail-prev"))
    assert.ok(findUiNode(rendered, "fleet-detail-next-card"))
    assert.ok(findUiNode(rendered, "fleet-detail-actions"))
})

test("red: narrow layout omits bars, size, engine and protocol and uses icon actions", () => {
    const rendered = viewModule
        .createView(modelModule.PANEL_DESIGN_TOKENS)
        .renderBoard(
            createFakeUi(),
            createFakeView().view,
            modelForState({ placement: "popup", width: 360 }),
            redHandlers(),
        )
    assert.doesNotMatch(String(findUiNode(rendered, "fleet-load")?.props.text), /▮|▯/)
    assert.equal(findUiNode(rendered, "fleet-add")?.props.text, "+")
    assert.equal(findUiNode(rendered, "fleet-card-size-T-0001"), undefined)
    assert.doesNotMatch(String(findUiNode(rendered, "fleet-footer-version")?.text), /engine|protocol/)
    assert.equal(findUiNode(rendered, "fleet-card-top-T-0001")?.props.wrap, false)
    assert.equal(findUiNode(rendered, "fleet-card-title-T-0001")?.props.minW, 0)
})

test("red: mobile detail tabs meet 44px touch targets", () => {
    const rendered = viewModule.createView(modelModule.PANEL_DESIGN_TOKENS).renderTaskDetail(
        createFakeUi(),
        createFakeView().view,
        modelForState({
            placement: "mobile",
            detail: { id: "T-0001", task: reviewState().tasks[0], history: [], loading: false, error: "" },
        }),
        redHandlers(),
    )
    for (const tab of ["overview", "reviews", "activity", "files"]) {
        assert.equal(findUiNode(rendered, `fleet-detail-tab-${tab}`)?.props.minH, 44, tab)
        assert.equal(findUiNode(rendered, `fleet-detail-tab-${tab}`)?.props.minW, 44, tab)
    }
})

test("red: topological cycle warning renders alongside a board read error and hides flip", () => {
    // Arrange
    const columns = Object.fromEntries(
        ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled", "archived"].map((column) => [
            column,
            { key: "topological", direction: "asc" },
        ]),
    )
    const model = modelForState({
        error: "read offline",
        sort: { sync: true, active: { key: "topological", direction: "asc" }, columns },
        tasks: [
            {
                id: "T-0001",
                title: "Cycle ready",
                status: "ready",
                priority: 1,
                size: "S",
                risk: "standard",
                deps: ["T-0002"],
            },
            {
                id: "T-0002",
                title: "Cycle doing",
                status: "doing",
                priority: 2,
                size: "S",
                risk: "standard",
                deps: ["T-0001"],
            },
        ],
    })

    // Act
    const rendered = viewModule
        .createView(modelModule.PANEL_DESIGN_TOKENS)
        .renderBoard(createFakeUi(), createFakeView().view, model, redHandlers())

    // Assert
    assert.equal(findUiNode(rendered, "fleet-error-banner")?.type, "row")
    assert.equal(findUiNode(rendered, "fleet-error-text")?.text, "read offline")
    assert.equal(findUiNode(rendered, "fleet-sort-warning")?.type, "row")
    assert.equal(
        findUiNode(rendered, "fleet-sort-warning-text")?.text,
        "Dependency cycle detected; order within the cycle uses priority",
    )
    assert.equal(findUiNode(rendered, "fleet-sort-flip-ready"), undefined)
    assert.equal(findUiNode(rendered, "fleet-sort-ready")?.props.text, "Topological sort")
})

test("red: topological sort without a cycle omits the warning and flip controls", () => {
    // Arrange
    const columns = {
        ready: { key: "topological", direction: "asc" },
        doing: { key: "priority", direction: "desc" },
    }
    const model = modelForState({
        sort: { sync: false, active: { key: "topological", direction: "asc" }, columns },
        tasks: [
            {
                id: "T-0001",
                title: "Prerequisite",
                status: "ready",
                priority: 1,
                size: "S",
                risk: "standard",
                deps: [],
            },
            {
                id: "T-0002",
                title: "Dependent",
                status: "ready",
                priority: 2,
                size: "S",
                risk: "standard",
                deps: ["T-0001"],
            },
            {
                id: "T-0003",
                title: "Working task",
                status: "doing",
                priority: 3,
                size: "S",
                risk: "standard",
                deps: [],
            },
        ],
    })

    // Act
    const rendered = viewModule
        .createView(modelModule.PANEL_DESIGN_TOKENS)
        .renderBoard(createFakeUi(), createFakeView().view, model, redHandlers())

    // Assert
    assert.equal(findUiNode(rendered, "fleet-sort-warning"), undefined)
    assert.equal(findUiNode(rendered, "fleet-sort-flip-ready"), undefined)
    assert.equal(findUiNode(rendered, "fleet-sort-flip-doing")?.type, "button")
    assert.equal(findUiNode(rendered, "fleet-sort-flip-doing")?.props.text, "Desc ↓")
})
