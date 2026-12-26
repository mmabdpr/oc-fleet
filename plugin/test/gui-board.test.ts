import assert from "node:assert/strict"
import test from "node:test"
import {
    BOARD_COLUMNS,
    SPINNER_FRAMES,
    createBoardNavigation,
    nextSpinnerIndex,
    resetBoardSession,
    restoredSortState,
    spinnerFrame,
    storedSortState,
} from "../src/gui-board.ts"
import type { LoopInfo } from "../src/gui-controller.ts"

// State-based unit tests for the board lane, spinner, navigation, session
// reset, and persisted sort-state helpers extracted from the GUI JSX shell.

function loop(overrides: Partial<LoopInfo> = {}): LoopInfo {
    return { paused: false, ...overrides }
}

function navigationPorts(overrides: Partial<Parameters<typeof createBoardNavigation>[0]> = {}) {
    const tabs: Array<{ server: string; id: string }> = []
    const ports = {
        sessionId: () => "ses_current",
        serverId: () => "srv_1",
        loop: () => loop(),
        openTab: (server: string, id: string) => {
            tabs.push({ server, id })
        },
        t: (key: string) => key,
        ...overrides,
    }
    return { ports, tabs }
}

test("BOARD_COLUMNS lists the seven board lanes in display order", () => {
    const ids = BOARD_COLUMNS.map((column) => column.id)

    assert.deepEqual(ids, ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled"])
})

test("spinnerFrame walks the frame string and nextSpinnerIndex wraps", () => {
    const first = spinnerFrame(0)
    const second = spinnerFrame(1)
    const wrapped = spinnerFrame(SPINNER_FRAMES.length)

    assert.equal(first, "⠋")
    assert.equal(second, "⠙")
    assert.equal(wrapped, first)
    assert.equal(nextSpinnerIndex(SPINNER_FRAMES.length - 1), 0)
    assert.equal(nextSpinnerIndex(0), 1)
})

test("openLoop focuses the loop session tab", () => {
    const { ports, tabs } = navigationPorts({
        loop: () => loop({ session: "ses_loop" }),
    })
    const navigation = createBoardNavigation(ports)

    navigation.openLoop()

    assert.deepEqual(tabs, [{ server: "srv_1", id: "ses_loop" }])
})

test("openLoop does nothing when the loop has no session", () => {
    const { ports, tabs } = navigationPorts({ loop: () => loop() })
    const navigation = createBoardNavigation(ports)

    navigation.openLoop()

    assert.deepEqual(tabs, [])
})

test("orchestrator returns the loop parent when it differs from this session", () => {
    // Arrange
    const navigation = createBoardNavigation(
        navigationPorts({
            loop: () => loop({ parent: "ses_parent" }),
        }).ports,
    )

    // Act
    const parent = navigation.orchestrator()

    // Assert
    assert.equal(parent, "ses_parent")
})

test("orchestrator hides the loop parent when it matches this session", () => {
    // Arrange
    const navigation = createBoardNavigation(
        navigationPorts({
            loop: () => loop({ parent: "ses_current" }),
        }).ports,
    )

    // Act
    const parent = navigation.orchestrator()

    // Assert
    assert.equal(parent, undefined)
})

test("orchestrator returns undefined when there is no loop", () => {
    // Arrange
    const navigation = createBoardNavigation(
        navigationPorts({
            loop: () => null,
        }).ports,
    )

    // Act
    const parent = navigation.orchestrator()

    // Assert
    assert.equal(parent, undefined)
})

test("openOrchestrator focuses the parent session tab", () => {
    const { ports, tabs } = navigationPorts({
        loop: () => loop({ parent: "ses_parent" }),
    })
    const navigation = createBoardNavigation(ports)

    navigation.openOrchestrator()

    assert.deepEqual(tabs, [{ server: "srv_1", id: "ses_parent" }])
})

test("openOrchestrator does nothing without a parent", () => {
    const { ports, tabs } = navigationPorts({ loop: () => loop({ parent: "ses_current" }) })
    const navigation = createBoardNavigation(ports)

    navigation.openOrchestrator()

    assert.deepEqual(tabs, [])
})

test("orchestratorButtonLabel shows open when the loop is another session", () => {
    // Arrange
    const navigation = createBoardNavigation(navigationPorts({ loop: () => loop({ session: "ses_other" }) }).ports)

    // Act
    const label = navigation.orchestratorButtonLabel()

    // Assert
    assert.equal(label, "board.openOrchestrator")
})

test("orchestratorButtonLabel shows return when the loop is this session", () => {
    // Arrange
    const navigation = createBoardNavigation(navigationPorts({ loop: () => loop({ session: "ses_current" }) }).ports)

    // Act
    const label = navigation.orchestratorButtonLabel()

    // Assert
    assert.equal(label, "board.returnOrchestrator")
})

test("resetBoardSession clears every session read model before refreshing", () => {
    const calls: string[] = []

    resetBoardSession(
        {
            clearStatus: () => calls.push("status"),
            clearTasks: () => calls.push("tasks"),
            clearLoop: () => calls.push("loop"),
            clearError: () => calls.push("error"),
            clearFleetMissing: () => calls.push("fleetMissing"),
            clearLoaded: () => calls.push("loaded"),
            closeDetail: () => calls.push("detail"),
            closeRules: () => calls.push("rules"),
            refresh: (root) => calls.push(`refresh ${root}`),
        },
        "/repo",
    )

    assert.deepEqual(calls, [
        "status",
        "tasks",
        "loop",
        "error",
        "fleetMissing",
        "loaded",
        "detail",
        "rules",
        "refresh /repo",
    ])
})

test("storedSortState converts active and per-column sorts into the persisted shape", () => {
    // Arrange
    const state = {
        sync: false,
        active: { key: "priority" as const, direction: "asc" as const },
        columns: {
            ready: { key: "priority" as const, direction: "asc" as const },
            done: undefined,
        },
    }

    // Act
    const stored = storedSortState(state)

    // Assert
    assert.deepEqual(stored, {
        sync: false,
        active: { key: "priority", direction: "asc" },
        columns: { ready: { key: "priority", direction: "asc" } },
    })
})

test("storedSortState omits an inactive sort and empty columns", () => {
    // Arrange
    const state = { sync: true, active: undefined, columns: {} }

    // Act
    const stored = storedSortState(state)

    // Assert
    assert.deepEqual(stored, { sync: true, active: undefined, columns: {} })
})

test("restoredSortState rebuilds shared state from the persisted shape", () => {
    // Arrange
    const stored = {
        sync: false,
        active: { key: "title" as const, direction: "desc" as const },
        columns: { ready: { key: "title" as const, direction: "desc" as const } },
    }

    // Act
    const restored = restoredSortState(stored)

    // Assert
    assert.deepEqual(restored, {
        sync: false,
        active: { key: "title", direction: "desc" },
        columns: { ready: { key: "title", direction: "desc" } },
    })
})

test("restoredSortState restores an inactive sort with no columns", () => {
    // Arrange
    const stored = { sync: true, active: undefined, columns: {} }

    // Act
    const restored = restoredSortState(stored)

    // Assert
    assert.deepEqual(restored, { sync: true, active: undefined, columns: {} })
})
