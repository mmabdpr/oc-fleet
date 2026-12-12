import assert from "node:assert/strict"
import test from "node:test"
import {
    BOARD_COLUMNS,
    SPINNER_FRAMES,
    createBoardNavigation,
    nextSpinnerIndex,
    resetBoardSession,
    spinnerFrame,
} from "../src/gui-board.ts"
import type { LoopInfo } from "../src/gui-controller.ts"

// State-based unit tests for the board lane, spinner, navigation, and session
// reset helpers extracted from the GUI JSX shell.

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

test("coordinator exposes the loop parent only when it differs from this session", () => {
    const sameSession = createBoardNavigation(
        navigationPorts({
            loop: () => loop({ parent: "ses_current" }),
        }).ports,
    )
    const otherParent = createBoardNavigation(
        navigationPorts({
            loop: () => loop({ parent: "ses_parent" }),
        }).ports,
    )
    const noLoop = createBoardNavigation(
        navigationPorts({
            loop: () => null,
        }).ports,
    )

    assert.equal(sameSession.coordinator(), undefined)
    assert.equal(otherParent.coordinator(), "ses_parent")
    assert.equal(noLoop.coordinator(), undefined)
})

test("openCoordinator focuses the parent session tab", () => {
    const { ports, tabs } = navigationPorts({
        loop: () => loop({ parent: "ses_parent" }),
    })
    const navigation = createBoardNavigation(ports)

    navigation.openCoordinator()

    assert.deepEqual(tabs, [{ server: "srv_1", id: "ses_parent" }])
})

test("openCoordinator does nothing without a parent", () => {
    const { ports, tabs } = navigationPorts({ loop: () => loop({ parent: "ses_current" }) })
    const navigation = createBoardNavigation(ports)

    navigation.openCoordinator()

    assert.deepEqual(tabs, [])
})

test("coordinatorButtonLabel toggles between open and return", () => {
    const open = createBoardNavigation(navigationPorts({ loop: () => loop({ session: "ses_other" }) }).ports)
    const back = createBoardNavigation(navigationPorts({ loop: () => loop({ session: "ses_current" }) }).ports)

    assert.equal(open.coordinatorButtonLabel(), "board.openCoordinator")
    assert.equal(back.coordinatorButtonLabel(), "board.returnCoordinator")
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
