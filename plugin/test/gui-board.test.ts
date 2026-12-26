import assert from "node:assert/strict"
import test from "node:test"
import {
    BOARD_COLUMNS,
    CARD_TAG_WIDTH,
    SPINNER_FRAMES,
    boardTagButtonLabel,
    cardTagLine,
    columnTagButtonLabel,
    columnTasksFor,
    createBoardNavigation,
    nextSpinnerIndex,
    resetBoardSession,
    restoredSortState,
    spinnerFrame,
    storedSortState,
    withBoardTagInput,
    withColumnTagInput,
} from "../src/gui-board.ts"
import type { BoardTask, LoopInfo } from "../src/gui-controller.ts"
import { NO_TAG_FILTERS } from "../src/tui-format.ts"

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

test("BOARD_COLUMNS labels the doing lane In progress while keeping its wire id", () => {
    // Arrange
    const columns = BOARD_COLUMNS

    // Act
    const doing = columns.find((column) => column.id === "doing")

    // Assert
    assert.equal(doing?.title, "In progress")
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

function card(id: string, status: string, tags?: string[]): BoardTask {
    return {
        id,
        title: `Task ${id}`,
        status,
        size: "S",
        risk: "standard",
        priority: 1,
        approvals: 0,
        review_count: 0,
        deps: [],
        lease_expired: false,
        updated_at: "2026-01-01T00:00:00Z",
        ...(tags ? { tags } : {}),
    }
}

const TAGGED = [
    card("T-1", "ready", ["gui", "Bug"]),
    card("T-2", "ready", ["gui"]),
    card("T-3", "ready"),
    card("T-4", "doing", ["gui", "bug"]),
]

// State-based unit tests for the pure tag-filter projection.
const FILTER_CASES: Array<{
    name: string
    column: string
    query: string
    filters: Parameters<typeof columnTasksFor>[3]
    ids: string[]
}> = [
    {
        name: "no filter keeps every card in the column",
        column: "ready",
        query: "",
        filters: NO_TAG_FILTERS,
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

for (const item of FILTER_CASES) {
    test(`columnTasksFor: ${item.name}`, () => {
        // Arrange
        const input = TAGGED
        const filters = item.filters

        // Act
        const result = columnTasksFor(input, item.column, item.query, filters)

        // Assert
        assert.deepEqual(
            result.map((task) => task.id),
            item.ids,
        )
    })
}

test("columnTasksFor returns a new list and leaves the input tasks unchanged", () => {
    // Arrange
    const input = TAGGED.map((task) => ({ ...task }))
    const snapshot = JSON.stringify(input)

    // Act
    const result = columnTasksFor(input, "ready", "", NO_TAG_FILTERS)

    // Assert
    assert.notEqual(result, input)
    assert.equal(JSON.stringify(input), snapshot)
})

test("cardTagLine collapses long tag lists into a bounded overflow line", () => {
    // Arrange
    const many = card("T-9", "ready", ["alpha", "beta", "gamma", "delta", "epsilon", "zeta"])

    // Act
    const line = cardTagLine(many)

    // Assert
    assert.match(line, /^#alpha .* \+\d+$/)
    assert.ok(line.length <= CARD_TAG_WIDTH)
})

test("cardTagLine renders nothing for an untagged card", () => {
    // Arrange
    const untagged = card("T-8", "ready")

    // Act
    const line = cardTagLine(untagged)

    // Assert
    assert.equal(line, "")
})

test("cardTagLine renders one chip for a single tag", () => {
    // Arrange
    const single = card("T-7", "ready", ["gui"])

    // Act
    const line = cardTagLine(single)

    // Assert
    assert.equal(line, "#gui")
})

test("boardTagButtonLabel is bare without board filters", () => {
    // Arrange
    const filters = NO_TAG_FILTERS

    // Act
    const label = boardTagButtonLabel(filters)

    // Assert
    assert.equal(label, "Tags")
})

test("boardTagButtonLabel names the active board filter", () => {
    // Arrange
    const filters = { board: ["gui"], lanes: { ready: ["bug", "x"] } }

    // Act
    const label = boardTagButtonLabel(filters)

    // Assert
    assert.equal(label, "Tags: #gui")
})

test("columnTagButtonLabel counts the active tags for its column", () => {
    // Arrange
    const filters = { board: ["gui"], lanes: { ready: ["bug", "x"] } }

    // Act
    const label = columnTagButtonLabel(filters, "ready")

    // Assert
    assert.equal(label, "#2")
})

test("columnTagButtonLabel is bare for an unfiltered column", () => {
    // Arrange
    const filters = { board: ["gui"], lanes: { ready: ["bug", "x"] } }

    // Act
    const label = columnTagButtonLabel(filters, "doing")

    // Assert
    assert.equal(label, "#")
})

test("withBoardTagInput replaces board tags and keeps column filters", () => {
    // Arrange
    const start = { board: ["gui"], lanes: { ready: ["bug"] } }

    // Act
    const board = withBoardTagInput(start, "#A, b")

    // Assert
    assert.deepEqual(board, { board: ["a", "b"], lanes: { ready: ["bug"] } })
})

test("withColumnTagInput clears one column without touching board or other columns", () => {
    // Arrange
    const start = { board: ["gui"], lanes: { ready: ["bug"] } }

    // Act
    const column = withColumnTagInput(start, "ready", "")

    // Assert
    assert.deepEqual(column, { board: ["gui"], lanes: {} })
})

test("filtering a column then sorting keeps exactly the matching set", () => {
    // Arrange
    const input = [card("T-2", "ready", ["gui"]), card("T-1", "ready", ["gui"]), card("T-3", "ready")]
    const filters = { board: ["gui"], lanes: {} }

    // Act
    const sorted = columnTasksFor(input, "ready", "", filters).sort((a, b) => a.id.localeCompare(b.id))

    // Assert
    assert.deepEqual(
        sorted.map((task) => task.id),
        ["T-1", "T-2"],
    )
})

test("a column filter ignores tags set for other columns", () => {
    // Arrange
    const filters = { board: [], lanes: { doing: ["nope"] } }

    // Act
    const ready = columnTasksFor(TAGGED, "ready", "", filters)

    // Assert
    assert.equal(ready.length, 3)
})

test("a column filter applies only to its own column", () => {
    // Arrange
    const filters = { board: [], lanes: { doing: ["nope"] } }

    // Act
    const doing = columnTasksFor(TAGGED, "doing", "", filters)

    // Assert
    assert.equal(doing.length, 0)
})
