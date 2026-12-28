import assert from "node:assert/strict"
import test from "node:test"
import { defineBoardUiContracts } from "./contracts/board-ui.ts"
import {
    BoardUiNodeUnavailableError,
    createFakeTask,
    createFakeUi,
    createFakeView,
    createPsychoscriptHostFixture,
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
